namespace WoofWare.PawPrint.Test

open System
open System.IO
open Microsoft.CodeAnalysis
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// `typeof(K<>).MakeGenericType(arg)` where `arg` is open but is not a type variable: a generic
/// definition, an open construction such as `S<U>`, or an array over a variable. CoreCLR judges such an
/// argument as it judges a closed one (`TypeVarTypeDesc::SatisfiesConstraints`, typedesc.cpp), from its
/// definition and from what it casts to, and `NativeRuntimeTypeHelpers.validateConstraints` must agree
/// with the host on every (constraint, argument) pair of one corpus, loaded into both.
///
/// The corpus honours the exclusions of `TestGenericConstraintSatisfaction`: no pointer, byref or `void`
/// argument, and no interface declaring a static abstract member, except in the test of that refusal.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestOpenArgumentConstraintSatisfaction =

    let private corpusSource : string =
        """
using System;
using System.Collections;

public interface IA<T> { }
public interface IVar<out T> { }
public interface IIn<in T> { }
public interface IMarker { }
public class Root { }
public class RootG<T> { }

public class CPlain<T> { }
public class CCtor<T> { public CCtor(int x) { } }
public class CHiddenCtor<T> { private CHiddenCtor() { } }
public abstract class CAbs<T> : IMarker { }
public class CDer<T> : Root, IA<T> { }
public class CDerG<T> : RootG<T>, IVar<string> { }
public class CIn<T> : IIn<object> { }
public class CSelf<T> : IA<CSelf<T>> { }
public struct SPlain<T> { }
public struct SIface<T> : IA<T>, IMarker { }
public struct SSelf<T> : IA<SSelf<T>> { }
public ref struct RPlain<T> { }
public ref struct RMarker<T> : IMarker { }
public interface IOpen<T> : IA<T> { }
public class Outer<T> { public enum E { A } public delegate void D(); }

public class Holder<U, V>
{
    public Outer<U>.E Enum;
    public Outer<U>.D Delegate;
    public Outer<U>.E[] EnumArray;
    public Outer<U>.E[,] EnumArray2;
    public CDer<V> OverSecond;
    public CDer<U[]> OverArray;
    public CDerG<int> Closed;
}

public class K_None<X> { }
public class K_Class<X> where X : class { }
public class K_Struct<X> where X : struct { }
public class K_New<X> where X : new() { }
public class K_Unmanaged<X> where X : unmanaged { }
public class K_Enum<X> where X : Enum { }
public class K_Delegate<X> where X : Delegate { }
public class K_Enumerable<X> where X : IEnumerable { }
public class K_ListInt<X> where X : System.Collections.Generic.IList<int> { }
public class K_ListUInt<X> where X : System.Collections.Generic.IList<uint> { }
public class K_ListLong<X> where X : System.Collections.Generic.IList<long> { }
public class K_Marker<X> where X : IMarker { }
public class K_Root<X> where X : Root { }
public class K_RootGInt<X> where X : RootG<int> { }
public class K_AInt<X> where X : IA<int> { }
public class K_VarObject<X> where X : IVar<object> { }
public class K_InString<X> where X : IIn<string> { }
public class K_ASelf<X> where X : IA<X> { }
public class K_ClassMarker<X> where X : class, IMarker { }
public class K_StructMarker<X> where X : struct, IMarker { }
public class K_AllowsRef<X> where X : allows ref struct { }
public class K_AllowsRefMarker<X> where X : IMarker, allows ref struct { }

public class K2_AOfSecond<X, Y> where X : IA<Y> { }
public class K2_RootGOfSecond<X, Y> where X : RootG<Y> { }
public class K2_Naked<X, Y> where X : Y { }
public class K2_SecondNeedsMarker<X, Y> where Y : IMarker { }
"""

    let private image : byte[] =
        Roslyn.compileAssembly "OpenArgumentConstraintCorpus" OutputKind.DynamicallyLinkedLibrary [] [ corpusSource ]

    let private hostAssembly : Reflection.Assembly = Reflection.Assembly.Load image

    // The factory is intentionally undisposed: the DumpedAssembly loggers close over its sinks and
    // outlive this scope.
    let private loggerFactory : Microsoft.Extensions.Logging.ILoggerFactory =
        let _, loggerFactory = LoggerFactory.makeTest ()
        loggerFactory

    let private corelib : DumpedAssembly =
        Assembly.readFile loggerFactory HostImage.coreLibPath

    let private bct : BaseClassTypes<DumpedAssembly> = BaseClassTypes.ofCorelib corelib

    let private read (image : byte[]) : DumpedAssembly =
        use stream = new MemoryStream (image)
        AssemblyApi.read loggerFactory None stream

    let private stateWith (guest : DumpedAssembly) : IlMachineState =
        let state =
            (IlMachineState.initial loggerFactory HostImage.runtimeDirs HostImage.nativeRuntime guest)
                .WithLoadedAssembly
                corelib

        { state with
            TypeSystem =
                { state.TypeSystem with
                    ConcreteTypes = Corelib.concretizeAll state.TypeSystem._LoadedAssemblies bct AllConcreteTypes.Empty
                }
        }

    let private guest : DumpedAssembly = read image

    let private images : HostTypeTarget.Images =
        [ typeof<obj>.Assembly, corelib ; hostAssembly, guest ]

    let private hostType (name : string) : Type =
        match hostAssembly.GetType name with
        | null -> failwith $"corpus type %s{name} not found in the host-loaded image"
        | ty -> ty

    /// The host's verdict: the index of the first parameter it rejects, if any.
    let private hostVerdict (definition : Type) (arguments : Type list) : int option =
        try
            definition.MakeGenericType (List.toArray arguments) |> ignore<Type>
            None
        with :? ArgumentException as e ->
            let m =
                Text.RegularExpressions.Regex.Match (e.Message, @"^GenericArguments\[(\d+)\]")

            if m.Success then
                Some (int m.Groups.[1].Value)
            else
                failwith $"the host rejected %O{definition} with an unparseable message: %s{e.Message}"

    let private pawPrintVerdict
        (images : HostTypeTarget.Images)
        (state : IlMachineState)
        (definition : Type)
        (arguments : Type list)
        : IlMachineState * int option
        =
        let state, targets =
            ((state, []), arguments)
            ||> List.fold (fun (state, acc) argument ->
                let state, target = HostTypeTarget.target loggerFactory bct images state argument
                state, target :: acc
            )

        let state, violation =
            NativeRuntimeTypeHelpers.validateConstraints
                loggerFactory
                bct
                state
                (HostTypeTarget.typeInfoOf images definition)
                (List.rev targets)

        state, violation |> Option.map (fun violation -> violation.Parameter.SequenceNumber)

    let private variables : Type[] = (hostType "Holder`2").GetGenericArguments ()

    let private openArguments : Type list =
        let u = variables.[0]

        let definitions =
            [
                "CPlain`1"
                "CCtor`1"
                "CHiddenCtor`1"
                "CAbs`1"
                "CDer`1"
                "CDerG`1"
                "CIn`1"
                "CSelf`1"
                "SPlain`1"
                "SIface`1"
                "SSelf`1"
                "RPlain`1"
                "RMarker`1"
                "IOpen`1"
            ]
            |> List.map hostType

        let field (name : string) : Type =
            (hostType "Holder`2").GetField(name).FieldType

        definitions
        @ (definitions |> List.map (fun definition -> definition.MakeGenericType u))
        @ [
            field "Enum"
            field "Delegate"
            field "EnumArray"
            field "EnumArray2"
            field "OverSecond"
            field "OverArray"
            u.MakeArrayType ()
            u.MakeArrayType 2
            typedefof<Collections.Generic.List<obj>>.MakeGenericType u
            typedefof<Nullable<int>>
            typedefof<Collections.Generic.KeyValuePair<obj, obj>>.MakeGenericType (u, typeof<int>)
            typedefof<ReadOnlyMemory<obj>>.MakeGenericType u
        ]

    let private constraintDefinitions (prefix : string) : Type list =
        hostAssembly.GetTypes ()
        |> Array.filter (fun t -> t.Name.StartsWith (prefix, StringComparison.Ordinal))
        |> Array.sortBy (fun t -> t.Name)
        |> List.ofArray

    /// Every definition with each of `argumentLists`, against the host.
    let private compareAll (definitions : Type list) (argumentLists : Type list list) : unit =
        let mutable state = stateWith guest
        let mutable failures = []
        let mutable rejected = 0
        let mutable accepted = 0

        for definition in definitions do
            for arguments in argumentLists do
                let expected = hostVerdict definition arguments

                if expected.IsSome then
                    rejected <- rejected + 1
                else
                    accepted <- accepted + 1

                let actual =
                    try
                        let after, actual = pawPrintVerdict images state definition arguments
                        state <- after
                        Ok actual
                    with e ->
                        Error e.Message

                if actual <> Ok expected then
                    let rendered = arguments |> List.map string<Type> |> String.concat ", "

                    failures <-
                        $"%s{definition.Name}<%s{rendered}>: host %O{expected}, PawPrint %O{actual}"
                        :: failures

        if not failures.IsEmpty then
            let shown = failures |> List.rev |> List.truncate 40 |> String.concat "\n"
            failwith $"%d{failures.Length} disagreements with the host CLR:\n%s{shown}"

        TestContext.Progress.WriteLine $"%d{accepted} accepted, %d{rejected} rejected"
        Assert.That (accepted, Is.GreaterThanOrEqualTo 100)
        Assert.That (rejected, Is.GreaterThanOrEqualTo 100)

    [<Test>]
    let ``Every (constraint, open argument) pair agrees with the host`` () : unit =
        let definitions = constraintDefinitions "K_"
        definitions.Length |> shouldEqual 22
        compareAll definitions (openArguments |> List.map List.singleton)

    [<Test>]
    let ``Constraints relating two parameters agree with the host`` () : unit =
        let definitions = constraintDefinitions "K2_"
        definitions.Length |> shouldEqual 4

        let byRefLike (t : Type) : bool = t.IsByRefLike

        // No parameter here allows a ref struct, which the first test covers.
        let arguments = openArguments |> List.filter (byRefLike >> not)

        [
            for argument in arguments do
                for second in
                    [
                        variables.[0]
                        variables.[1]
                        variables.[0].MakeArrayType ()
                        typeof<int>
                        typeof<int[]>
                        typeof<obj>
                        argument
                        (hostType "SIface`1").MakeGenericType variables.[0]
                    ] do
                    [ argument ; second ]
        ]
        |> compareAll definitions

    /// CoreCLR asks of an abstract argument whether it implements an interface's static abstract
    /// methods (typedesc.cpp, `HasVirtualStaticMethods`), which PawPrint does not model.
    [<Test>]
    let ``An abstract argument to a constraint with static abstract methods is refused`` () : unit =
        let image =
            Roslyn.compileAssembly
                "OpenArgumentStaticConstraint"
                OutputKind.DynamicallyLinkedLibrary
                []
                [
                    """
public interface IStatic { static abstract void M(); }
public interface IDefault { static virtual void M() { } }
public interface IDefaultChild<T> : IDefault { }
public class K_Default<X> where X : IDefault { }
public interface IChild<T> : IStatic { }
public class Implements<T> : IStatic { public static void M() { } }
public class K_Static<X> where X : IStatic { }
"""
                ]

        let host = Reflection.Assembly.Load image
        let ownGuest = read image
        let images = (host, ownGuest) :: images
        let state = (stateWith guest).WithLoadedAssembly ownGuest
        let constrained = host.GetType "K_Static`1"
        let child = host.GetType("IChild`1").MakeGenericType variables.[0]
        let closedChild = host.GetType("IChild`1").MakeGenericType typeof<int>
        let implements = host.GetType("Implements`1").MakeGenericType variables.[0]

        hostVerdict constrained [ child ] |> shouldEqual (Some 0)
        hostVerdict constrained [ implements ] |> shouldEqual None

        hostVerdict constrained [ closedChild ] |> shouldEqual (Some 0)

        for abstractArgument in [ child ; closedChild ] do
            let e =
                Assert.Throws<Exception> (fun () ->
                    pawPrintVerdict images state constrained [ abstractArgument ]
                    |> ignore<IlMachineState * int option>
                )

            e.Message |> shouldContainText "abstract static methods"

        pawPrintVerdict images state constrained [ implements ]
        |> snd
        |> shouldEqual None

        // A static virtual method with a default body asks nothing of the argument.
        let withDefault = host.GetType "K_Default`1"
        let defaultChild = host.GetType("IDefaultChild`1").MakeGenericType variables.[0]
        hostVerdict withDefault [ defaultChild ] |> shouldEqual None

        pawPrintVerdict images state withDefault [ defaultChild ]
        |> snd
        |> shouldEqual None

    /// Whether a class whose only public parameterless constructor is not one CoreCLR takes for its
    /// default constructor satisfies `new()`: it does not. No C# compiler emits either shape.
    [<TestCase "Unnamed">]
    [<TestCase "Modified">]
    [<TestCase "GenericFlagged">]
    let ``An open argument's constructor must be one CoreCLR takes for a default`` (shape : string) : unit =
        let image =
            let builder =
                Reflection.Emit.PersistedAssemblyBuilder (
                    Reflection.AssemblyName $"OpenArgumentCtor%s{shape}",
                    typeof<obj>.Assembly
                )

            let modul = builder.DefineDynamicModule "OpenArgumentCtor"

            let ty =
                modul.DefineType ("Ctor`1", Reflection.TypeAttributes.Public ||| Reflection.TypeAttributes.Class)

            ty.DefineGenericParameters [| "T" |]
            |> ignore<Reflection.Emit.GenericTypeParameterBuilder[]>

            // Without a constructor of its own, the type would be given a public parameterless one.
            let other =
                ty.DefineConstructor (
                    Reflection.MethodAttributes.Private,
                    Reflection.CallingConventions.Standard,
                    [| typeof<int64> |]
                )

            other.GetILGenerator().Emit Reflection.Emit.OpCodes.Ret

            let named =
                Reflection.MethodAttributes.SpecialName
                ||| Reflection.MethodAttributes.RTSpecialName

            let modifiers, special, parameters =
                match shape with
                | "Unnamed" -> [||], enum<Reflection.MethodAttributes> 0, [||]
                // `instance void (int32)`, whose signature is patched below.
                | "GenericFlagged" -> [||], named, [| typeof<int> |]
                | "Modified" -> [| typeof<Runtime.CompilerServices.IsConst> |], named, [||]
                | other -> failwith $"unknown shape %s{other}"

            let ctor =
                ty.DefineMethod (
                    ".ctor",
                    Reflection.MethodAttributes.Public
                    ||| Reflection.MethodAttributes.HideBySig
                    ||| special,
                    Reflection.CallingConventions.HasThis,
                    typeof<Void>,
                    null,
                    modifiers,
                    parameters,
                    null,
                    null
                )

            ctor.GetILGenerator().Emit Reflection.Emit.OpCodes.Ret
            ty.CreateType () |> ignore<Type>
            use stream = new MemoryStream ()
            builder.Save stream
            let image = stream.ToArray ()

            if shape = "GenericFlagged" then
                // The length-prefixed blob of `instance void (int32)` becomes that of
                // `instance void <>()`: the generic flag, with no type parameters.
                let original = [| 0x04uy ; 0x20uy ; 0x01uy ; 0x01uy ; 0x08uy |]
                let patched = [| 0x04uy ; 0x30uy ; 0x00uy ; 0x00uy ; 0x01uy |]

                let at =
                    [ 0 .. image.Length - original.Length ]
                    |> List.filter (fun i -> Array.sub image i original.Length = original)
                    |> List.exactlyOne

                Array.blit patched 0 image at patched.Length

            image

        let host = Reflection.Assembly.Load image
        let emitted = read image
        let state = (stateWith guest).WithLoadedAssembly emitted
        let argument = host.GetType("Ctor`1").MakeGenericType variables.[0]
        let needsNew = hostType "K_New`1"

        hostVerdict needsNew [ argument ] |> shouldEqual (Some 0)

        pawPrintVerdict ((host, emitted) :: images) state needsNew [ argument ]
        |> snd
        |> shouldEqual (Some 0)

    /// Whether `Arg&lt;K&gt;` is a value type turns on its base class, in an assembly nothing else in the
    /// guest has loaded.
    [<Test>]
    let ``An open argument's base class can be in an assembly not yet loaded`` () : unit =
        {
            Assemblies =
                [
                    CrossAssemblySpec.library "OpenArgumentForeignBase" [] [ "public class ForeignBase { }" ]
                    CrossAssemblySpec.library "OpenArgumentOtherForeignBase" [] [ "public class OtherForeignBase { }" ]
                    CrossAssemblySpec.library "OpenArgumentThirdForeignBase" [] [ "public class ThirdForeignBase { }" ]
                    CrossAssemblySpec.entryPoint
                        "OpenArgumentForeignBaseEntry"
                        [
                            "OpenArgumentForeignBase"
                            "OpenArgumentOtherForeignBase"
                            "OpenArgumentThirdForeignBase"
                        ]
                        [
                            """
using System;
using System.Collections.Generic;

public class Arg<T> : ForeignBase { }
public interface IOut<out T> { }
public class Produces<T> : IOut<Inner<T>> { }
public class Inner<T> : OtherForeignBase { }
public class ProducesVariable<T> : IOut<T> where T : Bound<T> { }
public class Bound<T> : ThirdForeignBase { }
public class NeedsOut<X> where X : IOut<object> { }
public class NeedsClass<X> where X : class { }
public class NeedsStruct<X> where X : struct { }

public static class Program
{
    public static int Main()
    {
        Type k = typeof(Dictionary<,>).GetGenericArguments()[0];

        // The type a variant argument compares, `Inner<K>`, is no argument of anything here.
        if (typeof(NeedsOut<>).MakeGenericType(typeof(Produces<>).MakeGenericType(k)) == null) return 3;

        // Nor is the class that constrains the variable compared here.
        if (typeof(NeedsOut<>).MakeGenericType(typeof(ProducesVariable<>)) == null) return 4;

        Type open = typeof(Arg<>).MakeGenericType(k);
        if (typeof(NeedsClass<>).MakeGenericType(open).GetGenericArguments()[0] != open) return 1;
        try
        {
            typeof(NeedsStruct<>).MakeGenericType(open);
            return 2;
        }
        catch (ArgumentException)
        {
            return 0;
        }
    }
}
"""
                        ]
                ]
            EntryAssemblyName = "OpenArgumentForeignBaseEntry"
            ExpectedReturnCode = 0
        }
        |> CrossAssemblyHarness.runTest
