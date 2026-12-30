namespace WoofWare.PawPrint.Test

open System
open System.Reflection
open System.Reflection.Metadata.Ecma335
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// The fields of open types, checked against the host's reflection over the same image of CoreLib.
///
/// The receivers are the open types reflection can reach from CoreLib's generic definitions: each
/// definition, its base classes and its interfaces, and the declared types of its fields. A generic
/// definition's inherited and interface fields are looked up on those types, so a guest asks for
/// their fields without naming them.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestOpenTypeFields =

    // The factory is intentionally undisposed: the DumpedAssembly loggers close over its sinks and
    // outlive this scope.
    let private loggerFactory : Microsoft.Extensions.Logging.ILoggerFactory =
        let _, loggerFactory = LoggerFactory.makeTest ()
        loggerFactory

    let private corelib : DumpedAssembly =
        Assembly.readFile loggerFactory HostImage.coreLibPath

    let private hostCoreLib : Assembly = typeof<obj>.Assembly

    let private images : HostTypeTarget.Images = [ hostCoreLib, corelib ]

    let private bct : BaseClassTypes<DumpedAssembly> = BaseClassTypes.ofCorelib corelib

    let private coreState : IlMachineState =
        let initial =
            IlMachineState.initial loggerFactory HostImage.runtimeDirs HostImage.nativeRuntime corelib

        { initial with
            TypeSystem =
                { initial.TypeSystem with
                    ConcreteTypes =
                        Corelib.concretizeAll initial.TypeSystem._LoadedAssemblies bct AllConcreteTypes.Empty
                }
        }

    let private declared : BindingFlags =
        BindingFlags.Public
        ||| BindingFlags.NonPublic
        ||| BindingFlags.Instance
        ||| BindingFlags.Static
        ||| BindingFlags.DeclaredOnly

    /// `HostTypeTarget` builds no function pointer.
    let rec private mentionsFunctionPointer (t : Type) : bool =
        t.IsFunctionPointer
        || (t.HasElementType && mentionsFunctionPointer (t.GetElementType ()))
        || (t.IsGenericType
            && t.GetGenericArguments () |> Array.exists mentionsFunctionPointer)

    let private receivers : Lazy<Type list> =
        lazy
            let rec bases (t : Type) : Type list =
                match t.BaseType with
                | null -> []
                | parent -> parent :: bases parent

            hostCoreLib.GetTypes ()
            |> Seq.filter (fun t -> t.IsGenericTypeDefinition)
            |> Seq.collect (fun definition ->
                seq {
                    yield definition
                    yield! bases definition
                    yield! definition.GetInterfaces ()
                    yield! definition.GetFields declared |> Seq.map (fun f -> f.FieldType)
                }
            )
            |> Seq.filter (fun t ->
                t.IsGenericType
                && t.ContainsGenericParameters
                && not (mentionsFunctionPointer t)
            )
            |> Seq.distinct
            |> List.ofSeq

    let private report (failures : string list) : unit =
        if not failures.IsEmpty then
            let shown = failures |> List.truncate 40 |> String.concat "\n"
            failwith $"%d{failures.Length} disagreements with the host CLR:\n%s{shown}"

    [<Test>]
    let ``The type of every field of an open CoreLib type agrees with the host`` () : unit =
        let mutable state = coreState
        let mutable failures = []
        let mutable openConstructed = 0
        let mutable mentioningVariable = 0

        for receiver in receivers.Force () do
            let after, receiverTarget =
                HostTypeTarget.target loggerFactory bct images state receiver

            state <- after

            for field in receiver.GetFields declared do
                if not (mentionsFunctionPointer field.FieldType) then
                    let after, expected =
                        HostTypeTarget.target loggerFactory bct images state field.FieldType

                    let row =
                        corelib.Fields.[MetadataTokens.FieldDefinitionHandle (field.MetadataToken &&& 0x00FFFFFF)]

                    state <- after

                    let result =
                        try
                            ReflectedFieldType.ofField loggerFactory bct "test" state corelib row receiverTarget
                            |> Ok
                        with e ->
                            Error e.Message

                    match result with
                    | Error message -> failures <- $"%O{receiver}.%s{field.Name}: threw %s{message}" :: failures
                    | Ok (after, actual) ->
                        state <- after

                        if actual <> expected then
                            failures <- $"%O{receiver}.%s{field.Name}: %O{actual}, host %O{field.FieldType}" :: failures

                    if not receiver.IsGenericTypeDefinition then
                        openConstructed <- openConstructed + 1

                        if field.FieldType.ContainsGenericParameters then
                            mentioningVariable <- mentioningVariable + 1

        report (List.rev failures)

        TestContext.Progress.WriteLine
            $"%d{receivers.Force().Length} open types; %d{openConstructed} fields of open constructions, %d{mentioningVariable} mentioning a variable"

        // Guards against a corpus gone quietly empty.
        Assert.That (openConstructed, Is.GreaterThanOrEqualTo 100)
        Assert.That (mentioningVariable, Is.GreaterThanOrEqualTo 50)

    /// Where an open construction is shared over `__Canon`, its static fields' handles belong to the
    /// canonical form, and `GetFieldFromHandle` does not find the field on the type the guest asked;
    /// where it is not, the handle belongs to the construction itself. So the host says which
    /// constructions are shared.
    [<Test>]
    let ``Which open constructions are shared agrees with the host`` () : unit =
        let mutable state = coreState
        let mutable failures = []
        let mutable shared = 0
        let mutable unshared = 0

        let witness (receiver : Type) : FieldInfo option =
            receiver.GetFields declared
            |> Array.tryFind (fun f -> f.IsStatic && not f.IsLiteral)

        let variables =
            typedefof<Collections.Generic.Dictionary<obj, obj>>.GetGenericArguments ()

        let pair (a : Type) (b : Type) : Type =
            typedefof<Collections.Generic.KeyValuePair<obj, obj>>.MakeGenericType (a, b)

        // Arguments of each kind the rule tells apart, applied to a definition with a static field.
        let arguments : Type list =
            [
                variables.[0]
                variables.[0].MakeArrayType ()
                variables.[0].MakeArrayType 2
                typedefof<Collections.Generic.List<obj>>
                typedefof<Collections.Generic.List<obj>>.MakeGenericType variables.[0]
                typedefof<Collections.Generic.IEnumerable<obj>>.MakeGenericType variables.[0]
                typedefof<Collections.Generic.KeyValuePair<obj, obj>>
                pair variables.[0] variables.[1]
                pair variables.[0] typeof<int>
                pair variables.[0] typeof<string>
                pair variables.[0] (variables.[1].MakeArrayType ())
                pair (pair variables.[0] typeof<int>) variables.[1]
                pair (pair variables.[0] typeof<obj>) variables.[1]
            ]

        let constructed =
            arguments
            |> List.map (fun argument -> typedefof<Collections.Generic.List<obj>>.MakeGenericType argument)

        let candidates =
            constructed
            @ (receivers.Force () |> List.filter (fun t -> not t.IsGenericTypeDefinition))
            |> List.distinct

        for receiver in candidates do
            match witness receiver with
            | None -> ()
            | Some field ->
                let expected =
                    try
                        FieldInfo.GetFieldFromHandle (field.FieldHandle, receiver.TypeHandle)
                        |> ignore<FieldInfo>

                        false
                    with :? ArgumentException ->
                        true

                if expected then
                    shared <- shared + 1
                else
                    unshared <- unshared + 1

                let after, target = HostTypeTarget.target loggerFactory bct images state receiver

                state <- after

                match target with
                | RuntimeTypeHandleTarget.OpenConstructed (_, arguments) ->
                    let actual =
                        arguments
                        |> List.exists (IlMachineRuntimeMetadata.isSharedArgumentTarget bct state "test")

                    if actual <> expected then
                        failures <- $"%O{receiver}: shared %b{actual}, host %b{expected}" :: failures
                | other -> failures <- $"%O{receiver}: is not an open construction but %O{other}" :: failures

        report (List.rev failures)
        TestContext.Progress.WriteLine $"%d{shared} shared, %d{unshared} not"
        constructed |> List.forall (fun t -> (witness t).IsSome) |> shouldEqual true
        Assert.That (shared, Is.GreaterThanOrEqualTo 8)
        Assert.That (unshared, Is.GreaterThanOrEqualTo 5)

    /// `program`, whose `Main` returns 0 where the real runtime answers as it expects; PawPrint must
    /// refuse, naming `native` and the canonical form.
    let private refusesSharedConstruction (name : string) (native : string) (program : string) : unit =
        {
            Assemblies = [ CrossAssemblySpec.entryPoint name [] [ program ] ]
            EntryAssemblyName = name
            ExpectedReturnCode = 0
        }
        |> CrossAssemblyHarness.runTestExpectingRefusal [ "TODO" ; native ; "System.__Canon" ] [] []

    /// The handle's own declaring type is refused by the real runtime, because the handle belongs to
    /// `Base<__Canon>`. PawPrint's handle is the exact type's, so going on would find the field.
    [<Test>]
    let ``The handle of a static field shared over Canon is refused`` () : unit =
        """
using System;
using System.Reflection;

public class Base<T> { public static int Shared; }
public class Derived<U> : Base<U[]> { }

public static class Program
{
    public static int Main()
    {
        Type open = typeof(Derived<>).BaseType;
        FieldInfo shared = open.GetField("Shared");
        if (shared.DeclaringType != open) return 1;
        try
        {
            FieldInfo.GetFieldFromHandle(shared.FieldHandle, open.TypeHandle);
            return 2;
        }
        catch (ArgumentException)
        {
            return 0;
        }
    }
}
"""
        |> refusesSharedConstruction "SharedOpenStaticHandle" "RuntimeFieldHandle.GetApproxDeclaringMethodTable"

    /// The real runtime answers from `S<__Canon>`, which contains no generic variable.
    [<Test>]
    let ``Marshal.OffsetOf on an open construction shared over Canon is refused`` () : unit =
        """
using System;
using System.Runtime.InteropServices;

public struct S<T> { public int A; public int B; }
public class Holder<U> { public S<U[]> Field; }

public static class Program
{
    public static int Main()
    {
        Type open = typeof(Holder<>).GetField("Field").FieldType;
        return Marshal.OffsetOf(open, "B").ToInt32() == 4 ? 0 : 1;
    }
}
"""
        |> refusesSharedConstruction "SharedOpenOffsetOf" "MarshalNative_OffsetOf"
