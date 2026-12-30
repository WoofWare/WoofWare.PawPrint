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
        TypeLayoutContext.withTypes concretization.ConcreteTypes concretization.LoadedAssemblies context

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

    let private sizeCorpus : byte[] =
        let source =
            """
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// Either side of the limit on a field's offset, 0x7FFFFF8, and of Int32.MaxValue.
[StructLayout(LayoutKind.Sequential, Size = 0x7FFFFF0)] public struct Under { byte b; }
[StructLayout(LayoutKind.Sequential, Size = 0x7FFFFF5)] public struct RoundsToLimit { byte b; }
[StructLayout(LayoutKind.Sequential, Size = 0x7FFFFF8)] public struct AtLimit { byte b; }
[StructLayout(LayoutKind.Sequential, Size = 0x7FFFFF9)] public struct OverLimit { byte b; }
[StructLayout(LayoutKind.Sequential, Size = 0x7FFFFFFD)] public struct UnderMaxAligned { int i; }
[StructLayout(LayoutKind.Sequential, Size = 0x7FFFFFFF)] public struct Max { byte b; }

public struct Sequential<A, B> { A a; B b; }
[StructLayout(LayoutKind.Sequential, Pack = 1)] public struct Packed<A, B> { A a; B b; }
[StructLayout(LayoutKind.Sequential, Size = 0x7FFFFF9)] public struct Sized<A, B> { A a; B b; }
[StructLayout(LayoutKind.Auto)] public struct Auto<A, B> { A a; B b; }
public struct Triple<A, B> { A a; B b; A c; }
public struct Second<A, B> { B b; }
[InlineArray(1)] public struct Array1<A, B> { Sequential<A, B> e; }
[InlineArray(2)] public struct Array2<A, B> { Sequential<A, B> e; }
[InlineArray(3)] [StructLayout(LayoutKind.Auto)] public struct AutoArray3<A, B> { Packed<A, B> e; }
"""

        Roslyn.compileAssembly "SizeCorpus" Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary [] [ source ]

    /// What loading a type comes to.
    [<RequireQualifiedAccess>]
    type private Load =
        | Loads
        /// `IDS_CLASSLOAD_FIELDTOOLARGE`, naming this type.
        | TooLarge of string
        /// A `TypeLoadException` that says nothing but `COR_E_TYPELOAD`.
        | BareTypeLoad
        | OutOfMemory
        /// Another `TypeLoadException`. The 32-bit sum of an auto-layout type's fields wraps, and what
        /// is left can be nothing ("has zero size").
        | Other of message : string

    /// How large a type may be, and which of three ways CoreCLR refuses one that is too large, depend
    /// on its layout and on which field is the large one.
    [<Test>]
    let ``an oversized type is refused as the host refuses it`` () : unit =
        let host = Assembly.Load sizeCorpus
        let image = readImage sizeCorpus

        let arguments : (Type * TypeDefn) list =
            [
                typeof<byte>, TypeDefn.PrimitiveType PrimitiveType.Byte
                typeof<int64>, TypeDefn.PrimitiveType PrimitiveType.Int64
                typeof<string>, TypeDefn.PrimitiveType PrimitiveType.String
                for name in
                    [
                        "Under"
                        "RoundsToLimit"
                        "AtLimit"
                        "OverLimit"
                        "UnderMaxAligned"
                        "Max"
                    ] do
                    host.GetType (name, true), valueType (named image "" name) []
            ]

        let hostLoad (definition : Type) (args : Type[]) : Load =
            try
                definition.MakeGenericType args |> ignore<Type>
                Load.Loads
            with
            | :? OutOfMemoryException -> Load.OutOfMemory
            | :? TypeLoadException as e when e.TypeName = "" -> Load.BareTypeLoad
            | :? TypeLoadException as e when e.Message.StartsWith ("Size of field of type", StringComparison.Ordinal) ->
                Load.TooLarge e.TypeName
            | :? TypeLoadException as e -> Load.Other e.Message

        let seen = System.Collections.Generic.HashSet<Load> ()
        let unmodelled = ResizeArray<string> ()
        let mutable context = contextOver image
        let wrong = ResizeArray<string> ()

        for name in
            [
                "Sequential`2"
                "Packed`2"
                "Sized`2"
                "Auto`2"
                "Triple`2"
                "Second`2"
                "Array1`2"
                "Array2`2"
                "AutoArray3`2"
            ] do
            for hostA, a in arguments do
                for hostB, b in arguments do
                    let handle, afterwards =
                        concretize image (valueType (named image "" name) [ a ; b ]) context

                    context <- afterwards

                    let expected = hostLoad (host.GetType (name, true)) [| hostA ; hostB |]

                    let nameOf (context : TypeLayoutContext) (handle : ConcreteTypeHandle) : string =
                        (AllConcreteTypes.lookup handle context.ConcreteTypes |> Option.get).Name

                    let actual =
                        match TypeLayout.ofHandle hostLoader bct context handle with
                        | Ok _, _ -> Some Load.Loads
                        | Error (TypeLayoutFailure.Refused refusal), context ->
                            match refusal with
                            | TypeLayoutRefusal.Placement (declared, InstancePlacementRefusal.InstanceTooLarge)
                            | TypeLayoutRefusal.InlineArray (declared, _, InlineArrayRefusal.TooLarge _) ->
                                Some (Load.TooLarge (nameOf context declared))
                            | TypeLayoutRefusal.Placement (_, InstancePlacementRefusal.OffsetTooLarge _) ->
                                Some Load.BareTypeLoad
                            | TypeLayoutRefusal.Placement (_, InstancePlacementRefusal.SizeOverflows) ->
                                Some Load.OutOfMemory
                            | TypeLayoutRefusal.Placement (_, InstancePlacementRefusal.Unmodelled _) ->
                                unmodelled.Add $"%s{name}<%s{hostA.Name}, %s{hostB.Name}>"
                                None
                            | other -> failwith $"%s{name}: %O{other}"
                        | Error other, _ -> failwith $"%s{name}: %O{other}"

                    seen.Add expected |> ignore<bool>

                    match actual with
                    | Some actual when actual <> expected ->
                        wrong.Add
                            $"%s{name}<%s{hostA.Name}, %s{hostB.Name}>: the host gives %O{expected}, and the layout %O{actual}"
                    | _ -> ()

        if wrong.Count > 0 then
            failwith (String.Join ("\n", wrong))

        // Auto layout, declared or because of a reference, over two fields of the largest types: they
        // come to nearly 2^32 bytes.
        List.ofSeq unmodelled
        |> shouldEqual
            [
                "Auto`2<UnderMaxAligned, UnderMaxAligned>"
                "Auto`2<UnderMaxAligned, Max>"
                "Auto`2<Max, UnderMaxAligned>"
                "Auto`2<Max, Max>"
                "Triple`2<UnderMaxAligned, String>"
                "Triple`2<Max, String>"
            ]

        for expected in [ Load.Loads ; Load.TooLarge "Auto`2" ; Load.BareTypeLoad ; Load.OutOfMemory ] do
            seen |> shouldContain expected

    /// Types that a method only mentions must not stop the run that calls it.
    [<Test>]
    let ``preparing a type whose size overflows is not a failure`` () : unit =
        let pair = named corelib "System.Collections.Generic" "KeyValuePair`2"

        let both =
            valueType pair [ TypeDefn.GenericTypeParameter 0 ; TypeDefn.GenericTypeParameter 0 ]

        let string, context =
            concretize corelib (TypeDefn.PrimitiveType PrimitiveType.String) (contextOver corelib)

        let handle, context =
            ((string, context), [ 1..40 ])
            ||> List.fold (fun (held, context) _ -> concretizeOver [ held ] corelib both context)

        TypeLayout.prepare hostLoader bct context.ConcreteTypes context.LoadedAssemblies [ handle ]
        |> fun (outcome, _, _) -> outcome |> shouldEqual (Ok ())

        match TypeLayout.ofHandle hostLoader bct context handle with
        | Error (TypeLayoutFailure.Refused (TypeLayoutRefusal.Placement (declared,
                                                                         InstancePlacementRefusal.InstanceTooLarge))),
          _ -> declared |> shouldNotEqual handle
        | other, _ -> failwith $"expected a pair too large to load, got %O{other}"

    /// `0x18` in `TypeAttributes.LayoutMask`, which .NET 10 gives no meaning, and .NET 11 one only beside
    /// an `ExtendedLayoutAttribute`. The compiler here writes neither, so the bits are patched in.
    [<Test>]
    let ``preparing a type with extended layout is not a failure`` () : unit =
        let image =
            let patched = Array.copy sizeCorpus

            use pe =
                new System.Reflection.PortableExecutable.PEReader (ImmutableArray.Create<byte> sizeCorpus)

            let reader = pe.GetMetadataReader ()

            let row =
                reader.TypeDefinitions
                |> Seq.find (fun handle -> reader.GetString (reader.GetTypeDefinition handle).Name = "Under")
                |> fun handle -> MetadataTokens.GetRowNumber (TypeDefinitionHandle.op_Implicit handle : EntityHandle)

            // `Flags` is the first column of a TypeDef row.
            let flags =
                pe.PEHeaders.MetadataStartOffset
                + reader.GetTableMetadataOffset TableIndex.TypeDef
                + (row - 1) * reader.GetTableRowSize TableIndex.TypeDef

            patched.[flags] <- patched.[flags] ||| 0x18uy
            patched

        Assert.Throws<TypeLoadException> (fun () -> Assembly.Load(image).GetType ("Under", true) |> ignore<Type>)
        |> ignore<TypeLoadException>

        let image = readImage image

        let handle, context =
            concretize image (valueType (named image "" "Under") []) (contextOver image)

        TypeLayout.prepare hostLoader bct context.ConcreteTypes context.LoadedAssemblies [ handle ]
        |> fun (outcome, _, _) -> outcome |> shouldEqual (Ok ())

        match TypeLayout.ofHandle hostLoader bct context handle with
        | Error (TypeLayoutFailure.Refused (TypeLayoutRefusal.ExtendedLayout _)), _ -> ()
        | other, _ -> failwith $"expected the layout bits to be refused, got %O{other}"

    /// An auto-layout `[InlineArray(N)]` can demand an alignment that is not a power of two, and auto
    /// layout then rounds in a way that is not rounding to a multiple.
    [<Test>]
    let ``auto layout rounds to an odd alignment as the host does`` () : unit =
        let lengths = [ 2..9 ]

        let bytes =
            let buffers =
                lengths
                |> List.map (fun n ->
                    $"[InlineArray(%d{n})] [StructLayout(LayoutKind.Auto)] public struct Bytes%d{n} {{ byte e; }} [InlineArray(%d{n})] [StructLayout(LayoutKind.Auto)] public struct Shorts%d{n} {{ short e; }}"
                )
                |> String.concat "\n"

            let source =
                $"""
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
%s{buffers}
[StructLayout(LayoutKind.Auto)] public struct Before<T> {{ T t; byte b; }}
[StructLayout(LayoutKind.Auto)] public struct BeforeShort<T> {{ T t; short s; byte b; }}
[StructLayout(LayoutKind.Auto)] public struct Twice<T> {{ T t; byte b; T u; }}
[StructLayout(LayoutKind.Auto)] public struct WithReference<T> {{ T t; byte b; object o; T u; }}
public struct Sequential<T> {{ T t; byte b; }}
[StructLayout(LayoutKind.Sequential, Pack = 2)] public struct Packed<T> {{ byte b; T t; }}
"""

            Roslyn.compileAssembly
                "OddAlignment"
                Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary
                []
                [ source ]

        let host = Assembly.Load bytes
        let image = readImage bytes
        let mutable context = contextOver image
        let mutable compared = 0

        let mutable refused = 0

        for container in
            [
                "Before`1"
                "BeforeShort`1"
                "Twice`1"
                "WithReference`1"
                "Sequential`1"
                "Packed`1"
            ] do
            for buffer in lengths |> List.collect (fun n -> [ $"Bytes%d{n}" ; $"Shorts%d{n}" ]) do
                // The size in the method table: compiling anything that uses some of these fails.
                let expected : int option =
                    try
                        host.GetType(container, true).MakeGenericType [| host.GetType (buffer, true) |]
                        |> fun ty -> System.Runtime.CompilerServices.RuntimeHelpers.SizeOf ty.TypeHandle
                        |> Some
                    with :? InvalidProgramException ->
                        None

                let handle, afterwards =
                    concretize
                        image
                        (valueType (named image "" container) [ valueType (named image "" buffer) [] ])
                        context

                context <- afterwards

                let actual =
                    match TypeLayout.ofHandle hostLoader bct context handle with
                    | Ok layout, _ -> Some layout.Shape.Size.Size
                    | Error (TypeLayoutFailure.Refused (TypeLayoutRefusal.Placement (_,
                                                                                     InstancePlacementRefusal.OddAlignment _))),
                      _ ->
                        refused <- refused + 1
                        None
                    | Error failure, _ -> failwith $"%s{container}<%s{buffer}>: %O{failure}"

                if actual <> expected then
                    failwith $"%s{container}<%s{buffer}>: the host gives %O{expected}, and the layout %O{actual}"

                compared <- compared + 1

        compared |> shouldEqual 96
        // `Sequential` over three, five, six and seven bytes, and over three shorts. `Pack` makes 2 of
        // every alignment that would be odd.
        refused |> shouldEqual 5

    /// An enum which is an inline array of three of its integer. C# will not put the attribute on one.
    [<Test>]
    let ``preparing a struct holding an enum of another size is not a failure`` () : unit =
        let bytes =
            let builder =
                PersistedAssemblyBuilder (AssemblyName "WideEnum", typeof<obj>.Assembly)

            let modul = builder.DefineDynamicModule "WideEnum"

            let wide =
                modul.DefineType (
                    "Wide",
                    TypeAttributes.Public ||| TypeAttributes.AutoLayout ||| TypeAttributes.Sealed,
                    typeof<Enum>
                )

            CustomAttributeBuilder (
                typeof<System.Runtime.CompilerServices.InlineArrayAttribute>.GetConstructor [| typeof<int> |],
                [| box 3 |]
            )
            |> wide.SetCustomAttribute

            wide.DefineField (
                "value__",
                typeof<byte>,
                FieldAttributes.Public
                ||| FieldAttributes.SpecialName
                ||| FieldAttributes.RTSpecialName
            )
            |> ignore<FieldBuilder>

            let holder =
                modul.DefineType (
                    "Holder",
                    TypeAttributes.Public ||| TypeAttributes.AutoLayout ||| TypeAttributes.Sealed,
                    typeof<ValueType>
                )

            holder.DefineField ("Held", wide, FieldAttributes.Public)
            |> ignore<FieldBuilder>

            wide.CreateType () |> ignore<Type>
            holder.CreateType () |> ignore<Type>
            use stream = new MemoryStream ()
            builder.Save stream
            stream.ToArray ()

        let image = readImage bytes

        // A vacuity guard: the emitter did write what makes the enum another size.
        (named image "" "Wide").InlineArrayLength |> shouldEqual (Some 3)

        let handle, context =
            concretize image (valueType (named image "" "Holder") []) (contextOver image)

        TypeLayout.prepare hostLoader bct context.ConcreteTypes context.LoadedAssemblies [ handle ]
        |> fun (outcome, _, _) -> outcome |> shouldEqual (Ok ())

        match TypeLayout.ofHandle hostLoader bct context handle with
        | Error (TypeLayoutFailure.Refused (TypeLayoutRefusal.EnumOfAnotherSize _)), _ -> ()
        | other, _ -> failwith $"expected the enum to be refused, got %O{other}"

    /// ECMA-335 II.14.3 allows an enum over any of these, though C# only over the fixed-width integers.
    /// Auto layout places a field of one where it would place its integer.
    [<Test>]
    let ``auto layout places an enum as its underlying type`` () : unit =
        let underlying : Type list =
            [
                typeof<bool>
                typeof<char>
                typeof<sbyte>
                typeof<byte>
                typeof<int16>
                typeof<uint16>
                typeof<int>
                typeof<uint32>
                typeof<int64>
                typeof<uint64>
                typeof<nativeint>
                typeof<unativeint>
            ]

        let bytes =
            let builder =
                PersistedAssemblyBuilder (AssemblyName "EnumFields", typeof<obj>.Assembly)

            let modul = builder.DefineDynamicModule "EnumFields"

            // Eight bytes that need no alignment.
            let loose =
                modul.DefineType (
                    "Loose",
                    TypeAttributes.Public
                    ||| TypeAttributes.SequentialLayout
                    ||| TypeAttributes.Sealed,
                    typeof<ValueType>
                )

            for i in 1..8 do
                loose.DefineField ($"B%d{i}", typeof<byte>, FieldAttributes.Public)
                |> ignore<FieldBuilder>

            loose.CreateType () |> ignore<Type>

            for ty in underlying do
                let enumType =
                    modul.DefineType (
                        $"Enum%s{ty.Name}",
                        TypeAttributes.Public ||| TypeAttributes.AutoLayout ||| TypeAttributes.Sealed,
                        typeof<Enum>
                    )

                enumType.DefineField (
                    "value__",
                    ty,
                    FieldAttributes.Public
                    ||| FieldAttributes.SpecialName
                    ||| FieldAttributes.RTSpecialName
                )
                |> ignore<FieldBuilder>

                let holder =
                    modul.DefineType (
                        $"Holds%s{ty.Name}",
                        TypeAttributes.Public ||| TypeAttributes.AutoLayout ||| TypeAttributes.Sealed,
                        typeof<ValueType>
                    )

                holder.DefineField ("Before", loose, FieldAttributes.Public)
                |> ignore<FieldBuilder>

                holder.DefineField ("Held", enumType, FieldAttributes.Public)
                |> ignore<FieldBuilder>

                enumType.CreateType () |> ignore<Type>
                holder.CreateType () |> ignore<Type>

            use stream = new MemoryStream ()
            builder.Save stream
            stream.ToArray ()

        let host = Assembly.Load bytes
        let image = readImage bytes

        for ty in underlying do
            let name = $"Holds%s{ty.Name}"

            let handle, context =
                concretize image (valueType (named image "" name) []) (contextOver image)

            match TypeLayout.ofHandle hostLoader bct context handle with
            | Ok (TypeLayout.ValueType layout), context ->
                let expected =
                    System.Runtime.CompilerServices.RuntimeHelpers.SizeOf (host.GetType (name, true)).TypeHandle

                (name, layout.Shape.Size.Size) |> shouldEqual (name, expected)
                layout.Fields |> List.map _.Offset |> List.item 1 |> shouldEqual 0

                // The interpreter places an object's fields from the cells that hold them.
                for field in layout.Fields do
                    CliType.zeroOfLayout bct context.ConcreteTypes field.Layout
                    |> CliType.FieldShape
                    |> shouldEqual field.Layout.Shape
            | other, _ -> failwith $"%s{name}: %O{other}"

    /// Which failure a type gives must not depend on the order of its fields: a method that mentions a
    /// type which does not bind is to fail, whatever else is wrong with the type.
    [<Test>]
    let ``a field that does not bind is reported past one whose layout is refused`` () : unit =
        let missing =
            Roslyn.compileAssembly
                "NobodySuppliesThis"
                Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary
                []
                [ "public struct Absent { public int X; }" ]

        let bytes =
            Roslyn.compileAssembly
                "HoldsBoth"
                Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary
                [ Microsoft.CodeAnalysis.MetadataReference.CreateFromImage missing ]
                [
                    """
using System.Runtime.InteropServices;
[StructLayout(LayoutKind.Sequential, Size = 0x7FFFFFFF)] public struct Max { byte b; }
public struct TooLarge { Max m; byte b; }
public struct Holds { public TooLarge First; public Absent Second; }
"""
                ]

        let image = readImage bytes

        let handle, context =
            concretize image (valueType (named image "" "Holds") []) (contextOver image)

        match TypeLayout.prepare hostLoader bct context.ConcreteTypes context.LoadedAssemblies [ handle ] with
        | Error (TypeBindingFailure.AssemblyUnavailable _), _, _ -> ()
        | other, _, _ -> failwith $"expected the missing assembly to be reported, got %O{other}"

    /// `A` holds a `B` and then something whose assembly is missing, and `B` holds a `B` and an `A`. So
    /// laying out `A` comes to two cycles before it comes to that.
    [<Test>]
    let ``a cycle found on the way to a missing assembly is not remembered`` () : unit =
        let bytes =
            let absent =
                let builder =
                    PersistedAssemblyBuilder (AssemblyName "AlsoNotSupplied", typeof<obj>.Assembly)

                let ty =
                    builder
                        .DefineDynamicModule("AlsoNotSupplied")
                        .DefineType (
                            "Absent",
                            TypeAttributes.Public
                            ||| TypeAttributes.SequentialLayout
                            ||| TypeAttributes.Sealed,
                            typeof<ValueType>
                        )

                ty.CreateType () |> ignore<Type>
                ty

            let builder =
                PersistedAssemblyBuilder (AssemblyName "CycleAndMissing", typeof<obj>.Assembly)

            let modul = builder.DefineDynamicModule "CycleAndMissing"

            let define (name : string) : TypeBuilder =
                modul.DefineType (
                    name,
                    TypeAttributes.Public
                    ||| TypeAttributes.SequentialLayout
                    ||| TypeAttributes.Sealed,
                    typeof<ValueType>
                )

            let a = define "A"
            let b = define "B"

            for holder, name, held in
                [
                    a, "First", b :> Type
                    a, "Second", absent :> Type
                    b, "First", b :> Type
                    b, "Second", a :> Type
                ] do
                holder.DefineField (name, held, FieldAttributes.Public) |> ignore<FieldBuilder>

            a.CreateType () |> ignore<Type>
            b.CreateType () |> ignore<Type>
            use stream = new MemoryStream ()
            builder.Save stream
            stream.ToArray ()

        let image = readImage bytes
        let context = contextOver image
        let a, context = concretize image (valueType (named image "" "A") []) context
        let b, context = concretize image (valueType (named image "" "B") []) context

        let unbound (handle : ConcreteTypeHandle) (context : TypeLayoutContext) : TypeLayoutContext =
            match TypeLayout.ofHandle hostLoader bct context handle with
            | Error (TypeLayoutFailure.Unbound _), context -> context
            | other, _ -> failwith $"expected the missing assembly to be reported for %O{handle}, got %O{other}"

        context |> unbound a |> unbound b |> ignore<TypeLayoutContext>
        context |> unbound b |> unbound a |> ignore<TypeLayoutContext>

    /// Struct `S0` holds two `S1`s, which each hold two `S2`s, and so on, until the last holds an `S0`.
    /// Following every occurrence would be 2^40 steps.
    [<Test ; MaxTime 60000>]
    let ``a cycle of many shared types is refused in good time`` () : unit =
        let length = 40

        let bytes =
            let builder =
                PersistedAssemblyBuilder (AssemblyName "SharedCycle", typeof<obj>.Assembly)

            let modul = builder.DefineDynamicModule "SharedCycle"

            let types =
                Array.init
                    length
                    (fun i ->
                        modul.DefineType (
                            $"S%d{i}",
                            TypeAttributes.Public
                            ||| TypeAttributes.SequentialLayout
                            ||| TypeAttributes.Sealed,
                            typeof<ValueType>
                        )
                    )

            for i in 0 .. length - 1 do
                for name in [ "First" ; "Second" ] do
                    types.[i].DefineField (name, types.[(i + 1) % length], FieldAttributes.Public)
                    |> ignore<FieldBuilder>

            for ty in types do
                ty.CreateType () |> ignore<Type>

            use stream = new MemoryStream ()
            builder.Save stream
            stream.ToArray ()

        let image = readImage bytes

        let handles, context =
            (contextOver image, [ 0 .. length - 1 ])
            ||> List.mapFold (fun context i -> concretize image (valueType (named image "" $"S%d{i}") []) context)

        (context, handles)
        ||> List.fold (fun context handle ->
            match TypeLayout.ofHandle hostLoader bct context handle with
            | Error (TypeLayoutFailure.Refused (TypeLayoutRefusal.ContainsItself _)), context -> context
            | other, _ -> failwith $"expected %O{handle} to be refused for containing itself, got %O{other}"
        )
        |> ignore<TypeLayoutContext>

    [<Test>]
    let ``an enum without exactly one instance field has no layout`` () : unit =
        let bytes =
            let builder =
                PersistedAssemblyBuilder (AssemblyName "OddEnums", typeof<obj>.Assembly)

            let modul = builder.DefineDynamicModule "OddEnums"

            for name, fields in [ "NoFields", [] ; "TwoFields", [ "value__" ; "other" ] ] do
                let ty =
                    modul.DefineType (
                        name,
                        TypeAttributes.Public ||| TypeAttributes.AutoLayout ||| TypeAttributes.Sealed,
                        typeof<Enum>
                    )

                for field in fields do
                    ty.DefineField (field, typeof<int>, FieldAttributes.Public)
                    |> ignore<FieldBuilder>

                ty.CreateType () |> ignore<Type>

            use stream = new MemoryStream ()
            builder.Save stream
            stream.ToArray ()

        let host = Assembly.Load bytes
        let image = readImage bytes

        for name in [ "NoFields" ; "TwoFields" ] do
            Assert.Throws<TypeLoadException> (fun () -> host.GetType (name, true) |> ignore<Type>)
            |> ignore<TypeLoadException>

            let handle, context =
                concretize image (valueType (named image "" name) []) (contextOver image)

            match TypeLayout.ofHandle hostLoader bct context handle with
            | Error (TypeLayoutFailure.Refused (TypeLayoutRefusal.MalformedEnum _)), _ -> ()
            | other, _ -> failwith $"expected %s{name} to be refused, got %O{other}"
