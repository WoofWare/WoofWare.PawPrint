namespace WoofWare.PawPrint.Test

open System.Collections.Immutable
open System.IO
open System.Reflection
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// The atomic primitives that take a byref (`Interlocked.CompareExchange`, `Exchange` and
/// `ExchangeAdd` at each operand CoreLib has them for), performed by
/// `Intrinsics.performPrimitive` directly on a location in a `localloc` block or a native-heap
/// block.
///
/// Such memory has no declared type: it holds whatever was last stored at each address. So an
/// atomic access there is its operand's width and type, whatever stores wrote the bytes it
/// covers: an `Int32` exchange over four bytes stored one at a time exchanges all four, and a
/// `UInt8` exchange of a byte stored by `stind.i1` returns it unsigned. The oracle is the same
/// operation on the block's bytes, as the interpreter's own byte reads report them.
///
/// That holds at an offset into the block that is a multiple of the operand's size. At any other
/// the access is misaligned, which real .NET does not perform alike on every machine, and PawPrint
/// refuses it.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestAtomicAccessAtRawMemory =

    let private baseClassTypes : BaseClassTypes<DumpedAssembly> =
        BaseClassTypes.ofCorelib ThreadFixtures.corelib

    /// How many bytes every block here holds.
    let private blockBytes : int = 16

    /// Where the block is.
    type private Memory =
        | Stack
        | NativeHeap

    /// The type of one store into the block.
    type private Stored =
        | Int8
        | UInt8
        | Bool
        | Int16
        | UInt16
        | Char
        | Int32
        | Float32
        | Int64
        | Float64
        | NativeInt

    let private storedZero (stored : Stored) : CliType =
        match stored with
        | Stored.Int8 -> CliType.Numeric (CliNumericType.Int8 0y)
        | Stored.UInt8 -> CliType.Numeric (CliNumericType.UInt8 (UInt8Source.Verbatim 0uy))
        | Stored.Bool -> CliType.Bool 0uy
        | Stored.Int16 -> CliType.Numeric (CliNumericType.Int16 0s)
        | Stored.UInt16 -> CliType.Numeric (CliNumericType.UInt16 0us)
        | Stored.Char -> CliType.Char (0uy, 0uy)
        | Stored.Int32 -> CliType.Numeric (CliNumericType.Int32 0)
        | Stored.Float32 -> CliType.Numeric (CliNumericType.Float32 0.0f)
        | Stored.Int64 -> CliType.Numeric (CliNumericType.Int64 (Int64Source.Verbatim 0L))
        | Stored.Float64 -> CliType.Numeric (CliNumericType.Float64 0.0)
        | Stored.NativeInt -> CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim 0L))

    let private operandZero (operand : AtomicOperand) : CliType =
        match operand with
        | AtomicOperand.UInt8 -> storedZero Stored.UInt8
        | AtomicOperand.UInt16 -> storedZero Stored.UInt16
        | AtomicOperand.Int32 -> storedZero Stored.Int32
        | AtomicOperand.Int64 -> storedZero Stored.Int64

    let private operandPrimitive (operand : AtomicOperand) : PrimitiveType =
        match operand with
        | AtomicOperand.UInt8 -> PrimitiveType.Byte
        | AtomicOperand.UInt16 -> PrimitiveType.UInt16
        | AtomicOperand.Int32 -> PrimitiveType.Int32
        | AtomicOperand.Int64 -> PrimitiveType.Int64

    let private operandType (operand : AtomicOperand) : TypeInfo<GenericParamFromMetadata, TypeDefn> =
        match operand with
        | AtomicOperand.UInt8 -> baseClassTypes.Byte
        | AtomicOperand.UInt16 -> baseClassTypes.UInt16
        | AtomicOperand.Int32 -> baseClassTypes.Int32
        | AtomicOperand.Int64 -> baseClassTypes.Int64

    /// An atomic read-modify-write, and the values it is given besides its location, as the
    /// little-endian bytes of its operand.
    type private Operation =
        | CompareExchange of value : byte[] * comparand : byte[]
        | Exchange of value : byte[]
        | ExchangeAdd of addend : byte[]

    /// How the byref reaches the byte at an offset into the block.
    type private Addressing =
        /// A pointer to that byte and nothing more, as `p + offset` is.
        | BarePointer
        /// A pointer to that byte viewed as the operand's type, as `Unsafe.As` leaves one.
        | ViewOfOperand
        /// A pointer to the block's first byte viewed as bytes and moved the offset along, as a
        /// `Span<byte>` indexer leaves one.
        | ByteCursor

    type private Case =
        {
            Memory : Memory
            /// The stores that wrote the block, in address order: where each starts and its type.
            /// Bytes no store covers were never written.
            Stores : (int * Stored) list
            /// The bytes the stores wrote, at the offsets they wrote them.
            Written : byte[]
            Operand : AtomicOperand
            Operation : Operation
            Offset : int
            Addressing : Addressing
        }

    let private primitiveOf (case : Case) : IntrinsicPrimitive =
        match case.Operation, case.Operand with
        | Operation.CompareExchange _, operand ->
            IntrinsicPrimitive.AtomicCompareExchange (operand, AtomicLocation.Byref)
        | Operation.Exchange _, operand -> IntrinsicPrimitive.AtomicExchange operand
        | Operation.ExchangeAdd _, AtomicOperand.Int32 -> IntrinsicPrimitive.AtomicAdd AtomicAddOperand.Int32
        | Operation.ExchangeAdd _, AtomicOperand.Int64 -> IntrinsicPrimitive.AtomicAdd AtomicAddOperand.Int64
        | Operation.ExchangeAdd _, operand -> failwith $"CoreLib has no atomic addition of %A{operand}"

    let private littleEndian (bytes : byte[]) : uint64 =
        (0UL, Array.rev bytes)
        ||> Array.fold (fun acc b -> (acc <<< 8) ||| uint64<byte> b)

    let private ofLittleEndian (width : int) (value : uint64) : byte[] =
        Array.init width (fun i -> byte<uint64> ((value >>> (8 * i)) &&& 0xFFUL))

    /// What the operation returns and what it leaves, computed on bytes alone from the bytes the
    /// block held.
    let private model (case : Case) (held : byte[]) : byte[] * byte[] =
        let width = CliType.sizeOf (operandZero case.Operand)
        let before = Array.sub held case.Offset width

        let after =
            match case.Operation with
            | Operation.CompareExchange (value, comparand) -> if before = comparand then value else before
            | Operation.Exchange value -> value
            | Operation.ExchangeAdd addend -> ofLittleEndian width (littleEndian before + littleEndian addend)

        let storage = Array.copy held
        Array.blit after 0 storage case.Offset width
        before, storage

    /// The block's bytes, each read as a byte through `byteAt`'s pointer to it.
    let private bytesOf (byteAt : int -> AddressedByref) (state : IlMachineState) : byte[] =
        Array.init
            blockBytes
            (fun i ->
                IlMachineState.readManagedByrefBytesAs baseClassTypes state (byteAt i) (storedZero Stored.UInt8)
                |> CliType.ToBytes
                |> Array.exactlyOne
            )

    /// The bytes `case`'s stores leave in a zeroed block.
    let private storedBytes (case : Case) : byte[] =
        Array.init
            blockBytes
            (fun at ->
                let covered =
                    case.Stores
                    |> List.exists (fun (start, stored) ->
                        start <= at && at < start + CliType.sizeOf (storedZero stored)
                    )

                if covered then case.Written.[at] else 0uy
            )

    /// A machine with its entry thread, holding a zeroed block that `case.Stores` have written,
    /// CoreLib's method that performs `primitive`, the location the case names, and a function
    /// from a byte offset to a bare pointer to that byte of the block.
    let private machine (case : Case) (primitive : IntrinsicPrimitive) =
        let _, loggerFactory = LoggerFactory.makeTest ()
        let state, frame = ThreadFixtures.aFrame (ThreadFixtures.bare ())
        let state, thread = IlMachineState.addThread frame state

        let name, arity =
            match case.Operation with
            | Operation.CompareExchange _ -> "CompareExchange", 3
            | Operation.Exchange _ -> "Exchange", 2
            | Operation.ExchangeAdd _ -> "ExchangeAdd", 2

        let operandDefn = TypeDefn.PrimitiveType (operandPrimitive case.Operand)

        let raw =
            baseClassTypes.Corelib.TryGetTopLevelTypeDef "System.Threading" "Interlocked"
            |> Option.get
            |> fun ty -> ty.Methods
            |> List.find (fun m ->
                m.Name = name
                && m.Signature.ParameterTypes = TypeDefn.Byref operandDefn :: List.replicate (arity - 1) operandDefn
            )

        IntrinsicPrimitive.recognise baseClassTypes.Corelib (Option.get raw.TryMetadata).Handle
        |> shouldEqual (Some primitive)

        let state, methodToCallResult =
            ExecutionConcretization.concretizeMethodWithAllGenerics
                loggerFactory
                baseClassTypes
                ImmutableArray.Empty
                raw
                ImmutableArray.Empty
                state

        let methodToCall, _ = BindingResult.value methodToCallResult

        let concretise (ty : TypeInfo<GenericParamFromMetadata, TypeDefn>) (state : IlMachineState) =
            LoadedTypeInfo.typeInfoToTypeDefn' baseClassTypes state.TypeSystem._LoadedAssemblies ty
            |> IlMachineState.concretizeType
                loggerFactory
                baseClassTypes
                state
                baseClassTypes.Corelib.DefinitionFullName
                ImmutableArray.Empty
                ImmutableArray.Empty

        let state, byteHandle = concretise baseClassTypes.Byte state
        let state, operandHandle = concretise (operandType case.Operand) state

        let first, state =
            match case.Memory with
            | Memory.Stack ->
                IlMachineState.allocateStackMemory thread MemoryBlockInitialization.ZeroInitialized blockBytes state
            | Memory.NativeHeap ->
                IlMachineState.allocateNativeMemory
                    MemoryBlockInitialization.ZeroInitialized
                    NativeBlockAlignment.malloc
                    blockBytes
                    state

        let byteAt (offset : int) : AddressedByref =
            match ManagedPointerSource.requireAddressed first with
            | {
                  Root = ByrefRoot.StackMemoryByte (thread, frame, block, 0)
                  Projections = []
              } ->
                {
                    Root = ByrefRoot.StackMemoryByte (thread, frame, block, offset)
                    Projections = []
                }
            | {
                  Root = ByrefRoot.NativeMemoryByte (block, 0)
                  Projections = []
              } ->
                {
                    Root = ByrefRoot.NativeMemoryByte (block, offset)
                    Projections = []
                }
            | other -> failwith $"expected a bare pointer to the first byte of a fresh block, got %O{other}"

        let state =
            (state, case.Stores)
            ||> List.fold (fun state (offset, stored) ->
                let zero = storedZero stored

                IlMachineState.writeIndirectPrimitiveStore
                    baseClassTypes
                    state
                    (byteAt offset)
                    (CliType.ofBytesLike zero (Array.sub case.Written offset (CliType.sizeOf zero)))
            )

        let location : AddressedByref =
            match case.Addressing with
            | Addressing.BarePointer -> byteAt case.Offset
            | Addressing.ViewOfOperand ->
                { byteAt case.Offset with
                    Projections = [ ByrefProjection.ReinterpretAs operandHandle ]
                }
            | Addressing.ByteCursor ->
                ManagedPointerSource.Byref (byteAt 0)
                |> ManagedPointerByteView.addByteOffset state byteHandle case.Offset
                |> ManagedPointerSource.requireAddressed

        loggerFactory, state, thread, methodToCall, location, byteAt

    /// A tiling of `length` bytes from `offset` by stores each at a multiple of its own size, with
    /// some stretches left unwritten.
    let rec private genStores (offset : int) (length : int) : Gen<(int * Stored) list> =
        let whole (choices : Stored list) : Gen<(int * Stored) list> =
            Gen.elements choices |> Gen.map (fun stored -> [ offset, stored ])

        let halves : Gen<(int * Stored) list> =
            gen {
                let! low = genStores offset (length / 2)
                let! high = genStores (offset + length / 2) (length / 2)
                return low @ high
            }

        let unwritten : Gen<(int * Stored) list> = Gen.constant []

        match length with
        | 1 -> Gen.frequency [ 6, whole [ Stored.Int8 ; Stored.UInt8 ; Stored.Bool ] ; 1, unwritten ]
        | 2 ->
            Gen.frequency
                [
                    3, whole [ Stored.Int16 ; Stored.UInt16 ; Stored.Char ]
                    3, halves
                    1, unwritten
                ]
        | 4 -> Gen.frequency [ 3, whole [ Stored.Int32 ; Stored.Float32 ] ; 3, halves ; 1, unwritten ]
        | 8 ->
            Gen.frequency
                [
                    3, whole [ Stored.Int64 ; Stored.Float64 ; Stored.NativeInt ]
                    3, halves
                    1, unwritten
                ]
        | _ -> halves

    let private genCase : Gen<Case> =
        gen {
            let! memory = Gen.elements [ Memory.Stack ; Memory.NativeHeap ]
            let! stores = genStores 0 blockBytes
            let! written = Gen.arrayOfLength blockBytes (ArbMap.defaults |> ArbMap.generate<byte>)

            // A Boolean is stored as 0 or 1; no store of one writes any other byte.
            let written =
                (Array.copy written, stores)
                ||> List.fold (fun written (offset, stored) ->
                    match stored with
                    | Stored.Bool -> written.[offset] <- written.[offset] &&& 1uy
                    | _ -> ()

                    written
                )

            let! operand =
                Gen.elements
                    [
                        AtomicOperand.UInt8
                        AtomicOperand.UInt16
                        AtomicOperand.Int32
                        AtomicOperand.Int64
                    ]

            let width = CliType.sizeOf (operandZero operand)

            let operandBytes =
                Gen.arrayOfLength width (ArbMap.defaults |> ArbMap.generate<byte>)

            let! addressing = Gen.elements [ Addressing.BarePointer ; Addressing.ViewOfOperand ; Addressing.ByteCursor ]

            let! offset =
                Gen.frequency
                    [
                        3, Gen.choose (0, blockBytes / width - 1) |> Gen.map (fun i -> i * width)
                        1, Gen.choose (0, blockBytes - width)
                    ]

            let! value = operandBytes

            let withOperation (operation : Operation) : Case =
                {
                    Memory = memory
                    Stores = stores
                    Written = written
                    Operand = operand
                    Operation = operation
                    Offset = offset
                    Addressing = addressing
                }

            // A comparand equal to what the block holds at the access, so that half the
            // compare-exchanges succeed.
            let held =
                Array.sub (storedBytes (withOperation (Operation.Exchange value))) offset width

            let! comparand = Gen.oneof [ Gen.constant held ; operandBytes ]

            let! operation =
                [
                    yield Operation.CompareExchange (value, comparand)
                    yield Operation.Exchange value
                    match operand with
                    | AtomicOperand.Int32
                    | AtomicOperand.Int64 -> yield Operation.ExchangeAdd value
                    | AtomicOperand.UInt8
                    | AtomicOperand.UInt16 -> ()
                ]
                |> Gen.elements

            return withOperation operation
        }

    /// How an access lies against the stores that wrote the bytes it covers.
    let private classify (case : Case) : string =
        let operand = operandZero case.Operand
        let width = CliType.sizeOf operand

        let overlapping =
            case.Stores
            |> List.filter (fun (start, stored) ->
                start < case.Offset + width
                && case.Offset < start + CliType.sizeOf (storedZero stored)
            )

        match overlapping with
        | _ when case.Offset % width <> 0 -> "misaligned"
        | [] -> "unwritten"
        | [ start, stored ] when start = case.Offset && CliType.sizeOf (storedZero stored) = width ->
            if storedZero stored = operand then
                "one store of its own type"
            else
                "one store of another type"
        | [ _, stored ] when CliType.sizeOf (storedZero stored) > width -> "inside a wider store"
        | _ -> "over narrower stores"

    /// The bytes the block held before `case`'s operation, and what the operation returns and the
    /// bytes it leaves, or the message it is refused with.
    let private perform (case : Case) : byte[] * Result<EvalStackValue * byte[], string> =
        let primitive = primitiveOf case

        let loggerFactory, state, thread, methodToCall, location, byteAt =
            machine case primitive

        let held = bytesOf byteAt state
        let zero = operandZero case.Operand

        let arguments =
            match case.Operation with
            | Operation.CompareExchange (value, comparand) -> [ value ; comparand ]
            | Operation.Exchange value -> [ value ]
            | Operation.ExchangeAdd addend -> [ addend ]

        let state =
            state
            |> IlMachineState.pushToEvalStack'
                (EvalStackValue.ManagedPointer (ManagedPointerSource.Byref location))
                thread

        let state =
            (state, arguments)
            ||> List.fold (fun state bytes ->
                IlMachineState.pushToEvalStack (CliType.ofBytesLike zero bytes) thread state
            )

        let outcome =
            try
                Intrinsics.performPrimitive loggerFactory baseClassTypes primitive methodToCall thread false state
                |> Ok
            with e ->
                Error e.Message

        match outcome with
        | Error message -> held, Error message
        | Ok (IntrinsicResult.Completed after) ->
            let returned, after = IlMachineState.popEvalStack thread after
            held, Ok (returned, bytesOf byteAt after)
        | Ok other -> failwith $"expected completion or a refusal, got %A{other}"

    [<Test>]
    let ``an atomic primitive at raw memory is its operand's width and type where it is aligned, and refused where it is not``
        ()
        : unit
        =
        let property (cover : string * Memory * Addressing -> unit) (case : Case) : unit =
            cover (classify case, case.Memory, case.Addressing)

            let held, outcome = perform case
            held |> shouldEqual (storedBytes case)

            let isRefused = classify case = "misaligned"

            match outcome with
            | Ok (returned, left) when not isRefused ->
                let expectedReturn, expectedLeft = model case held

                returned
                |> shouldEqual (
                    EvalStackValue.ofCliType (CliType.ofBytesLike (operandZero case.Operand) expectedReturn)
                )

                left |> shouldEqual expectedLeft
            | Ok completed -> failwith $"expected a refusal, and the access completed with %A{completed}"
            | Error message when isRefused -> message |> shouldContainText "refusing an atomic access"
            | Error message -> failwith $"expected completion, and was refused: %s{message}"

        let coverage =
            CoverageSample.check (Config.QuickThrowOnFailure.WithMaxTest 3000) (Arb.fromGen genCase) property

        // Counted over a fixed sample, so a run cannot miss one by chance.
        for shape in
            [
                "unwritten"
                "one store of its own type"
                "one store of another type"
                "inside a wider store"
                "over narrower stores"
                "misaligned"
            ] do
            for memory in [ Memory.Stack ; Memory.NativeHeap ] do
                for addressing in [ Addressing.BarePointer ; Addressing.ViewOfOperand ; Addressing.ByteCursor ] do
                    coverage.Count (shape, memory, addressing) |> shouldBeGreaterThan 10

    /// A guest whose `Main` is `body`, which returns 0 if the operation read and wrote exactly its
    /// own type's bytes, and which also exits 0 if the machine raised `DataMisalignedException`.
    let private source (body : string) : string =
        $$"""
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

unsafe class Program
{
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct Packed { public byte Tag; public int Count; }

    static int Main()
    {
        try
        {
            unchecked
            {
{{body}}
            }
        }
        catch (DataMisalignedException)
        {
            return 0;
        }
    }
}
"""

    /// Atomic accesses at addresses that are not multiples of their sizes, each of which a machine
    /// either performs at its own width or faults on, however the byref reaches the address.
    let private misaligned : Map<string, string> =
        [
            "Int32AtAnOddStackOffset",
            """
            byte* p = stackalloc byte[16];
            for (int i = 0; i < 16; i++) p[i] = (byte)(0x81 + i);
            int* q = (int*)(p + 1);
            if (Interlocked.Exchange(ref *q, 0x11223344) != (int)0x85848382) return 1;
            return p[0] == 0x81 && p[1] == 0x44 && p[4] == 0x11 && p[5] == 0x86 ? 0 : 2;
"""
            "UInt16AtAnOddStackOffset",
            """
            byte* p = stackalloc byte[16];
            for (int i = 0; i < 16; i++) p[i] = (byte)(0x81 + i);
            ushort* q = (ushort*)(p + 3);
            if (Interlocked.Exchange(ref *q, (ushort)0x1122) != 0x8584) return 1;
            return p[2] == 0x83 && p[3] == 0x22 && p[4] == 0x11 && p[5] == 0x86 ? 0 : 2;
"""
            "SingleAtAnOddStackOffset",
            """
            byte* p = stackalloc byte[16];
            for (int i = 0; i < 16; i++) p[i] = (byte)(0x81 + i);
            float* q = (float*)(p + 1);
            if (BitConverter.SingleToInt32Bits(Interlocked.Exchange(ref *q, 1.5f)) != (int)0x85848382) return 1;
            return p[0] == 0x81 && p[5] == 0x86 && BitConverter.SingleToInt32Bits(*q) == 0x3FC00000 ? 0 : 2;
"""
            "Int32ThroughAViewAtAnOddOffset",
            """
            Span<byte> bytes = stackalloc byte[16];
            for (int i = 0; i < 16; i++) bytes[i] = (byte)(0x81 + i);
            ref int word = ref Unsafe.As<byte, int>(ref bytes[1]);
            if (Interlocked.Exchange(ref word, 0x11223344) != (int)0x85848382) return 1;
            return bytes[0] == 0x81 && bytes[1] == 0x44 && bytes[4] == 0x11 && bytes[5] == 0x86 ? 0 : 2;
"""
            "Int32FieldOfAPackedStruct",
            """
            Packed* p = stackalloc Packed[1];
            p->Tag = 7; p->Count = -5;
            if (Interlocked.Increment(ref p->Count) != -4) return 1;
            return p->Tag == 7 && p->Count == -4 ? 0 : 2;
"""
            "Int64AtOffsetFourOfNativeMemory",
            """
            int* p = (int*)NativeMemory.AllocZeroed(16);
            p[1] = 0x55667788; p[2] = 0x11223344;
            long* q = (long*)(p + 1);
            if (Interlocked.CompareExchange(ref *q, -1L, 0x1122334455667788L) != 0x1122334455667788L) return 1;
            int result = p[0] == 0 && p[1] == -1 && p[2] == -1 && p[3] == 0 ? 0 : 2;
            NativeMemory.Free(p);
            return result;
"""
        ]
        |> Map.ofList

    let private runRefused (name : string) (image : byte[]) : GuestFailureException =
        let _messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", name ]

        use _loggerFactoryResource = loggerFactory
        use peImage = new MemoryStream (image)

        Assert.Throws<GuestFailureException> (fun () ->
            BoundedRun.runWith
                loggerFactory
                BoundedRun.defaultMaxSteps
                name
                (Some name)
                peImage
                (HostConfig.Default (
                    FrameworkUnderTest.assembliesFor
                        (GuestFramework.PinnedPackOf KernelConfig.Default.UnixPlatform)
                        GuestApplication.InMemory
                ))
            |> ExpectRun.ended
            |> ignore<RunOutcome>
        )

    [<TestCase "Int32AtAnOddStackOffset">]
    [<TestCase "UInt16AtAnOddStackOffset">]
    [<TestCase "SingleAtAnOddStackOffset">]
    [<TestCase "Int32ThroughAViewAtAnOddOffset">]
    [<TestCase "Int32FieldOfAPackedStruct">]
    [<TestCase "Int64AtOffsetFourOfNativeMemory">]
    let ``a misaligned operation at raw memory is its own width or a fault on real .NET, and is refused``
        (name : string)
        : unit
        =
        let image = Roslyn.compile [ source misaligned.[name] ]

        RealRuntime.executeWithRealRuntime [||] image
        |> shouldEqual (RealRuntimeResult.NormalExit 0)

        let exc = runRefused $"%s{name}.cs" image

        exc.Message |> shouldContainText "refusing an atomic access"

    [<Test>]
    let ``every misaligned guest is run`` () : unit =
        let run =
            (MethodBase.GetCurrentMethod ()).DeclaringType.GetMethods ()
            |> Seq.collect (fun m -> m.GetCustomAttributes (typeof<TestCaseAttribute>, false))
            |> Seq.map (fun attribute -> (attribute :?> TestCaseAttribute).Arguments.[0] :?> string)
            |> Set.ofSeq

        run |> shouldEqual (misaligned |> Map.keys |> Set.ofSeq)
