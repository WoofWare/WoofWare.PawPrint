namespace WoofWare.PawPrint.Test

open System
open System.Runtime.InteropServices
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// Values put together from bytes of which some have only names, and explicit-layout fields read
/// through one another's bytes.
///
/// The oracle is storage as real .NET has it, an array of bytes, together with a statement of which
/// eight bytes PawPrint can read as which kind of value (`isReadable`). Every other read must be
/// refused, and no read that succeeds may lose, move or invent a byte.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestNamedByteReassembly =

    // Factory intentionally undisposed: corelib.Logger outlives this scope.
    let private corelib : DumpedAssembly =
        let _, loggerFactory = LoggerFactory.makeTest ()
        Assembly.readFile loggerFactory HostImage.coreLibPath

    let private bct : BaseClassTypes<DumpedAssembly> = BaseClassTypes.ofCorelib corelib

    let private allCt : AllConcreteTypes =
        Corelib.concretizeAll
            (LoadedAssemblies.ofAssemblies (NativeRuntimeMachine.ofCoreLib corelib) [ corelib ])
            bct
            AllConcreteTypes.Empty

    let private handleOf (ty : TypeInfo<GenericParamFromMetadata, TypeDefn>) : ConcreteTypeHandle =
        AllConcreteTypes.getRequiredNonGenericHandle allCt ty

    let private outerType : ConcreteTypeHandle = handleOf bct.ValueType
    let private innerType : ConcreteTypeHandle = handleOf bct.Enum
    let private int32Handle : ConcreteTypeHandle = handleOf bct.Int32

    /// What a field holds, by the CLI shape of its cell.
    [<RequireQualifiedAccess>]
    type private Leaf =
        | Byte
        | Int32
        | Double
        | Int64
        | NativeInt
        | Pointer
        | Reference

    let private leaves : Leaf list =
        [
            Leaf.Byte
            Leaf.Int32
            Leaf.Double
            Leaf.Int64
            Leaf.NativeInt
            Leaf.Pointer
            Leaf.Reference
        ]

    let private leafSize (leaf : Leaf) : int =
        match leaf with
        | Leaf.Byte -> 1
        | Leaf.Int32 -> 4
        | Leaf.Double
        | Leaf.Int64
        | Leaf.NativeInt
        | Leaf.Pointer
        | Leaf.Reference -> 8

    let private leafZero (leaf : Leaf) : CliType =
        match leaf with
        | Leaf.Byte -> CliType.Numeric (CliNumericType.UInt8 (UInt8Source.Verbatim 0uy))
        | Leaf.Int32 -> CliType.Numeric (CliNumericType.Int32 0)
        | Leaf.Double -> CliType.Numeric (CliNumericType.Float64 0.0)
        | Leaf.Int64 -> CliType.Numeric (CliNumericType.Int64 (Int64Source.Verbatim 0L))
        | Leaf.NativeInt -> CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim 0L))
        | Leaf.Pointer -> CliType.RuntimePointer (CliRuntimePointer.Managed ManagedPointerSource.Null)
        | Leaf.Reference -> CliType.ObjectRef None

    let private leafType (leaf : Leaf) : ConcreteTypeHandle =
        match leaf with
        | Leaf.Byte -> handleOf bct.Byte
        | Leaf.Int32 -> int32Handle
        | Leaf.Double -> handleOf bct.Double
        | Leaf.Int64 -> handleOf bct.Int64
        | Leaf.NativeInt -> handleOf bct.IntPtr
        | Leaf.Pointer -> ConcreteTypeHandle.Pointer int32Handle
        | Leaf.Reference -> handleOf bct.Object

    let private isKindOf (leaf : Leaf) (value : CliType) : bool =
        match leaf, value with
        | Leaf.Byte, CliType.Numeric (CliNumericType.UInt8 _)
        | Leaf.Int32, CliType.Numeric (CliNumericType.Int32 _)
        | Leaf.Double, CliType.Numeric (CliNumericType.Float64 _)
        | Leaf.Int64, CliType.Numeric (CliNumericType.Int64 _)
        | Leaf.NativeInt, CliType.Numeric (CliNumericType.NativeInt _)
        | Leaf.Pointer, CliType.RuntimePointer _
        | Leaf.Reference, CliType.ObjectRef _ -> true
        | _ -> false

    let private onTheStack (offset : int) : NativeIntSource =
        NativeIntSource.ManagedPointer
            {
                Root = ByrefRoot.StackMemoryByte (ThreadId 0, FrameId 0, StackMemoryBlockId 0, offset)
                Projections = []
            }

    /// Native ints with no numeric value, and whether a pointer can hold each.
    let private identities : (NativeIntSource * bool) list =
        [
            onTheStack 4, true
            onTheStack 8, true
            NativeIntSource.FieldHandlePtr 1234L, true
            NativeIntSource.TypeHandlePtr (RuntimeTypeHandleTarget.Closed int32Handle), true
            NativeIntSource.AssemblyHandle "Some.Assembly", false
        ]

    /// Whether PawPrint can read exactly these bytes as a `leaf`.
    let private isReadable (leaf : Leaf) (bytes : UInt8Source[]) : bool =
        let whole (byteOf : int -> UInt8Source) : bool = bytes = Array.init 8 byteOf

        let wholeIdentity (needsPointer : bool) : bool =
            identities
            |> List.exists (fun (source, isPointer) ->
                (isPointer || not needsPointer)
                && whole (fun i -> UInt8Source.NativeIntByte (source, i))
            )

        let allNumbers =
            bytes
            |> Array.forall (fun b ->
                match b with
                | UInt8Source.Verbatim _ -> true
                | UInt8Source.NativeIntByte _
                | UInt8Source.ReferenceByte _ -> false
            )

        match leaf with
        | Leaf.Byte -> true
        | Leaf.Int32
        | Leaf.Double -> allNumbers
        | Leaf.Int64
        | Leaf.NativeInt -> allNumbers || wholeIdentity false
        | Leaf.Pointer -> allNumbers || wholeIdentity true
        | Leaf.Reference ->
            whole (fun _ -> UInt8Source.Verbatim 0uy)
            || (
                match bytes.[0] with
                | UInt8Source.ReferenceByte (target, _) -> whole (fun i -> UInt8Source.ReferenceByte (target, i))
                | _ -> false
            )

    /// Eight bytes: usually the image of one value, and sometimes one spoilt in a single place.
    let private wordGen : Gen<UInt8Source[]> =
        let identity =
            Gen.elements identities
            |> Gen.map (fun (source, _) -> Array.init 8 (fun i -> UInt8Source.NativeIntByte (source, i)))

        let reference =
            Gen.elements [ 7 ; 8 ]
            |> Gen.map (fun a -> Array.init 8 (fun i -> UInt8Source.ReferenceByte (ManagedHeapAddress a, i)))

        let numbers =
            Gen.arrayOfLength 8 (ArbMap.defaults |> ArbMap.generate<byte> |> Gen.map UInt8Source.Verbatim)

        let whole =
            Gen.frequency
                [
                    4, identity
                    3, reference
                    2, numbers
                    1, Gen.constant (Array.create 8 (UInt8Source.Verbatim 0uy))
                ]

        let spoilt =
            gen {
                let! word = whole
                let! other = whole
                let! at = Gen.choose (0, 7)
                let! from = Gen.choose (0, 7)
                return word |> Array.mapi (fun i b -> if i = at then other.[from] else b)
            }

        Gen.frequency [ 5, whole ; 1, spoilt ]

    let private bytesGen (size : int) : Gen<UInt8Source[]> =
        gen {
            let! words = Gen.listOfLength (size / 8 + 2) wordGen
            let! shift = Gen.frequency [ 6, Gen.constant 0 ; 1, Gen.choose (1, 7) ]
            return Array.sub (Array.concat words) shift size
        }

    let private field (name : string) (offset : int) (contents : CliType) (fieldType : ConcreteTypeHandle) : CliField =
        {
            Id = FieldId.named name
            Name = name
            Contents = contents
            Offset = Some (uint32<int> offset)
            Type = fieldType
            MarshallingDescriptor = None
        }

    let private explicitStruct (declared : ConcreteTypeHandle) (size : int) (fields : CliField list) : CliValueType =
        SynthesisedLayoutKind.ofFields
            bct
            allCt
            declared
            (Layout.Custom (size = size, packingSize = 0))
            CharSet.Ansi
            fields

    [<RequireQualifiedAccess>]
    type private Shape =
        | Leaf of Leaf
        /// Sixteen bytes, with a leaf at each offset given. The leaves may overlap, and whatever they
        /// leave uncovered is padding.
        | Struct of leaves : (int * Leaf) list
        /// A `Struct`, eight bytes into a struct of twenty-four, whose first eight are padding.
        | Nested of leaves : (int * Leaf) list

    let private structOf (declared : ConcreteTypeHandle) (leaves : (int * Leaf) list) : CliValueType =
        leaves
        |> List.mapi (fun i (offset, leaf) -> field $"F%d{i}" offset (leafZero leaf) (leafType leaf))
        |> explicitStruct declared 16

    let private templateOf (shape : Shape) : CliType =
        match shape with
        | Shape.Leaf leaf -> leafZero leaf
        | Shape.Struct leaves -> structOf outerType leaves |> CliType.ValueType
        | Shape.Nested leaves ->
            [ field "Inner" 8 (structOf innerType leaves |> CliType.ValueType) innerType ]
            |> explicitStruct outerType 24
            |> CliType.ValueType

    /// Each leaf of `shape`, with where it starts.
    let private leavesOf (shape : Shape) : (int * Leaf) list =
        match shape with
        | Shape.Leaf leaf -> [ 0, leaf ]
        | Shape.Struct leaves -> leaves
        | Shape.Nested leaves -> leaves |> List.map (fun (offset, leaf) -> offset + 8, leaf)

    let private placedLeafGen : Gen<int * Leaf> =
        gen {
            let! leaf = Gen.elements leaves
            let step = min 4 (leafSize leaf)
            let! offset = Gen.choose (0, (16 - leafSize leaf) / step)

            let offset =
                match leaf with
                // The GC needs a reference to be aligned.
                | Leaf.Reference -> offset * step / 8 * 8
                | _ -> offset * step

            return offset, leaf
        }

    let private placedLeavesGen : Gen<(int * Leaf) list> =
        gen {
            let! count = Gen.choose (1, 3)
            return! Gen.listOfLength count placedLeafGen
        }

    let private shapeGen : Gen<Shape> =
        Gen.frequency
            [
                3, Gen.elements leaves |> Gen.map Shape.Leaf
                3, placedLeavesGen |> Gen.map Shape.Struct
                2, placedLeavesGen |> Gen.map Shape.Nested
            ]

    let private imageOf (value : CliType) : UInt8Source[] =
        match CliType.TryNamedBytesAt 0 (CliType.sizeOf value) value with
        | Ok bytes -> bytes
        | Error obstruction -> failwith $"%O{value} has no named bytes: %s{obstruction.Description}"

    let private messageOf (f : unit -> 'a) : string =
        let ex = Assert.Throws<exn> (fun () -> f () |> ignore)
        ex.Message

    let private config : Config = Config.QuickThrowOnFailure.WithMaxTest 3000

    let private readShapeGen : Gen<Shape * UInt8Source[]> =
        gen {
            let! shape = shapeGen
            let! bytes = bytesGen (CliType.sizeOf (templateOf shape))
            return shape, bytes
        }

    [<Test>]
    let ``bytes are read as a value exactly when they spell one, and it has exactly those bytes`` () : unit =
        let property (cover : bool * bool -> unit) (shape : Shape, bytes : UInt8Source[]) : unit =
            let readable =
                leavesOf shape
                |> List.forall (fun (offset, leaf) -> isReadable leaf (Array.sub bytes offset (leafSize leaf)))

            cover (readable, (UInt8Source.tryValues bytes).IsSome)

            match CliType.TryOfSymbolicBytesLike (templateOf shape) bytes with
            | Ok value ->
                readable |> shouldEqual true
                imageOf value |> shouldEqual bytes

                match shape with
                | Shape.Leaf leaf -> isKindOf leaf value |> shouldEqual true
                | Shape.Struct _
                | Shape.Nested _ -> ()
            | Error refusal ->
                if readable then
                    failwith $"refused bytes that can be read: %s{refusal}"

        let coverage = CoverageSample.check config (Arb.fromGen readShapeGen) property

        // Read from names, read from numbers, and refused for a name.
        for kind in [ true, false ; true, true ; false, false ] do
            coverage.Count kind |> shouldBeGreaterThan 100

    /// A name in padding is a byte of the value like any other: it is never given out as a number,
    /// and it can be moved and cleared.
    [<Test>]
    let ``padding holds the names it is given`` () : unit =
        let property (cover : bool -> unit) (shape : Shape, bytes : UInt8Source[]) : unit =
            match CliType.TryOfSymbolicBytesLike (templateOf shape) bytes with
            | Error _ -> ()
            | Ok value ->

            for at = 0 to bytes.Length - 1 do
                match CliType.TryPaddingRunAt at value with
                | None -> ()
                | Some (start, length) ->
                    let run = Array.sub bytes start length
                    let hasName = (UInt8Source.tryValues run).IsNone
                    cover hasName

                    CliType.PaddingBytesAt start length value |> shouldEqual run

                    if hasName then
                        CliType.TryBytesAt start length value |> Result.isError |> shouldEqual true
                        messageOf (fun () -> CliType.ToBytes value) |> ignore<string>
                        (CliType.ByteAddressability value).IsByteAddressable |> shouldEqual false

                    let cleared =
                        Array.append bytes.[.. start - 1] (Array.create length (UInt8Source.Verbatim 0uy))

                    let cleared = Array.append cleared bytes.[start + length ..]

                    let zeroed =
                        CliType.WithZeroedRangeIfChanged start length value |> Option.defaultValue value

                    imageOf zeroed |> shouldEqual cleared

                    CliType.WithPaddingBytesAtIfChanged start run zeroed
                    |> Option.defaultValue zeroed
                    |> imageOf
                    |> shouldEqual bytes

        let coverage = CoverageSample.check config (Arb.fromGen readShapeGen) property
        coverage.Count true |> shouldBeGreaterThan 100

    /// A store to an explicit-layout field replaces the bytes under it, and a load of any field is
    /// of the bytes then under that one.
    [<Test>]
    let ``overlapping fields read as storage of bytes says`` () : unit =
        let gen =
            gen {
                let! count = Gen.choose (2, 5)
                let! fields = Gen.listOfLength count placedLeafGen
                let! storeCount = Gen.choose (1, 5)

                let! stores =
                    gen {
                        let! index = Gen.choose (0, count - 1)
                        let! bytes = bytesGen (leafSize (snd fields.[index]))
                        return index, bytes
                    }
                    |> Gen.listOfLength storeCount

                return fields, stores
            }

        let property
            (cover : bool * bool -> unit)
            (fields : (int * Leaf) list, stores : (int * UInt8Source[]) list)
            : unit
            =
            let storage = Array.create 16 (UInt8Source.Verbatim 0uy)

            let value =
                (structOf outerType fields, stores)
                ||> List.fold (fun value (index, bytes) ->
                    let offset, leaf = fields.[index]

                    if isReadable leaf bytes then
                        let stored =
                            match CliType.TryOfSymbolicBytesLike (leafZero leaf) bytes with
                            | Ok stored -> stored
                            | Error refusal -> failwith refusal

                        Array.blit bytes 0 storage offset bytes.Length
                        CliValueType.WithFieldSetById (FieldId.named $"F%d{index}") stored value
                    else
                        value
                )

            imageOf (CliType.ValueType value) |> shouldEqual storage

            for index, (offset, leaf) in List.indexed fields do
                let expected = Array.sub storage offset (leafSize leaf)
                let readable = isReadable leaf expected
                cover (readable, (UInt8Source.tryValues expected).IsSome)

                let read () : CliType =
                    CliValueType.DereferenceFieldById (FieldId.named $"F%d{index}") value

                if readable then
                    let actual = read ()
                    imageOf actual |> shouldEqual expected
                    isKindOf leaf actual |> shouldEqual true
                else
                    messageOf read |> shouldContainText "which other fields overlap"

        let coverage = CoverageSample.check config (Arb.fromGen gen) property

        for kind in [ true, false ; true, true ; false, false ] do
            coverage.Count kind |> shouldBeGreaterThan 100

    let private nativeInt (source : NativeIntSource) : CliType =
        CliType.Numeric (CliNumericType.NativeInt source)

    /// A synthesised hash has no bytes at all, so a field overlapping it can be read only by being
    /// the same thing in the same place.
    [<Test>]
    let ``a value with no bytes is read through another field of its own type and place`` () : unit =
        let hash = nativeInt (NativeIntSource.OpaqueHashBits 99L)
        let zero = leafZero Leaf.NativeInt

        let value =
            explicitStruct
                outerType
                8
                [
                    field "A" 0 zero (leafType Leaf.NativeInt)
                    field "B" 0 zero (leafType Leaf.NativeInt)
                    field "Number" 0 (leafZero Leaf.Int64) (leafType Leaf.Int64)
                ]
            |> CliValueType.WithFieldSetById (FieldId.named "A") hash

        CliValueType.DereferenceFieldById (FieldId.named "B") value |> shouldEqual hash

        messageOf (fun () -> CliValueType.DereferenceFieldById (FieldId.named "Number") value)
        |> shouldContainText "which other fields overlap"

    /// A store through a pointer can leave a field's cell holding a number of another type, whose
    /// value is not the one the bytes have as the field's. The field reads as what it was declared
    /// to be, whichever field the store was to.
    [<Test>]
    let ``an overlapping field is read as its declared type, whatever its cell was left holding`` () : unit =
        let names = [ "A" ; "B" ]

        let gen =
            gen {
                let! stores =
                    Gen.nonEmptyListOf (
                        gen {
                            let! name = Gen.elements names
                            let! signed = Gen.elements [ true ; false ]
                            let! byte = ArbMap.defaults |> ArbMap.generate<byte>
                            return name, signed, byte
                        }
                    )

                let! withPointer = Gen.elements [ true ; false ]
                let! pointee = Gen.elements [ ValueNone ; ValueSome (onTheStack 4) ]
                return stores, withPointer, pointee
            }

        let property
            (stores : (string * bool * byte) list, withPointer : bool, pointee : NativeIntSource voption)
            : unit
            =
            let fresh =
                explicitStruct
                    outerType
                    8
                    [
                        for name in names do
                            field name 0 (leafZero Leaf.Byte) (leafType Leaf.Byte)
                        if withPointer then
                            field "P" 0 (leafZero Leaf.Pointer) (leafType Leaf.Pointer)
                    ]

            let value =
                (fresh, stores)
                ||> List.fold (fun value (name, signed, byte) ->
                    let stored =
                        if signed then
                            CliNumericType.Int8 (Microsoft.FSharp.Core.Operators.sbyte<byte> byte)
                        else
                            CliNumericType.UInt8 (UInt8Source.Verbatim byte)

                    CliValueType.WithFieldSetById (FieldId.named name) (CliType.Numeric stored) value
                )

            let _, _, last = List.last stores
            let expected = CliType.Numeric (CliNumericType.UInt8 (UInt8Source.Verbatim last))

            for name in names do
                CliValueType.DereferenceFieldById (FieldId.named name) value
                |> shouldEqual expected

            // The same stores, `A` being a field of a struct which `B` overlaps.
            let pointer =
                match pointee with
                | ValueNone -> leafZero Leaf.NativeInt
                | ValueSome source -> CliType.Numeric (CliNumericType.NativeInt source)

            let inner =
                explicitStruct
                    innerType
                    16
                    [
                        field "Pointer" 0 (leafZero Leaf.NativeInt) (leafType Leaf.NativeInt)
                        field "A" 8 (leafZero Leaf.Byte) (leafType Leaf.Byte)
                    ]
                |> CliValueType.WithFieldSetById (FieldId.named "Pointer") pointer

            let whole = FieldId.named "Whole"

            let nested =
                (explicitStruct
                    outerType
                    16
                    [
                        field "Whole" 0 (CliType.ValueType inner) innerType
                        field "B" 8 (leafZero Leaf.Byte) (leafType Leaf.Byte)
                    ],
                 stores)
                ||> List.fold (fun value (name, signed, byte) ->
                    let stored =
                        if signed then
                            CliNumericType.Int8 (Microsoft.FSharp.Core.Operators.sbyte<byte> byte)
                        else
                            CliNumericType.UInt8 (UInt8Source.Verbatim byte)

                    if name = "B" then
                        CliValueType.WithFieldSetById (FieldId.named "B") (CliType.Numeric stored) value
                    else
                        match CliValueType.DereferenceFieldById whole value with
                        | CliType.ValueType current ->
                            let updated =
                                CliValueType.WithFieldSetById (FieldId.named "A") (CliType.Numeric stored) current

                            CliValueType.WithFieldSetById whole (CliType.ValueType updated) value
                        | other -> failwith $"expected a struct, got %O{other}"
                )

            CliValueType.DereferenceFieldById (FieldId.named "B") nested
            |> shouldEqual expected

            match CliValueType.DereferenceFieldById whole nested with
            | CliType.ValueType inner ->
                CliValueType.DereferenceFieldById (FieldId.named "A") inner
                |> shouldEqual expected

                CliValueType.DereferenceFieldById (FieldId.named "Pointer") inner
                |> shouldEqual pointer
            | other -> failwith $"expected a struct, got %O{other}"

        Check.One (config, Prop.forAll (Arb.fromGen gen) property)

    /// Work which doubled at each level of nesting would not finish at this depth.
    [<Test>]
    let ``deeply nested overlapping structs are laid out, read and compared in reasonable time`` () : unit =
        let rec nest (depth : int) (contents : CliType) : CliType =
            if depth = 0 then
                contents
            else
                [ field "Inner" 0 contents innerType ]
                |> explicitStruct innerType 4
                |> CliType.ValueType
                |> nest (depth - 1)

        let deep (value : int) : CliType =
            CliType.Numeric (CliNumericType.Int32 value) |> nest 60

        let value =
            explicitStruct outerType 4 [ field "A" 0 (deep 0) innerType ; field "B" 0 (deep 0) innerType ]
            |> CliValueType.WithFieldSetById (FieldId.named "A") (deep 5)

        CliValueType.DereferenceFieldById (FieldId.named "B") value
        |> CliType.ToBytes
        |> shouldEqual [| 5uy ; 0uy ; 0uy ; 0uy |]

        (deep 5 = deep 5) |> shouldEqual true

    /// A struct whose padding holds a name is still a struct. `UInt8SourceNotByteAddressable` is a
    /// cell that is a single byte, which a store may replace whole.
    [<Test>]
    let ``a name in padding does not make a struct a byte`` () : unit =
        let bytes =
            Array.init
                16
                (fun i ->
                    if i < 8 then
                        UInt8Source.Verbatim 0uy
                    else
                        UInt8Source.ReferenceByte (ManagedHeapAddress 7, i - 8)
                )

        match CliType.TryOfSymbolicBytesLike (templateOf (Shape.Struct [ 0, Leaf.Int32 ])) bytes with
        | Error refusal -> failwith refusal
        | Ok value ->
            match CliType.ByteAddressability value with
            | CliByteAddressability.SymbolicallyAddressable (CliByteAddressabilityRejection.UInt8SourceNotByteAddressable _) ->
                failwith "the struct was classified as a single named byte"
            | CliByteAddressability.SymbolicallyAddressable _ -> ()
            | other -> failwith $"expected a struct whose bytes can be named, got %O{other}"

    [<Test>]
    let ``bytes of the wrong length are no value type`` () : unit =
        for length in [ 0 ; 8 ; 15 ; 17 ] do
            let bytes = Array.create length (UInt8Source.Verbatim 0uy)

            messageOf (fun () -> CliValueType.TryOfSymbolicBytesLike (structOf outerType [ 0, Leaf.Int32 ]) bytes)
            |> shouldContainText "byte count mismatch"

    /// PawPrint's byrefs say what type they are viewed as, and the names of a pointer's bytes do not
    /// say what type another field views it as.
    [<Test>]
    let ``a byref read through bytes is viewed as its own field's type`` () : unit =
        let pointer =
            match onTheStack 4 with
            | NativeIntSource.ManagedPointer byref -> ManagedPointerSource.Byref byref
            | other -> failwith $"expected a managed pointer, got %O{other}"

        let zero = leafZero Leaf.Pointer
        let byteHandle = handleOf bct.Byte

        let value =
            explicitStruct
                outerType
                8
                [
                    field "Int" 0 zero (ConcreteTypeHandle.Byref int32Handle)
                    field "Byte" 0 zero (ConcreteTypeHandle.Byref byteHandle)
                    field "Pointer" 0 zero (ConcreteTypeHandle.Pointer int32Handle)
                ]

        CliValueType.DereferenceFieldById (FieldId.named "Byte") value
        |> shouldEqual zero

        let value =
            CliValueType.WithFieldSetById
                (FieldId.named "Int")
                (CliType.RuntimePointer (CliRuntimePointer.Managed pointer))
                value

        for name, expected in
            [
                "Int", ManagedPointerSource.reinterpretAs int32Handle pointer
                "Byte", ManagedPointerSource.reinterpretAs byteHandle pointer
                "Pointer", pointer
            ] do
            CliValueType.DereferenceFieldById (FieldId.named name) value
            |> shouldEqual (CliType.RuntimePointer (CliRuntimePointer.Managed expected))

    /// A reference field whose cell was left holding a number is still a reference to read.
    [<Test>]
    let ``numbers are refused, not raised over, for a reference field holding a number`` () : unit =
        let template =
            structOf outerType [ 0, Leaf.Reference ]
            |> CliValueType.WithFieldSetById (FieldId.named "F0") (leafZero Leaf.Int64)
            |> CliType.ValueType

        CliType.TryOfSymbolicBytesLike template (Array.create 16 (UInt8Source.Verbatim 1uy))
        |> Result.isError
        |> shouldEqual true
