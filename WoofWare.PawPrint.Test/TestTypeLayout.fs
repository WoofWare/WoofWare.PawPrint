namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.IO
open System.Reflection
open System.Reflection.Emit
open System.Reflection.Metadata
open System.Reflection.Metadata.Ecma335
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// `TypeLayout`, asked about types directly: nothing here zeroes a value except to compare the two.
/// `TestNominalAlignment` holds the answers to the host's over CoreLib, by way of the zero values the
/// interpreter builds from them.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestTypeLayout =

    let private loggerFactory = snd (LoggerFactory.makeTest ())

    let private corelib : DumpedAssembly =
        Assembly.readFile loggerFactory HostImage.coreLibPath

    let private bct : BaseClassTypes<DumpedAssembly> = BaseClassTypes.ofCorelib corelib

    let private hostLoader : IAssemblyLoad =
        TypeResolution.directoryLoader loggerFactory [ Path.GetDirectoryName HostImage.coreLibPath ]

    let private readImage (image : byte[]) : DumpedAssembly =
        use stream = new MemoryStream (image)
        AssemblyApi.read loggerFactory None stream

    let private contextOver (assembly : DumpedAssembly) : TypeLayoutContext =
        let assemblies =
            List.distinctBy (fun (a : DumpedAssembly) -> a.DefinitionFullName) [ corelib ; assembly ]

        let loaded =
            LoadedAssemblies.ofAssemblies (NativeRuntimeMachine.ofCoreLib corelib) assemblies

        TypeLayoutContext.make (Corelib.concretizeAll loaded bct AllConcreteTypes.Empty) loaded

    /// Concretize `ty`, in which `!i` is the `i`th of `typeArguments`.
    let private concretizeOver
        (typeArguments : ConcreteTypeHandle list)
        (assembly : DumpedAssembly)
        (ty : TypeDefn)
        (context : TypeLayoutContext)
        : ConcreteTypeHandle * TypeLayoutContext
        =
        let handle, concretization =
            TypeConcretization.concretizeType
                {
                    ConcreteTypes = context.ConcreteTypes
                    LoadedAssemblies = context.LoadedAssemblies
                    BaseTypes = bct
                }
                hostLoader
                assembly.DefinitionFullName
                (ImmutableArray.CreateRange typeArguments)
                ImmutableArray.Empty
                ty

        BindingResult.value handle,
        { context with
            ConcreteTypes = concretization.ConcreteTypes
            LoadedAssemblies = concretization.LoadedAssemblies
        }

    let private concretize
        (assembly : DumpedAssembly)
        (ty : TypeDefn)
        (context : TypeLayoutContext)
        : ConcreteTypeHandle * TypeLayoutContext
        =
        concretizeOver [] assembly ty context

    let private valueType (ti : TypeInfo<GenericParamFromMetadata, TypeDefn>) (args : TypeDefn list) : TypeDefn =
        let definition = TypeDefn.FromDefinition (ti.Identity, SignatureTypeKind.ValueType)

        match args with
        | [] -> definition
        | args -> TypeDefn.GenericInstantiation (definition, ImmutableArray.CreateRange args)

    let private named (assembly : DumpedAssembly) (ns : string) (name : string) =
        assembly.TryGetTopLevelTypeDef ns name
        |> Option.defaultWith (fun () -> failwith $"expected %s{ns}.%s{name} in %s{assembly.DefinitionFullName}")

    /// Every value type CoreLib defines, a generic one at each of these for all of its parameters.
    let private corelibValueTypes : TypeDefn list =
        let loaded = (contextOver corelib).LoadedAssemblies

        corelib.TypeDefs
        |> Seq.map _.Value
        |> Seq.filter (LoadedTypeInfo.isValueType bct loaded)
        |> Seq.sortBy (fun ti ->
            MetadataTokens.GetRowNumber (TypeDefinitionHandle.op_Implicit ti.TypeDefHandle : EntityHandle)
        )
        |> Seq.collect (fun ti ->
            if ti.Generics.IsEmpty then
                [ valueType ti [] ]
            else
                [ PrimitiveType.Object ; PrimitiveType.Int64 ; PrimitiveType.Byte ]
                |> List.map (fun arg -> List.replicate ti.Generics.Length (TypeDefn.PrimitiveType arg) |> valueType ti)
        )
        |> List.ofSeq

    /// What `MethodState` and the byref walks rely on: they have nowhere to put a type registered or
    /// an assembly loaded while they lay something out.
    [<Test>]
    let ``once prepared, a layout needs nothing loaded or registered`` () : unit =
        let context = contextOver corelib

        let handles, context =
            (context, corelibValueTypes)
            ||> List.mapFold (fun context ty -> concretize corelib ty context)

        let outcome, concreteTypes, loaded =
            TypeLayout.prepare hostLoader bct context.ConcreteTypes context.LoadedAssemblies handles

        BindingResult.value outcome

        // A vacuity guard: preparing did find types to register.
        (concreteTypes = context.ConcreteTypes) |> shouldEqual false

        let mutable laidOut = 0

        for handle in handles do
            match
                TypeLayout.ofHandle
                    IAssemblyLoad.alreadyLoadedOnly
                    bct
                    (TypeLayoutContext.make concreteTypes loaded)
                    handle
            with
            | Ok _, after ->
                laidOut <- laidOut + 1

                if after.ConcreteTypes <> concreteTypes then
                    failwith $"laying out %O{handle} registered a type that preparing its layout had not"
            | Error failure, _ -> failwith $"%O{handle} was prepared, but has no layout: %O{failure}"

        laidOut |> shouldBeGreaterThan 500

    /// A layout classifies a field's type from metadata, and `CliType.FieldShape` from the cell that
    /// holds it. An object's fields are placed by the second, so the two must place alike.
    [<Test>]
    let ``placing a type's zeroed fields as cells gives the type's layout`` () : unit =
        let mutable compared = 0

        (contextOver corelib, corelibValueTypes)
        ||> List.fold (fun context ty ->
            let handle, context = concretize corelib ty context

            match TypeLayout.ofHandle hostLoader bct context handle with
            | Error failure, _ -> failwith $"%O{handle} has no layout: %O{failure}"
            | Ok (TypeLayout.Cell _), context -> context
            | Ok (TypeLayout.ValueType layout), context ->
                let zeroOf (layout : TypeLayout) : CliType =
                    CliType.zeroOfLayout bct context.ConcreteTypes layout

                CliType.FieldShape (zeroOf (TypeLayout.ValueType layout))
                |> shouldEqual layout.Shape

                let cells : CliField list =
                    layout.Fields
                    |> List.collect (fun field ->
                        List.init
                            layout.Repeat
                            (fun index ->
                                let definition = field.Definition

                                {
                                    Id =
                                        FieldId.inlineArrayElement
                                            handle
                                            (ComparableFieldDefinitionHandle.Make definition.Handle)
                                            definition.Name
                                            index
                                    Name = FieldId.inlineArrayElementName definition.Name index
                                    Contents = zeroOf field.Layout
                                    Offset = definition.Offset
                                    Type = field.Type
                                    MarshallingDescriptor = definition.MarshallingDescriptor
                                }
                            )
                    )

                let placed =
                    CliValueType.OfFields bct context.ConcreteTypes handle layout.Facts cells

                CliValueType.SizeOf placed |> shouldEqual layout.Shape.Size

                for field in layout.Fields do
                    let id = FieldId.metadata handle field.Definition.Handle field.Definition.Name

                    CliValueType.GetFieldLayoutById id placed
                    |> shouldEqual (field.Offset, field.Layout.Shape.Size.Size)

                    compared <- compared + 1

                context
        )
        |> ignore<TypeLayoutContext>

        compared |> shouldBeGreaterThan 1000

    /// Walking the fields as a tree would visit 2^22 of them here.
    [<Test>]
    let ``every occurrence of a type shares one layout`` () : unit =
        let pair = named corelib "System.Collections.Generic" "KeyValuePair`2"
        let depth = 22

        let string, context =
            concretize corelib (TypeDefn.PrimitiveType PrimitiveType.String) (contextOver corelib)

        // Built from handles, since spelling the whole type out would be a tree of the same size.
        let handle, context =
            let both =
                valueType pair [ TypeDefn.GenericTypeParameter 0 ; TypeDefn.GenericTypeParameter 0 ]

            ((string, context), [ 1..depth ])
            ||> List.fold (fun (held, context) _ -> concretizeOver [ held ] corelib both context)

        let rec check (depth : int) (layout : TypeLayout) : unit =
            match layout with
            | TypeLayout.Cell cell ->
                depth |> shouldEqual 0
                cell |> shouldEqual StorageCell.ObjectReference
            | TypeLayout.ValueType layout ->
                layout.Shape.Size.Size |> shouldEqual (8 <<< depth)

                match layout.Fields with
                | [ first ; second ] ->
                    Object.ReferenceEquals (first.Layout, second.Layout) |> shouldEqual true
                    check (depth - 1) first.Layout
                | fields -> failwith $"expected a pair to have two fields, got %d{fields.Length}"

        match TypeLayout.ofHandle hostLoader bct context handle with
        | Ok layout, _ -> check depth layout
        | Error failure, _ -> failwith $"%O{failure}"

    /// A struct `Direct` which holds a `Direct`, and structs `First` and `Second` which hold each
    /// other. C# refuses to compile any of them.
    let private selfContaining : byte[] =
        let builder =
            PersistedAssemblyBuilder (AssemblyName "SelfContaining", typeof<obj>.Assembly)

        let modul = builder.DefineDynamicModule "SelfContaining"

        let define (name : string) : TypeBuilder =
            modul.DefineType (
                name,
                TypeAttributes.Public
                ||| TypeAttributes.SequentialLayout
                ||| TypeAttributes.Sealed,
                typeof<ValueType>
            )

        let direct = define "Direct"
        let first = define "First"
        let second = define "Second"

        for holder, held in [ direct, direct ; first, second ; second, first ] do
            holder.DefineField ("Held", held, FieldAttributes.Public)
            |> ignore<FieldBuilder>

        for ty in [ direct ; first ; second ] do
            ty.CreateType () |> ignore<Type>

        use stream = new MemoryStream ()
        builder.Save stream
        stream.ToArray ()

    [<Test>]
    let ``a value type that contains itself has no layout`` () : unit =
        let host = Assembly.Load selfContaining
        let image = readImage selfContaining

        for name in [ "Direct" ; "First" ; "Second" ] do
            Assert.Throws<TypeLoadException> (fun () -> host.GetType (name, true) |> ignore<Type>)
            |> ignore<TypeLoadException>

            let handle, context =
                concretize image (valueType (named image "" name) []) (contextOver image)

            match TypeLayout.ofHandle hostLoader bct context handle with
            | Error (TypeLayoutFailure.Refused (TypeLayoutRefusal.ContainsItself _)), _ -> ()
            | other, _ -> failwith $"expected %s{name} to be refused for containing itself, got %O{other}"

    /// The refusal belongs to the type, so preparing a method whose signature mentions the type is not
    /// where it surfaces.
    [<Test>]
    let ``preparing a type that has no layout is not a failure`` () : unit =
        let image = readImage selfContaining

        let handle, context =
            concretize image (valueType (named image "" "Direct") []) (contextOver image)

        TypeLayout.prepare hostLoader bct context.ConcreteTypes context.LoadedAssemblies [ handle ]
        |> fun (outcome, _, _) -> outcome |> shouldEqual (Ok ())
