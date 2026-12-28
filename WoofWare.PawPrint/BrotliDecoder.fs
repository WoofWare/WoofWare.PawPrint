namespace WoofWare.PawPrint

open System
open System.Collections.Immutable

/// `BrotliDecoderResult`: what one call to the decoder answers.
[<RequireQualifiedAccess>]
type BrotliResult =
    /// The input is not a valid stream, or an earlier call found that.
    | Error
    /// The stream has been read whole, and everything it holds has been output.
    | Success
    /// All the input was consumed. There may also be output that there was no room for.
    | NeedsMoreInput
    /// There is output that there was no room for, and the decoder will not read on until it has gone.
    | NeedsMoreOutput

/// What a metablock has blocks of, each with codes of its own.
[<RequireQualifiedAccess>]
type BrotliElement =
    | Literal
    | Command
    | Distance

/// Why it cannot be said what Brotli would do, though it would do something.
[<RequireQualifiedAccess>]
type BrotliUndecidable =
    /// A metablock has only one type of block for some element, and more of them than one block can hold, which is `most`.
    /// Brotli goes on to a next block that does not exist.
    | OutlastsOnlyBlock of BrotliElement * most : int

[<RequireQualifiedAccess>]
module BrotliUndecidable =
    /// What the call was asked to do, and why that cannot be decided, to follow words such as "cannot decode".
    let describe (undecidable : BrotliUndecidable) : string =
        match undecidable with
        | BrotliUndecidable.OutlastsOnlyBlock (element, most) ->
            let elements =
                match element with
                | BrotliElement.Literal -> "literals"
                | BrotliElement.Command -> "commands"
                | BrotliElement.Distance -> "distances"

            $"a metablock of more than %d{most} %s{elements}, which has only one type of block for them, and that is as many as one block can hold. Brotli 1.1.0 tries to go on to a next block that does not exist. Depending on how much input it has left, it then asks for more input, loops for ever, or carries on as if the block had not ended."

/// A complete prefix code, as RFC 7932 section 3 derives it from its code lengths.
type private PrefixCode =
    {
        /// How many codes there are of each length, from 0 to 15. The only code of length 0 is that of a symbol with
        /// no alternative.
        Counts : ImmutableArray<int>
        /// The symbols that have a code, in the order of their codes.
        Symbols : ImmutableArray<int>
    }

[<RequireQualifiedAccess>]
module private PrefixCode =
    [<Literal>]
    let MaxCodeLength = 15

    /// The code of one symbol, which takes no bits to read.
    let single (symbol : int) : PrefixCode =
        {
            Counts = ImmutableArray.CreateRange (1 :: List.replicate MaxCodeLength 0)
            Symbols = ImmutableArray.Create<int> symbol
        }

    /// The code giving each symbol its length. The symbols are in increasing order among those of one length, and
    /// the lengths make a complete code.
    let create (lengths : struct (int * int) seq) : PrefixCode =
        let byLength = Array.init (MaxCodeLength + 1) (fun _ -> ResizeArray<int> ())

        for struct (symbol, length) in lengths do
            byLength.[length].Add symbol

        {
            Counts = byLength |> Seq.map (fun symbols -> symbols.Count) |> ImmutableArray.CreateRange
            Symbols = byLength |> Seq.collect id |> ImmutableArray.CreateRange
        }

    /// The symbol whose code begins `bits`, of which the lowest is the first and only `available` are known, and the
    /// length of that code. `ValueNone` if the code is longer than what is known.
    let tryDecode (code : PrefixCode) (bits : uint64) (available : int) : struct (int * int) voption =
        let rec go (length : int) (prefix : int) (first : int) (index : int) : struct (int * int) voption =
            let count = code.Counts.[length]

            if prefix - first < count then
                ValueSome (struct (code.Symbols.[index + prefix - first], length))
            elif length = available then
                ValueNone
            elif length = MaxCodeLength then
                failwith "BUG: a Brotli prefix code is not complete"
            else

            let prefix = (prefix <<< 1) ||| (int<uint64> (bits >>> length) &&& 1)
            go (length + 1) prefix ((first + count) <<< 1) (index + count)

        go 0 0 0 0

/// How far the reading of a number from 0 to 255 has got.
[<RequireQualifiedAccess>]
type private SmallNumberStep =
    | IsZero
    | Width
    | Extra of width : int

/// How far the reading of a prefix code has got. Lists are in reverse order of reading.
[<RequireQualifiedAccess>]
type private PrefixCodeStep =
    | Kind
    | SymbolCount
    | Symbols of count : int * symbols : int list
    /// Which of the two shapes a code of four symbols has.
    | Shape of symbols : int list
    /// `index` lengths of the code length code have been read, or skipped. Those that are not 0 are in `lengths`, and
    /// leave `space` of 32.
    | CodeLengthLengths of index : int * space : int * lengths : struct (int * int) list
    | CodeLengths of PrefixCode * CodeLengthsStep

and private CodeLengthsStep =
    {
        /// How many symbols have a length so far.
        Symbol : int
        /// The symbols whose length is not 0, and their lengths.
        Lengths : struct (int * int) list
        /// What those leave of 32,768.
        Space : int
        /// The last length that was not 0.
        Previous : int
        /// What the last instruction to repeat repeated, and how often, if nothing has come after it.
        Repeated : int
        Repeats : int
    }

/// How far the reading of a block's length has got.
[<RequireQualifiedAccess>]
type private BlockLengthStep =
    | Symbol
    | Extra of symbol : int

/// How far the reading of a context map has got.
[<RequireQualifiedAccess>]
type private ContextMapStep =
    | TreeCount of SmallNumberStep
    | LongestRun of trees : int
    | Code of trees : int * longestRun : int * PrefixCodeStep
    /// `run` is the symbol of a run of zeros whose length is still to be read.
    | Entries of trees : int * longestRun : int * PrefixCode * entries : ImmutableArray<byte> * run : int voption
    | Transform of trees : int * entries : ImmutableArray<byte>

/// How far the reading of a metablock's header has got.
[<RequireQualifiedAccess>]
type private MetablockHeaderStep =
    | IsLast
    | IsEmpty
    | NibbleCount
    | Length of nibbles : int * index : int * length : int
    | IsUncompressed of length : int
    | Reserved
    | SkipByteCount
    | SkipLength of bytes : int * index : int * length : int

/// Which of the three kinds of element a block holds (RFC 7932 section 2).
[<RequireQualifiedAccess>]
type private BlockCategory =
    | Literals
    | Commands
    | Distances

/// How the blocks of one category follow each other in a metablock.
type private BlockSwitching =
    {
        Types : int
        /// `None` if there is only one type of block, which lasts for the whole metablock.
        Codes : (PrefixCode * PrefixCode) option
        /// The length of the first block.
        FirstLength : int
    }

/// How far the reading of a `BlockSwitching` has got.
[<RequireQualifiedAccess>]
type private BlockSwitchingStep =
    | TypeCount of SmallNumberStep
    | TypeCode of types : int * PrefixCodeStep
    | LengthCode of types : int * typeCode : PrefixCode * PrefixCodeStep
    | FirstLength of types : int * typeCode : PrefixCode * lengthCode : PrefixCode * BlockLengthStep

/// What the commands of a metablock are read with.
type private MetablockCodes =
    {
        LiteralBlocks : BlockSwitching
        CommandBlocks : BlockSwitching
        DistanceBlocks : BlockSwitching
        /// RFC 7932's NPOSTFIX and NDIRECT.
        PostfixBits : int
        DirectDistances : int
        ContextModes : ImmutableArray<int>
        LiteralContextMap : ImmutableArray<byte>
        DistanceContextMap : ImmutableArray<byte>
        /// How many codes each context map chooses between.
        LiteralTrees : int
        DistanceTrees : int
        LiteralCodes : ImmutableArray<PrefixCode>
        CommandCodes : ImmutableArray<PrefixCode>
        DistanceCodes : ImmutableArray<PrefixCode>
    }

