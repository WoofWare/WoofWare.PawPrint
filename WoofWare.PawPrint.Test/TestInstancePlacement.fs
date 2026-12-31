namespace WoofWare.PawPrint.Test

open System
open System.Collections.Generic
open System.Collections.Immutable
open System.IO
open System.Reflection
open System.Reflection.Emit
open System.Reflection.Metadata
open System.Reflection.Metadata.Ecma335
open System.Runtime
open System.Runtime.CompilerServices
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// How large a type is, or how it is refused, against the host, for types whose layout is unusual:
/// near the limits on a type's size, over alignments that are not powers of two, and holding enums over
/// every type an enum may be over.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestInstancePlacement =

    let private loggerFactory = snd (LoggerFactory.makeTest ())

    let private corelib : DumpedAssembly =
        Assembly.readFile loggerFactory HostImage.coreLibPath

    let private bct : BaseClassTypes<DumpedAssembly> = BaseClassTypes.ofCorelib corelib

    /// What loading a type comes to.
    [<RequireQualifiedAccess>]
    type private Load =
        | Loads of size : int
        /// `TypeLoadException`, `IDS_CLASSLOAD_FIELDTOOLARGE`.
        | TooLarge
        /// A `TypeLoadException` that says nothing but `COR_E_TYPELOAD`.
        | BareTypeLoad
        | OutOfMemory
        | InvalidProgram
        /// Another `TypeLoadException`. The 32-bit sum of an auto-layout type's fields wraps, and what
        /// is left can be nothing ("has zero size").
        | Other of message : string

    /// The size in the method table: compiling anything that uses some of these types fails.
    let private onHost (load : unit -> Type) : Load =
        try
            Load.Loads (RuntimeHelpers.SizeOf (load ()).TypeHandle)
        with
        | :? OutOfMemoryException -> Load.OutOfMemory
        | :? InvalidProgramException -> Load.InvalidProgram
        | :? TypeLoadException as e when e.TypeName = "" -> Load.BareTypeLoad
        | :? TypeLoadException as e when e.Message.StartsWith ("Size of field of type", StringComparison.Ordinal) ->
            Load.TooLarge
        | :? TypeLoadException as e -> Load.Other e.Message

    /// Where the host puts the field `name` of the struct `ty`.
    let private offsetOnHost (ty : Type) (name : string) : int =
        let method = DynamicMethod ("OffsetOf", typeof<int>, Type.EmptyTypes)
        let il = method.GetILGenerator ()
        let local = il.DeclareLocal ty
        il.Emit (OpCodes.Ldloca, local)
        il.Emit (OpCodes.Ldflda, ty.GetField name)
        il.Emit (OpCodes.Ldloca, local)
        il.Emit OpCodes.Sub
        il.Emit OpCodes.Conv_I4
        il.Emit OpCodes.Ret
        (method.CreateDelegate typeof<Func<int>> :?> Func<int>).Invoke ()

    /// A type laid out from the shapes of its fields, with the refusal CoreCLR would give instead; `None` where
    /// PawPrint does not know.
    let private place
        (kind : TypeLayoutKind)
        (layout : Layout)
        (inlineArrayLength : int option)
        (fields : FieldShape list)
        : Result<FieldShape, Load option>
        =
        let level : LevelToPlace<int> =
            {
                Facts =
                    {
                        IsValueType = true
                        IsEnum = false
                        NominalAlignment = None
                        LayoutKind = kind
                        Layout = layout
                        CharSet = InteropServices.CharSet.Ansi
                    }
                Fields =
                    fields
                    |> List.mapi (fun i shape ->
                        {
                            Field = i
                            Shape = shape
                            ConfiguredOffset = None
                        }
                    )
                InlineArrayLength = inlineArrayLength
            }

        match InstanceFieldPlacement.placeLevel (fun () -> "a type of the size corpus") None level with
        | Ok (_, placed) ->
            Ok
                {
                    Size =
                        {
                            Size = placed.InstanceSize
                            Alignment = placed.AlignmentRequirement
                        }
                    StorageClass = FieldStorageClass.ValueClass placed.ContainsReferences
                }
        | Error InstancePlacementRefusal.InstanceTooLarge -> Error (Some Load.TooLarge)
        | Error (InstancePlacementRefusal.OffsetTooLarge _) -> Error (Some Load.BareTypeLoad)
        | Error InstancePlacementRefusal.SizeOverflows -> Error (Some Load.OutOfMemory)
        | Error (InstancePlacementRefusal.OddAlignment _) -> Error (Some Load.InvalidProgram)
        | Error (InstancePlacementRefusal.Unmodelled _) -> Error None
        | Error (InstancePlacementRefusal.InvalidPacking _ as refusal)
        | Error (InstancePlacementRefusal.ExplicitOffset _ as refusal) -> failwith $"unexpected: %O{refusal}"

    /// A type of `image`, or a primitive.
    [<RequireQualifiedAccess>]
    type private Named =
        | Primitive of PrimitiveType
        | Struct of string * arguments : Named list

    /// To be disposed, or its reader lasts until it is collected.
    let private readImage (image : byte[]) : DumpedAssembly =
        use stream = new MemoryStream (image)
        AssemblyApi.read loggerFactory None stream

    /// The zero value of each type of `assembly` it is asked for, or why PawPrint refuses to make one.
    let private zeroOf (assembly : DumpedAssembly) : Named -> Result<CliType, string> =
        let state =
            ((TypeSystemState.Empty HostImage.nativeRuntime).WithLoadedAssembly corelib).WithLoadedAssembly assembly

        let state =
            { state with
                ConcreteTypes = Corelib.concretizeAll state._LoadedAssemblies bct AllConcreteTypes.Empty
            }

        let loader = TypeResolution.directoryLoader loggerFactory HostImage.runtimeDirs

        let rec spell (ty : Named) : TypeDefn =
            match ty with
            | Named.Primitive primitive -> TypeDefn.PrimitiveType primitive
            | Named.Struct (name, arguments) ->
                let definition =
                    assembly.TryGetTopLevelTypeDef "" name
                    |> Option.defaultWith (fun () -> failwith $"no type %s{name} in the image")

                let definition =
                    TypeDefn.FromDefinition (definition.Identity, SignatureTypeKind.ValueType)

                match arguments with
                | [] -> definition
                | arguments ->
                    TypeDefn.GenericInstantiation (
                        definition,
                        arguments |> List.map spell |> ImmutableArray.CreateRange
                    )

        fun ty ->
            let state, handle =
                TypeSystemState.concretizeType
                    loggerFactory
                    HostImage.runtimeDirs
                    bct
                    state
                    assembly.DefinitionFullName
                    ImmutableArray.Empty
                    ImmutableArray.Empty
                    (spell ty)
                |> BindingResult.bound

            try
                let zero, _, _ =
                    CliType.zeroOf loader state.ConcreteTypes state._LoadedAssemblies bct handle

                Ok zero
            with e ->
                Error e.Message

    /// What PawPrint makes of each type of `assembly` it is asked for, given its zero value.
    let private onPawPrint (assembly : DumpedAssembly) : Named -> Load =
        let zeroOf = zeroOf assembly

        fun ty ->
            match zeroOf ty with
            | Ok zero -> Load.Loads (CliType.SizeOf zero).Size
            | Error message when message.Contains "which is not a power of two" -> Load.InvalidProgram
            | Error message when message.Contains "IDS_CLASSLOAD_FIELDTOOLARGE" -> Load.TooLarge
            | Error message -> failwith $"%O{ty}: PawPrint refused it with something unexpected: %s{message}"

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

    /// How large a type may be, and which of three ways CoreCLR refuses one that is too large, depend
    /// on its layout and on which field is the large one.
    [<Test>]
    let ``an oversized type is refused as the host refuses it`` () : unit =
        let host = Assembly.Load sizeCorpus

        let primitive (size : int) (isReference : bool) : FieldShape =
            {
                Size =
                    {
                        Size = size
                        Alignment = size
                    }
                StorageClass = FieldStorageClass.Primitive isReference
            }

        let sized (size : int) : Layout =
            Layout.Custom (size = size, packingSize = 0)

        let leaf (size : int) (field : FieldShape) : FieldShape =
            match place TypeLayoutKind.Sequential (sized size) None [ field ] with
            | Ok shape -> shape
            | Error refusal -> failwith $"a leaf of %d{size} bytes was refused: %O{refusal}"

        let byte = primitive 1 false

        // As the source above declares them.
        let arguments : (Type * FieldShape) list =
            [
                typeof<byte>, byte
                typeof<int64>, primitive 8 false
                typeof<string>, primitive 8 true
                host.GetType ("Under", true), leaf 0x7FFFFF0 byte
                host.GetType ("RoundsToLimit", true), leaf 0x7FFFFF5 byte
                host.GetType ("AtLimit", true), leaf 0x7FFFFF8 byte
                host.GetType ("OverLimit", true), leaf 0x7FFFFF9 byte
                host.GetType ("UnderMaxAligned", true), leaf 0x7FFFFFFD (primitive 4 false)
                host.GetType ("Max", true), leaf 0x7FFFFFFF byte
            ]

        let sequential (fields : FieldShape list) =
            place TypeLayoutKind.Sequential Layout.Default None fields

        let packed (fields : FieldShape list) =
            place TypeLayoutKind.Sequential (Layout.Custom (size = 0, packingSize = 1)) None fields

        let inlineArray (kind : TypeLayoutKind) (length : int) (element : Result<FieldShape, Load option>) =
            element
            |> Result.bind (fun element -> place kind Layout.Default (Some length) [ element ])

        let containers : (string * (FieldShape -> FieldShape -> Result<FieldShape, Load option>)) list =
            [
                "Sequential`2", (fun a b -> sequential [ a ; b ])
                "Packed`2", (fun a b -> packed [ a ; b ])
                "Sized`2", (fun a b -> place TypeLayoutKind.Sequential (sized 0x7FFFFF9) None [ a ; b ])
                "Auto`2", (fun a b -> place TypeLayoutKind.Auto Layout.Default None [ a ; b ])
                "Triple`2", (fun a b -> sequential [ a ; b ; a ])
                "Second`2", (fun _ b -> sequential [ b ])
                "Array1`2", (fun a b -> inlineArray TypeLayoutKind.Sequential 1 (sequential [ a ; b ]))
                "Array2`2", (fun a b -> inlineArray TypeLayoutKind.Sequential 2 (sequential [ a ; b ]))
                "AutoArray3`2", (fun a b -> inlineArray TypeLayoutKind.Auto 3 (packed [ a ; b ]))
            ]

        let seen = HashSet<Load> ()
        let unmodelled = ResizeArray<string> ()
        let wrong = ResizeArray<string> ()

        for name, container in containers do
            for hostA, a in arguments do
                for hostB, b in arguments do
                    let described = $"%s{name}<%s{hostA.Name}, %s{hostB.Name}>"

                    let expected =
                        onHost (fun () -> host.GetType(name, true).MakeGenericType [| hostA ; hostB |])

                    seen.Add expected |> ignore<bool>

                    let actual =
                        match container a b with
                        | Ok shape -> Some (Load.Loads shape.Size.Size)
                        | Error refusal -> refusal

                    match actual with
                    | None -> unmodelled.Add described
                    | Some actual when actual <> expected ->
                        wrong.Add $"%s{described}: the host gives %O{expected}, and PawPrint %O{actual}"
                    | Some _ -> ()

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

        for expected in [ Load.TooLarge ; Load.BareTypeLoad ; Load.OutOfMemory ] do
            seen |> shouldContain expected

    /// A class whose fields end just beyond where a field may start, and one with explicit layout that adds none.
    [<Test>]
    let ``an explicit-layout class with no fields is as large as its parent, however large that is`` () : unit =
        let bytes =
            [
                """
using System.Runtime.InteropServices;

[StructLayout(LayoutKind.Explicit)]
public class Parent { [FieldOffset(0)] object o; [FieldOffset(0x7FFFFF8)] long l; }
[StructLayout(LayoutKind.Explicit)] public class Child : Parent { }
"""
            ]
            |> Roslyn.compileAssembly "LargeParent" Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary []

        // The handle of a type that does not load cannot be taken.
        (Assembly.Load bytes).GetType("Child", true).TypeHandle.Value
        |> shouldNotEqual IntPtr.Zero

        let facts : DeclaredTypeFacts =
            {
                IsValueType = false
                IsEnum = false
                NominalAlignment = None
                LayoutKind = TypeLayoutKind.Explicit
                Layout = Layout.Default
                CharSet = InteropServices.CharSet.Ansi
            }

        let level (fields : (string * bool * int) list) : LevelToPlace<string> =
            {
                Facts = facts
                Fields =
                    fields
                    |> List.map (fun (name, isReference, offset) ->
                        {
                            Field = name
                            Shape =
                                {
                                    Size =
                                        {
                                            Size = 8
                                            Alignment = 8
                                        }
                                    StorageClass = FieldStorageClass.Primitive isReference
                                }
                            ConfiguredOffset = Some (uint32<int> offset)
                        }
                    )
                InlineArrayLength = None
            }

        let place (parent : ParentLayout option) (level : LevelToPlace<string>) : ParentLayout =
            match InstanceFieldPlacement.placeLevel (fun () -> "a class of this test") parent level with
            | Ok (_, layout) -> layout
            | Error refusal -> failwith $"refused: %O{refusal}"

        let parent = place None (level [ "o", true, 0 ; "l", false, 0x7FFFFF8 ])
        parent.InstanceSize |> shouldEqual 0x8000000
        (place (Some parent) (level [])).InstanceSize |> shouldEqual 0x8000000

    /// CoreCLR's limit on an inline array is on its element's size as rounded up, even where there is one
    /// element. `Element` has the largest size that may be a field's offset.
    [<Test>]
    let ``an inline array is refused if its elements are too large as the host rounds them`` () : unit =
        let bytes =
            [
                """
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

[StructLayout(LayoutKind.Sequential, Size = 0x7FFFFF8)] public struct Element { Int128 i; }
[InlineArray(1)] public struct One { Element e; }
[InlineArray(1)] [StructLayout(LayoutKind.Sequential, Pack = 8)] public struct Packed { Element e; }

// Holding a reference, it is aligned as one in an auto-layout type, which an array of it then is.
[StructLayout(LayoutKind.Explicit, Size = 13416)]
public struct WithReference { [FieldOffset(0)] Int128 i; [FieldOffset(16)] object o; }
[InlineArray(10000)] public struct Many { WithReference e; }
"""
            ]
            |> Roslyn.compileAssembly "OneElement" Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary []

        let host = Assembly.Load bytes
        use assembly = readImage bytes

        for name, expected in
            [
                "Element", Load.Loads 0x7FFFFF8
                "One", Load.TooLarge
                "Packed", Load.Loads 0x7FFFFF8
                "Many", Load.Loads 134160000
            ] do
            (name, onHost (fun () -> host.GetType (name, true)))
            |> shouldEqual (name, expected)

            (name, onPawPrint assembly (Named.Struct (name, [])))
            |> shouldEqual (name, expected)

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
        use assembly = readImage bytes
        let pawPrint = onPawPrint assembly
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
                let expected =
                    onHost (fun () -> host.GetType(container, true).MakeGenericType [| host.GetType (buffer, true) |])

                let actual = pawPrint (Named.Struct (container, [ Named.Struct (buffer, []) ]))

                if actual <> expected then
                    failwith $"%s{container}<%s{buffer}>: the host gives %O{expected}, and PawPrint %O{actual}"

                if expected = Load.InvalidProgram then
                    refused <- refused + 1

                compared <- compared + 1

        compared |> shouldEqual 96
        // `Sequential` over three, five, six and seven bytes, and over three shorts. `Pack` makes 2 of
        // every alignment that would be odd.
        refused |> shouldEqual 5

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
        use assembly = readImage bytes
        let zeroOf = zeroOf assembly

        for ty in underlying do
            let name = $"Holds%s{ty.Name}"
            let holder = host.GetType (name, true)

            let zero =
                match zeroOf (Named.Struct (name, [])) with
                | Ok zero -> zero
                | Error message -> failwith $"PawPrint refused %s{name}: %s{message}"

            (name, Load.Loads (CliType.SizeOf zero).Size)
            |> shouldEqual (name, onHost (fun () -> holder))

            // The size does not tell where an enum of eight bytes is.
            let storage =
                match zero with
                | CliType.ValueType storage -> storage
                | other -> failwith $"the zero value of %s{name} is %O{other}"

            for field in [ "Before" ; "Held" ] do
                (name, field, fst (CliValueType.GetFieldLayout field storage))
                |> shouldEqual (name, field, offsetOnHost holder field)

    /// A struct that holds references is aligned as a pointer inside an explicit-layout one, even if it also
    /// holds an `Int128`, which demands more.
    [<Test>]
    let ``an explicit-layout struct aligns a nested one as the host does`` () : unit =
        let nested : string list =
            [
                "[StructLayout(LayoutKind.Explicit)] public struct Wide { [FieldOffset(0)] System.Int128 w; }"
                "[StructLayout(LayoutKind.Explicit)] public struct WideAndReference { [FieldOffset(0)] System.Int128 w; [FieldOffset(16)] object o; }"
                "public struct AutoWideAndReference { System.Int128 w; object o; }"
                "public struct Reference { object o; }"
                "public struct Byte { byte b; }"
            ]

        let names =
            [ "Wide" ; "WideAndReference" ; "AutoWideAndReference" ; "Reference" ; "Byte" ]

        // Generic types may not have explicit layout, so there is a container for each.
        let containers =
            [
                for name in names do
                    for pack in [ 0 ; 1 ; 4 ; 16 ] do
                        $"Holds%s{name}%i{pack}",
                        $"[StructLayout(LayoutKind.Explicit, Pack = %i{pack})] public struct Holds%s{name}%i{pack} {{ [FieldOffset(0)] %s{name} inner; [FieldOffset(32)] byte b; }}"
            ]

        let image =
            "using System.Runtime.InteropServices;" :: nested @ List.map snd containers
            |> String.concat "\n"
            |> List.singleton
            |> Roslyn.compileAssembly "NestedInExplicit" Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary []

        let host = Assembly.Load image
        use assembly = readImage image
        let pawPrint = onPawPrint assembly

        for name, _ in containers do
            (name, pawPrint (Named.Struct (name, [])))
            |> shouldEqual (name, onHost (fun () -> host.GetType (name, true)))

    /// No C# source can give these packing sizes, and `PersistedAssemblyBuilder` writes a `ClassLayout` row
    /// only for an explicit-layout type, so each type is built explicit, and its layout bits patched.
    [<Test>]
    let ``a packing size is refused where the host refuses it`` () : unit =
        let imageOf (kind : TypeAttributes) (packing : int) : byte[] =
            let builder =
                PersistedAssemblyBuilder (AssemblyName $"Packing%O{kind}%d{packing}", typeof<obj>.Assembly)

            let ty =
                builder
                    .DefineDynamicModule("Packing")
                    .DefineType (
                        "T",
                        TypeAttributes.Public
                        ||| TypeAttributes.Sealed
                        ||| TypeAttributes.ExplicitLayout,
                        typeof<ValueType>,
                        enum<PackingSize> packing,
                        4
                    )

            ty.DefineField("A", typeof<byte>, FieldAttributes.Public).SetOffset 0
            ty.CreateType () |> ignore<Type>
            use stream = new MemoryStream ()
            builder.Save stream
            let image = stream.ToArray ()

            use pe =
                new System.Reflection.PortableExecutable.PEReader (ImmutableArray.CreateRange image)

            let reader = pe.GetMetadataReader ()

            let row =
                reader.TypeDefinitions
                |> Seq.find (fun handle -> reader.GetString (reader.GetTypeDefinition handle).Name = "T")
                |> fun handle -> MetadataTokens.GetRowNumber (TypeDefinitionHandle.op_Implicit handle : EntityHandle)

            // `Flags` is the first column of a TypeDef row, and the layout bits are in its first byte.
            let flags =
                pe.PEHeaders.MetadataStartOffset
                + reader.GetTableMetadataOffset TableIndex.TypeDef
                + (row - 1) * reader.GetTableRowSize TableIndex.TypeDef

            image.[flags] <- (image.[flags] &&& ~~~(byte TypeAttributes.LayoutMask)) ||| byte kind
            image

        let mutable refused = 0

        for kind in
            [
                TypeAttributes.AutoLayout
                TypeAttributes.SequentialLayout
                TypeAttributes.ExplicitLayout
            ] do
            for packing in [ 0 ; 1 ; 2 ; 3 ; 4 ; 5 ; 6 ; 8 ; 16 ; 64 ; 127 ; 128 ; 129 ; 255 ; 256 ; 512 ] do
                let image = imageOf kind packing

                let onHost =
                    try
                        Some (RuntimeHelpers.SizeOf (Assembly.Load(image).GetType ("T", true)).TypeHandle)
                    with
                    | :? BadImageFormatException
                    | :? TypeLoadException -> None

                use assembly = readImage image

                let onPawPrint =
                    try
                        match onPawPrint assembly (Named.Struct ("T", [])) with
                        | Load.Loads size -> Some size
                        | other -> failwith $"%O{other}"
                    with e when e.Message.Contains $"declares a packing size of %d{packing}," ->
                        None

                (kind, packing, onPawPrint) |> shouldEqual (kind, packing, onHost)

                if onHost.IsNone then
                    refused <- refused + 1

        refused |> shouldBeGreaterThan 10
