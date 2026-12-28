namespace WoofWare.PawPrint

open System
open System.Buffers.Binary
open System.Collections.Immutable
open WoofWare.PosixKernel

/// `libSystem.IO.Compression.Native`, the shim `System.IO.Compression` calls: zlib's entry points
/// (`CompressionNative_*`, `pal_zlib.c`), and those of Brotli's decoder, which the shim exports as Brotli defines
/// them. `NativeZstandard` has Zstandard's.
///
/// Unlike OpenSSL's, the libraries under this shim are facts about the runtime rather than about the
/// machine: Microsoft's builds of it link the zlib-ng and the Brotli in the runtime's own source tree, which are
/// 2.2.5 and 1.1.0 in both supported runtimes.
[<RequireQualifiedAccess>]
module NativeCompression =
    /// What the guest's stream offered to a call of `inflate` or `deflate`, and what the call did with it.
    type private ZLibTransfer =
        {
            NextIn : BufferPointer
            AvailableIn : uint32
            Consumed : int64
            NextOut : BufferPointer
            AvailableOut : uint32
            Output : ImmutableArray<byte>
            /// How many bytes from `NextOut` on the call may have written, which is no fewer than it output.
            MayWrite : int64
        }

    [<Literal>]
    let private Library = "libSystem.IO.Compression.Native"

    /// Stops a call of `operation`, which .NET 10's library does not export.
    let internal refuseMissingExport (operation : string) : 'a =
        failwith
            $"%s{operation}: .NET 10's %s{Library} exports no such function, so a real process's P/Invoke of it throws EntryPointNotFoundException; PawPrint does not raise that"

    let private zlibVersion (ctx : NativeCallContext) : ZlibVersion =
        EmulatedRuntime.ofCoreLib ctx.BaseClassTypes.Corelib |> CompressionVersions.zlib

    let private brotliVersion (ctx : NativeCallContext) : BrotliVersion =
        EmulatedRuntime.ofCoreLib ctx.BaseClassTypes.Corelib
        |> CompressionVersions.brotli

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

    /// What zlib says of `StreamErrorCode`.
    [<Literal>]
    let private StreamErrorMessage = "stream error"

    [<Literal>]
    let private DataErrorCode = -3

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

    let private fieldSize (offset : int) : int =
        if offset < AvailableInOffset then 8 else 4

    let private loadPointer
        (ctx : NativeCallContext)
        (stream : GuestStruct)
        (offset : int)
        (name : string)
        (state : IlMachineState)
        : BufferPointer
        =
        GuestStruct.load ctx stream offset (fieldSize offset) state
        |> NativeSystemNative.bufferPointerArgument stream.Operation name

    let private loadUInt32
        (ctx : NativeCallContext)
        (stream : GuestStruct)
        (offset : int)
        (state : IlMachineState)
        : uint32
        =
        let bytes =
            GuestStruct.load ctx stream offset (fieldSize offset) state |> CliType.ToBytes

        BinaryPrimitives.ReadUInt32LittleEndian (ReadOnlySpan<byte> bytes)

    let internal pointerValue (pointer : ManagedPointerSource) : EvalStackValue =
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
    let internal blockOf (operation : string) (pointer : ManagedPointerSource) : NativeMemoryBlockId =
        match NativeCall.tryResolveNativeHeapFreeTarget pointer with
        | Ok (Some block) -> block
        | Ok None
        | Error _ -> failwith $"BUG: %s{operation} allocated a native block, and got %O{pointer}"

    /// The address of a message that this library has as a constant, such as what the shim stores as a stream's `msg`.
    /// Null if there is none.
    let internal messageValue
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
        (stream : GuestStruct)
        (message : string option)
        (values : (int * EvalStackValue) list)
        (state : IlMachineState)
        : IlMachineState
        =
        let message, state = messageValue stream.Operation message state

        (state, (MessageOffset, message) :: values)
        ||> List.fold (fun state (offset, value) -> GuestStruct.store ctx stream offset (fieldSize offset) value state)

    /// The `z_stream` that the guest's `stream` holds as its `internalState`. Refuses one that names no `z_stream`,
    /// because the shim dereferences it without a check.
    let private streamOf
        (ctx : NativeCallContext)
        (stream : GuestStruct)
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
        : GuestStruct * IlMachineState
        =
        GuestStruct.ofArgument
            ctx
            operation
            "stream"
            "the shim's PAL_ZStream"
            "ZLibNative.ZStream"
            PalStreamBytes
            declared
            argument
            ctx.State

    let internal isNull (pointer : BufferPointer) : bool =
        match pointer with
        | BufferPointer.RawAddress 0UL -> true
        | BufferPointer.RawAddress _
        | BufferPointer.Storage _
        | BufferPointer.Symbolic _
        | BufferPointer.Unstatable _ -> false

    /// Whether some byte is in both of two ranges, each its first byte and its length. True also of ranges of one
    /// container that PawPrint cannot tell apart.
    let internal mayOverlap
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
                $"%s{operation}: refusing input that the output overwrites, or that PawPrint cannot tell apart from it. zlib writes output before it has read all its input, so the answer would depend on how far ahead it reads. The input is %d{inputLength} bytes at %O{input}, and the output up to %d{outputLength} bytes at %O{output}."

    let internal answer (code : int) (ctx : NativeCallContext) (state : IlMachineState) : NativeHandlerResult =
        state
        |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim code)) ctx.Thread
        |> NativeHandlerResult.completed

    /// Refuses a stream that was initialised for the other direction. `does` says which.
    let private refuseOtherKind (operation : string) (does : string) : 'a =
        failwith
            $"%s{operation}: refusing a stream that %s{does}. zlib would read the state of one kind of stream as the other, so the answer would depend on how both are laid out. CoreLib does not do this, so this is a hand-rolled P/Invoke."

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
                match ZLibArguments.inflateFormat windowBits with
                | Some format -> ZLibStream.Inflating (Inflate.start (zlibVersion ctx) format), 0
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

            match streamOf ctx stream state, ZLibArguments.inflateFormat windowBits with
            | (_, ZLibStream.Uninitialised), _ -> state |> storeOutcome ctx stream None [] |> answer StreamErrorCode ctx
            | (_, ZLibStream.Deflating _), _ -> refuseOtherKind operation "compresses"
            | (_, ZLibStream.Inflating inflater), None ->
                state
                |> storeOutcome ctx stream (Inflate.message inflater) []
                |> answer StreamErrorCode ctx
            | (block, ZLibStream.Inflating _), Some format ->
                state
                |> withRegistry (
                    ZLibStreamRegistry.set
                        block
                        (ZLibStream.Inflating (Inflate.start (zlibVersion ctx) format))
                        state.ZLibStreams
                )
                |> storeOutcome ctx stream None []
                |> answer 0 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (ZStream*, int)"

    /// The shim's function `operation`, which frees a stream. `finish` is what zlib answers about the stream.
    let private endStream
        (operation : string)
        (finish : string -> ZLibStream -> int)
        (ctx : NativeCallContext)
        : NativeHandlerResult
        =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CompressionNative_InflateEnd(PAL_ZStream* stream)`, and `CompressionNative_DeflateEnd`.
        | [ ConcretePointer declared ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let stream, state = streamArgument ctx operation declared instruction.Arguments.[0]
            let block, zlibStream = streamOf ctx stream state
            let code = finish operation zlibStream

            // The shim frees the `z_stream` whatever zlib answers, and does not copy `msg` back, so
            // the guest's still says what the last call left there.
            state
            |> IlMachineState.freeNativeMemory block
            |> withRegistry (ZLibStreamRegistry.remove block state.ZLibStreams)
            |> GuestStruct.store ctx stream InternalStateOffset 8 (pointerValue ManagedPointerSource.Null)
            |> answer code ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (ZStream*)"

    /// How many bytes there are from `pointer` to the end of the storage it names, or `None` if PawPrint cannot tell.
    let internal roomAt (ctx : NativeCallContext) (pointer : BufferPointer) (state : IlMachineState) : int64 option =
        match pointer with
        | BufferPointer.RawAddress _
        | BufferPointer.Symbolic _
        | BufferPointer.Unstatable _ -> Some 0L
        | BufferPointer.Storage _ ->
            BufferPointer.dereferenceable pointer
            |> Option.bind (fun storage -> StorageLocation.bytesFrom ctx.BaseClassTypes state storage)

    /// The address `count` bytes on from `pointer`.
    let private advance
        (ctx : NativeCallContext)
        (operation : string)
        (state : IlMachineState)
        (count : int64)
        (pointer : ManagedPointerSource)
        : ManagedPointerSource
        =
        let byteType =
            NativeCall.requiredByteConcreteType operation ctx.BaseClassTypes state

        ManagedPointerByteView.addByteOffset state byteType (Checked.int count) pointer

    /// The guest's `size` bytes at `pointer`, which `name` describes, and how far from there has been read by then. Only what is
    /// asked for is read, so a size that promises more than the buffer holds is noticed only if that is needed, and `pointer`
    /// is looked at only if something is.
    let internal inputFrom
        (ctx : NativeCallContext)
        (operation : string)
        (name : string)
        (pointer : Lazy<BufferPointer>)
        (size : uint64)
        (state : IlMachineState)
        : ByteSource * int64 ref
        =
        let read = ref 0L

        ByteSource.create
            size
            (fun position count ->
                read.Value <- max read.Value (position + int64<int> count)

                let source =
                    NativeSystemNative.requireUnscreenedStorage operation name pointer.Value

                NativeSystemNative.readBytesThrough
                    ctx
                    operation
                    (advance ctx operation state position source)
                    count
                    state
            ),
        read

    /// Write what a call output, store in the guest's stream how far the call got, and store `message` as its `msg`.
    let private storeTransfer
        (ctx : NativeCallContext)
        (stream : GuestStruct)
        (transfer : ZLibTransfer)
        (message : string option)
        (state : IlMachineState)
        : IlMachineState
        =
        let operation = stream.Operation

        let input =
            if transfer.Consumed = 0L then
                None
            else
                Some (NativeSystemNative.requireUnscreenedStorage operation "nextIn" transfer.NextIn)

        let output =
            if transfer.Output.IsEmpty then
                None
            else
                Some (NativeSystemNative.requireUnscreenedStorage operation "nextOut" transfer.NextOut)

        match output with
        | Some output when
            mayOverlap
                ctx
                state
                (ManagedPointerSource.Byref stream.Address, int64<int> PalStreamBytes)
                (output, transfer.MayWrite)
            ->
            failwith
                $"%s{operation}: refusing output that overwrites the stream, or that PawPrint cannot tell apart from it. The shim stores to the stream's fields after zlib has written the output, but not to all of them. The output is up to %d{transfer.MayWrite} bytes at %O{output}, and the stream %d{PalStreamBytes} bytes at %O{stream.Address}."
        | _ -> ()

        match input, output with
        | Some input, Some output ->
            requireDisjoint ctx operation input transfer.Consumed output transfer.MayWrite state
        | _ -> ()

        let state =
            match output with
            | None -> state
            | Some output -> NativeSystemNative.writeBytesThrough ctx operation output transfer.Output state

        // The fields that zlib did not change keep their values. The shim stores them again, which nothing can see,
        // because the output did not overwrite them.
        let moved =
            [
                match input with
                | None -> ()
                | Some input ->
                    NextInOffset, pointerValue (advance ctx operation state transfer.Consumed input)
                    AvailableInOffset, uint32Value (transfer.AvailableIn - uint32<int64> transfer.Consumed)

                match output with
                | None -> ()
                | Some output ->
                    let written = transfer.Output.Length
                    NextOutOffset, pointerValue (advance ctx operation state (int64<int> written) output)
                    AvailableOutOffset, uint32Value (transfer.AvailableOut - uint32<int> written)
            ]

        storeOutcome ctx stream message moved state

    let private inflateEnd (ctx : NativeCallContext) : NativeHandlerResult =
        endStream
            "CompressionNative_InflateEnd"
            (fun operation zlibStream ->
                match zlibStream with
                | ZLibStream.Uninitialised -> StreamErrorCode
                | ZLibStream.Deflating _ -> refuseOtherKind operation "compresses"
                | ZLibStream.Inflating _ -> 0
            )
            ctx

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
            | ZLibStream.Deflating _ -> refuseOtherKind operation "compresses"
            | ZLibStream.Inflating inflater when isNull nextOut || (isNull nextIn && availableIn <> 0u) ->
                state
                |> storeOutcome ctx stream (Inflate.message inflater) []
                |> answer StreamErrorCode ctx
            | ZLibStream.Inflating inflater ->

            if flush = BlockFlush || flush = TreesFlush then
                failwith
                    $"%s{operation}: refusing flush %d{flush} (Z_BLOCK or Z_TREES), which stops at a block's boundary. CoreLib's FlushCode has neither, so this is a hand-rolled P/Invoke."

            let input, _ =
                inputFrom ctx operation "nextIn" (lazy nextIn) (uint64<uint32> availableIn) state

            // `availOut` may promise more room than the buffer has. The write below refuses output that does not fit,
            // and one byte too many is enough for that, so nothing beyond it need be inflated.
            let outputLimit =
                match roomAt ctx nextOut state with
                | Some room when room < int64<uint32> availableOut -> uint32<int64> room + 1u
                | Some _
                | None -> availableOut

            let outcome = Inflate.run (flush = FinishFlush) input outputLimit inflater

            let code =
                match outcome.Code with
                | InflateCode.Ok -> 0
                | InflateCode.StreamEnd -> 1
                | InflateCode.NeedDictionary -> 2
                | InflateCode.DataError -> DataErrorCode
                | InflateCode.BufferError -> -5

            state
            |> withRegistry (ZLibStreamRegistry.set block (ZLibStream.Inflating outcome.State) state.ZLibStreams)
            |> storeTransfer
                ctx
                stream
                {
                    NextIn = nextIn
                    AvailableIn = availableIn
                    Consumed = outcome.Consumed
                    NextOut = nextOut
                    AvailableOut = availableOut
                    Output = outcome.Output
                    // zlib may write past the end of its output, by an amount that depends on the CPU.
                    MayWrite = int64<uint32> availableOut
                }
                (Inflate.message outcome.State)
            |> answer code ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (ZStream*, int)"

    let private deflateInit (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let concreteTypes = state.TypeSystem.ConcreteTypes
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CompressionNative_DeflateInit2_(PAL_ZStream* stream, int32_t level, int32_t method, int32_t windowBits,
        // int32_t memLevel, int32_t strategy)`
        | [ ConcretePointer declared
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32
            ConcretePrimitive concreteTypes PrimitiveType.Int32
            ConcretePrimitive concreteTypes PrimitiveType.Int32
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32 ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "CompressionNative_DeflateInit2_"
            let stream, state = streamArgument ctx operation declared instruction.Arguments.[0]

            let argument (index : int) : int =
                NativeCall.int32Argument operation instruction.Arguments.[index]

            let build =
                match SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform with
                | SimulatedUnixFlavour.Darwin -> DeflateBuild.Apple
                | SimulatedUnixFlavour.Linux -> DeflateBuild.Unix

            let level = argument 1
            let strategy = argument 5

            let parameters =
                ZLibArguments.deflateSettings level (argument 2) (argument 3) (argument 4) strategy
                |> Option.map (DeflateParameters.create (zlibVersion ctx))

            let zlibStream, code =
                match parameters with
                | Some (Ok parameters) -> ZLibStream.Deflating (Deflate.start build parameters, None), 0
                | None
                | Some (Error DeflateSettingsError.LevelOutOfRange)
                | Some (Error DeflateSettingsError.MemoryLevelOutOfRange)
                | Some (Error DeflateSettingsError.WindowTooSmall) -> ZLibStream.Uninitialised, StreamErrorCode
                | Some (Error DeflateSettingsError.LevelNotImplemented) ->
                    failwith
                        $"TODO: %s{operation}: PawPrint does not implement zlib's compressor at level %d{level} with strategy %d{strategy}, but only at levels 0 to 8, and at level 9 (CompressionLevel.SmallestSize) with strategies 2 (Z_HUFFMAN_ONLY) and 3 (Z_RLE)"

            // As for `inflateInit`, the shim allocates the `z_stream` whatever zlib makes of the arguments.
            let pointer, state =
                IlMachineState.allocateNativeMemory
                    MemoryBlockInitialization.Uninitialized
                    NativeBlockAlignment.malloc
                    ZStreamBytes
                    state

            state
            |> withRegistry (ZLibStreamRegistry.set (blockOf operation pointer) zlibStream state.ZLibStreams)
            |> storeOutcome ctx stream None [ InternalStateOffset, pointerValue pointer ]
            |> answer code ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (ZStream*, int, int, int, int, int)"

    let private deflateEnd (ctx : NativeCallContext) : NativeHandlerResult =
        endStream
            "CompressionNative_DeflateEnd"
            (fun operation zlibStream ->
                match zlibStream with
                | ZLibStream.Uninitialised -> StreamErrorCode
                | ZLibStream.Inflating _ -> refuseOtherKind operation "decompresses"
                | ZLibStream.Deflating (deflater, _) -> if Deflate.isUnfinished deflater then DataErrorCode else 0
            )
            ctx

    let private deflateReset (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CompressionNative_DeflateReset(PAL_ZStream* stream)`
        | [ ConcretePointer declared ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "CompressionNative_DeflateReset"

            match EmulatedRuntime.ofCoreLib ctx.BaseClassTypes.Corelib with
            | EmulatedRuntime.Net10 -> refuseMissingExport operation
            | EmulatedRuntime.Net11 ->

            let stream, state = streamArgument ctx operation declared instruction.Arguments.[0]

            match streamOf ctx stream state with
            | _, ZLibStream.Uninitialised -> state |> storeOutcome ctx stream None [] |> answer StreamErrorCode ctx
            | _, ZLibStream.Inflating _ -> refuseOtherKind operation "decompresses"
            | block, ZLibStream.Deflating (deflater, _) ->
                state
                |> withRegistry (
                    ZLibStreamRegistry.set block (ZLibStream.Deflating (Deflate.reset deflater, None)) state.ZLibStreams
                )
                |> storeOutcome ctx stream None []
                |> answer 0 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (ZStream*)"

    let private deflate (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CompressionNative_Deflate(PAL_ZStream* stream, int32_t flush)`
        | [ ConcretePointer declared ; NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32 ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "CompressionNative_Deflate"
            let stream, state = streamArgument ctx operation declared instruction.Arguments.[0]
            let flush = NativeCall.int32Argument operation instruction.Arguments.[1]
            let block, zlibStream = streamOf ctx stream state
            let nextIn = loadPointer ctx stream NextInOffset "nextIn" state
            let nextOut = loadPointer ctx stream NextOutOffset "nextOut" state
            let availableIn = loadUInt32 ctx stream AvailableInOffset state
            let availableOut = loadUInt32 ctx stream AvailableOutOffset state

            match zlibStream, ZLibArguments.deflateFlush flush with
            | ZLibStream.Inflating _, _ -> refuseOtherKind operation "decompresses"
            | ZLibStream.Uninitialised, _ -> state |> storeOutcome ctx stream None [] |> answer StreamErrorCode ctx
            | ZLibStream.Deflating (_, message), None ->
                state |> storeOutcome ctx stream message [] |> answer StreamErrorCode ctx
            | ZLibStream.Deflating (deflater, _), Some _ when isNull nextOut || (isNull nextIn && availableIn <> 0u) ->
                let message = Some StreamErrorMessage

                state
                |> withRegistry (
                    ZLibStreamRegistry.set block (ZLibStream.Deflating (deflater, message)) state.ZLibStreams
                )
                |> storeOutcome ctx stream message []
                |> answer StreamErrorCode ctx
            | ZLibStream.Deflating (deflater, message), Some flush ->

            let input, _ =
                inputFrom ctx operation "nextIn" (lazy nextIn) (uint64<uint32> availableIn) state

            let outcome = Deflate.run flush input availableOut deflater

            // A call that succeeds leaves the message of one that did not.
            let code, message =
                match outcome.Code with
                | DeflateCode.Ok -> 0, message
                | DeflateCode.StreamEnd -> 1, message
                | DeflateCode.StreamError -> StreamErrorCode, Some StreamErrorMessage
                | DeflateCode.BufferError -> -5, Some "buffer error"

            state
            |> withRegistry (
                ZLibStreamRegistry.set block (ZLibStream.Deflating (outcome.State, message)) state.ZLibStreams
            )
            |> storeTransfer
                ctx
                stream
                {
                    NextIn = nextIn
                    AvailableIn = availableIn
                    Consumed = outcome.Consumed
                    NextOut = nextOut
                    AvailableOut = availableOut
                    Output = outcome.Output
                    MayWrite = int64<int> outcome.Output.Length
                }
                message
            |> answer code ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (ZStream*, int)"

    let private withBrotliDecoders
        (decoders : ImmutableDictionary<NativeMemoryBlockId, BrotliContext>)
        (state : IlMachineState)
        : IlMachineState
        =
        { state with
            Handles =
                { state.Handles with
                    BrotliDecoders = decoders
                }
        }

    /// The decoder that the guest's `argument` points to. Refuses one that points to no decoder, because Brotli
    /// dereferences it without a check.
    let private brotliDecoderArgument
        (operation : string)
        (argument : CliType)
        (state : IlMachineState)
        : NativeMemoryBlockId * BrotliContext
        =
        let pointer = NativeSystemNative.bufferPointerArgument operation "state" argument

        let decoder =
            match
                BufferPointer.dereferenceable pointer
                |> Option.map NativeCall.tryResolveNativeHeapFreeTarget
            with
            | Some (Ok (Some block)) when NativeMemoryPool.isLive block state.Kernel.NativeMemoryPool ->
                match state.BrotliDecoders.TryGetValue block with
                | true, decoder -> Some (block, decoder)
                | false, _ -> None
            | _ -> None

        match decoder with
        | Some decoder -> decoder
        | None ->
            failwith
                $"%s{operation}: refusing %O{pointer}, which is not a decoder that BrotliDecoderCreateInstance returned and that is still allocated. Brotli dereferences it without a check, so a real run would read memory that holds no decoder."

    /// A `size_t` that the guest passes the address of.
    let private loadSize
        (ctx : NativeCallContext)
        (operation : string)
        (cell : ManagedPointerSource)
        (state : IlMachineState)
        : uint64
        =
        let bytes = NativeSystemNative.readBytesThrough ctx operation cell 8 state
        BinaryPrimitives.ReadUInt64LittleEndian (bytes.AsSpan ())

    let private storeSize
        (ctx : NativeCallContext)
        (operation : string)
        (cell : ManagedPointerSource)
        (value : uint64)
        (state : IlMachineState)
        : IlMachineState
        =
        let bytes = Array.zeroCreate<byte> 8
        BinaryPrimitives.WriteUInt64LittleEndian (Span<byte> bytes, value)
        NativeSystemNative.writeBytesThrough ctx operation cell (ImmutableArray.CreateRange bytes) state

    /// Refuses ranges of the guest's memory of which two overlap, or may. `library` stores to its size and pointer
    /// cells, and to the output, while it still has input to read, so the answer would depend on the order in which it
    /// does so.
    let internal requireApart
        (library : string)
        (ctx : NativeCallContext)
        (operation : string)
        (ranges : (string * ManagedPointerSource * int64) list)
        (state : IlMachineState)
        : unit
        =
        for index, (first, firstPointer, firstLength) in List.indexed ranges do
            for second, secondPointer, secondLength in List.skip (index + 1) ranges do
                if mayOverlap ctx state (firstPointer, firstLength) (secondPointer, secondLength) then
                    failwith
                        $"%s{operation}: refusing a call whose %s{first} (%d{firstLength} bytes at %O{firstPointer}) overlaps %s{second} (%d{secondLength} bytes at %O{secondPointer}), or that PawPrint cannot tell apart from it. The answer would depend on the order in which %s{library} reads and writes them."

    /// The bytes of a `size_t` or a pointer that the guest passes the address of.
    let private cellRange (name : string, cell : ManagedPointerSource) : string * ManagedPointerSource * int64 =
        name, cell, 8L

    /// `BrotliDecoder.run` between the guest's buffers, refusing input or output that overlaps the other or any of
    /// `cells`, or `cells` that overlap each other. The decoder afterwards, what the call did, and the machine with the
    /// output written.
    let private runBrotli
        (ctx : NativeCallContext)
        (operation : string)
        (input : Lazy<BufferPointer>)
        (availableIn : uint64)
        (output : BufferPointer)
        (availableOut : uint64)
        (cells : (string * ManagedPointerSource) list)
        (decoder : BrotliDecoderState)
        (state : IlMachineState)
        : BrotliOutcome * IlMachineState
        =
        let given, read = inputFrom ctx operation "the input" input availableIn state

        // As for `inflate`: one byte more than fits is enough for the write below to refuse.
        let outputLimit =
            match roomAt ctx output state with
            | Some room -> min availableOut (uint64<int64> room + 1UL)
            | None -> availableOut

        let outcome =
            match BrotliDecoder.run given outputLimit decoder with
            | Ok outcome -> outcome
            | Error undecidable -> failwith $"%s{operation}: refusing %s{BrotliUndecidable.describe undecidable}"

        let ranges =
            [
                yield! List.map cellRange cells

                // It may have read a little more than it says it consumed, or, if it failed, much more.
                if read.Value > 0L then
                    "the input it read",
                    NativeSystemNative.requireUnscreenedStorage operation "the input" input.Value,
                    read.Value

                if not outcome.Output.IsEmpty then
                    "the output",
                    NativeSystemNative.requireUnscreenedStorage operation "the output" output,
                    int64<int> outcome.Output.Length
            ]

        requireApart "Brotli" ctx operation ranges state

        if outcome.Output.IsEmpty then
            outcome, state
        else
            let output =
                NativeSystemNative.requireUnscreenedStorage operation "the output" output

            outcome, NativeSystemNative.writeBytesThrough ctx operation output outcome.Output state

    let private brotliDecoderCreateInstance (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let concreteTypes = state.TypeSystem.ConcreteTypes
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `BrotliDecoderState* BrotliDecoderCreateInstance(brotli_alloc_func, brotli_free_func, void* opaque)`
        | [ ConcreteIntPtr concreteTypes ; ConcreteIntPtr concreteTypes ; ConcreteIntPtr concreteTypes ],
          MethodReturnType.Returns (ConcreteIntPtr concreteTypes) ->
            let operation = "BrotliDecoderCreateInstance"

            let isGiven (name : string) (argument : CliType) : bool =
                not (isNull (NativeSystemNative.bufferPointerArgument operation name argument))

            let answer, state =
                match isGiven "alloc" instruction.Arguments.[0], isGiven "free" instruction.Arguments.[1] with
                | false, false ->
                    let pointer, state =
                        IlMachineState.allocateNativeMemory
                            MemoryBlockInitialization.Uninitialized
                            NativeBlockAlignment.malloc
                            0
                            state

                    let decoders =
                        state.BrotliDecoders.SetItem (
                            blockOf operation pointer,
                            {
                                Decoder = BrotliDecoder.start (brotliVersion ctx)
                                HadBadArguments = false
                            }
                        )

                    pointer, withBrotliDecoders decoders state
                // Brotli takes both or neither.
                | true, false
                | false, true -> ManagedPointerSource.Null, state
                | true, true ->
                    failwith
                        $"%s{operation}: refusing a guest's own allocator, which Brotli would call back. CoreLib passes none, so this is a hand-rolled P/Invoke."

            state
            |> IlMachineState.pushToEvalStack' (pointerValue answer) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "nint (nint, nint, nint)"

    let private brotliDecoderDestroyInstance (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `void BrotliDecoderDestroyInstance(BrotliDecoderState* state)`
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ], MethodReturnType.Void ->
            let operation = "BrotliDecoderDestroyInstance"
            let argument = instruction.Arguments.[0]

            if isNull (NativeSystemNative.bufferPointerArgument operation "state" argument) then
                state |> NativeHandlerResult.completed
            else

            let block, _ = brotliDecoderArgument operation argument state

            state
            |> IlMachineState.freeNativeMemory block
            |> withBrotliDecoders (state.BrotliDecoders.Remove block)
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "void (nint)"

    let private brotliDecoderIsFinished (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `BROTLI_BOOL BrotliDecoderIsFinished(const BrotliDecoderState* state)`
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let _, context =
                brotliDecoderArgument "BrotliDecoderIsFinished" instruction.Arguments.[0] state

            let isFinished =
                if context.HadBadArguments then
                    // After an error Brotli has no output waiting, whatever it had before.
                    BrotliDecoder.isReadWhole context.Decoder
                else
                    BrotliDecoder.isFinished context.Decoder

            answer (if isFinished then 1 else 0) ctx state
        | _ -> NativeCall.refuseDeclaration ctx "int (nint)"

    let private brotliDecoderDecompressStream (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let concreteTypes = state.TypeSystem.ConcreteTypes
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `BrotliDecoderResult BrotliDecoderDecompressStream(BrotliDecoderState* state, size_t* available_in,
        // const uint8_t** next_in, size_t* available_out, uint8_t** next_out, size_t* total_out)`
        | [ ConcreteIntPtr concreteTypes
            ConcretePointer (ConcreteUIntPtr concreteTypes)
            ConcretePointer (ConcretePointer (ConcretePrimitive concreteTypes PrimitiveType.Byte))
            ConcretePointer (ConcreteUIntPtr concreteTypes)
            ConcretePointer (ConcretePointer (ConcretePrimitive concreteTypes PrimitiveType.Byte))
            ConcretePointer (ConcreteUIntPtr concreteTypes) ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "BrotliDecoderDecompressStream"
            let block, context = brotliDecoderArgument operation instruction.Arguments.[0] state
            let decoder = context.Decoder

            let cell (index : int) (name : string) : BufferPointer =
                NativeSystemNative.bufferPointerArgument operation name instruction.Arguments.[index]

            let required (index : int) (name : string) : string * ManagedPointerSource =
                name, cell index name |> NativeSystemNative.requireUnscreenedStorage operation name

            /// One that Brotli allows to be null.
            let optional (index : int) (name : string) : (string * ManagedPointerSource) option =
                let cell = cell index name

                if isNull cell then
                    None
                else
                    Some (name, NativeSystemNative.requireStorage operation name cell)

            // A pointer has no bytes here, so it is loaded and stored whole.
            let loadPointer (name : string, cell : ManagedPointerSource) : BufferPointer =
                ManagedPointerSource.requireAddressed cell
                |> IlMachineState.readManagedByrefAs
                    ctx.BaseClassTypes
                    state
                    (CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim 0L)))
                |> NativeSystemNative.bufferPointerArgument operation name

            /// Moves the pointer in `cell` on by `count` bytes, and takes that from the size in `sizeCell`.
            let advance
                (cell : string * ManagedPointerSource)
                (_, sizeCell : ManagedPointerSource)
                (size : uint64)
                (count : int64)
                (state : IlMachineState)
                : IlMachineState
                =
                if count = 0L then
                    state
                else

                let moved =
                    loadPointer cell
                    |> NativeSystemNative.requireUnscreenedStorage operation (fst cell)
                    |> ManagedPointerByteView.addByteOffset
                        state
                        (NativeCall.requiredByteConcreteType operation ctx.BaseClassTypes state)
                        (Checked.int count)

                IlMachineState.writeIndirectPrimitiveStore
                    ctx.BaseClassTypes
                    state
                    (ManagedPointerSource.requireAddressed (snd cell))
                    (CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.ofManagedPointer moved)))
                |> storeSize ctx operation sizeCell (size - uint64<int64> count)

            let availableInCell = required 1 "availableIn"
            let availableIn = loadSize ctx operation (snd availableInCell) state
            let totalOutCell = optional 5 "totalOut"

            let storeTotal (decoder : BrotliDecoderState) (state : IlMachineState) : IlMachineState =
                match totalOutCell with
                | None -> state
                | Some (_, cell) -> storeSize ctx operation cell (uint64<int64> (BrotliDecoder.totalOut decoder)) state

            // Brotli looks at no other argument of a call that it is bound to fail.
            if context.HadBadArguments || BrotliDecoder.hasFailed decoder then
                state |> storeTotal decoder |> answer 0 ctx
            else

            let availableOutCell = required 3 "availableOut"
            let availableOut = loadSize ctx operation (snd availableOutCell) state

            // Nor at this one if there is no room for output.
            let nextOutCell = if availableOut = 0UL then None else optional 4 "nextOut"

            let cells =
                [
                    availableInCell
                    availableOutCell
                    yield! Option.toList nextOutCell
                    yield! Option.toList totalOutCell
                ]

            requireApart "Brotli" ctx operation (List.map cellRange cells) state

            let nextOut =
                match nextOutCell with
                | Some cell -> loadPointer cell
                | None -> BufferPointer.RawAddress 0UL

            if availableOut > 0UL && isNull nextOut then
                state
                |> withBrotliDecoders (
                    state.BrotliDecoders.SetItem (
                        block,
                        { context with
                            HadBadArguments = true
                        }
                    )
                )
                |> storeTotal decoder
                |> answer 0 ctx
            else

            let nextInCell = required 2 "nextIn"

            let outcome, state =
                runBrotli
                    ctx
                    operation
                    (lazy (loadPointer nextInCell))
                    availableIn
                    nextOut
                    availableOut
                    (nextInCell :: cells)
                    decoder
                    state

            let result =
                match outcome.Result with
                | BrotliResult.Error -> 0
                | BrotliResult.Success -> 1
                | BrotliResult.NeedsMoreInput -> 2
                | BrotliResult.NeedsMoreOutput -> 3

            state
            |> withBrotliDecoders (
                state.BrotliDecoders.SetItem (
                    block,
                    { context with
                        Decoder = outcome.State
                    }
                )
            )
            |> advance nextInCell availableInCell availableIn outcome.Consumed
            |> (
                match nextOutCell with
                | None -> id
                | Some cell -> advance cell availableOutCell availableOut (int64<int> outcome.Output.Length)
            )
            |> storeTotal outcome.State
            |> answer result ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, nuint*, byte**, nuint*, byte**, nuint*)"

    let private brotliDecoderDecompress (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let concreteTypes = state.TypeSystem.ConcreteTypes
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `BrotliDecoderResult BrotliDecoderDecompress(size_t encoded_size, const uint8_t encoded_buffer[],
        // size_t* decoded_size, uint8_t decoded_buffer[])`
        | [ ConcreteUIntPtr concreteTypes
            ConcretePointer (ConcretePrimitive concreteTypes PrimitiveType.Byte)
            ConcretePointer (ConcreteUIntPtr concreteTypes)
            ConcretePointer (ConcretePrimitive concreteTypes PrimitiveType.Byte) ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "BrotliDecoderDecompress"

            let encodedSize =
                NativeSystemNative.sizeArgument operation instruction.Arguments.[0]

            let input =
                NativeSystemNative.bufferPointerArgument operation "encoded_buffer" instruction.Arguments.[1]

            let decodedSize =
                NativeSystemNative.bufferPointerArgument operation "decoded_size" instruction.Arguments.[2]
                |> NativeSystemNative.requireUnscreenedStorage operation "decoded_size"

            let output =
                NativeSystemNative.bufferPointerArgument operation "decoded_buffer" instruction.Arguments.[3]

            let room = loadSize ctx operation decodedSize state

            let result, written, state =
                if room > 0UL && isNull output then
                    BrotliResult.Error, 0, state
                else

                let outcome, state =
                    runBrotli
                        ctx
                        operation
                        (lazy input)
                        encodedSize
                        output
                        room
                        // The size has been read, and is not stored until Brotli has done with the rest.
                        []
                        (BrotliDecoder.start (brotliVersion ctx))
                        state

                outcome.Result, outcome.Output.Length, state

            // The size says how much was written even if the answer is that decoding failed, as it is if the output did
            // not fit.
            state
            |> storeSize ctx operation decodedSize (uint64<int> written)
            |> answer (if result = BrotliResult.Success then 1 else 0) ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nuint, byte*, nuint*, byte*)"

    /// The `libSystem.IO.Compression.Native` entry points this module implements, keyed by the
    /// native each implements.
    let handlers : (NativeIdentity * KeyedNativeHandler) list =
        [
            NativeIdentity.PInvoke (Library, "CompressionNative_Crc32"), crc32
            NativeIdentity.PInvoke (Library, "CompressionNative_DeflateInit2_"), deflateInit
            NativeIdentity.PInvoke (Library, "CompressionNative_Deflate"), deflate
            NativeIdentity.PInvoke (Library, "CompressionNative_DeflateEnd"), deflateEnd
            NativeIdentity.PInvoke (Library, "CompressionNative_DeflateReset"), deflateReset
            NativeIdentity.PInvoke (Library, "CompressionNative_InflateInit2_"), inflateInit
            NativeIdentity.PInvoke (Library, "CompressionNative_Inflate"), inflate
            NativeIdentity.PInvoke (Library, "CompressionNative_InflateReset2_"), inflateReset
            NativeIdentity.PInvoke (Library, "CompressionNative_InflateEnd"), inflateEnd
            NativeIdentity.PInvoke (Library, "BrotliDecoderCreateInstance"), brotliDecoderCreateInstance
            NativeIdentity.PInvoke (Library, "BrotliDecoderDecompressStream"), brotliDecoderDecompressStream
            NativeIdentity.PInvoke (Library, "BrotliDecoderDecompress"), brotliDecoderDecompress
            NativeIdentity.PInvoke (Library, "BrotliDecoderIsFinished"), brotliDecoderIsFinished
            NativeIdentity.PInvoke (Library, "BrotliDecoderDestroyInstance"), brotliDecoderDestroyInstance
        ]