/// How far the reading of a compressed metablock's codes has got: what is read next, after everything the earlier
/// cases read. Lists are in reverse order of reading.
[<RequireQualifiedAccess>]
type private CodesStep =
    | Blocks of BlockSwitching list * BlockSwitchingStep
    | DistanceParameters
    | ContextModes of int list
    | LiteralContextMap of ContextMapStep
    | DistanceContextMap of ContextMapStep
    | Codes of BlockCategory * wanted : int * PrefixCode list * PrefixCodeStep

/// Where a category has got to in its blocks.
type private BlockPosition =
    {
        Type : int
        PreviousType : int
        /// How many elements the current block has left.
        Left : int
    }

/// Where to go on with a metablock's commands.
[<RequireQualifiedAccess>]
type private CommandStep =
    | Command
    /// `Count` literals are still to come.
    | Literals
    | Distance
    /// `Count` bytes are still to be copied.
    | Copy
    /// The ring buffer is full, after a literal, with `Count` still to come.
    | WriteThenLiterals
    /// The ring buffer is full, after a word of the dictionary.
    | WriteThenCommand
    /// The ring buffer is full, in the middle of a copy or at its end.
    | WriteThenCopy

type private CommandRegisters =
    {
        Literals : BlockPosition
        Commands : BlockPosition
        Distances : BlockPosition
        Count : int
        CopyLength : int
        /// Which code the next distance is read with, or, once it has been read, whether it was the last one again.
        DistanceContext : int
        /// Whether the command says that its distance is the last one again.
        ReusesDistance : bool
        Distance : int
    }

/// What one step of a metablock's commands led to.
[<RequireQualifiedAccess>]
type private CommandMove =
    | Next of CommandRegisters * CommandStep
    /// The call can do no more, and the next is to go on from here.
    | Stop of CommandRegisters * CommandStep * BrotliResult
    | MetablockDone
    | Invalid
    | Undecidable of BrotliUndecidable

[<RequireQualifiedAccess>]
type private BrotliMode =
    | StreamHeader
    | MetablockHeader of MetablockHeaderStep
    | Metadata
    | Uncompressed
    /// The ring buffer is full.
    | WriteThenUncompressed
    /// The record holds what has been read so far, and empty arrays for what has not.
    | Codes of MetablockCodes * CodesStep
    | Commands of MetablockCodes * CommandRegisters * CommandStep
    | MetablockDone
    | Done

/// A decoder between two calls of `BrotliDecoder.run`. An immutable value.
type BrotliDecoderState =
    private
        {
            Version : BrotliVersion
            Mode : BrotliMode
            Failed : bool
            /// Bits consumed from the input and not yet used, the first in the lowest place.
            Hold : uint64
            HoldBits : int
            /// Bytes consumed from the input which the reader has not got to yet: those of an element that did not
            /// arrive whole, and is to be read again from its start.
            Tail : ImmutableArray<byte>
            /// The base-two logarithm of the window's size, or 0 before the stream's header has been read.
            WindowBits : int
            IsLastMetablock : bool
            /// How many bytes the metablock has still to output. Less than 0 if it has output too many.
            Remaining : int
            /// The size of the library's ring buffer, or 0 before it has one. This has no such buffer, but the
            /// library stops to write output whenever its own is full.
            RingSize : int
            /// The size it will have when the current metablock begins.
            NextRingSize : int
            /// How many bytes had been decoded when the ring buffer last began again from its start.
            RingStart : int64
            /// How many bytes have been decoded, and how many of those have been output.
            Decoded : int64
            Sent : int64
            /// The last bytes decoded, up to `Decoded`: all those that have not been output, and all that a copy
            /// can still reach.
            History : ImmutableArray<byte>
            /// The last four distances, the last written being the one before `RecentIndex` modulo 4.
            RecentDistances : ImmutableArray<int>
            RecentIndex : int
        }

/// What one call of `BrotliDecoder.run` did.
type BrotliOutcome =
    {
        State : BrotliDecoderState
        Result : BrotliResult
        /// How many bytes of the input were consumed.
        Consumed : int64
        Output : ImmutableArray<byte>
    }

/// Whether some part of a stream could be read.
[<RequireQualifiedAccess>]
type private Reading<'step, 'value> =
    | Complete of 'value
    /// The input ended, and reading is to go on from `step`.
    | OutOfInput of 'step
    | Invalid

/// Reads bits, of the input after whatever earlier calls left. Never outlives the call.
///
/// The library asks for whole bytes only as it needs them, and which bytes it has asked for decides what `Tail` holds
/// afterwards, so this asks when the library does. (Far from the end of the input the library reads
/// faster, further ahead. It stops doing so while there is still at least a byte it has not asked for, and
/// asking for that leaves it where this is.)
[<Sealed>]
type private BrotliBits (state : BrotliDecoderState, input : ByteSource) =
    let availableIn = int64<uint64> (min input.Length (uint64<int64> Int64.MaxValue))
    let tail = ResizeArray<byte> state.Tail
    let mutable hold = state.Hold
    let mutable holdBits = state.HoldBits
    // Bytes of the input that the library says it has consumed.
    let mutable consumed = 0L
    // The next byte to read, and the end of what there is: of `tail` if there is one, and otherwise of the input.
    let mutable next = 0L

    let mutable last =
        if tail.Count = 0 then
            availableIn
        else
            int64<int> tail.Count

    member _.Hold : uint64 = hold
    member _.HoldBits : int = holdBits
    member _.Tail : ImmutableArray<byte> = ImmutableArray.CreateRange tail
    member _.Consumed : int64 = consumed

    /// Whether bytes come from the tail, rather than from the input.
    member _.InTail : bool = tail.Count <> 0
    member _.AtEnd : bool = next = last

    member _.NextByte () : byte =
        let b =
            if tail.Count = 0 then
                (input.Read next 1).[0]
            else
                tail.[int<int64> next]

        next <- next + 1L
        b

    member this.Pull () : bool =
        if this.AtEnd then
            false
        else
            hold <- hold ||| (uint64<byte> (this.NextByte ()) <<< holdBits)
            holdBits <- holdBits + 8
            true

    /// Whether there are `count` bits in `Hold`, once as many bytes as that needs have been pulled. Keeps those
    /// that were pulled if there are too few.
    member this.Need (count : int) : bool =
        while holdBits < count && this.Pull () do
            ()

        holdBits >= count

    member _.Peek (count : int) : int =
        int<uint64> (hold &&& ((1UL <<< count) - 1UL))

    member _.Drop (count : int) : unit =
        hold <- hold >>> count
        holdBits <- holdBits - count

    member this.Take (count : int) : int =
        let bits = this.Peek count
        this.Drop count
        bits

    /// The next symbol of `code`, if all its bits are already in `Hold`, without using them up.
    member _.TryPeekSymbol (code : PrefixCode) : struct (int * int) voption = PrefixCode.tryDecode code hold holdBits

    member this.TrySymbol (code : PrefixCode) : int voption =
        this.Need PrefixCode.MaxCodeLength |> ignore<bool>

        match this.TryPeekSymbol code with
        | ValueNone -> ValueNone
        | ValueSome (struct (symbol, length)) ->
            this.Drop length
            ValueSome symbol

    /// Uses up the bits before the next whole byte. Whether they were all 0.
    member this.DropToByteBoundary () : bool = this.Take (holdBits &&& 7) = 0

    member _.Save () : struct (uint64 * int * int64) = struct (hold, holdBits, next)

    member _.Restore (struct (savedHold, savedBits, savedNext) : struct (uint64 * int * int64)) : unit =
        hold <- savedHold
        holdBits <- savedBits
        next <- savedNext

    /// How many whole bytes there are to read.
    member _.BytesLeft : int64 = int64<int> (holdBits >>> 3) + (last - next)

    /// The next whole byte, when no part of one has been used.
    member this.TakeByte () : byte =
        if holdBits > 0 then
            byte<int> (this.Take 8)
        else
            this.NextByte ()

    /// Forgets the tail, and reads from the input.
    member _.LeaveTail () : unit =
        tail.Clear ()
        next <- consumed
        last <- availableIn

    /// Moves a byte of the input to the end of the tail, which is then read again from its start. Whether there was
    /// a byte.
    member _.ExtendTail () : bool =
        if consumed = availableIn then
            false
        else
            tail.Add ((input.Read consumed 1).[0])
            consumed <- consumed + 1L
            next <- 0L
            last <- int64<int> tail.Count
            true

    /// Moves what is left of the input to the tail.
    member _.KeepRest () : unit =
        for index in next .. last - 1L do
            tail.Add ((input.Read index 1).[0])

        consumed <- last
        next <- 0L
        last <- int64<int> tail.Count

    /// Gives back the whole bytes that have not been used, and says that the rest were consumed.
    member _.GiveBack () : unit =
        let unused = holdBits >>> 3
        next <- next - int64<int> unused
        holdBits <- holdBits &&& 7
        hold <- hold &&& ((1UL <<< holdBits) - 1UL)

        if next < consumed then
            failwith "BUG: the Brotli decoder gave back input that an earlier call consumed"

        consumed <- next

