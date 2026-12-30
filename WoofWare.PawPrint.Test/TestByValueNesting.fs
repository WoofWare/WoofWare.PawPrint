namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.IO
open System.Reflection
open System.Reflection.Emit
open System.Reflection.Metadata
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// Walks over the fields a value type holds by value, on generic structs whose fields name an ever
/// larger instantiation. A walk with nothing to stop it overflows the stack, which ends the test host.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestByValueNesting =

    let private loggerFactory = LoggerFactory.makeTest () |> snd

    let private corelib : DumpedAssembly =
        Assembly.readFile loggerFactory HostImage.coreLibPath

    let private bct : BaseClassTypes<DumpedAssembly> = BaseClassTypes.ofCorelib corelib

    let private attributes : TypeAttributes =
        TypeAttributes.Public
        ||| TypeAttributes.Sealed
        ||| TypeAttributes.SequentialLayout

    let private fabricated : Lazy<DumpedAssembly> =
        lazy
            let builder =
                PersistedAssemblyBuilder (AssemblyName "Nesting", typeof<obj>.Assembly)

            let modul = builder.DefineDynamicModule "Nesting"

            let define (name : string) : TypeBuilder * Type =
                let t = modul.DefineType (name, attributes, typeof<ValueType>)
                t, (t.DefineGenericParameters "T").[0] :> Type

            let at (t : TypeBuilder) (argument : Type) : Type = t.MakeGenericType argument

            let field (t : TypeBuilder) (fieldType : Type) : unit =
                t.DefineField ("Next", fieldType, FieldAttributes.Public)
                |> ignore<FieldBuilder>

            let expand, t = define "Expand"
            field expand (at expand (at expand t))

            let expandArray, t = define "ExpandArray"
            field expandArray (at expandArray (t.MakeArrayType ()))

            let mutualA, a = define "MutualA"
            let mutualB, b = define "MutualB"
            field mutualA (at mutualB (at mutualA a))
            field mutualB (at mutualA b)

            // Each step's type is a field only through the type variable of `Holder`.
            let holder, t = define "Holder"
            field holder t
            let throughHolder, t = define "ThroughHolder"
            field throughHolder (at holder (at throughHolder (at throughHolder t)))

            for t in [ expand ; expandArray ; mutualA ; mutualB ; holder ; throughHolder ] do
                t.CreateType () |> ignore<Type>

            use image = new MemoryStream ()
            builder.Save image
            image.Position <- 0L
            Assembly.read loggerFactory (Some "Nesting.dll") image

    /// `name`, `depth` deep over `int`: `name<name<...<int>>>`.
    let private nested (name : string) (depth : int) : TypeSystemState * ConcreteTypeHandle =
        let identity =
            (fabricated.Force().TryGetTopLevelTypeDef "" name
             |> Option.defaultWith (fun () -> failwith $"no %s{name} in the fabricated assembly"))
                .Identity

        let state =
            ((TypeSystemState.Empty HostImage.nativeRuntime).WithLoadedAssembly corelib)
                .WithLoadedAssembly (fabricated.Force ())

        let state =
            { state with
                ConcreteTypes = Corelib.concretizeAll state._LoadedAssemblies bct AllConcreteTypes.Empty
            }

        let concretize (generics : ConcreteTypeHandle ImmutableArray) (state : TypeSystemState) (signature : TypeDefn) =
            TypeSystemState.concretizeType
                loggerFactory
                HostImage.runtimeDirs
                bct
                state
                (fabricated.Force ()).DefinitionFullName
                generics
                ImmutableArray.Empty
                signature
            |> BindingResult.bound

        let over =
            TypeDefn.GenericInstantiation (
                TypeDefn.FromDefinition (identity, SignatureTypeKind.ValueType),
                ImmutableArray.Create (TypeDefn.GenericTypeParameter 0)
            )

        ((concretize ImmutableArray.Empty state (TypeDefn.PrimitiveType PrimitiveType.Int32)), [ 1..depth ])
        ||> List.fold (fun (state, handle) _ -> concretize (ImmutableArray.Create handle) state over)

    /// The walks, each answering why it refused the type, if it did.
    let private walks : (string * (TypeSystemState -> ConcreteTypeHandle -> string option)) list =
        let loadAssembly =
            TypeResolution.directoryLoader loggerFactory HostImage.runtimeDirs

        [
            "the assemblies a zero value needs",
            fun state handle ->
                let _, _, failure =
                    Concretization.ensureBaseAssembliesLoadedForConcreteHandle
                        loadAssembly
                        bct
                        (System.Collections.Generic.HashSet ())
                        state._LoadedAssemblies
                        state.ConcreteTypes
                        handle

                failure |> Option.map TypeBindingFailure.describe

            "the references it contains",
            fun state handle ->
                match
                    GcReferences.containsReferences loggerFactory HostImage.runtimeDirs bct state handle
                    |> snd
                with
                | Ok _ -> None
                | Error failure -> Some (TypeBindingFailure.describe failure)

            "its zero value",
            fun state handle ->
                try
                    CliType.zeroOf loadAssembly state.ConcreteTypes state._LoadedAssemblies bct handle
                    |> ignore<CliType * AllConcreteTypes * LoadedAssemblies>

                    None
                with e ->
                    Some e.Message
        ]

    let walkNames : string list = walks |> List.map fst

    let private walk (name : string) : TypeSystemState -> ConcreteTypeHandle -> string option =
        walks |> List.find (fun (candidate, _) -> candidate = name) |> snd

    let private limitReached : string =
        $"more than %d{ByValueNesting.Limit} value types deep"

    let private refusedForDepth (answer : string option) : unit =
        match answer with
        | Some message when message.Contains limitReached -> ()
        | other -> failwith $"expected a refusal for nesting too deep, got %O{other}"

    [<Test>]
    let ``a walk refuses a struct whose nesting never ends``
        (
            [<ValueSource(nameof walkNames)>] walkName : string,
            [<Values("Expand", "ExpandArray", "MutualA", "ThroughHolder")>] typeName : string
        )
        : unit
        =
        let state, handle = nested typeName 1
        walk walkName state handle |> refusedForDepth

    [<Test>]
    let ``a walk accepts a struct nested as deep as the limit, and no deeper``
        ([<ValueSource(nameof walkNames)>] walkName : string)
        : unit
        =
        let atLimit, handle = nested "Holder" ByValueNesting.Limit
        walk walkName atLimit handle |> shouldEqual None

        let past, handle = nested "Holder" (ByValueNesting.Limit + 1)
        walk walkName past handle |> refusedForDepth
