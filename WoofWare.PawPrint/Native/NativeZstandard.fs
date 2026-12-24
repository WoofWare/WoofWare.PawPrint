namespace WoofWare.PawPrint

open System
open System.Collections.Immutable

/// Zstandard's entry points in .NET 11's `libSystem.IO.Compression.Native`, which exports them as Zstandard 1.5.7
/// defines them: those of its decoder that take no dictionary, and those that say what a result or a level is.
[<RequireQualifiedAccess>]
module NativeZstandard =
    [<Literal>]
    let private Library = "libSystem.IO.Compression.Native"

    // The offsets of the fields of `ZSTD_inBuffer` and `ZSTD_outBuffer`, which are laid out alike.
    [<Literal>]
    let private AddressOffset = 0

    [<Literal>]
    let private SizeOffset = 8

    [<Literal>]
    let private PositionOffset = 16

    [<Literal>]
    let private BufferBytes = 24

    /// Stops a call that .NET 10's library does not export.
    let private requireNet11Export (ctx : NativeCallContext) (operation : string) : unit =
        match EmulatedRuntime.ofCoreLib ctx.BaseClassTypes.Corelib with
        | EmulatedRuntime.Net11 -> ()
        | EmulatedRuntime.Net10 ->
            failwith
                $"%s{operation}: .NET 10's %s{Library} exports no such function, so a real process's P/Invoke of it throws EntryPointNotFoundException; PawPrint does not raise that"

    let private sizeValue (value : uint64) : EvalStackValue =
        EvalStackValue.NativeInt (NativeIntSource.Verbatim (int64<uint64> value))

    /// Returns a `size_t` or an `unsigned long long`.
    let private answerWith
        (value : EvalStackValue)
        (ctx : NativeCallContext)
        (state : IlMachineState)
        : NativeHandlerResult
        =
        state
        |> IlMachineState.pushToEvalStack' value ctx.Thread
        |> NativeHandlerResult.completed

    let private answerSize (value : uint64) : NativeCallContext -> IlMachineState -> NativeHandlerResult =
        answerWith (sizeValue value)

    let private answerError (error : ZstandardError) : NativeCallContext -> IlMachineState -> NativeHandlerResult =
        answerSize (ZstandardError.toResult error)

    let private withDecoders
        (decoders : ImmutableDictionary<NativeMemoryBlockId, ZstandardDecoderState>)
        (state : IlMachineState)
        : IlMachineState
        =
        { state with
            Handles =
                { state.Handles with
                    ZstandardDecoders = decoders
                }
        }

    /// The decoder that the guest's `argument` points to. Refuses one that points to no decoder, because Zstandard
    /// dereferences it without a check.
    let private decoderArgument
        (operation : string)
        (argument : CliType)
        (state : IlMachineState)
        : NativeMemoryBlockId * ZstandardDecoderState
        =
        let pointer = NativeSystemNative.bufferPointerArgument operation "dctx" argument

        let decoder =
            match
                BufferPointer.dereferenceable pointer
                |> Option.map NativeCall.tryResolveNativeHeapFreeTarget
            with
            | Some (Ok (Some block)) when NativeMemoryPool.isLive block state.Kernel.NativeMemoryPool ->
                match state.ZstandardDecoders.TryGetValue block with
                | true, decoder -> Some (block, decoder)
                | false, _ -> None
            | _ -> None

        match decoder with
        | Some decoder -> decoder
        | None ->
            failwith
                $"%s{operation}: refusing %O{pointer}, which is not a decoder that ZSTD_createDCtx returned and that is still allocated. Zstandard dereferences it without a check, so a real run would read memory that holds no decoder."

    /// Replaces the decoder in `block` if `outcome` has another, and answers 0 or the error.
    let private answerChange
        (block : NativeMemoryBlockId)
        (outcome : Result<ZstandardDecoderState, ZstandardError>)
        (ctx : NativeCallContext)
        (state : IlMachineState)
        : NativeHandlerResult
        =
        match outcome with
        | Error error -> answerError error ctx state
        | Ok decoder ->
            state
            |> withDecoders (state.ZstandardDecoders.SetItem (block, decoder))
            |> answerSize 0UL ctx

    /// The input of a call, `size` bytes from `pointer`, and how much of it the decoder has asked for.
    ///
    /// A size that promises more than the buffer holds is noticed only if the decoder reads past the end of the buffer.
    let private inputFrom
        (ctx : NativeCallContext)
        (operation : string)
        (pointer : BufferPointer)
        (size : uint64)
        (state : IlMachineState)
        : ZstandardInput * int64 ref
        =
        let byteType =
            NativeCall.requiredByteConcreteType operation ctx.BaseClassTypes state

        let asked = ref 0L

        {
            Size = size
            Read =
                fun position count ->
                    asked.Value <- max asked.Value (position + int64<int> count)

                    let source =
                        NativeSystemNative.requireUnscreenedStorage operation "the input" pointer
                        |> ManagedPointerByteView.addByteOffset state byteType (Checked.int position)

                    NativeSystemNative.readBytesThrough ctx operation source count state
        },
        asked

    /// Writes what a call output. Refuses if its input, or any of `cells`, overlaps the output or another, or may.
    ///
    /// It compares the whole of the `room` for output with the input, and not only what was output, because Zstandard
    /// may use all of it as it decodes.
    let private writeOutput
        (ctx : NativeCallContext)
        (operation : string)
        (input : BufferPointer, asked : int64)
        (output : BufferPointer, room : uint64)
        (cells : (string * ManagedPointerSource * int64) list)
        (bytes : ImmutableArray<byte>)
        (state : IlMachineState)
        : IlMachineState
        =
        let isWithoutOutput = NativeCompression.isNull output || room = 0UL

        let room =
            match NativeCompression.roomAt ctx output state with
            | Some known when uint64<int64> known < room -> known
            | Some _
            | None -> int64<uint64> (min room (uint64<int64> Int64.MaxValue))

        let ranges =
            [
                yield! cells

                if asked > 0L then
                    "the input it read", NativeSystemNative.requireUnscreenedStorage operation "the input" input, asked

                if not isWithoutOutput && (asked > 0L || not bytes.IsEmpty) then
                    "the room for output",
                    NativeSystemNative.requireUnscreenedStorage operation "the output" output,
                    max room (int64<int> bytes.Length)
            ]

        NativeCompression.requireApart "Zstandard" ctx operation ranges state

        if bytes.IsEmpty then
            state
        else
            let output =
                NativeSystemNative.requireUnscreenedStorage operation "the output" output

            NativeSystemNative.writeBytesThrough ctx operation output bytes state

    let private createDCtx (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let signature = ctx.Instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `ZSTD_DCtx* ZSTD_createDCtx(void)`
        | [], MethodReturnType.Returns (ConcreteIntPtr state.TypeSystem.ConcreteTypes) ->
            // The decoder is in `RuntimeHandles.ZstandardDecoders`, so the block has no bytes, and a guest that reads
            // or writes what Zstandard would keep there is refused.
            let pointer, state =
                IlMachineState.allocateNativeMemory
                    MemoryBlockInitialization.Uninitialized
                    NativeBlockAlignment.malloc
                    0
                    state

            let block = NativeCompression.blockOf "ZSTD_createDCtx" pointer

            state
            |> withDecoders (state.ZstandardDecoders.SetItem (block, ZstandardDecoder.start))
            |> answerWith (NativeCompression.pointerValue pointer) ctx
        | _ -> NativeCall.refuseDeclaration ctx "nint ()"

    let private freeDCtx (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `size_t ZSTD_freeDCtx(ZSTD_DCtx* dctx)`
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcreteUIntPtr state.TypeSystem.ConcreteTypes) ->
            let operation = "ZSTD_freeDCtx"
            let argument = instruction.Arguments.[0]

            if NativeCompression.isNull (NativeSystemNative.bufferPointerArgument operation "dctx" argument) then
                answerSize 0UL ctx state
            else

            let block, _ = decoderArgument operation argument state

            state
            |> IlMachineState.freeNativeMemory block
            |> withDecoders (state.ZstandardDecoders.Remove block)
            |> answerSize 0UL ctx
        | _ -> NativeCall.refuseDeclaration ctx "nuint (nint)"

    let private dctxReset (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `size_t ZSTD_DCtx_reset(ZSTD_DCtx* dctx, ZSTD_ResetDirective reset)`
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ; NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcreteUIntPtr state.TypeSystem.ConcreteTypes) ->
            let operation = "ZSTD_DCtx_reset"
            let block, decoder = decoderArgument operation instruction.Arguments.[0] state

            let outcome =
                match NativeCall.int32Argument operation instruction.Arguments.[1] with
                | 1 -> ZstandardDecoder.reset ZstandardReset.Session decoder
                | 2 -> ZstandardDecoder.reset ZstandardReset.Parameters decoder
                | 3 -> ZstandardDecoder.reset ZstandardReset.SessionAndParameters decoder
                | _ -> Ok decoder

            answerChange block outcome ctx state
        | _ -> NativeCall.refuseDeclaration ctx "nuint (nint, int)"

    let private dctxSetParameter (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `size_t ZSTD_DCtx_setParameter(ZSTD_DCtx* dctx, ZSTD_dParameter param, int value)`
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcreteUIntPtr state.TypeSystem.ConcreteTypes) ->
            let operation = "ZSTD_DCtx_setParameter"
            let block, decoder = decoderArgument operation instruction.Arguments.[0] state
            let value = NativeCall.int32Argument operation instruction.Arguments.[2]

            let outcome =
                match NativeCall.int32Argument operation instruction.Arguments.[1] with
                | 100 -> ZstandardDecoder.setMaxWindowLog value decoder
                | _ when ZstandardDecoder.isWithinFrame decoder -> Error ZstandardError.StageWrong
                | parameter when parameter >= 1000 && parameter <= 1005 ->
                    failwith
                        $"%s{operation}: refusing to set parameter %d{parameter} to %d{value}, which PawPrint does not implement. It is one of Zstandard's experimental parameters, and CoreLib sets none, so this is a hand-rolled P/Invoke."
                | _ -> Error ZstandardError.ParameterUnsupported

            answerChange block outcome ctx state
        | _ -> NativeCall.refuseDeclaration ctx "nuint (nint, int, int)"

    let private dctxRefPrefix (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let concreteTypes = state.TypeSystem.ConcreteTypes
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `size_t ZSTD_DCtx_refPrefix(ZSTD_DCtx* dctx, const void* prefix, size_t prefixSize)`
        | [ ConcreteIntPtr concreteTypes
            ConcretePointer (ConcretePrimitive concreteTypes PrimitiveType.Byte)
            ConcreteUIntPtr concreteTypes ],
          MethodReturnType.Returns (ConcreteUIntPtr concreteTypes) ->
            let operation = "ZSTD_DCtx_refPrefix"
            let block, decoder = decoderArgument operation instruction.Arguments.[0] state

            let prefix =
                NativeSystemNative.bufferPointerArgument operation "prefix" instruction.Arguments.[1]

            let size = NativeSystemNative.sizeArgument operation instruction.Arguments.[2]

            if ZstandardDecoder.isWithinFrame decoder then
                answerError ZstandardError.StageWrong ctx state
            elif size = 0UL || NativeCompression.isNull prefix then
                // No prefix, which is what the decoder has.
                answerChange block (Ok decoder) ctx state
            else
                failwith
                    $"%s{operation}: PawPrint does not implement a prefix, which is %d{size} bytes that a frame may refer to as though they came before it"
        | _ -> NativeCall.refuseDeclaration ctx "nuint (nint, byte*, nuint)"

    let private decompressStream (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let concreteTypes = state.TypeSystem.ConcreteTypes
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `size_t ZSTD_decompressStream(ZSTD_DCtx* zds, ZSTD_outBuffer* output, ZSTD_inBuffer* input)`
        | [ ConcreteIntPtr concreteTypes ; ConcretePointer outputType ; ConcretePointer inputType ],
          MethodReturnType.Returns (ConcreteUIntPtr concreteTypes) ->
            let operation = "ZSTD_decompressStream"
            let block, decoder = decoderArgument operation instruction.Arguments.[0] state

            let output, state =
                GuestStruct.ofArgument
                    ctx
                    operation
                    "output"
                    "ZSTD_outBuffer"
                    "Interop.Zstd.ZstdOutBuffer"
                    BufferBytes
                    outputType
                    instruction.Arguments.[1]
                    state

            let input, state =
                GuestStruct.ofArgument
                    ctx
                    operation
                    "input"
                    "ZSTD_inBuffer"
                    "Interop.Zstd.ZstdInBuffer"
                    BufferBytes
                    inputType
                    instruction.Arguments.[2]
                    state

            let size (buffer : GuestStruct) (offset : int) : uint64 =
                GuestStruct.load ctx buffer offset 8 state
                |> NativeSystemNative.sizeArgument operation

            let inputSize = size input SizeOffset
            let inputPosition = size input PositionOffset
            let outputSize = size output SizeOffset
            let outputPosition = size output PositionOffset

            if inputPosition > inputSize then
                answerError ZstandardError.SourceSizeWrong ctx state
            elif outputPosition > outputSize then
                answerError ZstandardError.DestinationTooSmall ctx state
            else

            let byteType =
                NativeCall.requiredByteConcreteType operation ctx.BaseClassTypes state

            /// Where a buffer's position is.
            let current (buffer : GuestStruct) (position : uint64) : BufferPointer =
                let start =
                    GuestStruct.load ctx buffer AddressOffset 8 state
                    |> NativeSystemNative.bufferPointerArgument operation buffer.Name

                if position = 0UL then
                    start
                else
                    start
                    |> NativeSystemNative.requireUnscreenedStorage operation buffer.Name
                    |> ManagedPointerByteView.addByteOffset state byteType (Checked.int position)
                    |> NativeIntSource.ofManagedPointer
                    |> CliNumericType.NativeInt
                    |> CliType.Numeric
                    |> NativeSystemNative.bufferPointerArgument operation buffer.Name

            let source = current input inputPosition
            let target = current output outputPosition
            let room = outputSize - outputPosition

            let given, asked = inputFrom ctx operation source (inputSize - inputPosition) state

            let outcome =
                ZstandardDecoder.run given (NativeCompression.isNull target) room decoder

            let cells =
                [
                    for buffer in [ output ; input ] do
                        $"the %s{buffer.Declared}", ManagedPointerSource.Byref buffer.Address, int64<int> BufferBytes
                ]

            let move
                (buffer : GuestStruct)
                (position : uint64)
                (count : int64)
                (state : IlMachineState)
                : IlMachineState
                =
                if count = 0L then
                    state
                else
                    GuestStruct.store ctx buffer PositionOffset 8 (sizeValue (position + uint64<int64> count)) state

            let result =
                match outcome.Answer with
                | Ok result -> result
                | Error error -> ZstandardError.toResult error

            state
            |> writeOutput ctx operation (source, asked.Value) (target, room) cells outcome.Written
            |> withDecoders (state.ZstandardDecoders.SetItem (block, outcome.State))
            |> move input inputPosition outcome.Consumed
            |> move output outputPosition outcome.Produced
            |> answerSize result ctx
        | _ -> NativeCall.refuseDeclaration ctx "nuint (nint, ZstdOutBuffer*, ZstdInBuffer*)"

    let private decompress (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let concreteTypes = state.TypeSystem.ConcreteTypes
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `size_t ZSTD_decompress(void* dst, size_t dstCapacity, const void* src, size_t compressedSize)`
        | [ ConcretePointer (ConcretePrimitive concreteTypes PrimitiveType.Byte)
            ConcreteUIntPtr concreteTypes
            ConcretePointer (ConcretePrimitive concreteTypes PrimitiveType.Byte)
            ConcreteUIntPtr concreteTypes ],
          MethodReturnType.Returns (ConcreteUIntPtr concreteTypes) ->
            let operation = "ZSTD_decompress"

            let output =
                NativeSystemNative.bufferPointerArgument operation "dst" instruction.Arguments.[0]

            let room = NativeSystemNative.sizeArgument operation instruction.Arguments.[1]

            let input =
                NativeSystemNative.bufferPointerArgument operation "src" instruction.Arguments.[2]

            let size = NativeSystemNative.sizeArgument operation instruction.Arguments.[3]
            let given, asked = inputFrom ctx operation input size state

            let bytes, error =
                ZstandardDecoder.decompress given (NativeCompression.isNull output) room

            let result =
                match error with
                | None -> uint64<int> bytes.Length
                | Some error -> ZstandardError.toResult error

            state
            |> writeOutput ctx operation (input, asked.Value) (output, room) [] bytes
            |> answerSize result ctx
        | _ -> NativeCall.refuseDeclaration ctx "nuint (byte*, nuint, byte*, nuint)"

    let private decompressBound (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let concreteTypes = state.TypeSystem.ConcreteTypes
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `unsigned long long ZSTD_decompressBound(const void* src, size_t srcSize)`
        | [ ConcretePointer (ConcretePrimitive concreteTypes PrimitiveType.Byte) ; ConcreteUIntPtr concreteTypes ],
          MethodReturnType.Returns (ConcretePrimitive concreteTypes PrimitiveType.UInt64) ->
            let operation = "ZSTD_decompressBound"

            let input =
                NativeSystemNative.bufferPointerArgument operation "src" instruction.Arguments.[0]

            let size = NativeSystemNative.sizeArgument operation instruction.Arguments.[1]
            let given, _ = inputFrom ctx operation input size state

            let bound = ZstandardDecoder.bound given
            answerWith (EvalStackValue.Int64 (Int64Source.Verbatim (int64<uint64> bound))) ctx state
        | _ -> NativeCall.refuseDeclaration ctx "ulong (byte*, nuint)"

    let private isError (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let concreteTypes = state.TypeSystem.ConcreteTypes
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `unsigned ZSTD_isError(size_t result)`
        | [ ConcreteUIntPtr concreteTypes ],
          MethodReturnType.Returns (ConcretePrimitive concreteTypes PrimitiveType.UInt32) ->
            let result =
                NativeSystemNative.sizeArgument "ZSTD_isError" instruction.Arguments.[0]

            NativeCompression.answer (if ZstandardError.isError result then 1 else 0) ctx state
        | _ -> NativeCall.refuseDeclaration ctx "uint (nuint)"

    let private getErrorName (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let concreteTypes = state.TypeSystem.ConcreteTypes
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `const char* ZSTD_getErrorName(size_t result)`
        | [ ConcreteUIntPtr concreteTypes ], MethodReturnType.Returns (ConcreteIntPtr concreteTypes) ->
            let operation = "ZSTD_getErrorName"
            let result = NativeSystemNative.sizeArgument operation instruction.Arguments.[0]

            let message, state =
                NativeCompression.messageValue operation (Some (ZstandardError.describe result)) state

            answerWith message ctx state
        | _ -> NativeCall.refuseDeclaration ctx "nint (nuint)"

    /// One of the entry points that say which compression levels there are.
    let private level (value : int) (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let signature = ctx.Instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            NativeCompression.answer value ctx state
        | _ -> NativeCall.refuseDeclaration ctx "int ()"

    /// The entry points this module implements, keyed by the native each implements.
    let handlers : (NativeIdentity * KeyedNativeHandler) list =
        [
            "ZSTD_createDCtx", createDCtx
            "ZSTD_freeDCtx", freeDCtx
            "ZSTD_DCtx_reset", dctxReset
            "ZSTD_DCtx_setParameter", dctxSetParameter
            "ZSTD_DCtx_refPrefix", dctxRefPrefix
            "ZSTD_decompressStream", decompressStream
            "ZSTD_decompress", decompress
            "ZSTD_decompressBound", decompressBound
            "ZSTD_isError", isError
            "ZSTD_getErrorName", getErrorName
            // `int ZSTD_minCLevel(void)`, and its two siblings.
            "ZSTD_minCLevel", level -131072
            "ZSTD_maxCLevel", level 22
            "ZSTD_defaultCLevel", level 3
        ]
        |> List.map (fun (name, handler) ->
            let handler (ctx : NativeCallContext) : NativeHandlerResult =
                requireNet11Export ctx name
                handler ctx

            NativeIdentity.PInvoke (Library, name), handler
        )