/// The parts of a metablock's header, each read as far as the input goes.
[<RequireQualifiedAccess>]
module private BrotliHeader =
    let rec smallNumber (bits : BrotliBits) (step : SmallNumberStep) : Reading<SmallNumberStep, int> =
        match step with
        | SmallNumberStep.IsZero ->
            if not (bits.Need 1) then Reading.OutOfInput step
            elif bits.Take 1 = 0 then Reading.Complete 0
            else smallNumber bits SmallNumberStep.Width
        | SmallNumberStep.Width ->
            if not (bits.Need 3) then
                Reading.OutOfInput step
            else

            match bits.Take 3 with
            | 0 -> Reading.Complete 1
            | width -> smallNumber bits (SmallNumberStep.Extra width)
        | SmallNumberStep.Extra width ->
            if bits.Need width then
                Reading.Complete ((1 <<< width) + bits.Take width)
            else
                Reading.OutOfInput step

    /// Reads the lengths of a code's symbols, given the code they are in.
    let private codeLengths
        (bits : BrotliBits)
        (alphabet : int)
        (code : PrefixCode)
        (start : CodeLengthsStep)
        : Reading<CodeLengthsStep, PrefixCode>
        =
        let mutable step = start
        let mutable answer = ValueNone

        while answer.IsNone do
            if step.Space = 0 then
                answer <- ValueSome (Reading.Complete (PrefixCode.create (List.rev step.Lengths)))
            elif step.Symbol = alphabet then
                answer <- ValueSome Reading.Invalid
            else

            match bits.TryPeekSymbol code with
            | ValueSome (struct (0, used)) ->
                bits.Drop used

                step <-
                    { step with
                        Symbol = step.Symbol + 1
                        Repeats = 0
                    }
            | ValueSome (struct (length, used)) when length < 16 ->
                bits.Drop used

                step <-
                    { step with
                        Symbol = step.Symbol + 1
                        Lengths = struct (step.Symbol, length) :: step.Lengths
                        Space = step.Space - (32768 >>> length)
                        Previous = length
                        Repeats = 0
                    }
            // 16 repeats the last length that was not 0, with 2 extra bits, and 17 repeats 0, with 3.
            | ValueSome (struct (instruction, used)) when bits.HoldBits >= used + instruction - 14 ->
                bits.Drop used
                let extraBits = instruction - 14
                let extra = bits.Take extraBits
                let repeated = if instruction = 16 then step.Previous else 0
                let before = if repeated = step.Repeated then step.Repeats else 0

                let repeats = (if before > 0 then (before - 2) <<< extraBits else 0) + extra + 3

                let symbols = repeats - before

                if step.Symbol + symbols > alphabet then
                    answer <- ValueSome Reading.Invalid
                else

                let added =
                    if repeated = 0 then
                        []
                    else
                        List.init symbols (fun i -> struct (step.Symbol + symbols - 1 - i, repeated))

                step <-
                    { step with
                        Symbol = step.Symbol + symbols
                        Lengths = added @ step.Lengths
                        Space =
                            if repeated = 0 then
                                step.Space
                            else
                                step.Space - symbols * (32768 >>> repeated)
                        Repeated = repeated
                        Repeats = repeats
                    }
            | _ ->
                if not (bits.Pull ()) then
                    answer <- ValueSome (Reading.OutOfInput step)

        answer.Value

    /// Reads a prefix code over the symbols below `alphabet`, of which there are at least 2.
    let rec prefixCode
        (bits : BrotliBits)
        (alphabet : int)
        (step : PrefixCodeStep)
        : Reading<PrefixCodeStep, PrefixCode>
        =
        match step with
        | PrefixCodeStep.Kind ->
            if not (bits.Need 2) then
                Reading.OutOfInput step
            else

            match bits.Take 2 with
            | 1 -> prefixCode bits alphabet PrefixCodeStep.SymbolCount
            | skipped -> prefixCode bits alphabet (PrefixCodeStep.CodeLengthLengths (skipped, 32, []))
        | PrefixCodeStep.SymbolCount ->
            if bits.Need 2 then
                prefixCode bits alphabet (PrefixCodeStep.Symbols (bits.Take 2 + 1, []))
            else
                Reading.OutOfInput step
        | PrefixCodeStep.Symbols (count, symbols) when List.length symbols < count ->
            let width =
                32 - Numerics.BitOperations.LeadingZeroCount (uint32<int> (alphabet - 1))

            if not (bits.Need width) then
                Reading.OutOfInput step
            else

            let symbol = bits.Take width

            if symbol >= alphabet then
                Reading.Invalid
            else
                prefixCode bits alphabet (PrefixCodeStep.Symbols (count, symbol :: symbols))
        | PrefixCodeStep.Symbols (_, symbols) ->
            if List.length (List.distinct symbols) <> List.length symbols then
                Reading.Invalid
            else

            match List.rev symbols with
            | [ only ] -> Reading.Complete (PrefixCode.single only)
            | [ _ ; _ ] ->
                List.sort symbols
                |> List.map (fun symbol -> struct (symbol, 1))
                |> PrefixCode.create
                |> Reading.Complete
            | [ first ; second ; third ] ->
                struct (first, 1)
                :: [ struct (min second third, 2) ; struct (max second third, 2) ]
                |> PrefixCode.create
                |> Reading.Complete
            | _ -> prefixCode bits alphabet (PrefixCodeStep.Shape symbols)
        | PrefixCodeStep.Shape symbols ->
            if not (bits.Need 1) then
                Reading.OutOfInput step
            else

            match bits.Take 1, List.rev symbols with
            | 1, [ first ; second ; third ; fourth ] ->
                [
                    struct (first, 1)
                    struct (second, 2)
                    struct (min third fourth, 3)
                    struct (max third fourth, 3)
                ]
                |> PrefixCode.create
                |> Reading.Complete
            | _ ->
                List.sort symbols
                |> List.map (fun symbol -> struct (symbol, 2))
                |> PrefixCode.create
                |> Reading.Complete
        | PrefixCodeStep.CodeLengthLengths (index, space, lengths) when
            index < BrotliTables.codeLengthOrder.Length && space > 0
            ->
            bits.Need 4 |> ignore<bool>
            let struct (length, used) = BrotliTables.codeLengthLengths.[bits.Peek 4]

            if used > bits.HoldBits then
                Reading.OutOfInput step
            else

            bits.Drop used

            if length = 0 then
                prefixCode bits alphabet (PrefixCodeStep.CodeLengthLengths (index + 1, space, lengths))
            else
                PrefixCodeStep.CodeLengthLengths (
                    index + 1,
                    space - (32 >>> length),
                    struct (BrotliTables.codeLengthOrder.[index], length) :: lengths
                )
                |> prefixCode bits alphabet
        | PrefixCodeStep.CodeLengthLengths (_, space, lengths) ->
            let code =
                match lengths with
                | [ struct (symbol, _) ] -> Some (PrefixCode.single symbol)
                | _ when space = 0 ->
                    lengths
                    |> List.sortBy (fun (struct (symbol, _)) -> symbol)
                    |> PrefixCode.create
                    |> Some
                | _ -> None

            match code with
            | None -> Reading.Invalid
            | Some code ->
                PrefixCodeStep.CodeLengths (
                    code,
                    {
                        Symbol = 0
                        Lengths = []
                        Space = 32768
                        Previous = 8
                        Repeated = 0
                        Repeats = 0
                    }
                )
                |> prefixCode bits alphabet
        | PrefixCodeStep.CodeLengths (code, step) ->
            match codeLengths bits alphabet code step with
            | Reading.Complete code -> Reading.Complete code
            | Reading.OutOfInput step -> Reading.OutOfInput (PrefixCodeStep.CodeLengths (code, step))
            | Reading.Invalid -> Reading.Invalid

    let rec blockLength
        (bits : BrotliBits)
        (code : PrefixCode)
        (step : BlockLengthStep)
        : Reading<BlockLengthStep, int>
        =
        match step with
        | BlockLengthStep.Symbol ->
            match bits.TrySymbol code with
            | ValueNone -> Reading.OutOfInput step
            | ValueSome symbol -> blockLength bits code (BlockLengthStep.Extra symbol)
        | BlockLengthStep.Extra symbol ->
            let struct (first, extraBits) = BrotliTables.blockLengths.[symbol]

            if bits.Need extraBits then
                Reading.Complete (first + bits.Take extraBits)
            else
                Reading.OutOfInput step

    let rec blockSwitching
        (bits : BrotliBits)
        (step : BlockSwitchingStep)
        : Reading<BlockSwitchingStep, BlockSwitching>
        =
        match step with
        | BlockSwitchingStep.TypeCount count ->
            match smallNumber bits count with
            | Reading.Invalid -> Reading.Invalid
            | Reading.OutOfInput count -> Reading.OutOfInput (BlockSwitchingStep.TypeCount count)
            | Reading.Complete 0 ->
                Reading.Complete
                    {
                        Types = 1
                        Codes = None
                        // As many as a metablock can be long.
                        FirstLength = 1 <<< 24
                    }
            | Reading.Complete others ->
                blockSwitching bits (BlockSwitchingStep.TypeCode (others + 1, PrefixCodeStep.Kind))
        | BlockSwitchingStep.TypeCode (types, step) ->
            match prefixCode bits (types + 2) step with
            | Reading.Invalid -> Reading.Invalid
            | Reading.OutOfInput step -> Reading.OutOfInput (BlockSwitchingStep.TypeCode (types, step))
            | Reading.Complete typeCode ->
                blockSwitching bits (BlockSwitchingStep.LengthCode (types, typeCode, PrefixCodeStep.Kind))
        | BlockSwitchingStep.LengthCode (types, typeCode, step) ->
            match prefixCode bits BrotliTables.blockLengths.Length step with
            | Reading.Invalid -> Reading.Invalid
            | Reading.OutOfInput step -> Reading.OutOfInput (BlockSwitchingStep.LengthCode (types, typeCode, step))
            | Reading.Complete lengthCode ->
                BlockSwitchingStep.FirstLength (types, typeCode, lengthCode, BlockLengthStep.Symbol)
                |> blockSwitching bits
        | BlockSwitchingStep.FirstLength (types, typeCode, lengthCode, step) ->
            match blockLength bits lengthCode step with
            | Reading.Invalid -> Reading.Invalid
            | Reading.OutOfInput step ->
                Reading.OutOfInput (BlockSwitchingStep.FirstLength (types, typeCode, lengthCode, step))
            | Reading.Complete length ->
                Reading.Complete
                    {
                        Types = types
                        Codes = Some (typeCode, lengthCode)
                        FirstLength = length
                    }

    let private inverseMoveToFront (entries : ImmutableArray<byte>) : ImmutableArray<byte> =
        let order = ResizeArray<byte> (Seq.init 256 byte<int>)

        entries
        |> Seq.map (fun index ->
            let value = order.[int<byte> index]
            order.RemoveAt (int<byte> index)
            order.Insert (0, value)
            value
        )
        |> ImmutableArray.CreateRange

    /// Reads a context map of `size` entries, and how many codes it chooses between.
    let rec contextMap
        (bits : BrotliBits)
        (size : int)
        (step : ContextMapStep)
        : Reading<ContextMapStep, int * ImmutableArray<byte>>
        =
        match step with
        | ContextMapStep.TreeCount count ->
            match smallNumber bits count with
            | Reading.Invalid -> Reading.Invalid
            | Reading.OutOfInput count -> Reading.OutOfInput (ContextMapStep.TreeCount count)
            | Reading.Complete 0 -> Reading.Complete (1, ImmutableArray.CreateRange (Seq.replicate size 0uy))
            | Reading.Complete others -> contextMap bits size (ContextMapStep.LongestRun (others + 1))
        | ContextMapStep.LongestRun trees ->
            // The library waits for five bits even if the first says that it is the only one.
            if not (bits.Need 5) then
                Reading.OutOfInput step
            else

            let longestRun = if bits.Take 1 = 0 then 0 else bits.Take 4 + 1

            contextMap bits size (ContextMapStep.Code (trees, longestRun, PrefixCodeStep.Kind))
        | ContextMapStep.Code (trees, longestRun, step) ->
            match prefixCode bits (trees + longestRun) step with
            | Reading.Invalid -> Reading.Invalid
            | Reading.OutOfInput step -> Reading.OutOfInput (ContextMapStep.Code (trees, longestRun, step))
            | Reading.Complete code ->
                ContextMapStep.Entries (trees, longestRun, code, ImmutableArray.Empty, ValueNone)
                |> contextMap bits size
        | ContextMapStep.Entries (trees, longestRun, code, entries, run) ->
            let entries = entries.ToBuilder ()
            let mutable run = run
            let mutable answer = ValueNone

            while answer.IsNone && (run.IsSome || entries.Count < size) do
                match run with
                | ValueSome extraBits ->
                    if not (bits.Need extraBits) then
                        answer <- ValueSome true
                    else

                    let zeros = (1 <<< extraBits) + bits.Take extraBits

                    if entries.Count + zeros > size then
                        answer <- ValueSome false
                    else
                        entries.AddRange (Seq.replicate zeros 0uy)
                        run <- ValueNone
                | ValueNone ->
                    match bits.TrySymbol code with
                    | ValueNone -> answer <- ValueSome true
                    | ValueSome symbol when symbol > 0 && symbol <= longestRun -> run <- ValueSome symbol
                    | ValueSome symbol -> entries.Add (byte<int> (max 0 (symbol - longestRun)))

            match answer with
            | ValueNone -> contextMap bits size (ContextMapStep.Transform (trees, entries.ToImmutable ()))
            | ValueSome false -> Reading.Invalid
            | ValueSome true ->
                ContextMapStep.Entries (trees, longestRun, code, entries.ToImmutable (), run)
                |> Reading.OutOfInput
        | ContextMapStep.Transform (trees, entries) ->
            if not (bits.Need 1) then
                Reading.OutOfInput step
            else
                let entries =
                    if bits.Take 1 = 0 then
                        entries
                    else
                        inverseMoveToFront entries

                Reading.Complete (trees, entries)

