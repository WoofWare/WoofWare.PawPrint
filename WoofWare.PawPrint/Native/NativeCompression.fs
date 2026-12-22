namespace WoofWare.PawPrint

open System
open System.Buffers.Binary
open System.Collections.Immutable

/// `libSystem.IO.Compression.Native`, the shim `System.IO.Compression` calls: zlib's entry points
/// (`CompressionNative_*`, `pal_zlib.c`).
///
/// Unlike OpenSSL's, the library under this shim is a fact about the runtime rather than about the
/// machine: Microsoft's builds of it link the zlib-ng in the runtime's own source tree, which is
/// 2.2.5 in both supported runtimes.
[<RequireQualifiedAccess>]
module NativeCompression =
    [<Literal>]
    let private Library = "libSystem.IO.Compression.Native"

    let private crc32 (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `uint32_t CompressionNative_Crc32(uint32_t crc, uint8_t* buffer, int32_t len)`: zlib's
        // `crc32(crc, buffer, len)`. The shim's assertion that `buffer` is not null is compiled out
        // of a release build.
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt32
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Byte)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt32) ->
            let operation = "CompressionNative_Crc32"
            let crc = NativeCall.uint32Argument operation instruction.Arguments.[0]

            let buffer =
                NativeSystemNative.bufferPointerArgument operation "buffer" instruction.Arguments.[1]

            let len = NativeCall.int32Argument operation instruction.Arguments.[2]

            let answer =
                match buffer with
                // zlib answers a null buffer before it looks at anything else, and answers it with
                // the checksum of no data rather than with `crc`. CoreLib does pass one: an empty
                // span pins to null.
                | BufferPointer.RawAddress 0UL -> 0u
                | _ ->

                if len < 0 then
                    failwith
                        $"%s{operation}: len is %d{len}. The shim converts it to an unsigned length, so a real run would read %d{uint32<int> len} bytes from `buffer`, which runs out of any buffer the guest has. CoreLib passes a span's length, so this is a hand-rolled P/Invoke."
                elif len = 0 then
                    crc
                else
                    let storage = NativeSystemNative.requireStorage operation "buffer" buffer
                    let bytes = NativeSystemNative.readBytesThrough ctx operation storage len state
                    Crc32.update bytes crc

            state
            |> IlMachineState.pushToEvalStack (NativeCall.cliUInt32 answer) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "uint (uint, byte*, int)"

    // The block a guest holds the address of as its `z_stream`. PawPrint keeps the stream in
    // `RuntimeHandles.ZLibStreams`, so the block has no bytes, and a guest that reads or writes what zlib would keep
    // there is refused.
    [<Literal>]
    let private ZStreamBytes = 0

    // zlib's return codes and flush values (zlib.h), and the offsets of `PAL_ZStream`'s fields
    // (pal_zlib.h): four pointers, then two `uint32_t`s.
    [<Literal>]
    let private StreamErrorCode = -2

    [<Literal>]
    let private FinishFlush = 4

    [<Literal>]
    let private BlockFlush = 5

    [<Literal>]
    let private TreesFlush = 6

    [<Literal>]
    let private NextInOffset = 0

    [<Literal>]
    let private NextOutOffset = 8

    [<Literal>]
    let private MessageOffset = 16

    [<Literal>]
    let private InternalStateOffset = 24

    [<Literal>]
    let private AvailableInOffset = 32

    [<Literal>]
    let private AvailableOutOffset = 36

    [<Literal>]
    let private PalStreamBytes = 40

    /// A guest's `PAL_ZStream`.
    type private PalStream =
        {
            Operation : string
            Address : AddressedByref
            /// The zero value of the struct by which the guest declares it.
            Shape : CliValueType
        }

    /// The field of `stream` at `offset`. Found by where it is, because that is all the shim goes by, and a
    /// guest's own declaration may call it anything.
    let private fieldAt (stream : PalStream) (offset : int) : CliConcreteField =
        let size = if offset < AvailableInOffset then 8 else 4

        match
            CliValueType.FieldsAt offset stream.Shape
            |> List.filter (fun field -> field.Size = size)
        with
        | [ field ] -> field
        | found ->
            failwith
                $"%s{stream.Operation}: refusing a stream declared with %d{List.length found} fields of %d{size} bytes at offset %d{offset}, where the shim's PAL_ZStream has one. A guest's own declaration must be laid out as CoreLib's ZLibNative.ZStream is."

    // Each field is reached by its own address, as the guest's `ldflda` gives it. A pointer has no bytes here for a
    // byte offset to address, and the struct cannot be read whole if some of it has never been written.
    let private loadField
        (ctx : NativeCallContext)
        (stream : PalStream)
        (offset : int)
        (state : IlMachineState)
        : CliType
        =
        stream.Address
        |> AddressedByref.appendProjection (ByrefProjection.Field (fieldAt stream offset).Id)
        |> IlMachineState.readManagedByref ctx.BaseClassTypes state

    let private storeField
        (ctx : NativeCallContext)
        (stream : PalStream)
        (state : IlMachineState)
        (offset : int, value : EvalStackValue)
        : IlMachineState
        =
        let field = fieldAt stream offset

        IlMachineState.writeManagedByrefWithBase
            ctx.BaseClassTypes
            state
            (AddressedByref.appendProjection (ByrefProjection.Field field.Id) stream.Address)
            (EvalStackValue.toCliTypeCoerced field.Contents value)

    let private loadPointer
        (ctx : NativeCallContext)
        (stream : PalStream)
        (offset : int)
        (name : string)
        (state : IlMachineState)
        : BufferPointer
        =
        loadField ctx stream offset state
        |> NativeSystemNative.bufferPointerArgument stream.Operation name

    let private loadUInt32
        (ctx : NativeCallContext)
        (stream : PalStream)
        (offset : int)
        (state : IlMachineState)
        : uint32
        =
        let bytes = loadField ctx stream offset state |> CliType.ToBytes
        BinaryPrimitives.ReadUInt32LittleEndian (ReadOnlySpan<byte> bytes)

    let private pointerValue (pointer : ManagedPointerSource) : EvalStackValue =
        EvalStackValue.NativeInt (NativeIntSource.ofManagedPointer pointer)

    let private uint32Value (value : uint32) : EvalStackValue =
        EvalStackValue.Int32 (Int32Source.Verbatim (int32<uint32> value))

    let private withRegistry (registry : ZLibStreamRegistry) (state : IlMachineState) : IlMachineState =
        { state with
            Handles =
                { state.Handles with
                    ZLibStreams = registry
                }
        }

    /// The block whose address is at offset 0 of `pointer`, which `operation` allocated.
    let private blockOf (operation : string) (pointer : ManagedPointerSource) : NativeMemoryBlockId =
        match NativeCall.tryResolveNativeHeapFreeTarget pointer with
        | Ok (Some block) -> block
        | Ok None
        | Error _ -> failwith $"BUG: %s{operation} allocated a native block, and got %O{pointer}"

    /// What the shim stores as `msg` when zlib's own says `message`, which is null if there is nothing to say.
    let private messageValue
        (operation : string)
        (message : string option)
        (state : IlMachineState)
        : EvalStackValue * IlMachineState
        =
        match message with
        | None -> pointerValue ManagedPointerSource.Null, state
        | Some message ->

        let block, state =
            match ZLibStreamRegistry.tryMessage message state.ZLibStreams with
            | Some block -> block, state
            | None ->
                let pointer, state =
                    NativeCall.allocateNativeHeapNullTerminatedUtf8 operation message state

                let block = blockOf operation pointer
                block, withRegistry (ZLibStreamRegistry.withMessage message block state.ZLibStreams) state

        let pointer =
            ManagedPointerSource.Byref
                {
                    Root = ByrefRoot.NativeMemoryByte (block, 0)
                    Projections = []
                }

        pointerValue pointer, state

    /// Store `values` in the guest's stream, and `message` as its `msg`.
    let private storeOutcome
        (ctx : NativeCallContext)
        (stream : PalStream)
        (message : string option)
        (values : (int * EvalStackValue) list)
        (state : IlMachineState)
        : IlMachineState
        =
        let message, state = messageValue stream.Operation message state
        (MessageOffset, message) :: values |> List.fold (storeField ctx stream) state

    /// The `z_stream` that the guest's `stream` holds as its `internalState`. Refuses one that names no `z_stream`,
    /// because the shim dereferences it without a check.
    let private streamOf
        (ctx : NativeCallContext)
        (stream : PalStream)
        (state : IlMachineState)
        : NativeMemoryBlockId * ZLibStream
        =
        let refuse (what : string) : 'a =
            failwith
                $"%s{stream.Operation}: refusing a stream whose internalState is %s{what}. The shim dereferences it without a check, so a real run would read memory that holds no stream. CoreLib passes only a stream it has initialised and not yet ended, so this is a hand-rolled P/Invoke."

        match loadPointer ctx stream InternalStateOffset "internalState" state with
        | BufferPointer.Storage _ as pointer ->
            let block =
                BufferPointer.dereferenceable pointer
                |> Option.map NativeCall.tryResolveNativeHeapFreeTarget

            match block with
            | Some (Ok (Some block)) when NativeMemoryPool.isLive block state.Kernel.NativeMemoryPool ->
                match ZLibStreamRegistry.tryGet block state.ZLibStreams with
                | Some stream -> block, stream
                | None -> refuse $"%O{pointer}, which is not one this library allocated"
            | _ -> refuse $"%O{pointer}, which is not the address of a live allocation"
        | pointer -> refuse $"%O{pointer}"

    /// The native's `PAL_ZStream*` argument, declared as a pointer to `declared`.
    let private streamArgument
        (ctx : NativeCallContext)
        (operation : string)
        (declared : ConcreteTypeHandle)
        (argument : CliType)
        : PalStream * IlMachineState
        =
        let zero, state =
            IlMachineState.cliTypeZeroOfHandle ctx.State ctx.BaseClassTypes declared

        match zero with
        | CliType.ValueType shape when CliType.sizeOf zero = PalStreamBytes ->
            {
                Operation = operation
                Shape = shape
                Address =
                    NativeSystemNative.bufferPointerArgument operation "stream" argument
                    |> NativeSystemNative.requireUnscreenedStorage operation "stream"
                    |> ManagedPointerSource.requireAddressed
            },
            state
        | _ ->
            failwith
                $"%s{operation}: refusing a stream declared as something of %d{CliType.sizeOf zero} bytes, where the shim's PAL_ZStream is a struct of %d{PalStreamBytes}. A guest's own declaration must be laid out as CoreLib's ZLibNative.ZStream is."

    let private isNull (pointer : BufferPointer) : bool =
        match pointer with
        | BufferPointer.RawAddress 0UL -> true
        | BufferPointer.RawAddress _
        | BufferPointer.Storage _
        | BufferPointer.Symbolic _
        | BufferPointer.Unstatable _ -> false

    /// Whether some byte is in both of two ranges, each its first byte and its length. True also of ranges of one
    /// container that PawPrint cannot tell apart.
    let private mayOverlap
        (ctx : NativeCallContext)
        (state : IlMachineState)
        (first : ManagedPointerSource, firstLength : int64)
        (second : ManagedPointerSource, secondLength : int64)
        : bool
        =
        let resolve = StorageLocation.resolve ctx.BaseClassTypes state

        match resolve first, resolve second with
        | StorageLocation.LocationResolution.Located (_, Some (firstStorage, firstOffset)),
          StorageLocation.LocationResolution.Located (_, Some (secondStorage, secondOffset)) ->
            firstStorage = secondStorage
            && firstOffset < secondOffset + secondLength
            && secondOffset < firstOffset + firstLength
        | StorageLocation.LocationResolution.Located (first, _), StorageLocation.LocationResolution.Located (second, _) ->
            // Two elements of one array have different keys, but a range can run from one into the other.
            match first, second with
            | StorageLocation.SharedStorageKey.ArrayCell (first, _),
              StorageLocation.SharedStorageKey.ArrayCell (second, _) -> first = second
            | StorageLocation.SharedStorageKey.StringChar (first, _),
              StorageLocation.SharedStorageKey.StringChar (second, _) -> first = second
            | _ -> first = second
        | _ -> false

    /// Refuses input that the output overwrites, or may. zlib writes output while it still has input to read, so
    /// what it would then read depends on how far ahead it had read.
    let private requireDisjoint
        (ctx : NativeCallContext)
        (operation : string)
        (input : ManagedPointerSource)
        (inputLength : int64)
        (output : ManagedPointerSource)
        (outputLength : int64)
        (state : IlMachineState)
        : unit
        =
        if mayOverlap ctx state (input, inputLength) (output, outputLength) then
            failwith
                $"%s{operation}: refusing input that the output overwrites, or that PawPrint cannot tell apart from it. zlib writes output before it has read all its input, so the answer would depend on how far ahead it reads. The input is %d{inputLength} bytes at %O{input}, and the output buffer %d{outputLength} bytes at %O{output}."

    let private answer (code : int) (ctx : NativeCallContext) (state : IlMachineState) : NativeHandlerResult =
        state
        |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim code)) ctx.Thread
        |> NativeHandlerResult.completed

    let private inflateInit (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let concreteTypes = state.TypeSystem.ConcreteTypes
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CompressionNative_InflateInit2_(PAL_ZStream* stream, int32_t windowBits)`
        | [ ConcretePointer declared ; ConcretePrimitive concreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "CompressionNative_InflateInit2_"
            let stream, state = streamArgument ctx operation declared instruction.Arguments.[0]
            let windowBits = NativeCall.int32Argument operation instruction.Arguments.[1]

            // The shim allocates the `z_stream` whatever `internalState` held, and leaves it allocated
            // when zlib refuses `windowBits`.
            let pointer, state =
                IlMachineState.allocateNativeMemory
                    MemoryBlockInitialization.Uninitialized
                    NativeBlockAlignment.malloc
                    ZStreamBytes
                    state

            let zlibStream, code =
                match InflateParameters.ofWindowBits windowBits with
                | Some parameters -> ZLibStream.Inflating (Inflate.start parameters), 0
                | None -> ZLibStream.Uninitialised, StreamErrorCode

            state
            |> withRegistry (ZLibStreamRegistry.set (blockOf operation pointer) zlibStream state.ZLibStreams)
            |> storeOutcome ctx stream None [ InternalStateOffset, pointerValue pointer ]
            |> answer code ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (ZStream*, int)"

    let private inflateReset (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let concreteTypes = state.TypeSystem.ConcreteTypes
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CompressionNative_InflateReset2_(PAL_ZStream* stream, int32_t windowBits)`
        | [ ConcretePointer declared ; ConcretePrimitive concreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "CompressionNative_InflateReset2_"
            let stream, state = streamArgument ctx operation declared instruction.Arguments.[0]
            let windowBits = NativeCall.int32Argument operation instruction.Arguments.[1]

            match streamOf ctx stream state, InflateParameters.ofWindowBits windowBits with
            | (_, ZLibStream.Uninitialised), _ -> state |> storeOutcome ctx stream None [] |> answer StreamErrorCode ctx
            | (_, ZLibStream.Inflating inflater), None ->
                state
                |> storeOutcome ctx stream (Inflate.message inflater) []
                |> answer StreamErrorCode ctx
            | (block, ZLibStream.Inflating _), Some parameters ->
                state
                |> withRegistry (
                    ZLibStreamRegistry.set block (ZLibStream.Inflating (Inflate.start parameters)) state.ZLibStreams
                )
                |> storeOutcome ctx stream None []
                |> answer 0 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (ZStream*, int)"

    let private inflateEnd (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CompressionNative_InflateEnd(PAL_ZStream* stream)`
        | [ ConcretePointer declared ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "CompressionNative_InflateEnd"
            let stream, state = streamArgument ctx operation declared instruction.Arguments.[0]
            let block, zlibStream = streamOf ctx stream state

            let code =
                match zlibStream with
                | ZLibStream.Uninitialised -> StreamErrorCode
                | ZLibStream.Inflating _ -> 0

            // The shim frees the `z_stream` whatever zlib answers, and does not copy `msg` back, so
            // the guest's still says what the last call left there.
            state
            |> IlMachineState.freeNativeMemory block
            |> withRegistry (ZLibStreamRegistry.remove block state.ZLibStreams)
            |> fun state -> storeField ctx stream state (InternalStateOffset, pointerValue ManagedPointerSource.Null)
            |> answer code ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (ZStream*)"

    /// How many bytes there are from `pointer` to the end of the storage it names, or `None` if PawPrint cannot tell.
    let private roomAt (ctx : NativeCallContext) (pointer : BufferPointer) (state : IlMachineState) : int64 option =
        match pointer with
        | BufferPointer.RawAddress _
        | BufferPointer.Symbolic _
        | BufferPointer.Unstatable _ -> Some 0L
        | BufferPointer.Storage _ ->
            BufferPointer.dereferenceable pointer
            |> Option.bind (fun storage -> StorageLocation.bytesFrom ctx.BaseClassTypes state storage)

    let private inflate (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CompressionNative_Inflate(PAL_ZStream* stream, int32_t flush)`
        | [ ConcretePointer declared ; NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32 ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "CompressionNative_Inflate"
            let stream, state = streamArgument ctx operation declared instruction.Arguments.[0]
            let flush = NativeCall.int32Argument operation instruction.Arguments.[1]
            let block, zlibStream = streamOf ctx stream state
            let nextIn = loadPointer ctx stream NextInOffset "nextIn" state
            let nextOut = loadPointer ctx stream NextOutOffset "nextOut" state
            let availableIn = loadUInt32 ctx stream AvailableInOffset state
            let availableOut = loadUInt32 ctx stream AvailableOutOffset state

            match zlibStream with
            | ZLibStream.Uninitialised -> state |> storeOutcome ctx stream None [] |> answer StreamErrorCode ctx
            | ZLibStream.Inflating inflater when isNull nextOut || (isNull nextIn && availableIn <> 0u) ->
                state
                |> storeOutcome ctx stream (Inflate.message inflater) []
                |> answer StreamErrorCode ctx
            | ZLibStream.Inflating inflater ->

            if flush = BlockFlush || flush = TreesFlush then
                failwith
                    $"%s{operation}: refusing flush %d{flush} (Z_BLOCK or Z_TREES), which stops at a block's boundary. CoreLib's FlushCode has neither, so this is a hand-rolled P/Invoke."

            let byteType =
                NativeCall.requiredByteConcreteType operation ctx.BaseClassTypes state

            let advance (count : int64) (pointer : ManagedPointerSource) : ManagedPointerSource =
                ManagedPointerByteView.addByteOffset state byteType (Checked.int count) pointer

            // Only the bytes zlib consumes are read, so an `availIn` that promises more input than the buffer
            // holds is noticed only if zlib would have run out of the buffer.
            let read (index : int64) : byte =
                let source = NativeSystemNative.requireUnscreenedStorage operation "nextIn" nextIn
                (NativeSystemNative.readBytesThrough ctx operation (advance index source) 1 state).[0]

            // `availOut` may promise more room than the buffer has. The write below refuses output that does not fit,
            // and one byte too many is enough for that, so nothing beyond it need be inflated.
            let outputLimit =
                match roomAt ctx nextOut state with
                | Some room when room < int64<uint32> availableOut -> uint32<int64> room + 1u
                | Some _
                | None -> availableOut

            let outcome =
                Inflate.run (flush = FinishFlush) read availableIn outputLimit inflater

            let state =
                state
                |> withRegistry (ZLibStreamRegistry.set block (ZLibStream.Inflating outcome.State) state.ZLibStreams)

            let input =
                if outcome.Consumed = 0L then
                    None
                else
                    Some (NativeSystemNative.requireUnscreenedStorage operation "nextIn" nextIn)

            let output =
                if outcome.Output.IsEmpty then
                    None
                else
                    Some (NativeSystemNative.requireUnscreenedStorage operation "nextOut" nextOut)

            // The whole of the output buffer is compared, and not only what was written: zlib may write past that, by
            // an amount that depends on the CPU.
            match output with
            | Some output when
                mayOverlap
                    ctx
                    state
                    (ManagedPointerSource.Byref stream.Address, int64<int> PalStreamBytes)
                    (output, int64<uint32> availableOut)
                ->
                failwith
                    $"%s{operation}: refusing output that overwrites the stream, or that PawPrint cannot tell apart from it. The shim stores to the stream's fields after zlib has written the output, but not to all of them. The output buffer is %d{availableOut} bytes at %O{output}, and the stream %d{PalStreamBytes} bytes at %O{stream.Address}."
            | _ -> ()

            match input, output with
            | Some input, Some output ->
                requireDisjoint ctx operation input outcome.Consumed output (int64<uint32> availableOut) state
            | _ -> ()

            let state =
                match output with
                | None -> state
                | Some output -> NativeSystemNative.writeBytesThrough ctx operation output outcome.Output state

            // The fields that zlib did not change keep their values. The shim stores them again, which nothing can
            // see, because the output did not overwrite them.
            let moved =
                [
                    match input with
                    | None -> ()
                    | Some input ->
                        NextInOffset, pointerValue (advance outcome.Consumed input)
                        AvailableInOffset, uint32Value (availableIn - uint32<int64> outcome.Consumed)

                    match output with
                    | None -> ()
                    | Some output ->
                        NextOutOffset, pointerValue (advance (int64<int> outcome.Output.Length) output)
                        AvailableOutOffset, uint32Value (availableOut - uint32<int> outcome.Output.Length)
                ]

            let code =
                match outcome.Code with
                | InflateCode.Ok -> 0
                | InflateCode.StreamEnd -> 1
                | InflateCode.NeedDictionary -> 2
                | InflateCode.DataError -> -3
                | InflateCode.BufferError -> -5

            state
            |> storeOutcome ctx stream (Inflate.message outcome.State) moved
            |> answer code ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (ZStream*, int)"

    /// The `libSystem.IO.Compression.Native` entry points this module implements, keyed by the
    /// native each implements.
    let handlers : (NativeIdentity * KeyedNativeHandler) list =
        [
            NativeIdentity.PInvoke (Library, "CompressionNative_Crc32"), crc32
            NativeIdentity.PInvoke (Library, "CompressionNative_InflateInit2_"), inflateInit
            NativeIdentity.PInvoke (Library, "CompressionNative_Inflate"), inflate
            NativeIdentity.PInvoke (Library, "CompressionNative_InflateReset2_"), inflateReset
            NativeIdentity.PInvoke (Library, "CompressionNative_InflateEnd"), inflateEnd
        ]
