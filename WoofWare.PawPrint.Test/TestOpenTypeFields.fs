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
                        // No type a real field has may be refused.
                        state <- NativeSignature.refuseUnloadable loggerFactory bct "test" after actual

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

    /// The handle of an open construction's static field belongs to the construction's canonical
    /// form. So the host says which constructions share one: those whose handles for one field are
    /// equal. And it says which are their own: those on which `GetFieldFromHandle` finds the field.
    [<Test>]
    let ``The canonical forms of open constructions agree with the host`` () : unit =
        let witness (receiver : Type) : FieldInfo option =
            receiver.GetFields declared
            |> Array.tryFind (fun f -> f.IsStatic && not f.IsLiteral)

        let variables =
            typedefof<Collections.Generic.Dictionary<obj, obj>>.GetGenericArguments ()

        let pair (a : Type) (b : Type) : Type =
            typedefof<Collections.Generic.KeyValuePair<obj, obj>>.MakeGenericType (a, b)

        // Arguments of each kind the rule tells apart, applied to a definition with a static field.
        let constructed : Type list =
            [
                variables.[0]
                variables.[1]
                variables.[0].MakeArrayType ()
                variables.[0].MakeArrayType 2
                typedefof<Collections.Generic.List<obj>>
                typedefof<Collections.Generic.List<obj>>.MakeGenericType variables.[0]
                typedefof<Collections.Generic.IEnumerable<obj>>.MakeGenericType variables.[0]
                typedefof<Collections.Generic.KeyValuePair<obj, obj>>
                pair variables.[0] variables.[1]
                pair variables.[0] typeof<int>
                pair variables.[0] typeof<string>
                pair variables.[0] typeof<obj>
                pair variables.[0] (variables.[1].MakeArrayType ())
                pair (variables.[0].MakeArrayType ()) typeof<string>
                pair (variables.[0].MakeArrayType ()) typeof<Collections.Generic.KeyValuePair<string, int>>
                pair (variables.[1].MakeArrayType ()) typeof<Collections.Generic.KeyValuePair<obj, int>>
                pair (pair variables.[0] typeof<int>) variables.[1]
                pair (pair variables.[0] typeof<obj>) variables.[1]
                pair (pair variables.[0] typeof<string>) variables.[1]
            ]
            |> List.map (fun argument -> typedefof<Collections.Generic.List<obj>>.MakeGenericType argument)

        constructed |> List.forall (fun t -> (witness t).IsSome) |> shouldEqual true

        let candidates =
            constructed
            @ (receivers.Force () |> List.filter (fun t -> not t.IsGenericTypeDefinition))
            |> List.distinct
            |> List.choose (fun t -> witness t |> Option.map (fun field -> t, field))

        let _, answers =
            ((coreState, []), candidates)
            ||> List.fold (fun (state, acc) (receiver, field) ->
                let state, target = HostTypeTarget.target loggerFactory bct images state receiver

                match target with
                | RuntimeTypeHandleTarget.OpenConstructed (definition, arguments) ->
                    let state, canonical =
                        IlMachineRuntimeMetadata.canonicalInstantiation
                            loggerFactory
                            bct
                            "test"
                            state
                            definition
                            arguments

                    state, (receiver, field, target, canonical) :: acc
                | other -> failwith $"%O{receiver} is not an open construction but %O{other}"
            )

        let answers = List.rev answers

        let ownForm =
            answers
            |> List.choose (fun (receiver, field, target, canonical) ->
                let expected =
                    try
                        FieldInfo.GetFieldFromHandle (field.FieldHandle, receiver.TypeHandle)
                        |> ignore<FieldInfo>

                        true
                    with :? ArgumentException ->
                        false

                if (canonical = target) = expected then
                    None
                else
                    Some $"%O{receiver}: is its own canonical form on the host: %b{expected}"
            )

        let pairs =
            List.allPairs answers answers
            |> List.filter (fun ((left, leftField, _, _), (right, rightField, _, _)) ->
                left <> right && leftField.MetadataToken = rightField.MetadataToken
            )

        let sharedOnHost ((_, left : FieldInfo, _, _), (_, right : FieldInfo, _, _)) : bool =
            left.FieldHandle.Equals right.FieldHandle

        let sharing =
            pairs
            |> List.choose (fun pair ->
                let (left, _, _, leftForm), (right, _, _, rightForm) = pair
                let expected = sharedOnHost pair

                if (leftForm = rightForm) = expected then
                    None
                else
                    Some $"%O{left} and %O{right}: share a handle on the host: %b{expected}"
            )

        report (ownForm @ sharing)

        let sharedPairs = pairs |> List.filter sharedOnHost |> List.length

        TestContext.Progress.WriteLine
            $"%d{answers.Length} constructions, %d{sharedPairs} of %d{pairs.Length} ordered pairs share a handle"

        Assert.That (sharedPairs, Is.GreaterThanOrEqualTo 20)
        Assert.That (pairs.Length - sharedPairs, Is.GreaterThanOrEqualTo 100)

    /// `List&lt;T*&gt;` and the like, which CoreCLR's class loader refuses and no C# compiler emits. An
    /// argument after a type variable is not examined, as CoreCLR does not examine it.
    [<Test>]
    let ``A signature spelling an open type no loader accepts is refused`` () : unit =
        let variable =
            typedefof<Collections.Generic.Dictionary<obj, obj>>.GetGenericArguments().[0]

        let state, variable =
            HostTypeTarget.target loggerFactory bct images coreState variable

        let identityOf (t : Type) : ResolvedTypeIdentity =
            (HostTypeTarget.typeInfoOf images t).Identity

        let list (argument : RuntimeTypeHandleTarget) : RuntimeTypeHandleTarget =
            RuntimeTypeHandleTarget.openConstructed (identityOf typedefof<Collections.Generic.List<obj>>) [ argument ]

        let check (target : RuntimeTypeHandleTarget) : unit =
            NativeSignature.refuseUnloadable loggerFactory bct "test" state target
            |> ignore<IlMachineState>

        let pointer = RuntimeTypeHandleTarget.composite CompositeShape.Pointer variable
        let byref = RuntimeTypeHandleTarget.composite CompositeShape.Byref variable

        for malformed in
            [
                list pointer
                list byref
                list (list pointer)
                RuntimeTypeHandleTarget.composite CompositeShape.OneDimArrayZero (list pointer)
                RuntimeTypeHandleTarget.composite CompositeShape.Byref byref
                RuntimeTypeHandleTarget.composite CompositeShape.Pointer byref
                // `Nullable<T>` constrains `T` to a struct.
                RuntimeTypeHandleTarget.openConstructed
                    (identityOf typedefof<Nullable<int>>)
                    [ RuntimeTypeHandleTarget.composite CompositeShape.OneDimArrayZero variable ]
            ] do
            let e = Assert.Throws<Exception> (fun () -> check malformed)
            e.Message |> shouldContainText "TypeLoadException"

        for wellFormed in
            [
                variable
                pointer
                list variable
                list (list variable)
                RuntimeTypeHandleTarget.openConstructed
                    (identityOf typedefof<Collections.Generic.Dictionary<obj, obj>>)
                    [ variable ; pointer ]
            ] do
            check wellFormed

    /// `program`, whose `Main` returns 0 where the real runtime answers as it expects; PawPrint must
    /// refuse, naming `native` and the canonical form.
    let private refusesSharedConstruction (name : string) (native : string) (program : string) : unit =
        {
            Assemblies = [ CrossAssemblySpec.entryPoint name [] [ program ] ]
            EntryAssemblyName = name
            ExpectedReturnCode = 0
        }
        |> CrossAssemblyHarness.runTestExpectingRefusal [ "TODO" ; native ; "System.__Canon" ] [] []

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

    /// The canonical form of `Container&lt;Arg&lt;U&gt;&gt;` turns on whether `Arg&lt;&gt;` is a value type,
    /// and so on its base class, in an assembly nothing else in the guest has loaded.
    [<Test>]
    let ``An argument's base class can be in an assembly not yet loaded`` () : unit =
        {
            Assemblies =
                [
                    CrossAssemblySpec.library "OpenFieldsForeignBase" [] [ "public class ForeignBase { }" ]
                    CrossAssemblySpec.entryPoint
                        "OpenFieldsForeignBaseEntry"
                        [ "OpenFieldsForeignBase" ]
                        [
                            """
using System;
using System.Reflection;

public class Arg<T> : ForeignBase { }
public class Container<T> { public static int Shared; public T Item; }
public class Holder<U> { public Container<Arg<U>> Field; }

public static class Program
{
    public static int Main()
    {
        Type open = typeof(Holder<>).GetField("Field").FieldType;
        FieldInfo shared = open.GetField("Shared");
        if (shared.FieldType != typeof(int)) return 1;
        if (!ReferenceEquals(open.GetField("Item").FieldType, open.GetGenericArguments()[0])) return 2;

        // Made by hand, over the definition, so that no signature is read on the way.
        Type made = typeof(Container<>).MakeGenericType(typeof(Arg<>));
        if (!made.GetField("Shared").FieldHandle.Equals(shared.FieldHandle)) return 3;

        return 0;
    }
}
"""
                        ]
                ]
            EntryAssemblyName = "OpenFieldsForeignBaseEntry"
            ExpectedReturnCode = 0
        }
        |> CrossAssemblyHarness.runTest

    /// A signature that spells `Foreign&lt;U&gt;` as an unconstrained class, read where `Foreign&lt;&gt;` is
    /// a struct, or a class whose parameter neither `U` nor `string` satisfies.
    [<TestCase("Field", "Struct")>]
    [<TestCase("Property", "Struct")>]
    [<TestCase("Field", "Constrained")>]
    [<TestCase("Property", "Constrained")>]
    [<TestCase("Field", "Substituted")>]
    [<TestCase("Property", "Substituted")>]
    let ``A signature whose generic type has since changed is refused`` (memberKind : string, change : string) : unit =
        let changed, refusal =
            match change with
            | "Struct" -> "public struct Foreign<T> { }", "a signature spells it"
            // Read with `string` for `U`, so that the type the constraint refuses is closed.
            | "Substituted"
            | "Constrained" -> "public class Foreign<T> where T : struct { }", "violates the constraints"
            | other -> failwith $"unknown change %s{other}"

        let library = $"OpenFields%s{change}%s{memberKind}"
        let entry = $"OpenFields%s{change}%s{memberKind}Entry"

        let declaration, read =
            match memberKind with
            | "Field" -> "public Foreign<U> Member;", "GetField(\"Member\").FieldType"
            | "Property" -> "public Foreign<U> Member => default;", "GetProperty(\"Member\").PropertyType"
            | other -> failwith $"unknown member kind %s{other}"

        let declaring =
            match change with
            | "Substituted" -> "typeof(Derived<>).BaseType"
            | _ -> "typeof(Holder<,>)"

        let program =
            $"""
using System;

public class Holder<U, V> {{ %s{declaration} }}
public class Derived<V> : Holder<string, V> {{ }}

public static class Program
{{
    public static int Main()
    {{
        try
        {{
            Type t = %s{declaring}.%s{read};
            return t == null ? 1 : 2;
        }}
        catch (TypeLoadException)
        {{
            return 0;
        }}
    }}
}}
"""

        {
            Assemblies =
                [
                    CrossAssemblySpec.library library [] [ "public class Foreign<T> { }" ]
                    CrossAssemblySpec.entryPoint entry [ library ] [ program ]
                ]
            EntryAssemblyName = entry
            ExpectedReturnCode = 0
        }
        |> CrossAssemblyHarness.runTestExpectingRefusal
            [ "TypeLoadException" ; refusal ]
            []
            [ CrossAssemblySpec.library library [] [ changed ] ]
