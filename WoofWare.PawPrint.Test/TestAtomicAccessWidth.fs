namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// The atomic primitives that take a byref (`Interlocked.CompareExchange`, `Exchange` and
/// `ExchangeAdd` at each operand CoreLib has them for), performed by
/// `Intrinsics.performPrimitive` directly on a location in an array.
///
/// An atomic access is its operand's width at the address it is given. What the array's elements
/// are decides nothing: an `Int32` exchange through the address of a byte exchanges that byte and
/// the three after it, and through the address of an `Int64` element it exchanges half of it.
/// PawPrint performs the access where the location is a cell of the operand's own type and refuses
/// it everywhere else. The oracle for a completed access is the same operation on the array's
/// bytes.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestAtomicAccessWidth =

    let private baseClassTypes : BaseClassTypes<DumpedAssembly> =
        BaseClassTypes.ofCorelib ThreadFixtures.corelib

    /// How many bytes every array here holds, whatever its elements are.
    let private storageBytes : int = 16

    /// What an array's elements are.
    type private Element =
        | Bytes
        | SBytes
        | Int16s
        | UInt16s
        | Chars
        | Int32s
        | Float32s
        | Int64s
        | Float64s
        | NativeInts

    let private elementZero (element : Element) : CliType =
        match element with
        | Element.Bytes -> CliType.Numeric (CliNumericType.UInt8 (UInt8Source.Verbatim 0uy))
        | Element.SBytes -> CliType.Numeric (CliNumericType.Int8 0y)
        | Element.Int16s -> CliType.Numeric (CliNumericType.Int16 0s)
        | Element.UInt16s -> CliType.Numeric (CliNumericType.UInt16 0us)
        | Element.Chars -> CliType.Char (0uy, 0uy)
        | Element.Int32s -> CliType.Numeric (CliNumericType.Int32 0)
        | Element.Float32s -> CliType.Numeric (CliNumericType.Float32 0.0f)
        | Element.Int64s -> CliType.Numeric (CliNumericType.Int64 (Int64Source.Verbatim 0L))
        | Element.Float64s -> CliType.Numeric (CliNumericType.Float64 0.0)
        | Element.NativeInts -> CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim 0L))

    let private elementType (element : Element) : TypeInfo<GenericParamFromMetadata, TypeDefn> =
        match element with
        | Element.Bytes -> baseClassTypes.Byte
        | Element.SBytes -> baseClassTypes.SByte
        | Element.Int16s -> baseClassTypes.Int16
        | Element.UInt16s -> baseClassTypes.UInt16
        | Element.Chars -> baseClassTypes.Char
        | Element.Int32s -> baseClassTypes.Int32
        | Element.Float32s -> baseClassTypes.Single
        | Element.Int64s -> baseClassTypes.Int64
        | Element.Float64s -> baseClassTypes.Double
        | Element.NativeInts -> baseClassTypes.IntPtr

    let private operandZero (operand : AtomicOperand) : CliType =
        match operand with
        | AtomicOperand.UInt8 -> elementZero Element.Bytes
        | AtomicOperand.UInt16 -> elementZero Element.UInt16s
        | AtomicOperand.Int32 -> elementZero Element.Int32s
        | AtomicOperand.Int64 -> elementZero Element.Int64s

    let private operandPrimitive (operand : AtomicOperand) : PrimitiveType =
        match operand with
        | AtomicOperand.UInt8 -> PrimitiveType.Byte
        | AtomicOperand.UInt16 -> PrimitiveType.UInt16
        | AtomicOperand.Int32 -> PrimitiveType.Int32
        | AtomicOperand.Int64 -> PrimitiveType.Int64

    /// An atomic read-modify-write, and the values it is given besides its location, as the
    /// little-endian bytes of its operand.
    type private Operation =
        | CompareExchange of value : byte[] * comparand : byte[]
        | Exchange of value : byte[]
        | ExchangeAdd of addend : byte[]

    /// How the byref reaches the byte at an offset into the array.
    type private Addressing =
        /// A byref to the element starting there, as `ref array[i]` makes one. Only an offset that
        /// starts an element has one.
        | ElementByref
        /// A byref to element 0 viewed as bytes and moved the offset along, as a `byte*` taken from
        /// the array and advanced is.
        | ByteView

    type private Case =
        {
            Element : Element
            Initial : byte[]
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

    /// What the operation returns and what it leaves, computed on bytes alone.
    let private model (case : Case) : byte[] * byte[] =
        let width = CliType.sizeOf (operandZero case.Operand)
        let before = Array.sub case.Initial case.Offset width

        let after =
            match case.Operation with
            | Operation.CompareExchange (value, comparand) -> if before = comparand then value else before
            | Operation.Exchange value -> value
            | Operation.ExchangeAdd addend -> ofLittleEndian width (littleEndian before + littleEndian addend)

        let storage = Array.copy case.Initial
        Array.blit after 0 storage case.Offset width
        before, storage

    /// A machine with its entry thread, holding an array of `case.Element` whose bytes are
    /// `case.Initial`, and CoreLib's method that performs `primitive`.
    let private machine (case : Case) (primitive : IntrinsicPrimitive) =
        let _, loggerFactory = LoggerFactory.makeTest ()
        let state, frame = ThreadFixtures.aFrame (ThreadFixtures.bare ())
        let state, thread = IlMachineState.addThread frame state

        let name, arity =
            match case.Operation with
            | Operation.CompareExchange _ -> "CompareExchange", 3
            | Operation.Exchange _ -> "Exchange", 2
            | Operation.ExchangeAdd _ -> "ExchangeAdd", 2

        let operandType = TypeDefn.PrimitiveType (operandPrimitive case.Operand)

        let raw =
            baseClassTypes.Corelib.TryGetTopLevelTypeDef "System.Threading" "Interlocked"
            |> Option.get
            |> fun ty -> ty.Methods
            |> List.find (fun m ->
                m.Name = name
                && m.Signature.ParameterTypes = TypeDefn.Byref operandType :: List.replicate (arity - 1) operandType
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

        let state, byteType = concretise baseClassTypes.Byte state
        let state, arrayElementType = concretise (elementType case.Element) state
        let zero = elementZero case.Element
        let stride = CliType.sizeOf zero

        let array, state =
            IlMachineState.allocateArray
                (ConcreteTypeHandle.OneDimArrayZero arrayElementType)
                (fun () -> zero)
                (storageBytes / stride)
                state

        let state =
            (state, Array.chunkBySize stride case.Initial |> Array.indexed)
            ||> Array.fold (fun state (i, bytes) ->
                IlMachineState.setArrayValue array (CliType.ofBytesLike zero bytes) i state
            )

        let location : AddressedByref =
            match case.Addressing with
            | Addressing.ElementByref ->
                {
                    Root = ByrefRoot.ArrayElement (array, case.Offset / stride)
                    Projections = []
                }
            | Addressing.ByteView ->
                ManagedPointerSource.Byref
                    {
                        Root = ByrefRoot.ArrayElement (array, 0)
                        Projections = []
                    }
                |> ManagedPointerByteView.addByteOffset state byteType case.Offset
                |> ManagedPointerSource.requireAddressed

        loggerFactory, state, thread, methodToCall, array, location

    /// The array's bytes, element by element.
    let private bytesOf (case : Case) (array : ManagedHeapAddress) (state : IlMachineState) : byte[] =
        let stride = CliType.sizeOf (elementZero case.Element)

        Array.init (storageBytes / stride) (fun i -> CliType.ToBytes (IlMachineState.getArrayValue array i state))
        |> Array.concat

    let private genCase : Gen<Case> =
        gen {
            let! element =
                Gen.elements
                    [
                        Element.Bytes
                        Element.SBytes
                        Element.Int16s
                        Element.UInt16s
                        Element.Chars
                        Element.Int32s
                        Element.Float32s
                        Element.Int64s
                        Element.Float64s
                        Element.NativeInts
                    ]

            let! initial = Gen.arrayOfLength storageBytes (ArbMap.defaults |> ArbMap.generate<byte>)

            let! operand =
                Gen.elements
                    [
                        AtomicOperand.UInt8
                        AtomicOperand.UInt16
                        AtomicOperand.Int32
                        AtomicOperand.Int64
                    ]

            let width = CliType.sizeOf (operandZero operand)
            let stride = CliType.sizeOf (elementZero element)

            let operandBytes =
                Gen.arrayOfLength width (ArbMap.defaults |> ArbMap.generate<byte>)

            let! location = Gen.elements [ Addressing.ElementByref ; Addressing.ByteView ]

            let! offset =
                match location with
                | Addressing.ElementByref ->
                    Gen.choose (0, (storageBytes - width) / stride) |> Gen.map (fun i -> i * stride)
                | Addressing.ByteView -> Gen.choose (0, storageBytes - width)

            let! value = operandBytes

            let! comparand = Gen.oneof [ Gen.constant (Array.sub initial offset width) ; operandBytes ]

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

            return
                {
                    Element = element
                    Initial = initial
                    Operand = operand
                    Operation = operation
                    Offset = offset
                    Addressing = location
                }
        }

    /// How an access lies against the elements of the array it is into.
    let private classify (case : Case) : string =
        let width = CliType.sizeOf (operandZero case.Operand)
        let stride = CliType.sizeOf (elementZero case.Element)

        if case.Offset / stride <> (case.Offset + width - 1) / stride then
            if case.Offset % stride = 0 && width % stride = 0 then
                "wider"
            else
                "straddling"
        elif width < stride then
            "narrower"
        else
            "exact"

    /// What `case`'s operation returns and the bytes it leaves in the array, or the message it is
    /// refused with.
    let private perform (case : Case) : Result<EvalStackValue * byte[], string> =
        let primitive = primitiveOf case

        let loggerFactory, state, thread, methodToCall, array, location =
            machine case primitive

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
        | Error message -> Error message
        | Ok (IntrinsicResult.Completed after) ->
            let returned, after = IlMachineState.popEvalStack thread after
            Ok (returned, bytesOf case array after)
        | Ok other -> failwith $"expected completion or a refusal, got %A{other}"

    /// What real .NET returns from `case`'s operation and leaves in the array, wherever the access
    /// completes.
    let private expected (case : Case) : EvalStackValue * byte[] =
        let expectedReturn, expectedStorage = model case

        EvalStackValue.ofCliType (CliType.ofBytesLike (operandZero case.Operand) expectedReturn), expectedStorage

    /// Whether the location is a cell of the operand's own type: an element of that type reached
    /// by a byref to it, or any byte reached through a view of bytes, read as a byte.
    let private isOwnCell (case : Case) : bool =
        match case.Addressing, case.Element, case.Operand with
        | Addressing.ByteView, _, AtomicOperand.UInt8
        | Addressing.ElementByref, Element.Bytes, AtomicOperand.UInt8
        | Addressing.ElementByref, Element.UInt16s, AtomicOperand.UInt16
        | Addressing.ElementByref, Element.Int32s, AtomicOperand.Int32
        | Addressing.ElementByref, Element.Int64s, AtomicOperand.Int64 -> true
        | Addressing.ByteView, _, _
        | Addressing.ElementByref, _, _ -> false

    [<Test>]
    let ``an atomic primitive is its operand's width at a cell of its own type, and is refused elsewhere`` () : unit =
        let property (cover : string * Addressing * bool -> unit) (case : Case) : unit =
            cover (classify case, case.Addressing, isOwnCell case)

            match perform case with
            | Ok actual when isOwnCell case -> actual |> shouldEqual (expected case)
            | Ok actual -> failwith $"expected a refusal, and the access completed with %A{actual}"
            | Error message when isOwnCell case -> failwith $"expected completion, and was refused: %s{message}"
            | Error message -> message |> shouldContainText "refusing an atomic access"

        let coverage =
            CoverageSample.check (Config.QuickThrowOnFailure.WithMaxTest 3000) (Arb.fromGen genCase) property

        // Counted over a fixed sample, so a run cannot miss one by chance. An element byref starts
        // on an element, so only a byte view can straddle two; and an access of the operand's own
        // type is exactly one element or, through a byte view, exactly one byte, which is as wide
        // as an element or narrower.
        for shape in [ "narrower" ; "wider" ; "exact" ] do
            for location in [ Addressing.ElementByref ; Addressing.ByteView ] do
                coverage.Count (shape, location, false) |> shouldBeGreaterThan 20

        coverage.Count ("straddling", Addressing.ByteView, false)
        |> shouldBeGreaterThan 20

        coverage.Count ("exact", Addressing.ElementByref, true)
        |> shouldBeGreaterThan 20

        coverage.Count ("exact", Addressing.ByteView, true) |> shouldBeGreaterThan 20
        coverage.Count ("narrower", Addressing.ByteView, true) |> shouldBeGreaterThan 20
