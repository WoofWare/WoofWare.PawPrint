namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.IO
open FsUnitTyped
open Microsoft.CodeAnalysis
open NUnit.Framework
open WoofWare.PawPrint

/// `IlMachineState.isRuntimeTypeHandleTargetAssignableTo` is CoreCLR's `TypeHandle::CanCastTo`,
/// which is what reflection's `Type.IsAssignableFrom` asks of two runtime types (through
/// `CanCastToForReflection`, whose only extra rule, `T` to `Nullable<T>`, relates closed types). Here
/// a pool of types is built twice, as PawPrint targets and as host `Type`s: closed types, the
/// generic parameters of a few corpus definitions, and arrays, rank-one multi-dimensional arrays,
/// jagged arrays, pointers, byrefs and constructions over those parameters. For every ordered pair
/// with at least one side open, PawPrint's verdict must equal the host's.
///
/// The host is an outside oracle: nothing about the expected verdict is read out of the structure
/// under test. The pool has no `Nullable<T>`, so `IsAssignableFrom` and `CanCastTo` agree on it.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestCompositeTypeVariableCasts =

    let private corpusSource : string =
        """
using System;

public interface IMarker { }
public class Base { }
public class Derived : Base, IMarker { }

// Variables spread over what CoreCLR's `CanCastParam` asks of an array's element: whether the
// variable is an object reference (`ConstrainedAsObjRef`), and what it casts to.
public class N<T> { }
public class C<T> where T : class { }
public class B<T> where T : Base { }
public class V<T> where T : struct { }

// An enum nested in a generic type is generic itself, and `CanCastParam` relates it by width to a
// closed integer and to other enums, open or closed.
public enum ClosedKind { A }
public class Outer<T>
{
    public enum IntKind { A }
    public enum UIntKind : uint { A }
    public enum ByteKind : byte { A }
}
"""

    let private image : byte[] =
        Roslyn.compileAssembly "CompositeTypeVariableCastCorpus" OutputKind.DynamicallyLinkedLibrary [] [ corpusSource ]

    let private hostAssembly : Reflection.Assembly = Reflection.Assembly.Load image

    // The factory is intentionally undisposed: the DumpedAssembly loggers close over its sinks and
    // outlive this scope.
    let private loggerFactory : Microsoft.Extensions.Logging.ILoggerFactory =
        let _, loggerFactory = LoggerFactory.makeTest ()
        loggerFactory

    let private corelib : DumpedAssembly =
        Assembly.readFile loggerFactory HostImage.coreLibPath

    let private guest : DumpedAssembly =
        use stream = new MemoryStream (image)
        AssemblyApi.read loggerFactory None stream

    let private bct : BaseClassTypes<DumpedAssembly> = BaseClassTypes.ofCorelib corelib

    let private initialState : IlMachineState =
        let withAssemblies =
            (IlMachineState.initial loggerFactory ImmutableArray.Empty HostImage.nativeRuntime guest).WithLoadedAssembly
                corelib

        { withAssemblies with
            TypeSystem =
                { withAssemblies.TypeSystem with
                    ConcreteTypes =
                        Corelib.concretizeAll withAssemblies.TypeSystem._LoadedAssemblies bct AllConcreteTypes.Empty
                }
        }

    let private guestType (name : string) : TypeInfo<GenericParamFromMetadata, TypeDefn> =
        guest.TypeDefs.Values
        |> Seq.tryFind (fun ty -> ty.Name = name)
        |> Option.defaultWith (fun () -> failwith $"corpus type %s{name} not found in the PawPrint-read image")

    let private hostType (name : string) : Type =
        match hostAssembly.GetType name with
        | null -> failwith $"corpus type %s{name} not found in the host-loaded image"
        | ty -> ty

    let private corelibType (ns : string) (name : string) : TypeInfo<GenericParamFromMetadata, TypeDefn> =
        corelib.TryGetTopLevelTypeDef ns name
        |> Option.defaultWith (fun () -> failwith $"%s{ns}.%s{name} not found in corelib")

    let private definitionDefn (typeInfo : TypeInfo<GenericParamFromMetadata, TypeDefn>) : TypeDefn =
        TypeDefn.FromDefinition (
            typeInfo.Identity,
            LoadedTypeInfo.signatureTypeKind bct initialState.TypeSystem._LoadedAssemblies typeInfo
        )

    /// A pool member, spelled once for each side. `Owner` is the corpus definition whose first
    /// parameter `Defn`'s `!0` names, if it names one.
    type private Member =
        {
            Name : string
            Defn : TypeDefn
            Owner : TypeInfo<GenericParamFromMetadata, TypeDefn> option
            Host : Type
        }

    let private closed (name : string) (defn : TypeDefn) (host : Type) : Member =
        {
            Name = name
            Defn = defn
            Owner = None
            Host = host
        }

    let private closedCorelib (ns : string) (name : string) (host : Type) : Member =
        closed (string<Type> host) (definitionDefn (corelibType ns name)) host

    let private closedGuest (name : string) : Member =
        closed name (definitionDefn (guestType name)) (hostType name)

    /// Each shape over `element`, on both sides at once.
    let private szArray (element : Member) : Member =
        { element with
            Name = $"%s{element.Name}[]"
            Defn = TypeDefn.OneDimensionalArrayLowerBoundZero element.Defn
            Host = element.Host.MakeArrayType ()
        }

    let private mdArray (rank : int) (element : Member) : Member =
        { element with
            Name = $"%s{element.Name}[rank %d{rank}]"
            Defn = TypeDefn.Array (element.Defn, rank)
            Host = element.Host.MakeArrayType rank
        }

    let private pointer (element : Member) : Member =
        { element with
            Name = $"%s{element.Name}*"
            Defn = TypeDefn.Pointer element.Defn
            Host = element.Host.MakePointerType ()
        }

    let private byref (element : Member) : Member =
        { element with
            Name = $"%s{element.Name}&"
            Defn = TypeDefn.Byref element.Defn
            Host = element.Host.MakeByRefType ()
        }

    let private constructed (ns : string) (name : string) (hostDefinition : Type) (argument : Member) : Member =
        { argument with
            Name = $"%s{name}<%s{argument.Name}>"
            Defn =
                TypeDefn.GenericInstantiation (
                    definitionDefn (corelibType ns name),
                    ImmutableArray.Create argument.Defn
                )
            Host = hostDefinition.MakeGenericType argument.Host
        }

    let private iList : Member -> Member =
        constructed "System.Collections.Generic" "IList`1" typedefof<System.Collections.Generic.IList<obj>>

    let private iEnumerable : Member -> Member =
        constructed "System.Collections.Generic" "IEnumerable`1" typedefof<System.Collections.Generic.IEnumerable<obj>>

    let private variable (definition : string) : Member =
        let owner = guestType definition

        {
            Name = $"%s{definition}.T"
            Defn = TypeDefn.GenericTypeParameter 0
            Owner = Some owner
            Host = (hostType definition).GetGenericArguments().[0]
        }

    let private pool : Member list =
        let object' =
            closed "object" (TypeDefn.PrimitiveType PrimitiveType.Object) typeof<obj>

        let string' =
            closed "string" (TypeDefn.PrimitiveType PrimitiveType.String) typeof<string>

        let int' = closed "int" (TypeDefn.PrimitiveType PrimitiveType.Int32) typeof<int>
        let base' = closedGuest "Base"
        let derived = closedGuest "Derived"

        // `Outer<>.IntKind`, and `Outer<T>.IntKind` over the variable of another definition.
        let openEnum (name : string) : Member list =
            let definition = guestType name
            let host = hostType $"Outer`1+%s{name}"

            let over (owner : TypeInfo<GenericParamFromMetadata, TypeDefn>) (argument : Type) : Member =
                {
                    Name = $"Outer<%s{owner.Name}.T>.%s{name}"
                    Defn =
                        TypeDefn.GenericInstantiation (
                            definitionDefn definition,
                            ImmutableArray.Create (TypeDefn.GenericTypeParameter 0)
                        )
                    Owner = Some owner
                    Host = host.MakeGenericType argument
                }

            [
                over definition (host.GetGenericArguments().[0])
                over (guestType "N`1") ((hostType "N`1").GetGenericArguments().[0])
            ]

        let closedMembers =
            [
                object'
                string'
                int'
                base'
                derived
                closedGuest "IMarker"
                closedCorelib "System" "Array" typeof<Array>
                closedCorelib "System" "ICloneable" typeof<ICloneable>
                closedCorelib "System" "ValueType" typeof<ValueType>
                closedCorelib "System.Collections" "IList" typeof<System.Collections.IList>
                iList object'
                iList base'
                iList int'
                iEnumerable object'
                szArray object'
                szArray base'
                szArray derived
                szArray int'
                szArray (szArray object')
                mdArray 1 object'
                mdArray 2 object'
                pointer int'
                byref int'
                closedGuest "ClosedKind"
                szArray (closedGuest "ClosedKind")
                szArray (closed "uint" (TypeDefn.PrimitiveType PrimitiveType.UInt32) typeof<uint32>)
                szArray (closed "byte" (TypeDefn.PrimitiveType PrimitiveType.Byte) typeof<byte>)
                iList (closed "uint" (TypeDefn.PrimitiveType PrimitiveType.UInt32) typeof<uint32>)
                byref object'
            ]

        let openMembers =
            [
                for definition in [ "N`1" ; "C`1" ; "B`1" ; "V`1" ] do
                    let t = variable definition
                    yield t
                    yield szArray t
                    yield mdArray 1 t
                    yield mdArray 2 t
                    yield szArray (szArray t)
                    yield pointer t
                    yield byref t
                    yield iList t
                    yield iEnumerable (szArray t)
                for name in [ "IntKind" ; "UIntKind" ; "ByteKind" ] do
                    for kind in openEnum name do
                        yield kind
                        yield szArray kind
                        yield mdArray 2 kind
                        yield pointer kind
                        yield byref kind
                        yield iList kind
                        yield iEnumerable kind
            ]

        closedMembers @ openMembers

    /// The target PawPrint reflects for `member`, read with its owner's formals unbound.
    let private target (state : IlMachineState) (member' : Member) : IlMachineState * RuntimeTypeHandleTarget =
        let typeVariables =
            match member'.Owner with
            | None -> ImmutableArray.Empty
            | Some owner ->
                Seq.init
                    owner.Generics.Length
                    (fun index -> RuntimeTypeHandleTarget.GenericParameter (owner.Identity, index))
                |> ImmutableArray.CreateRange

        ReflectedTypeTarget.reflectedTypeTarget
            loggerFactory
            bct
            "TestCompositeTypeVariableCasts"
            member'.Name
            guest
            {
                ReflectedTypeTarget.ReflectionTypeEnvironment.TypeVariables =
                    ReflectedTypeTarget.ReflectionVariableBinding.Open typeVariables
                ReflectedTypeTarget.ReflectionTypeEnvironment.MethodVariables =
                    ReflectedTypeTarget.ReflectionVariableBinding.Open ImmutableArray.Empty
            }
            state
            member'.Defn

    [<Test>]
    let ``every pair with an open side agrees with the host CLR's IsAssignableFrom`` () : unit =
        let mutable state = initialState
        let mutable disagreements = []
        let mutable hostAccepted = 0
        let mutable compared = 0

        for source in pool do
            for destination in pool do
                if source.Owner.IsSome || destination.Owner.IsSome then
                    let expected = destination.Host.IsAssignableFrom source.Host
                    let state', sourceTarget = target state source
                    let state', destinationTarget = target state' destination

                    let state', actual =
                        IlMachineState.isRuntimeTypeHandleTargetAssignableTo
                            loggerFactory
                            bct
                            state'
                            sourceTarget
                            destinationTarget

                    state <- state'
                    compared <- compared + 1

                    if expected then
                        hostAccepted <- hostAccepted + 1

                    if expected <> actual then
                        disagreements <-
                            $"%s{source.Name} -> %s{destination.Name}: host %b{expected}, PawPrint %b{actual}"
                            :: disagreements

        if not (List.isEmpty disagreements) then
            failwith (
                $"%d{List.length disagreements} of %d{compared} pairs disagree with the host CLR:\n"
                + String.concat "\n" (List.rev disagreements)
            )

        // Agreement says nothing if the host accepts everything or nothing.
        Assert.That (hostAccepted, Is.GreaterThan 0)
        Assert.That (hostAccepted, Is.LessThan compared)

    /// Enums nested in `Outer<T>` that no C# compiler emits, each compared as an array's element with
    /// closed primitives, with the closed and open instantiations of the others, and with a type variable
    /// constrained to one of them. CoreCLR takes the one instance field that is not a literal, whatever
    /// its name and custom modifiers, and compares by its primitive.
    [<Test>]
    let ``arrays of unusual open enums agree with the host CLR`` () : unit =
        let image =
            let builder =
                Reflection.Emit.PersistedAssemblyBuilder (Reflection.AssemblyName "UnusualEnums", typeof<obj>.Assembly)

            let modul = builder.DefineDynamicModule "UnusualEnums"

            let outer =
                modul.DefineType ("Outer`1", Reflection.TypeAttributes.Public ||| Reflection.TypeAttributes.Class)

            outer.DefineGenericParameters [| "T" |]
            |> ignore<Reflection.Emit.GenericTypeParameterBuilder[]>

            let enumOf
                (name : string)
                (field : string)
                (modifiers : Type[])
                (backing : Type)
                : Reflection.Emit.TypeBuilder
                =
                let kind =
                    outer.DefineNestedType (
                        name,
                        Reflection.TypeAttributes.NestedPublic ||| Reflection.TypeAttributes.Sealed,
                        typeof<Enum>
                    )

                kind.DefineGenericParameters [| "T" |]
                |> ignore<Reflection.Emit.GenericTypeParameterBuilder[]>

                kind.DefineField (field, backing, null, modifiers, Reflection.FieldAttributes.Private)
                |> ignore<Reflection.Emit.FieldBuilder>

                kind

            let kinds =
                [
                    enumOf "Named" "storage" [||] typeof<int>
                    enumOf "Unsigned" "value__" [||] typeof<uint32>
                    enumOf "Modified" "value__" [| typeof<Runtime.CompilerServices.IsVolatile> |] typeof<int>
                    enumOf "Bool" "value__" [||] typeof<bool>
                    enumOf "Char" "value__" [||] typeof<char>
                    enumOf "Single" "value__" [||] typeof<single>
                    enumOf "Native" "value__" [||] typeof<unativeint>
                ]

            // `Constrained<T, U> where U : class, Outer<T>.Named`, which nothing satisfies and CoreCLR
            // loads.
            let constrained =
                modul.DefineType ("Constrained`2", Reflection.TypeAttributes.Public ||| Reflection.TypeAttributes.Class)

            let parameters = constrained.DefineGenericParameters [| "T" ; "U" |]

            parameters.[1].SetGenericParameterAttributes Reflection.GenericParameterAttributes.ReferenceTypeConstraint

            parameters.[1].SetBaseTypeConstraint (kinds.[0].MakeGenericType parameters.[0])

            outer.CreateType () |> ignore<Type>

            for kind in kinds do
                kind.CreateType () |> ignore<Type>

            constrained.CreateType () |> ignore<Type>

            use stream = new MemoryStream ()
            builder.Save stream
            stream.ToArray ()

        let host = Reflection.Assembly.Load image

        let emitted =
            use stream = new MemoryStream (image)
            AssemblyApi.read loggerFactory None stream

        let images : HostTypeTarget.Images =
            [ typeof<obj>.Assembly, corelib ; host, emitted ]

        let definitions =
            host.GetTypes () |> Array.filter (fun ty -> ty.IsNested) |> List.ofArray

        definitions.Length |> shouldEqual 7

        let constrained = host.GetType("Constrained`2").GetGenericArguments ()

        let elements : Type list =
            constrained.[1]
            :: definitions.[0].MakeGenericType constrained.[0]
            :: definitions
            @ (definitions
               |> List.map (fun definition -> definition.MakeGenericType typeof<string>))
            @ [
                typeof<bool>
                typeof<char>
                typeof<single>
                typeof<int16>
                typeof<uint16>
                typeof<int>
                typeof<uint32>
                typeof<int64>
                typeof<nativeint>
                typeof<DayOfWeek>
                typeof<string>
                typeof<obj>
            ]

        let mutable state = initialState.WithLoadedAssembly emitted
        let mutable disagreements = []
        let mutable accepted = 0
        let mutable compared = 0

        for source in elements do
            for destination in elements do
                if source.ContainsGenericParameters || destination.ContainsGenericParameters then
                    let expected =
                        destination.MakeArrayType().IsAssignableFrom (source.MakeArrayType ())

                    let after, sourceTarget =
                        HostTypeTarget.target loggerFactory bct images state (source.MakeArrayType ())

                    let after, destinationTarget =
                        HostTypeTarget.target loggerFactory bct images after (destination.MakeArrayType ())

                    let after, actual =
                        IlMachineState.isRuntimeTypeHandleTargetAssignableTo
                            loggerFactory
                            bct
                            after
                            sourceTarget
                            destinationTarget

                    state <- after
                    compared <- compared + 1

                    if expected then
                        accepted <- accepted + 1

                    if actual <> expected then
                        disagreements <-
                            $"%O{source}[] -> %O{destination}[]: host %b{expected}, PawPrint %b{actual}"
                            :: disagreements

        disagreements |> List.rev |> shouldEqual []
        Assert.That (accepted, Is.GreaterThan 30)
        Assert.That (accepted, Is.LessThan compared)

    /// CoreCLR refuses to load an enum with type parameters beyond its enclosing type's.
    [<Test>]
    let ``an open enum with a type parameter of its own is refused`` () : unit =
        let image =
            let builder =
                Reflection.Emit.PersistedAssemblyBuilder (Reflection.AssemblyName "GenericEnum", typeof<obj>.Assembly)

            let modul = builder.DefineDynamicModule "GenericEnum"

            let outer =
                modul.DefineType ("Outer`1", Reflection.TypeAttributes.Public ||| Reflection.TypeAttributes.Class)

            outer.DefineGenericParameters [| "T" |]
            |> ignore<Reflection.Emit.GenericTypeParameterBuilder[]>

            let kind =
                outer.DefineNestedType (
                    "Kind",
                    Reflection.TypeAttributes.NestedPublic ||| Reflection.TypeAttributes.Sealed,
                    typeof<Enum>
                )

            kind.DefineGenericParameters [| "T" ; "U" |]
            |> ignore<Reflection.Emit.GenericTypeParameterBuilder[]>

            kind.DefineField ("value__", typeof<int>, Reflection.FieldAttributes.Public)
            |> ignore<Reflection.Emit.FieldBuilder>

            outer.CreateType () |> ignore<Type>
            kind.CreateType () |> ignore<Type>
            use stream = new MemoryStream ()
            builder.Save stream
            stream.ToArray ()

        Assert.Throws<TypeLoadException> (fun () ->
            (Reflection.Assembly.Load image).GetType ("Outer`1+Kind", true) |> ignore<Type>
        )
        |> ignore<TypeLoadException>

        let emitted =
            use stream = new MemoryStream (image)
            AssemblyApi.read loggerFactory None stream

        let kind = emitted.TypeDefs.Values |> Seq.find (fun ty -> ty.Name = "Kind")
        let state = initialState.WithLoadedAssembly emitted

        let state, ints =
            HostTypeTarget.target loggerFactory bct [ typeof<obj>.Assembly, corelib ] state typeof<int[]>

        let kinds =
            RuntimeTypeHandleTarget.OpenGenericTypeDefinition kind.Identity
            |> RuntimeTypeHandleTarget.composite CompositeShape.OneDimArrayZero

        let e =
            Assert.Throws<Exception> (fun () ->
                IlMachineState.isRuntimeTypeHandleTargetAssignableTo loggerFactory bct state kinds ints
                |> ignore<IlMachineState * bool>
            )

        e.Message
        |> shouldContainText "introduces generic parameters beyond its enclosing type"

    /// CoreCLR refuses an array of more than `MAX_RANK` dimensions, or over a byref, whatever its
    /// element is, so reflection refuses one alike whether its element is open or bound.
    [<Test>]
    let ``reflection refuses an array CoreCLR refuses, over an open element as over a bound one`` () : unit =
        let owner = guestType "N`1"

        let int32Handle =
            AllConcreteTypes.getRequiredNonGenericHandle initialState.TypeSystem.ConcreteTypes bct.Int32

        let reflect (typeVariables : ReflectedTypeTarget.ReflectionVariableBinding) (defn : TypeDefn) =
            ReflectedTypeTarget.reflectedTypeTarget
                loggerFactory
                bct
                "TestCompositeTypeVariableCasts"
                "an array"
                guest
                {
                    ReflectedTypeTarget.ReflectionTypeEnvironment.TypeVariables = typeVariables
                    ReflectedTypeTarget.ReflectionTypeEnvironment.MethodVariables =
                        ReflectedTypeTarget.ReflectionVariableBinding.Open ImmutableArray.Empty
                }
                initialState
                defn

        let bindings =
            [
                ReflectedTypeTarget.ReflectionVariableBinding.Open (
                    ImmutableArray.Create (RuntimeTypeHandleTarget.GenericParameter (owner.Identity, 0))
                )
                ReflectedTypeTarget.ReflectionVariableBinding.Bound (ImmutableArray.Create int32Handle)
            ]

        let variable = TypeDefn.GenericTypeParameter 0

        for binding in bindings do
            reflect binding (TypeDefn.Array (variable, 32)) |> ignore

            for refused in
                [
                    TypeDefn.Array (variable, 33)
                    TypeDefn.OneDimensionalArrayLowerBoundZero (TypeDefn.Byref variable)
                ] do
                (fun () -> reflect binding refused |> ignore) |> shouldFail
