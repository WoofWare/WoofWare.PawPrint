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

    /// To be disposed, or its reader lasts until it is collected.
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
                let zeroOf (ty : ConcreteTypeHandle) : CliType =
                    let zero, _, _ =
                        CliType.zeroOf
                            IAssemblyLoad.alreadyLoadedOnly
                            context.ConcreteTypes
                            context.LoadedAssemblies
                            bct
                            ty

                    zero

                CliType.FieldShape (zeroOf handle) |> shouldEqual layout.Shape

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
                                    Contents = zeroOf field.Type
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
        use image = readImage selfContaining

        for name in [ "Direct" ; "First" ; "Second" ] do
            Assert.Throws<TypeLoadException> (fun () -> host.GetType (name, true) |> ignore<Type>)
            |> ignore<TypeLoadException>

            let handle, context =
                concretize image (valueType (named image "" name) []) (contextOver image)

            match TypeLayout.ofHandle hostLoader bct context handle with
            | Error (TypeLayoutFailure.Unbound failure), _ ->
                TypeBindingFailure.describe failure
                |> shouldContainText "holds another by value"
            | other, _ -> failwith $"expected %s{name} to be refused for containing itself, got %O{other}"

    /// An auto-layout struct whose field `Spelled` has the signature `VALUETYPE System.Byte`. The compiler here
    /// spells `Byte` properly, so the image is written with a `Guid`, and the name of the reference is patched.
    let private spelledAsValueType : byte[] =
        let builder =
            PersistedAssemblyBuilder (AssemblyName "SpelledAsValueType", typeof<obj>.Assembly)

        let modul = builder.DefineDynamicModule "SpelledAsValueType"

        let define (name : string) (fields : (string * Type) list) : Type =
            let ty =
                modul.DefineType (name, TypeAttributes.Public ||| TypeAttributes.Sealed, typeof<ValueType>)

            for name, fieldType in fields do
                ty.DefineField (name, fieldType, FieldAttributes.Public) |> ignore<FieldBuilder>

            ty.CreateType ()

        let short = define "Short" [ "Value", typeof<int16> ]

        define
            "Holder"
            [
                "Short", short
                "Bool", typeof<bool>
                "Spelled", typeof<Guid>
                "Int", typeof<int>
            ]
        |> ignore<Type>

        use stream = new MemoryStream ()
        builder.Save stream
        let image = stream.ToArray ()

        let written = "\000Guid\000"B
        let at = image.AsSpan().IndexOf (ReadOnlySpan written)
        at |> shouldBeGreaterThan 0
        image.AsSpan().LastIndexOf (ReadOnlySpan written) |> shouldEqual at
        "\000Byte\000"B.CopyTo (image, at)
        image

    [<Test>]
    let ``a primitive spelled as a value type is refused`` () : unit =
        let host = (Assembly.Load spelledAsValueType).GetType ("Holder", true)
        host.GetField("Spelled").FieldType |> shouldEqual typeof<byte>

        let sizeOf =
            typeof<System.Runtime.CompilerServices.Unsafe>.GetMethod("SizeOf").MakeGenericMethod host

        // It would be 8 if the byte were placed among the primitives.
        let size : int = sizeOf.Invoke ((null : obj), [||]) |> unbox<int>
        size |> shouldEqual 16

        use image = readImage spelledAsValueType

        let handle, context =
            concretize image (valueType (named image "" "Holder") []) (contextOver image)

        match TypeLayout.ofHandle hostLoader bct context handle with
        | Error (TypeLayoutFailure.Refused (TypeLayoutRefusal.MalformedField (declared, "Spelled", _))), _ ->
            declared |> shouldEqual handle
        | other, _ -> failwith $"expected the spelling to be refused, got %O{other}"

    /// The type of a field, as its signature spells it.
    type private Spelling =
        | Int
        | Void
        | Named of SignatureTypeKind * ns : string * name : string
        /// The struct that declares the field.
        | Itself of SignatureTypeKind
        | Modified of Spelling
        | Pinned of Spelling
        | Pointer of Spelling
        | Array of Spelling
        | Nullable of Spelling

    /// An image that declares `struct Holder`, with one field, `Spelled`. If it is `old`, its metadata table
    /// stream is version 1.0.
    let private holderOf (old : bool) (spelling : Spelling) : byte[] =
        let metadata = MetadataBuilder ()
        let assemblyName = $"Holder{Guid.NewGuid ():N}"

        metadata.AddModule (
            0,
            metadata.GetOrAddString $"%s{assemblyName}.dll",
            metadata.GetOrAddGuid (Guid.NewGuid ()),
            GuidHandle (),
            GuidHandle ()
        )
        |> ignore<ModuleDefinitionHandle>

        metadata.AddAssembly (
            metadata.GetOrAddString assemblyName,
            Version (1, 0, 0, 0),
            StringHandle (),
            BlobHandle (),
            enum 0,
            AssemblyHashAlgorithm.None
        )
        |> ignore<AssemblyDefinitionHandle>

        let corelibReference =
            let name = typeof<obj>.Assembly.GetName ()

            metadata.AddAssemblyReference (
                metadata.GetOrAddString name.Name,
                name.Version,
                StringHandle (),
                metadata.GetOrAddBlob (name.GetPublicKeyToken ()),
                enum 0,
                BlobHandle ()
            )

        let corelibType (ns : string) (name : string) : EntityHandle =
            metadata.AddTypeReference (
                AssemblyReferenceHandle.op_Implicit corelibReference,
                metadata.GetOrAddString ns,
                metadata.GetOrAddString name
            )
            |> TypeReferenceHandle.op_Implicit

        let holder = MetadataTokens.TypeDefinitionHandle 2
        let signature = BlobBuilder ()
        // ECMA-335 II.23.2.4: `FIELD`.
        signature.WriteByte 0x06uy

        let writeNamed (kind : SignatureTypeKind) (handle : EntityHandle) : unit =
            signature.WriteByte (byte kind)
            signature.WriteCompressedInteger (CodedIndex.TypeDefOrRefOrSpec handle)

        // II.23.1.16 has the element types.
        let rec write (spelling : Spelling) : unit =
            match spelling with
            | Spelling.Int -> signature.WriteByte 0x08uy
            | Spelling.Void -> signature.WriteByte 0x01uy
            | Spelling.Named (kind, ns, name) -> writeNamed kind (corelibType ns name)
            | Spelling.Itself kind -> writeNamed kind (TypeDefinitionHandle.op_Implicit holder)
            | Spelling.Modified inner ->
                signature.WriteByte 0x20uy

                corelibType "System.Runtime.CompilerServices" "IsVolatile"
                |> CodedIndex.TypeDefOrRefOrSpec
                |> signature.WriteCompressedInteger

                write inner
            | Spelling.Pinned inner ->
                signature.WriteByte 0x45uy
                write inner
            | Spelling.Pointer inner ->
                signature.WriteByte 0x0fuy
                write inner
            | Spelling.Array inner ->
                signature.WriteByte 0x1duy
                write inner
            | Spelling.Nullable inner ->
                signature.WriteByte 0x15uy
                writeNamed SignatureTypeKind.ValueType (corelibType "System" "Nullable`1")
                signature.WriteCompressedInteger 1
                write inner

        write spelling

        let define (attributes : TypeAttributes) (name : string) (baseType : EntityHandle) : unit =
            metadata.AddTypeDefinition (
                attributes,
                StringHandle (),
                metadata.GetOrAddString name,
                baseType,
                MetadataTokens.FieldDefinitionHandle 1,
                MetadataTokens.MethodDefinitionHandle 1
            )
            |> ignore<TypeDefinitionHandle>

        define (enum 0) "<Module>" (EntityHandle ())

        define
            (TypeAttributes.Public
             ||| TypeAttributes.Sealed
             ||| TypeAttributes.SequentialLayout)
            "Holder"
            (corelibType "System" "ValueType")

        metadata.AddFieldDefinition (
            FieldAttributes.Public,
            metadata.GetOrAddString "Spelled",
            metadata.GetOrAddBlob signature
        )
        |> ignore<FieldDefinitionHandle>

        let image = BlobBuilder ()

        System.Reflection.PortableExecutable
            .ManagedPEBuilder(
                System.Reflection.PortableExecutable.PEHeaderBuilder (
                    imageCharacteristics = System.Reflection.PortableExecutable.Characteristics.Dll
                ),
                MetadataRootBuilder metadata,
                BlobBuilder ()
            )
            .Serialize
            image
        |> ignore<BlobContentId>

        let image = image.ToArray ()

        if old then
            use reader =
                new System.Reflection.PortableExecutable.PEReader (new MemoryStream (image))

            let root = reader.PEHeaders.MetadataStartOffset
            // II.24.2.2: a stream's header is its offset, its size and its name.
            let name = root + image.AsSpan(root).IndexOf (ReadOnlySpan "#~\000\000"B)
            name |> shouldBeGreaterThan root
            let tables = root + BitConverter.ToInt32 (image, name - 8)
            // II.24.2.6: four reserved bytes, the major version and the minor version.
            image.[tables + 4] |> shouldEqual 2uy
            image.[tables + 4] <- 1uy
            image.[tables + 5] <- 0uy

        image

    /// The size of `Holder` in the host, and whether it holds a reference, or `None` if the host refuses it.
    let private hostHolder (image : byte[]) : (int * bool) option =
        let image = Assembly.Load image

        let ask (owner : Type) (question : string) : obj =
            owner.GetMethod(question).MakeGenericMethod(image.GetType ("Holder", true)).Invoke ((null : obj), [||])

        try
            let size = ask typeof<System.Runtime.CompilerServices.Unsafe> "SizeOf" |> unbox<int>

            let holdsReference =
                ask typeof<System.Runtime.CompilerServices.RuntimeHelpers> "IsReferenceOrContainsReferences"
                |> unbox<bool>

            Some (size, holdsReference)
        with
        | :? TypeLoadException
        | :? InvalidProgramException
        | :? System.Runtime.InteropServices.COMException -> None

    /// PawPrint's answer to what `hostHolder` asks, where `None` is `TypeLayoutRefusal.MalformedField`. Preparing
    /// the type must succeed either way.
    let private ourHolder (image : byte[]) : (int * bool) option =
        use image = readImage image

        let handle, context =
            concretize image (valueType (named image "" "Holder") []) (contextOver image)

        TypeLayout.prepare hostLoader bct context.ConcreteTypes context.LoadedAssemblies [ handle ]
        |> fun (outcome, _, _) -> outcome |> shouldEqual (Ok ())

        match TypeLayout.ofHandle hostLoader bct context handle with
        | Ok layout, _ -> Some (layout.Shape.Size.Size, layout.Shape.ContainsReferences)
        | Error (TypeLayoutFailure.Refused (TypeLayoutRefusal.MalformedField (declared, "Spelled", _))), _ when
            declared = handle
            ->
            None
        | Error failure, _ -> failwith $"refused for another reason: %O{failure}"

    [<Test>]
    let ``a field is refused where the host refuses its signature`` () : unit =
        let guid = Spelling.Named (SignatureTypeKind.ValueType, "System", "Guid")

        let accepted =
            [
                Spelling.Int
                Spelling.Modified Spelling.Int
                guid
                Spelling.Named (SignatureTypeKind.Class, "System", "String")
                Spelling.Named (SignatureTypeKind.Class, "System", "Version")
                Spelling.Pointer Spelling.Void
                Spelling.Pointer (Spelling.Pinned Spelling.Int)
                Spelling.Array (Spelling.Pinned Spelling.Int)
                Spelling.Nullable (Spelling.Pinned Spelling.Int)
            ]

        let refused =
            [
                Spelling.Pinned Spelling.Int
                Spelling.Pinned guid
                Spelling.Pinned (Spelling.Array Spelling.Int)
                Spelling.Pinned (Spelling.Named (SignatureTypeKind.ValueType, "System", "Byte"))
                Spelling.Modified (Spelling.Pinned Spelling.Int)
                Spelling.Pinned (Spelling.Modified Spelling.Int)
                Spelling.Void
                Spelling.Modified Spelling.Void
                Spelling.Named (SignatureTypeKind.ValueType, "System", "Void")
            ]

        for spelling in accepted @ refused do
            let image = holderOf false spelling
            let host = hostHolder image

            (spelling, host.IsSome)
            |> shouldEqual (spelling, List.contains spelling accepted)

            (spelling, ourHolder image) |> shouldEqual (spelling, host)

    /// CoreCLR checks a signature's `CLASS` or `VALUETYPE` against the type it names, except in an image this old.
    [<Test>]
    let ``a value type spelled as a class, or the reverse, is refused`` () : unit =
        for spelling in
            [
                Spelling.Named (SignatureTypeKind.Class, "System", "Guid")
                Spelling.Itself SignatureTypeKind.Class
            ] do
            let image = holderOf true spelling
            // The host makes the field a reference, so that a struct may even "hold" itself.
            hostHolder image |> shouldEqual (Some (IntPtr.Size, true))
            ourHolder image |> shouldEqual None

        holderOf true (Spelling.Named (SignatureTypeKind.ValueType, "System", "Version"))
        |> ourHolder
        |> shouldEqual None

    /// The holder is one deep, although the `Guid` its field names is one deep as well.
    [<Test>]
    let ``what a misspelled field names does not make its holder nest deeper`` () : unit =
        use image =
            Spelling.Named (SignatureTypeKind.Class, "System", "Guid")
            |> holderOf true
            |> readImage

        let tuple = named corelib "System" "ValueTuple`1"
        let tupleOf = valueType tuple [ TypeDefn.GenericTypeParameter 0 ]

        let guid, context =
            concretize corelib (valueType (named corelib "System" "Guid") []) (contextOver image)

        let holder, context =
            concretize image (valueType (named image "" "Holder") []) context

        let nested, context =
            ((holder, context), [ 1..499 ])
            ||> List.fold (fun (held, context) _ -> concretizeOver [ held ] corelib tupleOf context)

        for order in [ [ guid ; holder ; nested ] ; [ holder ; guid ; nested ] ; [ nested ] ] do
            TypeLayout.prepare hostLoader bct context.ConcreteTypes context.LoadedAssemblies order
            |> fun (outcome, _, _) -> outcome |> shouldEqual (Ok ())

    [<Test>]
    let ``a struct with a typed reference is refused, though it declares sequential layout`` () : unit =
        let builder =
            PersistedAssemblyBuilder (AssemblyName "HoldsTypedReference", typeof<obj>.Assembly)

        let holder =
            builder
                .DefineDynamicModule("HoldsTypedReference")
                .DefineType (
                    "Holder",
                    TypeAttributes.Public
                    ||| TypeAttributes.Sealed
                    ||| TypeAttributes.SequentialLayout,
                    typeof<ValueType>
                )

        let byRefLike =
            typeof<System.Runtime.CompilerServices.IsByRefLikeAttribute>.GetConstructor Type.EmptyTypes

        holder.SetCustomAttribute (CustomAttributeBuilder (byRefLike, [||]))

        let typedReference = typeof<obj>.Assembly.GetType ("System.TypedReference", true)

        for name, fieldType in [ "A", typeof<byte> ; "Reference", typedReference ; "B", typeof<byte> ] do
            holder.DefineField (name, fieldType, FieldAttributes.Public)
            |> ignore<FieldBuilder>

        holder.CreateType () |> ignore<Type>
        use stream = new MemoryStream ()
        builder.Save stream
        let image = stream.ToArray ()

        // Sequential layout would make it 32. The host puts the two bytes together.
        hostHolder image |> Option.map fst |> shouldEqual (Some 24)

        use image = readImage image

        let handle, context =
            concretize image (valueType (named image "" "Holder") []) (contextOver image)

        match TypeLayout.ofHandle hostLoader bct context handle with
        | Error (TypeLayoutFailure.Refused (TypeLayoutRefusal.TypedReferenceField (declared, "Reference"))), _ ->
            declared |> shouldEqual handle
        | other, _ -> failwith $"expected the typed reference to be refused, got %O{other}"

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

    /// The limit is `TypeLayout`'s `MAX_BY_VALUE_DEPTH`. Whether a type is within it must not depend on which of
    /// the types it holds have been laid out already.
    [<Test>]
    let ``a value type is refused if it nests too deep, whatever was laid out before it`` () : unit =
        let limit = 500
        let tuple = named corelib "System" "ValueTuple`1"
        let tupleOf = valueType tuple [ TypeDefn.GenericTypeParameter 0 ]

        let byte, context =
            concretize corelib (TypeDefn.PrimitiveType PrimitiveType.Byte) (contextOver corelib)

        // `nests.[i]` is `i` tuples, the innermost of which holds a byte.
        let nests, context =
            (([ byte ], context), [ 1 .. limit + 1 ])
            ||> List.fold (fun (nests, context) _ ->
                let next, context = concretizeOver [ List.head nests ] corelib tupleOf context
                next :: nests, context
            )

        let nests = nests |> List.rev |> Array.ofList

        for before in [ None ; Some 1 ; Some (limit / 2) ; Some limit ] do
            let context =
                match before with
                | None -> context
                | Some depth ->
                    match TypeLayout.ofHandle hostLoader bct context nests.[depth] with
                    | Ok _, context -> context
                    | Error failure, _ -> failwith $"%d{depth} deep was refused: %O{failure}"

            match TypeLayout.ofHandle hostLoader bct context nests.[limit] with
            | Ok layout, _ -> layout.Shape.Size.Size |> shouldEqual 1
            | Error failure, _ -> failwith $"%d{limit} deep was refused: %O{failure}"

            match TypeLayout.ofHandle hostLoader bct context nests.[limit + 1] with
            | Error (TypeLayoutFailure.Unbound failure), _ ->
                TypeBindingFailure.describe failure
                |> shouldContainText $"nests more than %d{limit} deep"
            | other, _ -> failwith $"expected %d{limit + 1} deep to be refused, got %O{other}"

        // Within the limit, there is stack enough to make a value of it too.
        let zero, _, _ =
            CliType.zeroOf hostLoader context.ConcreteTypes context.LoadedAssemblies bct nests.[limit]

        (CliType.SizeOf zero).Size |> shouldEqual 1

    /// `0x18` in `TypeAttributes.LayoutMask`, which .NET 10 gives no meaning, and .NET 11 one only beside
    /// an `ExtendedLayoutAttribute`. The compiler here writes neither, so the bits are patched in.
    [<Test>]
    let ``preparing a type with extended layout is not a failure`` () : unit =
        let image =
            let compiled =
                Roslyn.compileAssembly
                    "ExtendedLayout"
                    Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary
                    []
                    [ "public struct Extended { byte b; }" ]

            let patched = Array.copy compiled

            use pe =
                new System.Reflection.PortableExecutable.PEReader (ImmutableArray.Create<byte> compiled)

            let reader = pe.GetMetadataReader ()

            let row =
                reader.TypeDefinitions
                |> Seq.find (fun handle -> reader.GetString (reader.GetTypeDefinition handle).Name = "Extended")
                |> fun handle -> MetadataTokens.GetRowNumber (TypeDefinitionHandle.op_Implicit handle : EntityHandle)

            // `Flags` is the first column of a TypeDef row.
            let flags =
                pe.PEHeaders.MetadataStartOffset
                + reader.GetTableMetadataOffset TableIndex.TypeDef
                + (row - 1) * reader.GetTableRowSize TableIndex.TypeDef

            patched.[flags] <- patched.[flags] ||| 0x18uy
            patched

        Assert.Throws<TypeLoadException> (fun () -> Assembly.Load(image).GetType ("Extended", true) |> ignore<Type>)
        |> ignore<TypeLoadException>

        use image = readImage image

        let handle, context =
            concretize image (valueType (named image "" "Extended") []) (contextOver image)

        TypeLayout.prepare hostLoader bct context.ConcreteTypes context.LoadedAssemblies [ handle ]
        |> fun (outcome, _, _) -> outcome |> shouldEqual (Ok ())

        match TypeLayout.ofHandle hostLoader bct context handle with
        | Error (TypeLayoutFailure.Refused (TypeLayoutRefusal.ExtendedLayout _)), _ -> ()
        | other, _ -> failwith $"expected the layout bits to be refused, got %O{other}"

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

        use image = readImage bytes

        // A vacuity guard: the emitter did write what makes the enum another size.
        (named image "" "Wide").InlineArrayLength |> shouldEqual (Some 3)

        let handle, context =
            concretize image (valueType (named image "" "Holder") []) (contextOver image)

        TypeLayout.prepare hostLoader bct context.ConcreteTypes context.LoadedAssemblies [ handle ]
        |> fun (outcome, _, _) -> outcome |> shouldEqual (Ok ())

        match TypeLayout.ofHandle hostLoader bct context handle with
        | Error (TypeLayoutFailure.Refused (TypeLayoutRefusal.UnsupportedEnum _)), _ -> ()
        | other, _ -> failwith $"expected the enum to be refused, got %O{other}"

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

        use image = readImage bytes

        let handle, context =
            concretize image (valueType (named image "" "Holds") []) (contextOver image)

        match TypeLayout.prepare hostLoader bct context.ConcreteTypes context.LoadedAssemblies [ handle ] with
        | Error (TypeBindingFailure.AssemblyUnavailable _), _, _ -> ()
        | other, _, _ -> failwith $"expected the missing assembly to be reported, got %O{other}"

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

        use image = readImage bytes

        let handles, context =
            (contextOver image, [ 0 .. length - 1 ])
            ||> List.mapFold (fun context i -> concretize image (valueType (named image "" $"S%d{i}") []) context)

        (context, handles)
        ||> List.fold (fun context handle ->
            match TypeLayout.ofHandle hostLoader bct context handle with
            | Error (TypeLayoutFailure.Unbound failure), context ->
                TypeBindingFailure.describe failure
                |> shouldContainText "holds another by value"

                context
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
        use image = readImage bytes

        for name in [ "NoFields" ; "TwoFields" ] do
            Assert.Throws<TypeLoadException> (fun () -> host.GetType (name, true) |> ignore<Type>)
            |> ignore<TypeLoadException>

            let handle, context =
                concretize image (valueType (named image "" name) []) (contextOver image)

            match TypeLayout.ofHandle hostLoader bct context handle with
            | Error (TypeLayoutFailure.Refused (TypeLayoutRefusal.UnsupportedEnum _)), _ -> ()
            | other, _ -> failwith $"expected %s{name} to be refused, got %O{other}"
