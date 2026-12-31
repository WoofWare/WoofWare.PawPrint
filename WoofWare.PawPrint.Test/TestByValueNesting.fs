namespace WoofWare.PawPrint.Test

open System
open System.Collections.Generic
open System.Collections.Immutable
open System.IO
open System.Reflection
open System.Reflection.Emit
open System.Reflection.Metadata
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// The walks over the fields a value type holds by value, on generic structs that hold a value of
/// themselves. C# refuses to compile one, and CoreCLR refuses to load it. A walk with nothing to stop it
/// overflows the stack on one whose every step names a new instantiation, which ends the test host.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestByValueNesting =

    /// The type of a field of a generated struct.
    [<RequireQualifiedAccess>]
    type private FieldType =
        | Int
        /// The declaring struct's type parameter at this index.
        | Variable of int
        | ArrayOf of FieldType
        /// The struct of this name, at these arguments.
        | Struct of string * FieldType list

    type private Struct =
        {
            Name : string
            Arity : int
            Fields : FieldType list
        }

    /// Whether the struct called `name`, with every argument `int`, holds a value of itself: the
    /// obvious walk over its instantiations, which gives up at a depth no legal type here comes near.
    let private holdsItself (structs : Map<string, Struct>) (name : string) : bool =
        // Closed types, each once, so that equal ones have equal numbers.
        let interned = Dictionary<string * int list, int> ()
        let contents = Dictionary<int, string * int list> ()

        let intern (key : string * int list) : int =
            match interned.TryGetValue key with
            | true, id -> id
            | false, _ ->
                let id = interned.Count
                interned.[key] <- id
                contents.[id] <- key
                id

        let rec close (arguments : int list) (fieldType : FieldType) : int =
            match fieldType with
            | FieldType.Int -> intern ("int", [])
            | FieldType.Variable index -> arguments.[index]
            | FieldType.ArrayOf element -> intern ("[]", [ close arguments element ])
            | FieldType.Struct (name, fields) -> intern (name, fields |> List.map (close arguments))

        let finite = HashSet<int> ()

        let rec go (path : Set<int>) (id : int) : bool =
            let name, arguments = contents.[id]

            match Map.tryFind name structs with
            | None -> false
            | Some _ when finite.Contains id -> false
            | Some _ when path.Contains id || path.Count > 300 -> true
            | Some definition ->
                let holdsItself =
                    definition.Fields
                    |> List.exists (fun field -> go (path.Add id) (close arguments field))

                if not holdsItself then
                    finite.Add id |> ignore<bool>

                holdsItself

        go Set.empty (intern (name, List.replicate structs.[name].Arity (intern ("int", []))))

    let private emit (assemblyName : string) (structs : Struct list) : byte[] =
        let builder =
            PersistedAssemblyBuilder (AssemblyName assemblyName, typeof<obj>.Assembly)

        let modul = builder.DefineDynamicModule assemblyName

        let defined =
            structs
            |> List.map (fun definition ->
                let t =
                    modul.DefineType (
                        definition.Name,
                        TypeAttributes.Public
                        ||| TypeAttributes.Sealed
                        ||| TypeAttributes.SequentialLayout,
                        typeof<ValueType>
                    )

                let parameters =
                    t.DefineGenericParameters (Array.init definition.Arity (fun i -> $"T%d{i}"))
                    |> Array.map (fun parameter -> parameter :> Type)

                definition.Name, (definition, t, parameters)
            )
            |> Map.ofList

        for KeyValue (_, (definition, t, parameters)) in defined do
            let rec typeOf (fieldType : FieldType) : Type =
                match fieldType with
                | FieldType.Int -> typeof<int>
                | FieldType.Variable index -> parameters.[index]
                | FieldType.ArrayOf element -> (typeOf element).MakeArrayType ()
                | FieldType.Struct (name, arguments) ->
                    let _, named, _ = defined.[name]
                    named.MakeGenericType (arguments |> List.map typeOf |> Array.ofList)

            definition.Fields
            |> List.iteri (fun i field ->
                t.DefineField ($"F%d{i}", typeOf field, FieldAttributes.Public)
                |> ignore<FieldBuilder>
            )

        for KeyValue (_, (_, t, _)) in defined do
            t.CreateType () |> ignore<Type>

        use image = new MemoryStream ()
        builder.Save image
        image.ToArray ()

    let private loggerFactory = LoggerFactory.makeTest () |> snd

    let private corelib : DumpedAssembly =
        Assembly.readFile loggerFactory HostImage.coreLibPath

    let private bct : BaseClassTypes<DumpedAssembly> = BaseClassTypes.ofCorelib corelib

    /// Each of `structs` with every argument `int`, and a state in which they are all registered.
    let private load
        (assemblyName : string)
        (structs : Struct list)
        : TypeSystemState * (Struct * ConcreteTypeHandle) list
        =
        let assembly =
            use image = new MemoryStream (emit assemblyName structs)
            Assembly.read loggerFactory (Some $"%s{assemblyName}.dll") image

        let state =
            ((TypeSystemState.Empty HostImage.nativeRuntime).WithLoadedAssembly corelib).WithLoadedAssembly assembly

        let state =
            { state with
                ConcreteTypes = Corelib.concretizeAll state._LoadedAssemblies bct AllConcreteTypes.Empty
            }

        let handles, state =
            (state, structs)
            ||> List.mapFold (fun state definition ->
                let identity =
                    (assembly.TryGetTopLevelTypeDef "" definition.Name
                     |> Option.defaultWith (fun () -> failwith $"%s{definition.Name} was not emitted"))
                        .Identity

                let state, handle =
                    TypeSystemState.concretizeType
                        loggerFactory
                        HostImage.runtimeDirs
                        bct
                        state
                        assembly.DefinitionFullName
                        ImmutableArray.Empty
                        ImmutableArray.Empty
                        (TypeDefn.GenericInstantiation (
                            TypeDefn.FromDefinition (identity, SignatureTypeKind.ValueType),
                            ImmutableArray.CreateRange (
                                List.replicate definition.Arity (TypeDefn.PrimitiveType PrimitiveType.Int32)
                            )
                        ))
                    |> BindingResult.bound

                (definition, handle), state
            )

        state, handles

    let private refusalText : string = "without end, so it would have no size"

    /// Whether each walk refuses `handle` as holding itself. Any other failure fails the test.
    ///
    /// The walk for references stops at the first it finds, so where `mayHoldReference`, it may never reach
    /// what makes the type endless.
    let private check
        (state : TypeSystemState)
        (handle : ConcreteTypeHandle)
        (mayHoldReference : bool)
        (expected : bool)
        (name : string)
        : unit
        =
        let loadAssembly =
            TypeResolution.directoryLoader loggerFactory HostImage.runtimeDirs

        let isRefusal (failure : TypeBindingFailure) : bool =
            (TypeBindingFailure.describe failure).Contains refusalText

        let assemblies, concreteTypes, failure =
            Concretization.ensureBaseAssembliesLoadedForConcreteHandle
                loadAssembly
                bct
                (HashSet ())
                state._LoadedAssemblies
                state.ConcreteTypes
                handle

        match failure with
        | None -> (name, false) |> shouldEqual (name, expected)
        | Some failure when isRefusal failure -> (name, true) |> shouldEqual (name, expected)
        | Some failure -> failwith $"%s{name}: %s{TypeBindingFailure.describe failure}"

        let zeroRefused =
            try
                CliType.zeroOf loadAssembly concreteTypes assemblies bct handle
                |> ignore<CliType * AllConcreteTypes * LoadedAssemblies>

                false
            with e when e.Message.Contains refusalText ->
                true

        (name, zeroRefused) |> shouldEqual (name, expected)

        let context = TypeLayoutContext.make state.ConcreteTypes state._LoadedAssemblies

        let layoutRefused =
            match TypeLayout.ofHandle loadAssembly bct context handle |> fst with
            | Ok _ -> false
            | Error (TypeLayoutFailure.Unbound failure) when isRefusal failure -> true
            | Error failure -> failwith $"%s{name}: %O{failure}"

        (name, layoutRefused) |> shouldEqual (name, expected)

        match
            GcReferences.containsReferences loggerFactory HostImage.runtimeDirs bct state handle
            |> snd
        with
        | Ok true when mayHoldReference -> ()
        | Ok true -> failwith $"%s{name}: found a reference in a type with none"
        | Ok false -> (name, false) |> shouldEqual (name, expected)
        | Error failure when isRefusal failure -> (name, true) |> shouldEqual (name, expected)
        | Error failure -> failwith $"%s{name}: %s{TypeBindingFailure.describe failure}"

    let private generic (name : string) (argument : FieldType) : FieldType = FieldType.Struct (name, [ argument ])

    let private t : FieldType = FieldType.Variable 0

    /// Struct, its field's type, and whether real .NET 10 and 11 refuse to load it (TypeLoadException).
    let private measured : (string * FieldType * bool) list =
        [
            "Expand", generic "Expand" (generic "Expand" t), true
            "ExpandArgument", generic "ExpandArgument" (FieldType.ArrayOf t), true
            "Same", generic "Same" t, true
            "AtInt", generic "AtInt" FieldType.Int, true
            "MutualA", generic "MutualB" (generic "MutualA" t), true
            "MutualB", generic "MutualA" t, true
            "Holder", t, false
            "HolderOfExpanding", generic "Holder" (generic "HolderOfExpanding" (generic "HolderOfExpanding" t)), true
            "HolderOfSame", generic "Holder" (generic "HolderOfSame" t), true
            "HolderTwice", generic "Holder" (generic "Holder" t), false
            "InArray", FieldType.ArrayOf (generic "InArray" (generic "InArray" t)), false
        ]

    [<Test>]
    let ``a struct is refused as holding itself where the host refuses it`` () : unit =
        let structs =
            measured
            |> List.map (fun (name, field, _) ->
                {
                    Name = name
                    Arity = 1
                    Fields = [ field ]
                }
            )

        let byName = structs |> List.map (fun s -> s.Name, s) |> Map.ofList
        let state, handles = load "Measured" structs

        for (name, _, refused), (_, handle) in List.zip measured handles do
            (name, holdsItself byName name) |> shouldEqual (name, refused)
            check state handle (name = "InArray") refused name

    [<Test>]
    let ``generated structs are refused exactly when they hold themselves`` () : unit =
        let random = Random 1

        let families =
            List.init
                250
                (fun family ->
                    let names =
                        List.init (random.Next (1, 4)) (fun i -> $"S%d{family}_%d{i}", random.Next (1, 3))

                    let rec fieldType (arity : int) (depth : int) : FieldType =
                        match random.Next (if depth = 0 then 4 else 10) with
                        | 0 -> FieldType.Int
                        | 1
                        | 2
                        | 3 -> FieldType.Variable (random.Next arity)
                        | 4 -> FieldType.ArrayOf (fieldType arity (depth - 1))
                        | _ ->
                            let name, itsArity = names.[random.Next names.Length]
                            FieldType.Struct (name, List.init itsArity (fun _ -> fieldType arity (depth - 1)))

                    names
                    |> List.map (fun (name, arity) ->
                        {
                            Name = name
                            Arity = arity
                            Fields = List.init (random.Next (1, 3)) (fun _ -> fieldType arity 3)
                        }
                    )
                )

        let state, handles = load "Generated" (List.concat families)

        let expected =
            families
            |> List.collect (fun family ->
                let byName = family |> List.map (fun s -> s.Name, s) |> Map.ofList
                family |> List.map (fun s -> holdsItself byName s.Name)
            )

        let rec mentionsArray (fieldType : FieldType) : bool =
            match fieldType with
            | FieldType.Int
            | FieldType.Variable _ -> false
            | FieldType.ArrayOf _ -> true
            | FieldType.Struct (_, arguments) -> List.exists mentionsArray arguments

        // An array is the only reference there is, and any type of a family may reach any other.
        let mayHoldReference =
            families
            |> List.collect (fun family ->
                let any = family |> List.exists (fun s -> List.exists mentionsArray s.Fields)
                family |> List.map (fun _ -> any)
            )

        for (definition, handle), (mayHoldReference, expected) in List.zip handles (List.zip mayHoldReference expected) do
            check state handle mayHoldReference expected $"%s{definition.Name}: %A{definition.Fields}"

        List.zip mayHoldReference expected
        |> List.filter (fun (mayHoldReference, endless) -> endless && not mayHoldReference)
        |> List.length
        |> shouldBeGreaterThan 50

        expected |> List.filter id |> List.length |> shouldBeGreaterThan 100
        expected |> List.filter not |> List.length |> shouldBeGreaterThan 100

    /// A field's signature cannot be `pinned` in valid metadata, but PawPrint reads one that is, and
    /// gives the field the element's type.
    [<Test>]
    let ``endless nesting is seen through a pinned signature`` () : unit =
        let _, handles =
            load
                "Pinned"
                [
                    {
                        Name = "Expand"
                        Arity = 1
                        Fields = [ generic "Expand" (generic "Expand" t) ]
                    }
                ]
            |> fun (state, handles) ->
                handles
                |> List.map (fun (_, handle) -> AllConcreteTypes.lookup handle state.ConcreteTypes |> Option.get)
                |> fun types -> state, types

        let expand = List.exactlyOne handles

        let signature =
            TypeDefn.Pinned (
                TypeDefn.GenericInstantiation (
                    TypeDefn.FromDefinition (expand.Identity, SignatureTypeKind.ValueType),
                    ImmutableArray.Create (TypeDefn.GenericTypeParameter 0)
                )
            )

        ByValueNesting.field expand ByValueNesting.start signature
        |> ByValueNesting.isEndless expand
        |> shouldEqual true
