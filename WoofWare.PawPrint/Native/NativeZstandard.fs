namespace WoofWare.PawPrint

open System
open System.Collections.Immutable

/// Zstandard's entry points in .NET 11's `libSystem.IO.Compression.Native`, which exports them as Zstandard 1.5.7
/// defines them: those of its decoder, and those that say what a result or a level is.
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
        (decoders : ImmutableDictionary<NativeMemoryBlockId, ZstandardContext>)
        (state : IlMachineState)
        : IlMachineState
        =
        { state with
            Handles =
                { state.Handles with
                    ZstandardDecoders = decoders
                }
        }

    let private withDictionaries
        (dictionaries : ImmutableDictionary<NativeMemoryBlockId, ZstandardGuestDictionary>)
        (state : IlMachineState)
        : IlMachineState
        =
        { state with
            Handles =
                { state.Handles with
                    ZstandardDictionaries = dictionaries
                }
        }

    /// Allocates what the guest is given the address of. What it stands for is in one of the `RuntimeHandles`, so the
    /// block has no bytes, and a guest that reads or writes what Zstandard would keep there is refused.
    let private allocateHandle
        (operation : string)
        (state : IlMachineState)
        : NativeMemoryBlockId * EvalStackValue * IlMachineState
        =
        let pointer, state =
            IlMachineState.allocateNativeMemory
                MemoryBlockInitialization.Uninitialized
                NativeBlockAlignment.malloc
                0
                state

        NativeCompression.blockOf operation pointer, NativeCompression.pointerValue pointer, state

    /// What `find` has in the block that the guest's `argument` points to. Refuses one that points to no such thing,
    /// because Zstandard dereferences it without a check. `kind` says what it should be.
    let private handleArgument
        (operation : string)
        (name : string)
        (kind : string)
        (find : NativeMemoryBlockId -> 'a option)
        (argument : CliType)
        (state : IlMachineState)
        : NativeMemoryBlockId * 'a
        =
        let pointer = NativeSystemNative.bufferPointerArgument operation name argument

        let found =
            match
                BufferPointer.dereferenceable pointer
                |> Option.map NativeCall.tryResolveNativeHeapFreeTarget
            with
            | Some (Ok (Some block)) when NativeMemoryPool.isLive block state.Kernel.NativeMemoryPool ->
                find block |> Option.map (fun found -> block, found)
            | _ -> None

        match found with
        | Some found -> found
        | None ->
            failwith
                $"%s{operation}: refusing %O{pointer}, which is not a %s{kind} returned and that is still allocated. Zstandard dereferences it without a check, so a real run would read memory that holds something else."

    let private decoderArgument
        (operation : string)
        (argument : CliType)
        (state : IlMachineState)
        : NativeMemoryBlockId * ZstandardContext
        =
        let find (block : NativeMemoryBlockId) : ZstandardContext option =
            match state.ZstandardDecoders.TryGetValue block with
            | true, decoder -> Some decoder
            | false, _ -> None

        handleArgument operation "dctx" "decoder that ZSTD_createDCtx" find argument state

    /// The `ZSTD_DDict` that the guest's `argument` points to, or none if it is null.
    let private dictionaryArgument
        (operation : string)
        (argument : CliType)
        (state : IlMachineState)
        : (ZstandardDictionary * ZstandardReference) option
        =
        if NativeCompression.isNull (NativeSystemNative.bufferPointerArgument operation "ddict" argument) then
            None
        else

        let find (block : NativeMemoryBlockId) : (ZstandardDictionary * ZstandardReference) option =
            match state.ZstandardDictionaries.TryGetValue block with
            | true, ZstandardGuestDictionary.Decompression (dictionary, reference) -> Some (dictionary, reference)
            | true, ZstandardGuestDictionary.Compression
            | false, _ -> None

        handleArgument operation "ddict" "dictionary that ZSTD_createDDict_byReference" find argument state
        |> snd
        |> Some

    /// Replaces the decoder in `block`, and what it refers to, if `outcome` has another. Answers 0 or the error.
    let private answerChange
        (block : NativeMemoryBlockId)
        (reference : ZstandardReference option)
        (outcome : Result<ZstandardDecoderState, ZstandardError>)
        (ctx : NativeCallContext)
        (state : IlMachineState)
        : NativeHandlerResult
        =
        match outcome with
        | Error error -> answerError error ctx state
        | Ok decoder ->
            let context =
                {
                    Decoder = decoder
                    Reference = reference
                }

            state
            |> withDecoders (state.ZstandardDecoders.SetItem (block, context))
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

    /// Where the guest's dictionary or prefix is, if it has any bytes, and how many it has.
    let private contentArguments
        (operation : string)
        (name : string)
        (pointer : CliType)
        (size : CliType)
        : ManagedPointerSource option * uint64
        =
        let pointer = NativeSystemNative.bufferPointerArgument operation name pointer
        let size = NativeSystemNative.sizeArgument operation size

        if size = 0UL || NativeCompression.isNull pointer then
            None, 0UL
        elif size > uint64<int> Int32.MaxValue then
            failwith
                $"%s{operation}: refusing a `%s{name}` of %d{size} bytes, which is more than any buffer that PawPrint gives a guest."
        else
            Some (NativeSystemNative.requireUnscreenedStorage operation name pointer), size

    /// Reads what `reference` refers to, as it is now. Also what has been read by then: where it begins, and its length.
    let private readerOf
        (ctx : NativeCallContext)
        (operation : string)
        (reference : ZstandardReference option)
        (state : IlMachineState)
        : (int64 -> int -> ImmutableArray<byte>) * (unit -> (ManagedPointerSource * int64) option)
        =
        let byteType =
            NativeCall.requiredByteConcreteType operation ctx.BaseClassTypes state

        let asked = ref None

        let at (position : int64) : ManagedPointerSource =
            match reference |> Option.bind (fun reference -> reference.Content) with
            | Some content -> ManagedPointerByteView.addByteOffset state byteType (Checked.int position) content
            | None -> failwith $"BUG: %s{operation} read a dictionary that has no content"

        let read (position : int64) (count : int) : ImmutableArray<byte> =
            let last = position + int64<int> count

            asked.Value <-
                match asked.Value with
                | None -> Some (position, last)
                | Some (from, until) -> Some (min from position, max until last)

            NativeSystemNative.readBytesThrough ctx operation (at position) count state

        read, (fun () -> asked.Value |> Option.map (fun (from, until) -> at from, until - from))

    /// Writes what a call output. Refuses if its input, or any of `cells`, overlaps the output or another, or may, and if
    /// what it read of a dictionary overlaps the output.
    ///
    /// It compares the whole of the `room` for output with the input, and not only what was output, because Zstandard
    /// may use all of it as it decodes.
    let private writeOutput
        (ctx : NativeCallContext)
        (operation : string)
        (input : BufferPointer, asked : int64)
        (dictionary : (ManagedPointerSource * int64) option)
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

        let outputRange =
            [
                if not isWithoutOutput && (asked > 0L || not bytes.IsEmpty) then
                    "the room for output",
                    NativeSystemNative.requireUnscreenedStorage operation "the output" output,
                    max room (int64<int> bytes.Length)
            ]

        let ranges =
            [
                yield! cells

                if asked > 0L then
                    "the input it read", NativeSystemNative.requireUnscreenedStorage operation "the input" input, asked

                yield! outputRange
            ]

        NativeCompression.requireApart "Zstandard" ctx operation ranges state

        // It is only read, and so may be some of the input.
        match dictionary with
        | None -> ()
        | Some (start, length) ->
            NativeCompression.requireApart
                "Zstandard"
                ctx
                operation
                (("the dictionary it read", start, length) :: outputRange)
                state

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
            let block, pointer, state = allocateHandle "ZSTD_createDCtx" state

            let context =
                {
                    Decoder = ZstandardDecoder.start
                    Reference = None
                }

            state
            |> withDecoders (state.ZstandardDecoders.SetItem (block, context))
            |> answerWith pointer ctx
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
            let block, context = decoderArgument operation instruction.Arguments.[0] state
            let decoder = context.Decoder

            let reference, outcome =
                match NativeCall.int32Argument operation instruction.Arguments.[1] with
                | 1 -> context.Reference, ZstandardDecoder.reset ZstandardReset.Session decoder
                | 2 -> None, ZstandardDecoder.reset ZstandardReset.Parameters decoder
                | 3 -> None, ZstandardDecoder.reset ZstandardReset.SessionAndParameters decoder
                | _ -> context.Reference, Ok decoder

            answerChange block reference outcome ctx state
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
            let block, context = decoderArgument operation instruction.Arguments.[0] state
            let decoder = context.Decoder
            let value = NativeCall.int32Argument operation instruction.Arguments.[2]

            let outcome =
                match NativeCall.int32Argument operation instruction.Arguments.[1] with
                | 100 -> ZstandardDecoder.setMaxWindowLog value decoder
                | _ when ZstandardDecoder.isWithinFrame decoder -> Error ZstandardError.StageWrong
                | parameter when parameter >= 1000 && parameter <= 1005 ->
                    failwith
                        $"%s{operation}: refusing to set parameter %d{parameter} to %d{value}, which PawPrint does not implement. It is one of Zstandard's experimental parameters, and CoreLib sets none, so this is a hand-rolled P/Invoke."
                | _ -> Error ZstandardError.ParameterUnsupported

            answerChange block context.Reference outcome ctx state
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
            let block, context = decoderArgument operation instruction.Arguments.[0] state

            // Zstandard looks at nothing else if so.
            if ZstandardDecoder.isWithinFrame context.Decoder then
                answerError ZstandardError.StageWrong ctx state
            else

            let content, size =
                contentArguments operation "prefix" instruction.Arguments.[1] instruction.Arguments.[2]

            let reference =
                content
                |> Option.map (fun content ->
                    {
                        Content = Some content
                        Owner = None
                    }
                )

            answerChange block reference (ZstandardDecoder.setPrefix size context.Decoder) ctx state
        | _ -> NativeCall.refuseDeclaration ctx "nuint (nint, byte*, nuint)"

    let private dctxRefDDict (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let concreteTypes = state.TypeSystem.ConcreteTypes
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `size_t ZSTD_DCtx_refDDict(ZSTD_DCtx* dctx, const ZSTD_DDict* ddict)`
        | [ ConcreteIntPtr concreteTypes ; ConcreteIntPtr concreteTypes ],
          MethodReturnType.Returns (ConcreteUIntPtr concreteTypes) ->
            let operation = "ZSTD_DCtx_refDDict"
            let block, context = decoderArgument operation instruction.Arguments.[0] state

            // Zstandard looks at nothing else if so.
            if ZstandardDecoder.isWithinFrame context.Decoder then
                answerError ZstandardError.StageWrong ctx state
            else

            let dictionary = dictionaryArgument operation instruction.Arguments.[1] state

            let outcome =
                ZstandardDecoder.setDictionary (Option.map fst dictionary) context.Decoder

            answerChange block (Option.map snd dictionary) outcome ctx state
        | _ -> NativeCall.refuseDeclaration ctx "nuint (nint, nint)"

    /// Makes a dictionary of the guest's `content`, and answers its address, or null if it begins with tables that are
    /// corrupted. `make` gives what to keep.
    let private createDictionary
        (operation : string)
        (buffer : CliType)
        (size : CliType)
        (make : NativeMemoryBlockId -> ManagedPointerSource option -> ZstandardDictionary -> ZstandardGuestDictionary)
        (ctx : NativeCallContext)
        (state : IlMachineState)
        : NativeHandlerResult
        =
        let content, size = contentArguments operation "dictBuffer" buffer size

        let reference =
            {
                Content = content
                Owner = None
            }

        let read, _ = readerOf ctx operation (Some reference) state

        match
            ZstandardDictionary.read
                {
                    Size = size
                    Read = read
                }
        with
        | None -> answerWith (NativeCompression.pointerValue ManagedPointerSource.Null) ctx state
        | Some dictionary ->

        let block, pointer, state = allocateHandle operation state

        state
        |> withDictionaries (state.ZstandardDictionaries.SetItem (block, make block content dictionary))
        |> answerWith pointer ctx

    let private createDDict (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let concreteTypes = state.TypeSystem.ConcreteTypes
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `ZSTD_DDict* ZSTD_createDDict_byReference(const void* dictBuffer, size_t dictSize)`
        | [ ConcretePointer (ConcretePrimitive concreteTypes PrimitiveType.Byte) ; ConcreteUIntPtr concreteTypes ],
          MethodReturnType.Returns (ConcreteIntPtr concreteTypes) ->
            let make
                (block : NativeMemoryBlockId)
                (content : ManagedPointerSource option)
                (dictionary : ZstandardDictionary)
                : ZstandardGuestDictionary
                =
                ZstandardGuestDictionary.Decompression (
                    dictionary,
                    {
                        Content = content
                        Owner = Some block
                    }
                )

            createDictionary
                "ZSTD_createDDict_byReference"
                instruction.Arguments.[0]
                instruction.Arguments.[1]
                make
                ctx
                state
        | _ -> NativeCall.refuseDeclaration ctx "nint (byte*, nuint)"

    let private createCDict (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let concreteTypes = state.TypeSystem.ConcreteTypes
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `ZSTD_CDict* ZSTD_createCDict_byReference(const void* dictBuffer, size_t dictSize, int compressionLevel)`.
        // CoreLib makes one with every `ZSTD_DDict`, though only the encoder uses it, and Zstandard makes one of just the
        // same content. Every level is allowed.
        | [ ConcretePointer (ConcretePrimitive concreteTypes PrimitiveType.Byte)
            ConcreteUIntPtr concreteTypes
            ConcretePrimitive concreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcreteIntPtr concreteTypes) ->
            let operation = "ZSTD_createCDict_byReference"

            // This reads all of the content, or the end of it if there is a great deal, unless it is too short to use.
            match contentArguments operation "dictBuffer" instruction.Arguments.[0] instruction.Arguments.[1] with
            | Some content, size when size >= 8UL ->
                match
                    NativeCompression.roomAt
                        ctx
                        (NativeSystemNative.bufferPointerArgument operation "dictBuffer" instruction.Arguments.[0])
                        state
                with
                | Some room when uint64<int64> room < size ->
                    failwith
                        $"%s{operation}: refusing a dictionary of %d{size} bytes at %O{content}, where there are only %d{room}. Zstandard reads to the end of it now, so a real run would read past the end of the buffer."
                | _ -> ()
            | _ -> ()

            createDictionary
                operation
                instruction.Arguments.[0]
                instruction.Arguments.[1]
                (fun _ _ _ -> ZstandardGuestDictionary.Compression)
                ctx
                state
        | _ -> NativeCall.refuseDeclaration ctx "nint (byte*, nuint, int)"

    /// `ZSTD_freeDDict` and `ZSTD_freeCDict`, each of which frees only what `isOwn` picks out. `kind` says what that is.
    let private freeDictionary
        (operation : string)
        (kind : string)
        (isOwn : ZstandardGuestDictionary -> bool)
        (ctx : NativeCallContext)
        : NativeHandlerResult
        =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `size_t ZSTD_freeDDict(ZSTD_DDict* ddict)`
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcreteUIntPtr state.TypeSystem.ConcreteTypes) ->
            let argument = instruction.Arguments.[0]

            if NativeCompression.isNull (NativeSystemNative.bufferPointerArgument operation "dictionary" argument) then
                answerSize 0UL ctx state
            else

            let find (block : NativeMemoryBlockId) : ZstandardGuestDictionary option =
                match state.ZstandardDictionaries.TryGetValue block with
                | true, dictionary when isOwn dictionary -> Some dictionary
                | _ -> None

            let block, _ = handleArgument operation "dictionary" kind find argument state

            state
            |> IlMachineState.freeNativeMemory block
            |> withDictionaries (state.ZstandardDictionaries.Remove block)
            |> answerSize 0UL ctx
        | _ -> NativeCall.refuseDeclaration ctx "nuint (nint)"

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
            let block, context = decoderArgument operation instruction.Arguments.[0] state

            match context.Reference with
            | Some {
                       Owner = Some owner
                   } when not (NativeMemoryPool.isLive owner state.Kernel.NativeMemoryPool) ->
                failwith
                    $"%s{operation}: refusing a decoder whose dictionary has been freed. Zstandard still refers to it, so a real run would read memory that may hold something else."
            | _ -> ()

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

            let dictionary, readOfDictionary = readerOf ctx operation context.Reference state

            let outcome =
                ZstandardDecoder.run dictionary given (NativeCompression.isNull target) room context.Decoder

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
            |> writeOutput
                ctx
                operation
                (source, asked.Value)
                (readOfDictionary ())
                (target, room)
                cells
                outcome.Written
            |> withDecoders (
                state.ZstandardDecoders.SetItem (
                    block,
                    { context with
                        Decoder = outcome.State
                    }
                )
            )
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
            |> writeOutput ctx operation (input, asked.Value) None (output, room) [] bytes
            |> answerSize result ctx
        | _ -> NativeCall.refuseDeclaration ctx "nuint (byte*, nuint, byte*, nuint)"

    let private decompressUsingDDict (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let concreteTypes = state.TypeSystem.ConcreteTypes
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `size_t ZSTD_decompress_usingDDict(ZSTD_DCtx* dctx, void* dst, size_t dstCapacity, const void* src,
        // size_t srcSize, const ZSTD_DDict* ddict)`
        | [ ConcreteIntPtr concreteTypes
            ConcretePointer (ConcretePrimitive concreteTypes PrimitiveType.Byte)
            ConcreteUIntPtr concreteTypes
            ConcretePointer (ConcretePrimitive concreteTypes PrimitiveType.Byte)
            ConcreteUIntPtr concreteTypes
            ConcreteIntPtr concreteTypes ],
          MethodReturnType.Returns (ConcreteUIntPtr concreteTypes) ->
            let operation = "ZSTD_decompress_usingDDict"
            let block, context = decoderArgument operation instruction.Arguments.[0] state

            let output =
                NativeSystemNative.bufferPointerArgument operation "dst" instruction.Arguments.[1]

            let room = NativeSystemNative.sizeArgument operation instruction.Arguments.[2]

            let input =
                NativeSystemNative.bufferPointerArgument operation "src" instruction.Arguments.[3]

            let size = NativeSystemNative.sizeArgument operation instruction.Arguments.[4]
            let dictionary = dictionaryArgument operation instruction.Arguments.[5] state
            let given, asked = inputFrom ctx operation input size state

            let content, readOfDictionary =
                readerOf ctx operation (Option.map snd dictionary) state

            let bytes, error, decoder =
                ZstandardDecoder.decompressWith
                    (Option.map fst dictionary)
                    content
                    given
                    (NativeCompression.isNull output)
                    room
                    context.Decoder

            let result =
                match error with
                | None -> uint64<int> bytes.Length
                | Some error -> ZstandardError.toResult error

            state
            |> writeOutput ctx operation (input, asked.Value) (readOfDictionary ()) (output, room) [] bytes
            |> withDecoders (
                state.ZstandardDecoders.SetItem (
                    block,
                    { context with
                        Decoder = decoder
                    }
                )
            )
            |> answerSize result ctx
        | _ -> NativeCall.refuseDeclaration ctx "nuint (nint, byte*, nuint, byte*, nuint, nint)"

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
            "ZSTD_DCtx_refDDict", dctxRefDDict
            "ZSTD_createDDict_byReference", createDDict
            "ZSTD_freeDDict",
            freeDictionary
                "ZSTD_freeDDict"
                "dictionary that ZSTD_createDDict_byReference"
                (fun dictionary ->
                    match dictionary with
                    | ZstandardGuestDictionary.Decompression _ -> true
                    | ZstandardGuestDictionary.Compression -> false
                )
            "ZSTD_createCDict_byReference", createCDict
            "ZSTD_freeCDict",
            freeDictionary
                "ZSTD_freeCDict"
                "dictionary that ZSTD_createCDict_byReference"
                (fun dictionary ->
                    match dictionary with
                    | ZstandardGuestDictionary.Decompression _ -> false
                    | ZstandardGuestDictionary.Compression -> true
                )
            "ZSTD_decompressStream", decompressStream
            "ZSTD_decompress", decompress
            "ZSTD_decompress_usingDDict", decompressUsingDDict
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
