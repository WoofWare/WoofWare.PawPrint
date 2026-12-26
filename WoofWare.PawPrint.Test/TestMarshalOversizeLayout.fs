namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.IO
open System.Reflection.Metadata
open System.Reflection.Metadata.Ecma335
open System.Reflection.PortableExecutable
open System.Runtime.InteropServices
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// CoreCLR throws `OutOfMemoryException` for a type whose native layout reaches
/// `MAX_SIZE_FOR_INTEROP` bytes (0x7ffffff0, mlinfo.h), or whose layout overflows 32 bits on the
/// way. It does so before asking whether the type's fields are legal, and for a type that holds
/// such a type as a field. PawPrint refuses to answer for each of those, and must agree with real
/// .NET right up to the limit.
///
/// Some shapes over the limit have an answer in real .NET which PawPrint refuses to give; see
/// `Expected.Answered`.
///
/// The oracle is real .NET, in-process, for the reason `TestMarshalEnumFieldLayout` gives: the
/// corpus is a library with no entry point and no static state. Nothing here creates an instance of
/// a corpus type, so none of these sizes is ever allocated.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestMarshalOversizeLayout =

    let private loggerFactory = snd (LoggerFactory.makeTest ())

    let private corelib : DumpedAssembly =
        Assembly.readFile loggerFactory HostImage.coreLibPath

    let private bct : BaseClassTypes<DumpedAssembly> = BaseClassTypes.ofCorelib corelib

    let private corpusNamespace : string = "PawPrint.MarshalOversize"

    /// `MAX_SIZE_FOR_INTEROP`.
    let private limit : int64 = 0x7ffffff0L

    /// The largest `SizeConst` a marshalling blob can hold: ECMA-335 II.23.2's compressed integers
    /// have 29 bits.
    let private maxSizeConst : int64 = 0x1fffffffL

    /// What the shape's native size says of it. The size meant here is the extent of its padded
    /// fields, computed without overflow, which is not always what real .NET computes.
    [<RequireQualifiedAccess>]
    type private Expected =
        /// Below the limit: PawPrint gives real .NET's answer, whether a size or a refusal to
        /// marshal.
        | Agree
        /// At or over the limit, and real .NET throws `OutOfMemoryException`.
        | OutOfMemory
        /// At or over the limit, but real .NET answers: CoreCLR multiplies one field's `SizeConst`,
        /// or an inline array's length, by the element size modulo 2^32, so that the size it
        /// reports is not the size of the type; and it does not apply the limit to a blittable
        /// type, whose size it takes from the managed layout. Nor does it pad an inline array's
        /// elements, whose product may then be below the limit where the padded extent is not.
        | Answered

    type private Shape =
        {
            Name : string
            /// The whole C# declaration.
            Declaration : string
            Expected : Expected
        }

    let private byValArray (element : string) (count : int64) (name : string) : string =
        if count < 1L || count > maxSizeConst then
            failwith $"%s{name}: SizeConst %d{count} cannot be encoded"

        $"[MarshalAs(UnmanagedType.ByValArray, SizeConst = %d{count})] public %s{element}[] %s{name};"

    let private byValTStr (count : int64) (name : string) : string =
        $"[MarshalAs(UnmanagedType.ByValTStr, SizeConst = %d{count})] public string %s{name};"

    let private illegal : string = "[MarshalAs(UnmanagedType.I1)] public int Illegal;"

    let private expectedOf (size : int64) : Expected =
        if size >= limit then
            Expected.OutOfMemory
        else
            Expected.Agree

    let private declare
        (layout : string)
        (kind : string)
        (name : string)
        (expected : Expected)
        (fields : string list)
        : Shape
        =
        let fields = String.concat " " fields

        {
            Name = name
            Declaration =
                $"[StructLayout(%s{layout}, CharSet = CharSet.Unicode)] public %s{kind} %s{name} {{ %s{fields} }}"
            Expected = expected
        }

    let private sequential : string -> Expected -> string list -> Shape =
        declare "LayoutKind.Sequential" "struct"

    let private packed : string -> Expected -> string list -> Shape =
        declare "LayoutKind.Sequential, Pack = 1" "struct"

    let private explicitly : string -> Expected -> string list -> Shape =
        declare "LayoutKind.Explicit" "struct"

    let private roundUpTo8 (value : int64) : int64 = (value + 7L) / 8L * 8L

    /// Fields, none itself reaching the limit, which take `total` bytes between them at one-byte
    /// alignment: `long` buffers, then a `byte` buffer of what is left.
    let private fieldsTaking (total : int64) : string list =
        let buffers = total / 0x40000000L
        let longs = (total - buffers * 0x40000000L) / 8L
        let bytes = total % 8L

        [
            for i in 0L .. buffers - 1L do
                byValArray "long" 0x8000000L $"Buffer%d{i}"
            if longs > 0L then
                byValArray "long" longs "Longs"
            if bytes > 0L then
                byValArray "byte" bytes "Bytes"
        ]

    /// Every total close to the limit, to 2^31 and to 2^32.
    let private totals : int64 list =
        [
            for centre in [ limit ; 0x80000000L ; 0x100000000L ] do
                for delta in -18L .. 18L do
                    centre + delta
        ]
        |> List.distinct

    let private sweptShapes : Shape list =
        [
            for total in totals do
                let expected = expectedOf total
                packed $"Packed%x{total}" expected (fieldsTaking total)
                // Rounding the end up to the alignment can itself reach the limit.
                sequential $"Aligned%x{total}" (expectedOf (roundUpTo8 total)) (fieldsTaking total)
                // CoreCLR applies the limit before it looks for an illegal field, which takes a byte.
                packed $"Illegal%x{total}" (expectedOf (total + 1L)) (fieldsTaking total @ [ illegal ])
                sequential $"Holder%x{total}" expected [ $"public Packed%x{total} F;" ]

                sequential
                    $"HolderAndByte%x{total}"
                    (expectedOf (total + 1L))
                    [ $"public Packed%x{total} F; public byte B;" ]

                declare "LayoutKind.Sequential, Pack = 1" "class" $"Base%x{total}" expected (fieldsTaking total)

                {
                    Name = $"Derived%x{total}"
                    Declaration =
                        $"[StructLayout(LayoutKind.Sequential, Pack = 1)] public class Derived%x{total} : Base%x{total} {{ public byte B; }}"
                    Expected = expectedOf (total + 1L)
                }

                // One buffer beyond the fixed offset reaches the total by itself.
                if (total - 16L) / 8L <= maxSizeConst && total % 8L = 0L then
                    explicitly
                        $"Explicit%x{total}"
                        expected
                        [
                            "[FieldOffset(0)] public byte B;"
                            $"""[FieldOffset(16)] %s{byValArray "long" ((total - 16L) / 8L) "Longs"}"""
                        ]

                // One field, whose element size times its `SizeConst` is the total.
                if total % 16L = 0L then
                    let count = total / 16L

                    let expected =
                        if total >= 0x100000000L then
                            Expected.Answered
                        else
                            expected

                    sequential $"Decimals%x{total}" expected [ byValArray "decimal" count "F" ]

                    sequential
                        $"IllegalDecimals%x{total}"
                        (if total >= 0x100000000L then
                             expected
                         else
                             expectedOf (total + 1L))
                        [ byValArray "decimal" count "F" ; illegal ]

                // A declared size, on a class CoreCLR converts and on one it copies. (PawPrint holds the
                // whole managed image of a struct with a declared size, unless it is placed by auto
                // layout, so would allocate it here.)
                if total <= int64 Int32.MaxValue then
                    let layout = $"LayoutKind.Sequential, Size = %d{total}"
                    declare layout "class" $"Sized%x{total}" expected [ "public bool B;" ]

                    declare
                        layout
                        "class"
                        $"SizedBlittable%x{total}"
                        (if total >= limit then Expected.Answered else Expected.Agree)
                        [ "public int I;" ]
        ]

    let private namedShapes : Shape list =
        [
            sequential
                "TwoStringsAndALong"
                Expected.OutOfMemory
                [ byValTStr 536870906L "A" ; byValTStr 536870906L "B" ; "public long C;" ]
            sequential
                "LargestStrings"
                Expected.Agree
                [ byValTStr maxSizeConst "A" ; byValTStr (maxSizeConst - 8L) "B" ]

            // The largest single `long` buffer is just short of 2^32 bytes, so that adding to it, or
            // rounding it, overflows.
            sequential "LargestLongs" Expected.OutOfMemory [ byValArray "long" maxSizeConst "F" ]
            sequential
                "LargestLongsAndLong"
                Expected.OutOfMemory
                [ byValArray "long" maxSizeConst "F" ; "public long B;" ]
            sequential
                "LargestLongsAndByte"
                Expected.OutOfMemory
                [ byValArray "long" maxSizeConst "F" ; "public byte B;" ]

            // A product that wraps to a small number.
            sequential "WrapsToSixteen" Expected.Answered [ byValArray "decimal" 0x10000001L "F" ]
            sequential "HoldsWrapsToSixteen" Expected.Answered [ "public WrapsToSixteen F; public byte B;" ]
            // A product that wraps to a number over the limit.
            sequential "WrapsOverTheLimit" Expected.OutOfMemory [ byValArray "decimal" maxSizeConst "F" ]

            // The held type's refusal is the holder's.
            sequential "Over" Expected.OutOfMemory [ byValArray "long" 0x10000000L "F" ]
            sequential "HoldsOver" Expected.OutOfMemory [ "public byte A; public Over F;" ]
            sequential "HoldsOverAndIllegal" Expected.OutOfMemory [ illegal ; "public Over F;" ]
            sequential "HoldsOverIllegally" Expected.Agree [ "[MarshalAs(UnmanagedType.I4)] public Over F;" ]
            sequential "OverAndIllegal" Expected.OutOfMemory [ byValArray "long" 0x10000000L "F" ; illegal ]
            sequential "HoldsOverAndIllegalBelow" Expected.OutOfMemory [ "public OverAndIllegal F;" ]

            // The elements of this array are a struct, which PawPrint does not size.
            sequential "ArrayOfOver" Expected.OutOfMemory [ byValArray "Over" 1L "F" ]
            sequential "ArrayOfOverAndIllegal" Expected.OutOfMemory [ byValArray "Over" 1L "F" ; illegal ]
            // A field whose type is a class with layout holds that class's whole native image, which
            // PawPrint does not size.
            sequential "HoldsClassOver" Expected.OutOfMemory [ "public Base7ffffff0 F;" ]
            sequential "HoldsClassOverAndIllegal" Expected.OutOfMemory [ "public Base7ffffff0 F;" ; illegal ]
            sequential
                "HoldsClassOverAsStructAndIllegal"
                Expected.OutOfMemory
                [ "[MarshalAs(UnmanagedType.Struct)] public Base7ffffff0 F;" ; illegal ]
            sequential
                "HoldsClassOverIllegally"
                Expected.Agree
                [ "[MarshalAs(UnmanagedType.LPStruct)] public Base7ffffff0 F;" ; illegal ]
            // A field PawPrint does not size, but which is no larger than a pointer.
            sequential "StringAndIllegal" Expected.Agree [ "public string S;" ; illegal ]
            // Real .NET places a struct holding a reference by auto layout, which disregards the size it
            // declares, so it is small in managed form.
            declare
                $"LayoutKind.Sequential, Size = %d{limit}"
                "struct"
                "SizedString"
                Expected.OutOfMemory
                [ "public string S;" ]
            sequential "HoldsSizedStringAndIllegal" Expected.OutOfMemory [ "public SizedString F;" ; illegal ]
            sequential
                "HoldsHolderOfSizedStringAndIllegal"
                Expected.OutOfMemory
                [ "public HoldsSizedStringAndIllegal F;" ; illegal ]
            declare
                "LayoutKind.Sequential, Size = 64"
                "struct"
                "SmallSizedString"
                Expected.Agree
                [ "public string S;" ; illegal ]
            sequential "HoldsSmallSizedStringAndIllegal" Expected.Agree [ "public SmallSizedString F;" ; illegal ]
            // Inline buffers of known size, below a field PawPrint does not size.
            sequential
                "StringAndBuffers"
                Expected.Agree
                [ "public string S;" ; byValTStr 1L "T" ; byValArray "int" 4L "I" ; illegal ]
            sequential "HoldsStringAndBuffersAndIllegal" Expected.Agree [ "public StringAndBuffers F;" ; illegal ]
            sequential
                "StringAndLargeBuffer"
                Expected.OutOfMemory
                [ "public string S;" ; byValArray "long" 0xffffffdL "L" ]
            sequential
                "HoldsStringAndLargeBufferAndIllegal"
                Expected.OutOfMemory
                [ "public StringAndLargeBuffer F;" ; illegal ]
            // A struct without fields, too large for PawPrint to decide what CoreCLR makes of it as a
            // field.
            declare "LayoutKind.Sequential, Size = 65536" "struct" "Fieldless" Expected.Agree []
            sequential "HoldsFieldlessAndIllegal" Expected.Agree [ "public Fieldless F;" ; illegal ]

            // It takes one byte beside an illegal field, not 65536.
            packed
                "HoldsFieldlessAndIllegalAndBuffer"
                Expected.Agree
                [ "public Fieldless F;" ; byValArray "long" 0xffffffdL "L" ; illegal ]
            packed
                "HoldsFieldlessAndIllegalAndLargerBuffer"
                Expected.OutOfMemory
                [
                    "public Fieldless F;"
                    byValArray "long" 0xffffffdL "L"
                    byValArray "byte" 6L "B"
                    illegal
                ]

            // The same, with the illegal field and the oversized one in different classes of a chain.
            for name, bytes, expected in [ "Below", 1L, Expected.Agree ; "Over", 6L, Expected.OutOfMemory ] do
                let large =
                    [
                        "public Fieldless F;"
                        byValArray "long" 0xffffffdL "L"
                        byValArray "byte" bytes "B"
                    ]

                let packedClass = declare "LayoutKind.Sequential, Pack = 1" "class"

                let derived (name : string) (parent : string) (fields : string list) : Shape =
                    let fields = String.concat " " fields

                    {
                        Name = name
                        Declaration =
                            $"[StructLayout(LayoutKind.Sequential, Pack = 1)] public class %s{name} : %s{parent} {{ %s{fields} }}"
                        Expected = expected
                    }

                packedClass $"IllegalBase%s{name}" Expected.Agree [ illegal ]
                derived $"LargeOverIllegalBase%s{name}" $"IllegalBase%s{name}" large
                packedClass $"LargeIllegalBase%s{name}" expected (large @ [ illegal ])
                derived $"EmptyOverLargeIllegalBase%s{name}" $"LargeIllegalBase%s{name}" []

            // Each is laid out exactly at the limit, or just below it, with a field PawPrint does not
            // size: by its declared size, and by fields that overlap.
            for size in [ limit - 1L ; limit ] do
                declare
                    $"LayoutKind.Sequential, Size = %d{size}"
                    "struct"
                    $"SizedStringAndIllegal%x{size}"
                    (expectedOf size)
                    [ "public string S;" ; illegal ]

            for count in [ 0xffffffbL ; 0xffffffcL ] do
                explicitly
                    $"Overlapping%x{count}"
                    (expectedOf (16L + 8L * count))
                    [
                        "[FieldOffset(0)] public string S;"
                        $"""[FieldOffset(8)] %s{byValArray "long" 0x8000000L "A"}"""
                        $"""[FieldOffset(16)] %s{byValArray "long" count "B"}"""
                        $"[FieldOffset(24)] %s{illegal}"
                    ]
            sequential "StringBelow" Expected.Agree [ "public StringAndIllegal S;" ; illegal ]

            // An inline array's size is its one field's times its length, modulo 2^32.
            {
                Name = "InlineUnder"
                Declaration =
                    $"""[InlineArray(7)] public struct InlineUnder {{ %s{byValArray "byte" 0x10000000L "F"} }}"""
                Expected = Expected.Agree
            }
            {
                Name = "InlineOver"
                Declaration =
                    $"""[InlineArray(8)] public struct InlineOver {{ %s{byValArray "byte" 0x10000000L "F"} }}"""
                Expected = Expected.OutOfMemory
            }
            // Two unpadded elements are 0x7fffffea bytes, and two padded to their alignment 0x7ffffff0.
            declare
                "LayoutKind.Sequential, Size = 0x3ffffff5"
                "struct"
                "Unpadded"
                Expected.Agree
                [ "public long L;" ; byValArray "byte" 1L "B" ]
            {
                Name = "InlineUnpadded"
                Declaration = "[InlineArray(2)] public struct InlineUnpadded { public Unpadded F; }"
                Expected = Expected.Answered
            }
            {
                Name = "InlineOverWraps"
                Declaration =
                    $"""[InlineArray(2)] public struct InlineOverWraps {{ %s{byValArray "long" 0x10000001L "F"} }}"""
                Expected = Expected.Answered
            }
            {
                Name = "InlineWraps"
                Declaration =
                    $"""[InlineArray(17)] public struct InlineWraps {{ %s{byValArray "byte" 0x10000000L "F"} }}"""
                Expected = Expected.Answered
            }
        ]

    /// Stands in the C# for an offset that C# does not accept.
    let private placeholderOffset : int = 0x5a5b5c5d

    /// Sequential, with a FieldLayout row of 0x80000000 for `S`, which sequential layout ignores. C#
    /// cannot say that, so this declares an explicit struct for `makeSequential` to patch.
    let private sequentialWithOffset : Shape =
        explicitly
            "SequentialWithOffset"
            Expected.Agree
            [
                $"[FieldOffset(%d{placeholderOffset})] public string S;"
                $"[FieldOffset(0)] %s{illegal}"
            ]

    let private shapes : Shape list = sequentialWithOffset :: sweptShapes @ namedShapes

    /// `image`, in which `sequentialWithOffset` is what its documentation says.
    let private makeSequential (image : byte array) : byte array =
        let image = Array.copy image

        let placeholder = ReadOnlySpan (BitConverter.GetBytes placeholderOffset)
        let at = MemoryExtensions.IndexOf (ReadOnlySpan image, placeholder)
        at |> shouldBeGreaterThan 0
        MemoryExtensions.LastIndexOf (ReadOnlySpan image, placeholder) |> shouldEqual at
        BitConverter.GetBytes(0x80000000u).CopyTo (image, at)

        use stream = new MemoryStream (image)
        use pe = new PEReader (stream)
        let reader = pe.GetMetadataReader ()

        let handle =
            reader.TypeDefinitions
            |> Seq.filter (fun handle ->
                reader.GetString (reader.GetTypeDefinition(handle).Name) = sequentialWithOffset.Name
            )
            |> Seq.exactlyOne

        // `Flags` is the first column of a TypeDef row, in four bytes.
        let flagsAt =
            pe.PEHeaders.MetadataStartOffset
            + reader.GetTableMetadataOffset TableIndex.TypeDef
            + (MetadataTokens.GetRowNumber (TypeDefinitionHandle.op_Implicit handle : EntityHandle)
               - 1)
              * reader.GetTableRowSize TableIndex.TypeDef

        let flags =
            enum<System.Reflection.TypeAttributes> (BitConverter.ToInt32 (image, flagsAt))

        flags &&& System.Reflection.TypeAttributes.LayoutMask
        |> shouldEqual System.Reflection.TypeAttributes.ExplicitLayout

        let flags =
            (flags &&& ~~~System.Reflection.TypeAttributes.LayoutMask)
            ||| System.Reflection.TypeAttributes.SequentialLayout

        BitConverter.GetBytes(int flags).CopyTo (image, flagsAt)
        image

    let private corpusBytes : byte array =
        let body = shapes |> List.map _.Declaration |> String.concat "\n"

        Roslyn.compileAssembly
            corpusNamespace
            Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary
            []
            [
                $"using System.Runtime.CompilerServices;\nusing System.Runtime.InteropServices;\nnamespace %s{corpusNamespace};\n%s{body}\n"
            ]
        |> makeSequential

    let private hostAssembly : System.Reflection.Assembly =
        System.Reflection.Assembly.Load corpusBytes

    let private corpusAssembly : DumpedAssembly =
        use stream = new MemoryStream (corpusBytes)
        AssemblyApi.read loggerFactory (Some $"%s{corpusNamespace}.dll") stream

    let private corpusTypes : Map<string, WoofWare.PawPrint.TypeInfo<_, _>> =
        corpusAssembly.TypeDefs
        |> Seq.map (fun kvp -> kvp.Value.Name, kvp.Value)
        |> Map.ofSeq

    let private baseState : IlMachineState =
        let dirs =
            ImmutableArray.CreateRange [ Path.GetDirectoryName HostImage.coreLibPath ]

        let state =
            IlMachineState.initial loggerFactory dirs HostImage.nativeRuntime corelib

        { state with
            TypeSystem =
                { state.TypeSystem with
                    ConcreteTypes = Corelib.concretizeAll state.TypeSystem._LoadedAssemblies bct AllConcreteTypes.Empty
                }
        }
            .WithLoadedAssembly
            corpusAssembly

    /// A type's size, and the offset of each field it declares.
    [<RequireQualifiedAccess>]
    type private Answer =
        | Layout of size : int * offsets : (string * int) list
        | CannotMarshal
        | OutOfMemory

    let private hostType (shape : Shape) : Type =
        hostAssembly.GetType ($"%s{corpusNamespace}.%s{shape.Name}", true)

    let private hostAnswer (shape : Shape) : Answer =
        let t = hostType shape

        // The three ways of asking must agree, so that one `Answer` describes them all.
        let ask (question : unit -> int) : Result<int, Answer> =
            try
                Ok (question ())
            with
            | :? OutOfMemoryException -> Error Answer.OutOfMemory
            | :? ArgumentException -> Error Answer.CannotMarshal

        let offsets =
            t.GetFields ()
            |> Array.filter (fun field -> field.DeclaringType = t)
            |> Array.map (fun field -> field.Name, ask (fun () -> int (Marshal.OffsetOf (t, field.Name))))
            |> Array.toList

        match ask (fun () -> Marshal.SizeOf t) with
        | Ok size ->
            let offsets =
                offsets
                |> List.map (fun (name, offset) ->
                    match offset with
                    | Ok offset -> name, offset
                    | Error err -> failwith $"%s{shape.Name}: real .NET sized the type, but gave %A{err} for %s{name}"
                )

            Answer.Layout (size, offsets)
        | Error err ->
            offsets
            |> List.iter (fun (name, offset) ->
                if offset <> Error err then
                    failwith $"%s{shape.Name}: real .NET gave %A{err} for the size, but %A{offset} for %s{name}"
            )

            err

    let private pawPrintAnswer (shape : Shape) : Result<int * (string * int) list, MarshalSizeError> =
        let typeInfo = corpusTypes.[shape.Name]
        let isValueType = (hostType shape).IsValueType

        let kind =
            if isValueType then
                System.Reflection.Metadata.SignatureTypeKind.ValueType
            else
                System.Reflection.Metadata.SignatureTypeKind.Class

        let state, handle =
            IlMachineTypeResolution.concretizeType
                loggerFactory
                bct
                baseState
                typeInfo.AssemblyFullName
                ImmutableArray.Empty
                ImmutableArray.Empty
                (TypeDefn.FromDefinition (typeInfo.Identity, kind))

        let layout =
            if isValueType then
                match IlMachineState.cliTypeZeroOfHandle state bct handle with
                | CliType.ValueType vt, state ->
                    CliValueType.TryComputeMarshalLayout
                        state.TypeSystem.ConcreteTypes
                        state.TypeSystem._LoadedAssemblies
                        bct
                        vt
                | other, _ -> failwith $"%s{shape.Name} should be a value type, but its zero is %O{other}"
            else
                let _, layout = NativeMarshal.classMarshalLayout loggerFactory bct state handle

                layout
                |> Result.bind (fun layout -> layout.Size |> Result.map (fun size -> size, layout.Placements))

        layout
        |> Result.map (fun (size, placements) ->
            let offsets =
                typeInfo.Fields
                |> List.map (fun field ->
                    field.Name,
                    CliType.MarshalFieldOffset handle (ComparableFieldDefinitionHandle.Make field.Handle) placements
                )

            size.Size, offsets
        )

    /// The outermost `Error` is the message of an exception out of PawPrint, which is never right:
    /// catching it lets one run report every shape.
    let private answers : (Shape * Answer * Result<Result<int * (string * int) list, MarshalSizeError>, string>) list =
        shapes
        |> List.map (fun shape ->
            let pawPrint =
                try
                    Ok (pawPrintAnswer shape)
                with e ->
                    Error $"%s{e.GetType().Name}: %s{e.Message}"

            shape, hostAnswer shape, pawPrint
        )

    [<Test>]
    let ``PawPrint agrees with real .NET below the interop size limit, and refuses at and above it`` () : unit =
        let wrong =
            answers
            |> List.choose (fun (shape, host, pawPrint) ->
                let ok =
                    match shape.Expected, host, pawPrint with
                    | Expected.Agree, Answer.Layout (size, offsets), Ok (Ok actual) -> actual = (size, offsets)
                    | Expected.Agree, Answer.CannotMarshal, Ok (Error (MarshalSizeError.NotMarshalable _)) -> true
                    | Expected.OutOfMemory, Answer.OutOfMemory, Ok (Error (MarshalSizeError.NotImplemented _)) -> true
                    | Expected.Answered,
                      (Answer.Layout _ | Answer.CannotMarshal),
                      Ok (Error (MarshalSizeError.NotImplemented _)) -> true
                    | _, _, _ -> false

                if ok then
                    None
                else
                    Some
                        $"%s{shape.Declaration}\n    expected %A{shape.Expected}; real .NET: %A{host}; PawPrint: %A{pawPrint}"
            )

        match wrong with
        | [] -> ()
        | _ ->
            let described = wrong |> List.truncate 20 |> String.concat "\n"
            failwith $"%d{wrong.Length} of %d{shapes.Length} shapes are wrong, of which the first are:\n%s{described}"

    [<Test>]
    let ``Real .NET reports a size below that of the field where a field's size wraps`` () : unit =
        // Why PawPrint refuses rather than report real .NET's number: 0x10000001 decimals take
        // 0x100000010 bytes, and real .NET says 16.
        answers
        |> List.pick (fun (shape, host, _) -> if shape.Name = "WrapsToSixteen" then Some host else None)
        |> shouldEqual (Answer.Layout (16, [ "F", 0 ]))

    [<Test>]
    let ``The refusal says what CoreCLR does`` () : unit =
        for name in
            [
                "TwoStringsAndALong"
                "Over"
                "HoldsOver"
                "OverAndIllegal"
                "InlineOver"
                "Derived7fffffef"
            ] do
            match answers |> List.find (fun (shape, _, _) -> shape.Name = name) with
            | _, _, Ok (Error (MarshalSizeError.NotImplemented reason)) ->
                reason |> shouldContainText "OutOfMemoryException"
            | _, _, other -> failwith $"%s{name}: expected a refusal, got %A{other}"