/// One call of `BrotliDecoder.run`. Never outlives the call.
[<Sealed>]
type private BrotliRun (state : BrotliDecoderState, input : ByteSource, availableOut : uint64) =
    let bits = BrotliBits (state, input)
    let decoded = ResizeArray<byte> ()
    let mutable mode = state.Mode
    let mutable windowBits = state.WindowBits
    let mutable isLastMetablock = state.IsLastMetablock
    let mutable remaining = state.Remaining
    let mutable ringSize = state.RingSize
    let mutable nextRingSize = state.NextRingSize
    let mutable ringStart = state.RingStart
    let mutable sent = state.Sent
    let mutable room = availableOut
    let recentDistances = Seq.toArray state.RecentDistances
    let mutable recentIndex = state.RecentIndex

    let total () : int64 =
        state.Decoded + int64<int> decoded.Count

    /// How far into the library's ring buffer it has got.
    let position () : int64 = total () - ringStart

    let ringIsWindow () : bool = ringSize = (1 <<< windowBits)

    /// The byte decoded `distance` bytes ago, or 0 before the first.
    let byteBack (distance : int) : byte =
        if distance <= decoded.Count then
            decoded.[decoded.Count - distance]
        elif int64<int> distance <= total () then
            state.History.[state.History.Length - (distance - decoded.Count)]
        else
            0uy

    /// The library's `WriteRingBuffer`: output what there is room for of what has been decoded. `Error` if the
    /// metablock has output more than it should, `NeedsMoreOutput` if there was not room, and `Success` otherwise. If
    /// the ring buffer could still grow, not having room is no matter, unless `force`.
    let write (force : bool) : BrotliResult =
        if remaining < 0 then
            BrotliResult.Error
        else

        let unsent = ringStart + min (position ()) (int64<int> ringSize) - sent

        let count =
            if uint64<int64> unsent <= room then
                unsent
            else
                int64<uint64> room

        room <- room - uint64<int64> count
        sent <- sent + count

        if count < unsent then
            if ringIsWindow () || force then
                BrotliResult.NeedsMoreOutput
            else
                BrotliResult.Success
        else

        if ringIsWindow () && position () >= int64<int> ringSize then
            ringStart <- ringStart + int64<int> ringSize

        BrotliResult.Success

    /// The library's `BrotliCalculateRingBufferSize`, for a metablock of `remaining` bytes.
    let calculateRingSize () : unit =
        let window = 1 <<< windowBits

        if ringSize <> window then
            let least =
                max (if ringSize = 0 then 1024 else ringSize) (int<int64> (position ()) + remaining)

            let mutable size = window

            while size >>> 1 >= least do
                size <- size >>> 1

            nextRingSize <- size

    let streamHeader () : BrotliResult =
        if bits.HoldBits = 0 && not (bits.Pull ()) then
            BrotliResult.NeedsMoreInput
        else

        let size =
            if bits.Take 1 = 0 then
                Some 16
            else

            match bits.Take 3 with
            | 0 ->
                match bits.Take 3 with
                | 0 -> Some 17
                // The first bits of a "large window" stream, which this library reads only when told to expect one.
                | 1 -> None
                | n -> Some (8 + n)
            | n -> Some (17 + n)

        match size with
        | None -> BrotliResult.Error
        | Some size ->
            windowBits <- size
            mode <- BrotliMode.MetablockHeader MetablockHeaderStep.IsLast
            BrotliResult.Success

    let beginCompressed () : unit =
        let unread =
            {
                Types = 1
                Codes = None
                FirstLength = 0
            }

        mode <-
            BrotliMode.Codes (
                {
                    LiteralBlocks = unread
                    CommandBlocks = unread
                    DistanceBlocks = unread
                    PostfixBits = 0
                    DirectDistances = 0
                    ContextModes = ImmutableArray.Empty
                    LiteralContextMap = ImmutableArray.Empty
                    DistanceContextMap = ImmutableArray.Empty
                    LiteralTrees = 0
                    DistanceTrees = 0
                    LiteralCodes = ImmutableArray.Empty
                    CommandCodes = ImmutableArray.Empty
                    DistanceCodes = ImmutableArray.Empty
                },
                CodesStep.Blocks ([], BlockSwitchingStep.TypeCount SmallNumberStep.IsZero)
            )

    /// Reads one field of the metablock's header, or part of its length.
    let metablockHeader (step : MetablockHeaderStep) : BrotliResult =
        let wait () : BrotliResult = BrotliResult.NeedsMoreInput

        let go (step : MetablockHeaderStep) : BrotliResult =
            mode <- BrotliMode.MetablockHeader step
            BrotliResult.Success

        let compressed (length : int) : BrotliResult =
            remaining <- length
            calculateRingSize ()
            beginCompressed ()
            BrotliResult.Success

        /// Leaves the metablock's bits for its bytes.
        let aligned (length : int) (next : BrotliMode) : BrotliResult =
            remaining <- length

            if bits.DropToByteBoundary () then
                mode <- next
                BrotliResult.Success
            else
                BrotliResult.Error

        match step with
        | MetablockHeaderStep.IsLast ->
            if not (bits.Need 1) then
                wait ()
            else

            remaining <- 0
            isLastMetablock <- bits.Take 1 = 1

            go (
                if isLastMetablock then
                    MetablockHeaderStep.IsEmpty
                else
                    MetablockHeaderStep.NibbleCount
            )
        | MetablockHeaderStep.IsEmpty ->
            if not (bits.Need 1) then
                wait ()
            elif bits.Take 1 = 1 then
                mode <- BrotliMode.MetablockDone
                BrotliResult.Success
            else
                go MetablockHeaderStep.NibbleCount
        | MetablockHeaderStep.NibbleCount ->
            if not (bits.Need 2) then
                wait ()
            else

            match bits.Take 2 with
            | 3 -> go MetablockHeaderStep.Reserved
            | n -> go (MetablockHeaderStep.Length (n + 4, 0, 0))
        | MetablockHeaderStep.Length (nibbles, index, length) when index = nibbles ->
            if isLastMetablock then
                compressed (length + 1)
            else
                go (MetablockHeaderStep.IsUncompressed (length + 1))
        | MetablockHeaderStep.Length (nibbles, index, length) ->
            if not (bits.Need 4) then
                wait ()
            else

            let nibble = bits.Take 4

            if index + 1 = nibbles && nibbles > 4 && nibble = 0 then
                BrotliResult.Error
            else
                go (MetablockHeaderStep.Length (nibbles, index + 1, length ||| (nibble <<< (4 * index))))
        | MetablockHeaderStep.IsUncompressed length ->
            if not (bits.Need 1) then
                wait ()
            elif bits.Take 1 = 0 then
                compressed length
            else

            match aligned length BrotliMode.Uncompressed with
            | BrotliResult.Success ->
                calculateRingSize ()
                BrotliResult.Success
            | result -> result
        | MetablockHeaderStep.Reserved ->
            if not (bits.Need 1) then wait ()
            elif bits.Take 1 = 1 then BrotliResult.Error
            else go MetablockHeaderStep.SkipByteCount
        | MetablockHeaderStep.SkipByteCount ->
            if not (bits.Need 2) then
                wait ()
            else

            match bits.Take 2 with
            | 0 -> aligned 0 BrotliMode.Metadata
            | n -> go (MetablockHeaderStep.SkipLength (n, 0, 0))
        | MetablockHeaderStep.SkipLength (bytes, index, length) when index = bytes ->
            aligned (length + 1) BrotliMode.Metadata
        | MetablockHeaderStep.SkipLength (bytes, index, length) ->
            if not (bits.Need 8) then
                wait ()
            else

            let b = bits.Take 8

            if index + 1 = bytes && bytes > 1 && b = 0 then
                BrotliResult.Error
            else
                go (MetablockHeaderStep.SkipLength (bytes, index + 1, length ||| (b <<< (8 * index))))

    let metadata () : BrotliResult =
        while remaining > 0 && bits.BytesLeft > 0L do
            bits.TakeByte () |> ignore<byte>
            remaining <- remaining - 1

        if remaining = 0 then
            mode <- BrotliMode.MetablockDone
            BrotliResult.Success
        else
            BrotliResult.NeedsMoreInput

    let uncompressed () : BrotliResult =
        ringSize <- nextRingSize

        while remaining > 0 && bits.BytesLeft > 0L && position () < int64<int> ringSize do
            decoded.Add (bits.TakeByte ())
            remaining <- remaining - 1

        if position () >= int64<int> (1 <<< windowBits) then
            mode <- BrotliMode.WriteThenUncompressed
            BrotliResult.Success
        elif remaining = 0 then
            mode <- BrotliMode.MetablockDone
            BrotliResult.Success
        else
            BrotliResult.NeedsMoreInput

    let beginCommands (codes : MetablockCodes) : unit =
        let start (switching : BlockSwitching) : BlockPosition =
            {
                Type = 0
                PreviousType = 1
                Left = switching.FirstLength
            }

        ringSize <- nextRingSize

        mode <-
            BrotliMode.Commands (
                codes,
                {
                    Literals = start codes.LiteralBlocks
                    Commands = start codes.CommandBlocks
                    Distances = start codes.DistanceBlocks
                    Count = 0
                    CopyLength = 0
                    DistanceContext = 0
                    ReusesDistance = false
                    Distance = 0
                },
                CommandStep.Command
            )

    /// Reads one part of a compressed metablock's codes.
    let readCodes (codes : MetablockCodes) (step : CodesStep) : BrotliResult =
        let go (codes : MetablockCodes) (step : CodesStep) : BrotliResult =
            mode <- BrotliMode.Codes (codes, step)
            BrotliResult.Success

        let continueWith
            (suspended : 'step -> CodesStep)
            (complete : 'value -> BrotliResult)
            (reading : Reading<'step, 'value>)
            : BrotliResult
            =
            match reading with
            | Reading.Invalid -> BrotliResult.Error
            | Reading.Complete value -> complete value
            | Reading.OutOfInput step ->
                mode <- BrotliMode.Codes (codes, suspended step)
                BrotliResult.NeedsMoreInput

        match step with
        | CodesStep.Blocks (categories, step) ->
            BrotliHeader.blockSwitching bits step
            |> continueWith
                (fun step -> CodesStep.Blocks (categories, step))
                (fun category ->
                    match category :: categories with
                    | [ distances ; commands ; literals ] ->
                        go
                            { codes with
                                LiteralBlocks = literals
                                CommandBlocks = commands
                                DistanceBlocks = distances
                            }
                            CodesStep.DistanceParameters
                    | categories ->
                        CodesStep.Blocks (categories, BlockSwitchingStep.TypeCount SmallNumberStep.IsZero)
                        |> go codes
                )
        | CodesStep.DistanceParameters ->
            if not (bits.Need 6) then
                BrotliResult.NeedsMoreInput
            else

            let postfixBits = bits.Take 2

            go
                { codes with
                    PostfixBits = postfixBits
                    DirectDistances = bits.Take 4 <<< postfixBits
                }
                (CodesStep.ContextModes [])
        | CodesStep.ContextModes modes when List.length modes = codes.LiteralBlocks.Types ->
            CodesStep.LiteralContextMap (ContextMapStep.TreeCount SmallNumberStep.IsZero)
            |> go
                { codes with
                    ContextModes = ImmutableArray.CreateRange (List.rev modes)
                }
        | CodesStep.ContextModes modes ->
            if bits.Need 2 then
                go codes (CodesStep.ContextModes (bits.Take 2 :: modes))
            else
                BrotliResult.NeedsMoreInput
        | CodesStep.LiteralContextMap step ->
            BrotliHeader.contextMap bits (codes.LiteralBlocks.Types * 64) step
            |> continueWith
                CodesStep.LiteralContextMap
                (fun (trees, map) ->
                    CodesStep.DistanceContextMap (ContextMapStep.TreeCount SmallNumberStep.IsZero)
                    |> go
                        { codes with
                            LiteralContextMap = map
                            LiteralTrees = trees
                        }
                )
        | CodesStep.DistanceContextMap step ->
            BrotliHeader.contextMap bits (codes.DistanceBlocks.Types * 4) step
            |> continueWith
                CodesStep.DistanceContextMap
                (fun (trees, map) ->
                    CodesStep.Codes (BlockCategory.Literals, codes.LiteralTrees, [], PrefixCodeStep.Kind)
                    |> go
                        { codes with
                            DistanceContextMap = map
                            DistanceTrees = trees
                        }
                )
        | CodesStep.Codes (category, wanted, read, step) ->
            let alphabet =
                match category with
                | BlockCategory.Literals -> 256
                | BlockCategory.Commands -> 64 * BrotliTables.commandGroups.Length
                | BlockCategory.Distances -> 16 + codes.DirectDistances + (24 <<< (codes.PostfixBits + 1))

            BrotliHeader.prefixCode bits alphabet step
            |> continueWith
                (fun step -> CodesStep.Codes (category, wanted, read, step))
                (fun code ->
                    let read = code :: read

                    if List.length read < wanted then
                        go codes (CodesStep.Codes (category, wanted, read, PrefixCodeStep.Kind))
                    else

                    let all = ImmutableArray.CreateRange (List.rev read)

                    match category with
                    | BlockCategory.Literals ->
                        CodesStep.Codes (BlockCategory.Commands, codes.CommandBlocks.Types, [], PrefixCodeStep.Kind)
                        |> go
                            { codes with
                                LiteralCodes = all
                            }
                    | BlockCategory.Commands ->
                        CodesStep.Codes (BlockCategory.Distances, codes.DistanceTrees, [], PrefixCodeStep.Kind)
                        |> go
                            { codes with
                                CommandCodes = all
                            }
                    | BlockCategory.Distances ->
                        beginCommands
                            { codes with
                                DistanceCodes = all
                            }

                        BrotliResult.Success
                )

    let number (extraBits : int) : int option =
        if bits.Need extraBits then
            Some (bits.Take extraBits)
        else
            None

    /// Reads a symbol of `code`, and then what `rest` reads after it. `None` if the input ends first, and then none of
    /// it has been used. As in the library, the bytes that were pulled for the symbol stay pulled if it did not all
    /// arrive, but if `rest` did not then every byte is taken back.
    let symbolThen (code : PrefixCode) (rest : int -> 'a option) : 'a option =
        let before = bits.Save ()

        match bits.TrySymbol code with
        | ValueNone -> None
        | ValueSome symbol ->

        match rest symbol with
        | Some value -> Some value
        | None ->
            bits.Restore before
            None

    /// The block after `block`, whose type and length `typeCode` and `lengthCode` give, or `None` if the input ends first.
    let nextBlock
        (types : int)
        (typeCode : PrefixCode, lengthCode : PrefixCode)
        (block : BlockPosition)
        : BlockPosition option
        =
        fun code ->
            match BrotliHeader.blockLength bits lengthCode BlockLengthStep.Symbol with
            | Reading.Invalid
            | Reading.OutOfInput _ -> None
            | Reading.Complete length ->

            let next =
                match code with
                | 0 -> block.PreviousType
                | 1 -> block.Type + 1
                | code -> code - 2

            Some
                {
                    Type = if next >= types then next - types else next
                    PreviousType = block.Type
                    Left = length
                }
        |> symbolThen typeCode

    let command (codes : MetablockCodes) (registers : CommandRegisters) : CommandRegisters option =
        fun symbol ->
            let struct (insertGroup, copyGroup) = BrotliTables.commandGroups.[symbol >>> 6]

            let struct (insertBase, insertBits) =
                BrotliTables.insertLengths.[insertGroup + ((symbol >>> 3) &&& 7)]

            let copyCode = copyGroup + (symbol &&& 7)
            let struct (copyBase, copyBits) = BrotliTables.copyLengths.[copyCode]

            match number insertBits with
            | None -> None
            | Some insertExtra ->

            match number copyBits with
            | None -> None
            | Some copyExtra ->
                Some
                    { registers with
                        Commands =
                            { registers.Commands with
                                Left = registers.Commands.Left - 1
                            }
                        Count = insertBase + insertExtra
                        CopyLength = copyBase + copyExtra
                        DistanceContext = min copyCode 3
                        ReusesDistance = symbol < 128
                    }
        |> symbolThen codes.CommandCodes.[registers.Commands.Type]

    /// The distance `code` gives, one of the 16 that are relative to recent distances.
    let recentDistance (registers : CommandRegisters) (code : int) : CommandRegisters =
        let recent (back : int) : int =
            recentDistances.[(recentIndex - back) &&& 3]

        if code <= 3 then
            { registers with
                DistanceContext = (if code = 0 then 1 else 0)
                Distance = recent (code + 1)
            }
        else

        let back, nudge = if code < 10 then 1, code - 4 else 2, code - 10
        let distance = recent back + ImmutableArray.Create(-1, 1, -2, 2, -3, 3).[nudge]

        { registers with
            DistanceContext = 0
            // Too far for any window or dictionary, so an error.
            Distance = if distance <= 0 then Int32.MaxValue else distance
        }

    let distance (codes : MetablockCodes) (registers : CommandRegisters) : CommandRegisters option =
        let tree =
            codes.DistanceContextMap.[registers.Distances.Type * 4 + registers.DistanceContext]

        let registers =
            { registers with
                Distances =
                    { registers.Distances with
                        Left = registers.Distances.Left - 1
                    }
            }

        fun code ->
            if code < 16 then
                Some (recentDistance registers code)
            elif code < 16 + codes.DirectDistances then
                Some
                    { registers with
                        DistanceContext = 0
                        Distance = code - 15
                    }
            else

            // RFC 7932 section 4.
            let code = code - 16 - codes.DirectDistances
            let high = code >>> codes.PostfixBits
            let extraBits = 1 + (high >>> 1)

            match number extraBits with
            | None -> None
            | Some extra ->

            let offset = ((2 + (high &&& 1)) <<< extraBits) - 4

            Some
                { registers with
                    DistanceContext = 0
                    Distance =
                        ((offset + extra) <<< codes.PostfixBits)
                        + (code &&& ((1 <<< codes.PostfixBits) - 1))
                        + codes.DirectDistances
                        + 1
                }
        |> symbolThen codes.DistanceCodes.[int<byte> tree]

    let ringIsFull () : bool = position () >= int64<int> ringSize

    /// After output that completes a command, or a metablock's last literals.
    let unlessDone (registers : CommandRegisters) (next : CommandStep) : CommandMove =
        if remaining <= 0 then
            CommandMove.MetablockDone
        else
            CommandMove.Next (registers, next)

    /// There are more of what `element` names than their only block holds.
    let outlastsBlock (element : BrotliElement) (switching : BlockSwitching) : CommandMove =
        match state.Version with
        // Others may answer with an error, as 1.2.1 does (*measured*).
        | BrotliVersion.Brotli_1_1_0 ->
            BrotliUndecidable.OutlastsOnlyBlock (element, switching.FirstLength)
            |> CommandMove.Undecidable

    // The most frequent loop, so it keeps what changes in locals.
    let literals (codes : MetablockCodes) (registers : CommandRegisters) : CommandMove =
        let mutable block = registers.Literals
        let mutable blockLeft = block.Left
        let mutable count = registers.Count
        let mutable outOfInput = false
        // Whether there are more than the only block holds. The last command may ask for more than the metablock may output, which
        // is noticed only once the ring buffer is full.
        let mutable outlasted = false

        while count > 0 && not outOfInput && not outlasted && not (ringIsFull ()) do
            if blockLeft = 0 then
                match codes.LiteralBlocks.Codes with
                | None -> outlasted <- true
                | Some blockCodes ->

                match nextBlock codes.LiteralBlocks.Types blockCodes block with
                | None -> outOfInput <- true
                | Some next ->
                    block <- next
                    blockLeft <- next.Left
            else
                let context =
                    BrotliTables.literalContext codes.ContextModes.[block.Type] (byteBack 1) (byteBack 2)

                let tree = codes.LiteralContextMap.[block.Type * 64 + context]

                match bits.TrySymbol codes.LiteralCodes.[int<byte> tree] with
                | ValueNone -> outOfInput <- true
                | ValueSome literal ->
                    decoded.Add (byte<int> literal)
                    blockLeft <- blockLeft - 1
                    count <- count - 1

        let registers =
            { registers with
                Literals =
                    { block with
                        Left = blockLeft
                    }
                Count = count
            }

        if outlasted then
            outlastsBlock BrotliElement.Literal codes.LiteralBlocks
        elif outOfInput then
            CommandMove.Stop (registers, CommandStep.Literals, BrotliResult.NeedsMoreInput)
        elif ringIsFull () then
            CommandMove.Next (registers, CommandStep.WriteThenLiterals)
        else
            unlessDone registers CommandStep.Distance

    /// Begins the copy of `CopyLength` bytes from `Distance` ago, or carries it out if they are in the dictionary.
    let beginCopy (registers : CommandRegisters) : CommandMove =
        let reach = int<int64> (min (total ()) (int64<int> ((1 <<< windowBits) - 16)))

        if registers.Distance <= reach then
            // The last distance again changes nothing.
            if registers.DistanceContext = 0 then
                recentDistances.[recentIndex &&& 3] <- registers.Distance
                recentIndex <- recentIndex + 1

            remaining <- remaining - registers.CopyLength

            CommandMove.Next (
                { registers with
                    Count = registers.CopyLength
                },
                CommandStep.Copy
            )
        elif registers.Distance > 0x7FFFFFFC then
            CommandMove.Invalid
        else

        match BrotliDictionary.tryCopy registers.CopyLength (registers.Distance - reach - 1) with
        | None -> CommandMove.Invalid
        // The library refuses an empty word at a distance of up to 120, but there is none so near.
        | Some word ->

        decoded.AddRange word
        remaining <- remaining - word.Length

        if ringIsFull () then
            CommandMove.Next (registers, CommandStep.WriteThenCommand)
        else
            unlessDone registers CommandStep.Command

    let commandStep (codes : MetablockCodes) (registers : CommandRegisters) (step : CommandStep) : CommandMove =
        let orWait (next : ('a -> CommandMove)) (read : 'a option) : CommandMove =
            match read with
            | Some value -> next value
            | None -> CommandMove.Stop (registers, step, BrotliResult.NeedsMoreInput)

        /// Goes on to the next block of what `element` names, which `withBlock` puts in the registers.
        let changeBlock
            (element : BrotliElement)
            (switching : BlockSwitching)
            (block : BlockPosition)
            (withBlock : BlockPosition -> CommandRegisters)
            : CommandMove
            =
            match switching.Codes with
            // Only commands that output nothing can be so many, such as copies of dictionary words that a transform leaves empty.
            | None -> outlastsBlock element switching
            | Some codes ->
                nextBlock switching.Types codes block
                |> orWait (fun block -> CommandMove.Next (withBlock block, step))

        /// Goes on to the step that `next` chooses once what was decoded has been written.
        let afterWrite (next : unit -> CommandMove) : CommandMove =
            match write false with
            | BrotliResult.Success -> next ()
            | result -> CommandMove.Stop (registers, step, result)

        match step with
        | CommandStep.Command when registers.Commands.Left = 0 ->
            changeBlock
                BrotliElement.Command
                codes.CommandBlocks
                registers.Commands
                (fun block ->
                    { registers with
                        Commands = block
                    }
                )
        | CommandStep.Command ->
            command codes registers
            |> orWait (fun registers ->
                remaining <- remaining - registers.Count

                let next =
                    if registers.Count = 0 then
                        CommandStep.Distance
                    else
                        CommandStep.Literals

                CommandMove.Next (registers, next)
            )
        | CommandStep.Literals -> literals codes registers
        | CommandStep.Distance when registers.ReusesDistance ->
            beginCopy
                { registers with
                    DistanceContext = 1
                    Distance = recentDistances.[(recentIndex - 1) &&& 3]
                }
        | CommandStep.Distance when registers.Distances.Left = 0 ->
            changeBlock
                BrotliElement.Distance
                codes.DistanceBlocks
                registers.Distances
                (fun block ->
                    { registers with
                        Distances = block
                    }
                )
        | CommandStep.Distance -> distance codes registers |> orWait beginCopy
        // The last byte may have filled a ring buffer that is smaller than the window, which stays full.
        | CommandStep.Copy when registers.Count = 0 -> unlessDone registers CommandStep.Command
        | CommandStep.Copy ->
            let mutable left = registers.Count

            while left > 0 && not (ringIsFull ()) do
                decoded.Add (byteBack registers.Distance)
                left <- left - 1

            CommandMove.Next (
                { registers with
                    Count = left
                },
                if ringIsFull () then
                    CommandStep.WriteThenCopy
                else
                    CommandStep.Copy
            )
        | CommandStep.WriteThenCopy -> afterWrite (fun () -> CommandMove.Next (registers, CommandStep.Copy))
        | CommandStep.WriteThenCommand -> afterWrite (fun () -> unlessDone registers CommandStep.Command)
        | CommandStep.WriteThenLiterals ->
            afterWrite (fun () ->
                if registers.Count > 0 then
                    CommandMove.Next (registers, CommandStep.Literals)
                else
                    unlessDone registers CommandStep.Distance
            )

    /// Reads and carries out commands until the metablock ends, the input ends, or there is no room for output.
    let commands
        (codes : MetablockCodes)
        (registers : CommandRegisters)
        (step : CommandStep)
        : Result<BrotliResult, BrotliUndecidable>
        =
        let mutable registers = registers
        let mutable step = step
        let mutable answer = ValueNone

        while answer.IsNone do
            match commandStep codes registers step with
            | CommandMove.Next (nextRegisters, nextStep) ->
                registers <- nextRegisters
                step <- nextStep
            | CommandMove.Stop (registers, step, result) ->
                mode <- BrotliMode.Commands (codes, registers, step)
                answer <- ValueSome (Ok result)
            | CommandMove.MetablockDone ->
                mode <- BrotliMode.MetablockDone
                answer <- ValueSome (Ok BrotliResult.Success)
            | CommandMove.Invalid -> answer <- ValueSome (Ok BrotliResult.Error)
            | CommandMove.Undecidable undecidable -> answer <- ValueSome (Error undecidable)

        answer.Value

    let metablockDone () : BrotliResult =
        if remaining < 0 then
            BrotliResult.Error
        elif not isLastMetablock then
            mode <- BrotliMode.MetablockHeader MetablockHeaderStep.IsLast
            BrotliResult.Success
        elif not (bits.DropToByteBoundary ()) then
            BrotliResult.Error
        else
            if not bits.InTail then
                bits.GiveBack ()

            mode <- BrotliMode.Done
            BrotliResult.Success

    let advance () : Result<BrotliResult, BrotliUndecidable> =
        match mode with
        | BrotliMode.StreamHeader -> streamHeader () |> Ok
        | BrotliMode.MetablockHeader step -> metablockHeader step |> Ok
        | BrotliMode.Metadata -> metadata () |> Ok
        | BrotliMode.Uncompressed -> uncompressed () |> Ok
        | BrotliMode.WriteThenUncompressed ->
            match write false with
            | BrotliResult.Success ->
                mode <- BrotliMode.Uncompressed
                Ok BrotliResult.Success
            | result -> Ok result
        | BrotliMode.Codes (codes, step) -> readCodes codes step |> Ok
        | BrotliMode.Commands (codes, registers, step) -> commands codes registers step
        | BrotliMode.MetablockDone -> metablockDone () |> Ok
        | BrotliMode.Done -> failwith "BUG: the Brotli decoder went on after the end of the stream"

    /// What to do about what the last step came to: `Some` answer to the call, or `None` to take another step.
    let settle (result : BrotliResult) : BrotliResult option =
        match result with
        | BrotliResult.Success -> None
        | BrotliResult.NeedsMoreInput ->
            if ringSize <> 0 && write true = BrotliResult.Error then
                // The library does not say here how much input it has consumed.
                Some BrotliResult.Error
            elif not bits.InTail then
                bits.KeepRest ()
                Some result
            elif bits.AtEnd then
                bits.LeaveTail ()
                None
            elif bits.ExtendTail () then
                None
            else
                Some result
        | BrotliResult.NeedsMoreOutput
        | BrotliResult.Error ->
            if bits.InTail then bits.LeaveTail () else bits.GiveBack ()

            Some result

    /// The library's `BrotliDecoderDecompressStream`, after its checks of its arguments.
    member _.Run () : Result<BrotliOutcome, BrotliUndecidable> =
        let mutable answer =
            if bits.InTail then
                settle BrotliResult.NeedsMoreInput |> Option.map Ok
            else
                None

        while answer.IsNone do
            answer <-
                match mode with
                | BrotliMode.Done ->
                    match (if ringSize = 0 then BrotliResult.Success else write true) with
                    | BrotliResult.Success -> Some (Ok BrotliResult.Success)
                    | result -> settle result |> Option.map Ok
                | _ ->
                    match advance () with
                    | Ok result -> settle result |> Option.map Ok
                    | Error undecidable -> Some (Error undecidable)

        match answer.Value with
        | Error undecidable -> Error undecidable
        | Ok result ->

        if bits.InTail && bits.AtEnd then
            bits.LeaveTail ()

        let slice (first : int64) (last : int64) : ImmutableArray<byte> =
            let old = int<int64> (max 0L (state.Decoded - first))
            let wanted = int<int64> (last - first)
            let builder = ImmutableArray.CreateBuilder<byte> wanted
            let fromHistory = min old wanted
            builder.AddRange (state.History.AsSpan (state.History.Length - old, fromHistory))
            let start = int<int64> (max 0L (first - state.Decoded))

            builder.AddRange (
                Runtime.InteropServices.CollectionsMarshal.AsSpan(decoded).Slice (start, wanted - fromHistory)
            )

            builder.MoveToImmutable ()

        {
            Result = result
            Consumed = bits.Consumed
            Output = slice state.Sent sent
            State =
                {
                    Version = state.Version
                    Mode = mode
                    Failed = (result = BrotliResult.Error)
                    Hold = bits.Hold
                    HoldBits = bits.HoldBits
                    Tail = bits.Tail
                    WindowBits = windowBits
                    IsLastMetablock = isLastMetablock
                    Remaining = remaining
                    RingSize = ringSize
                    NextRingSize = nextRingSize
                    RingStart = ringStart
                    Decoded = total ()
                    Sent = sent
                    History =
                        if decoded.Count = 0 then
                            state.History
                        else
                            slice (max 0L (min sent (total () - (1L <<< windowBits)))) (total ())
                    RecentDistances = ImmutableArray.CreateRange recentDistances
                    RecentIndex = recentIndex
                }
        }
        |> Ok

/// Brotli's decoder, as a `BrotliVersion` behaves: which input it consumes, which output it writes and what it answers are
/// that library's for every division of the stream into calls.
[<RequireQualifiedAccess>]
module BrotliDecoder =
    /// `BrotliDecoderCreateInstance`.
    let start (version : BrotliVersion) : BrotliDecoderState =
        match version with
        | BrotliVersion.Brotli_1_1_0 ->

        {
            Version = version
            Mode = BrotliMode.StreamHeader
            Failed = false
            Hold = 0UL
            HoldBits = 0
            Tail = ImmutableArray.Empty
            WindowBits = 0
            IsLastMetablock = false
            Remaining = 0
            RingSize = 0
            NextRingSize = 0
            RingStart = 0L
            Decoded = 0L
            Sent = 0L
            History = ImmutableArray.Empty
            RecentDistances = ImmutableArray.Create (16, 15, 11, 4)
            RecentIndex = 0
        }

    /// How many bytes have been output since the start.
    let totalOut (state : BrotliDecoderState) : int64 = state.Sent

    /// Whether the input has been found not to be a valid stream. If so, every call from now on answers `Error`, and does
    /// nothing else.
    let hasFailed (state : BrotliDecoderState) : bool = state.Failed

    /// Whether the stream has been read to its end, though some of what it holds may not have been output.
    let isReadWhole (state : BrotliDecoderState) : bool =
        match state.Mode with
        | BrotliMode.Done -> true
        | _ -> false

    /// `BrotliDecoderIsFinished`.
    let isFinished (state : BrotliDecoderState) : bool =
        match state.Mode with
        | BrotliMode.Done -> state.Failed || state.Sent = state.Decoded
        | _ -> false

    /// `BrotliDecoderDecompressStream`, offered `input` and room for `availableOut` bytes. `input` may be asked for a
    /// byte that is not then consumed, or for one twice.
    let run
        (input : ByteSource)
        (availableOut : uint64)
        (state : BrotliDecoderState)
        : Result<BrotliOutcome, BrotliUndecidable>
        =
        if state.Failed then
            {
                State = state
                Result = BrotliResult.Error
                Consumed = 0L
                Output = ImmutableArray.Empty
            }
            |> Ok
        else
            BrotliRun(state, input, availableOut).Run ()
