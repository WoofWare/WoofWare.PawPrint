namespace WoofWare.PawPrint

open System
open System.Collections.Immutable

/// What zlib's `inflate` answers.
[<RequireQualifiedAccess>]
type InflateCode =
    /// `Z_OK`: input was consumed or output written, and the stream goes on.
    | Ok
    /// `Z_STREAM_END`: the stream, and its trailer if its format has one, has been read whole.
    | StreamEnd
    /// `Z_NEED_DICT`: the zlib header asks for a preset dictionary.
    | NeedDictionary
    /// `Z_DATA_ERROR`: the input is not a valid stream.
    | DataError
    /// `Z_BUF_ERROR`: the call could neither consume input nor write output, or it was told to finish the
    /// stream and did not.
    | BufferError

/// How the deflate data an inflater reads is wrapped.
[<RequireQualifiedAccess>]
type InflateFormat =
    /// Bare deflate data (RFC 1951).
    | Raw
    /// RFC 1950.
    | Zlib
    /// RFC 1952.
    | Gzip
    /// RFC 1950 or RFC 1952, whichever the first two bytes say.
    | ZlibOrGzip

/// zlib's `windowBits` argument to `inflateInit2`.
type InflateParameters =
    private
        {
            Format : InflateFormat
            /// The base-two logarithm of the window size. `None` takes it from a zlib header, and is 15 for gzip,
            /// whose header does not say.
            WindowBits : int option
        }

[<RequireQualifiedAccess>]
module InflateParameters =
    /// `None` for a `windowBits` that `inflateInit2` and `inflateReset2` answer with
    /// `Z_STREAM_ERROR`.
    let ofWindowBits (windowBits : int) : InflateParameters option =
        let make (format : InflateFormat) (bits : int) : InflateParameters option =
            if bits = 0 then
                Some
                    {
                        Format = format
                        WindowBits = None
                    }
            elif bits >= 8 && bits <= 15 then
                Some
                    {
                        Format = format
                        WindowBits = Some bits
                    }
            else
                None

        if windowBits < -15 then
            None
        elif windowBits < 0 then
            make InflateFormat.Raw -windowBits
        elif windowBits < 16 then
            make InflateFormat.Zlib windowBits
        elif windowBits < 32 then
            make InflateFormat.Gzip (windowBits - 16)
        elif windowBits < 48 then
            make InflateFormat.ZlibOrGzip (windowBits - 32)
        else
            None

/// A canonical Huffman code, as RFC 1951 section 3.2.2 derives it from its code lengths.
type private HuffmanCode =
    {
        /// How many codes there are of each length, from 0 to 15.
        Counts : ImmutableArray<int>
        /// The symbols that have a code, in the order of their codes.
        Symbols : ImmutableArray<int>
        /// The length of the longest code, or 0 if no symbol has one.
        MaxLength : int
    }

/// What the next bits of the input are, read against a `HuffmanCode`.
[<RequireQualifiedAccess>]
type private Decoded =
    /// A symbol, whose code is `length` bits long.
    | Symbol of symbol : int * length : int
    /// `length` bits that begin no code.
    | NoCode of length : int
    /// The input ends inside the code.
    | OutOfInput

[<RequireQualifiedAccess>]
module private HuffmanCode =
    [<Literal>]
    let MaxCodeLength = 15

    /// The code whose symbol `i` has a code of `lengths.[i]` bits, or none if that is 0. `None` if the lengths
    /// ask for more codes than there are, or leave some bit strings beginning no code, except that
    /// `allowSingle` permits a code of one symbol, of length 1. A code of no symbols is always
    /// permitted, because zlib permits it.
    let tryCreate (allowSingle : bool) (lengths : int seq) : HuffmanCode option =
        let lengths = Seq.toArray lengths
        let counts = Array.zeroCreate<int> (MaxCodeLength + 1)

        for length in lengths do
            counts.[length] <- counts.[length] + 1

        let maxLength =
            seq { MaxCodeLength .. -1 .. 1 }
            |> Seq.tryFind (fun length -> counts.[length] <> 0)
            |> Option.defaultValue 0

        // The bit strings of the current length that no shorter code begins, less the codes of this length.
        let mutable unused = 1
        let mutable oversubscribed = false

        for length = 1 to MaxCodeLength do
            if not oversubscribed then
                unused <- unused * 2 - counts.[length]
                oversubscribed <- unused < 0

        let incomplete = unused > 0 && not (allowSingle && maxLength = 1)

        if maxLength <> 0 && (oversubscribed || incomplete) then
            None
        else

        {
            Counts = ImmutableArray.CreateRange counts
            Symbols =
                seq { 0 .. lengths.Length - 1 }
                |> Seq.filter (fun symbol -> lengths.[symbol] <> 0)
                |> Seq.sortBy (fun symbol -> lengths.[symbol])
                |> ImmutableArray.CreateRange
            MaxLength = maxLength
        }
        |> Some

/// The codes of a compressed block.
type private BlockCodes =
    {
        LiteralLength : HuffmanCode
        Distance : HuffmanCode
    }

/// The sizes a dynamic block opens with.
type private TableSizes =
    {
        LiteralLengthCount : int
        DistanceCount : int
        CodeLengthCount : int
    }

/// What an inflater reads next. Each case carries what has been read of the element it is in the middle of.
[<RequireQualifiedAccess>]
type private InflateMode =
    | Header
    | GzipFlags
    | GzipTime of flags : uint32
    | GzipExtraFlagsAndOs of flags : uint32
    | GzipExtraLength of flags : uint32
    | GzipExtra of flags : uint32 * remaining : int
    | GzipName of flags : uint32
    | GzipComment of flags : uint32
    | GzipHeaderCrc of flags : uint32
    | DictionaryId
    /// The header asked for a preset dictionary. Nothing supplies one: the shim does not export
    /// `inflateSetDictionary`.
    | AwaitingDictionary
    | BlockHeader
    | StoredLength
    | StoredBytes of remaining : int
    | DynamicTableSizes
    /// `lengths` is in reverse order of reading.
    | DynamicCodeLengthLengths of TableSizes * lengths : int list
    /// `lengths` is in reverse order of reading, and holds `count` lengths.
    | DynamicCodeLengths of TableSizes * code : HuffmanCode * lengths : int list * count : int
    | Symbol of BlockCodes
    | Literal of BlockCodes * literal : byte
    | LengthExtra of BlockCodes * lengthBase : int * extraBits : int
    | Distance of BlockCodes * length : int
    | DistanceExtra of BlockCodes * length : int * distanceBase : int * extraBits : int
    | Match of BlockCodes * length : int * distance : int
    | CheckTrailer
    | LengthTrailer
    | Done
    | Bad of message : string

/// Which checksum covers the output, once the header has said.
[<RequireQualifiedAccess>]
type private InflateChecksum =
    | NoChecksum
    | Adler32
    | Crc32

/// An inflater between two calls of `Inflate.run`. An immutable value.
type InflateState =
    private
        {
            Format : InflateFormat
            WindowBits : int option
            Mode : InflateMode
            /// Whether the block being read, or read last, says it is the last.
            LastBlock : bool
            /// Bits consumed from the input and not yet used, the first in the lowest place.
            Hold : uint64
            HoldBits : int
            Checksum : InflateChecksum
            /// While a gzip header is being read, its CRC so far; afterwards, the checksum of
            /// everything output.
            Check : uint32
            /// Bytes output, modulo 2^32.
            TotalOut : uint32
            /// The last bytes output by earlier calls: at most a window of them.
            Window : ImmutableArray<byte>
        }

/// What one call of `Inflate.run` did.
type InflateOutcome =
    {
        State : InflateState
        Code : InflateCode
        /// How many bytes of the input were consumed.
        Consumed : int64
        Output : ImmutableArray<byte>
    }

/// The registers of one call of `Inflate.run`. Never outlives the call.
[<Sealed>]
type private InflateRun (state : InflateState, input : int64 -> byte, availableIn : uint32, availableOut : uint32) =
    let availableIn = int64<uint32> availableIn
    let availableOut = int64<uint32> availableOut
    let mutable hold = state.Hold
    let mutable holdBits = state.HoldBits
    let mutable consumed = 0L
    let output = ResizeArray<byte> ()

    member _.Hold = hold
    member _.HoldBits = holdBits
    member _.Consumed = consumed
    member _.Output = output
    member _.OutputFull : bool = int64<int> output.Count = availableOut
    member _.InputLeft : int64 = availableIn - consumed

    member _.NextByte () : byte =
        let b = input consumed
        consumed <- consumed + 1L
        b

    /// Whether `count` bits could be gathered in `Hold`. Consumes whole bytes, no more than are needed, and
    /// keeps those it consumed if there are too few.
    member this.Need (count : int) : bool =
        while holdBits < count && consumed < availableIn do
            hold <- hold ||| (uint64<byte> (this.NextByte ()) <<< holdBits)
            holdBits <- holdBits + 8

        holdBits >= count

    member _.Peek (count : int) : uint32 =
        uint32<uint64> (hold &&& ((1UL <<< count) - 1UL))

    member _.Drop (count : int) : unit =
        hold <- hold >>> count
        holdBits <- holdBits - count

    member this.Take (count : int) : uint32 =
        let bits = this.Peek count
        this.Drop count
        bits

    member this.DropToByteBoundary () : unit = this.Drop (holdBits &&& 7)

    /// The next symbol of `code`, without using up its bits.
    member this.Decode (code : HuffmanCode) : Decoded =
        let rec go (length : int) (bits : int) (first : int) (index : int) : Decoded =
            if not (this.Need length) then
                Decoded.OutOfInput
            else

            let bits = bits ||| (int<uint64> (hold >>> (length - 1)) &&& 1)
            let count = code.Counts.[length]

            if bits - first < count then
                Decoded.Symbol (code.Symbols.[index + bits - first], length)
            elif length >= code.MaxLength then
                Decoded.NoCode length
            else
                go (length + 1) (bits <<< 1) ((first + count) <<< 1) (index + count)

        go 1 0 0 0

/// zlib's decompressor, as zlib-ng 2.2.5 behaves: which input it consumes, which output it writes and what it answers
/// are zlib-ng's for every division of the stream into calls.
[<RequireQualifiedAccess>]
module Inflate =
    /// RFC 1951 section 3.2.5: the base length and extra bits of length symbols 257 to 285.
    let private lengthCodes : ImmutableArray<struct (int * int)> =
        [
            for length in 3..10 do
                struct (length, 0)
            for extra in 1..5 do
                for step in 0..3 do
                    struct (((4 + step) <<< extra) + 3, extra)
        ]
        // The last code of the last group is one more than its extra bits could reach, and is given a code of its own.
        |> fun codes -> ImmutableArray.CreateRange (codes @ [ struct (258, 0) ])

    /// RFC 1951 section 3.2.5: the base distance and extra bits of distance symbols 0 to 29.
    let private distanceCodes : ImmutableArray<struct (int * int)> =
        [
            for distance in 1..4 do
                struct (distance, 0)
            for extra in 1..13 do
                for step in 0..1 do
                    struct (((2 + step) <<< extra) + 1, extra)
        ]
        |> ImmutableArray.CreateRange

    /// RFC 1951 section 3.2.7: the order in which the lengths of the code length code are given.
    let private codeLengthOrder : ImmutableArray<int> =
        ImmutableArray.CreateRange
            [
                16
                17
                18
                0
                8
                7
                9
                6
                10
                5
                11
                4
                12
                3
                13
                2
                14
                1
                15
            ]

    /// RFC 1951 section 3.2.6. Symbols 286 and 287, and distances 30 and 31, have codes that no valid stream uses.
    let private fixedCodes : BlockCodes =
        let require (code : HuffmanCode option) : HuffmanCode =
            code
            |> Option.defaultWith (fun () -> failwith "BUG: deflate's fixed code is not a complete code")

        {
            LiteralLength =
                Seq.concat
                    [
                        Seq.replicate 144 8
                        Seq.replicate 112 9
                        Seq.replicate 24 7
                        Seq.replicate 8 8
                    ]
                |> HuffmanCode.tryCreate false
                |> require
            Distance = Seq.replicate 32 5 |> HuffmanCode.tryCreate false |> require
        }

    [<Literal>]
    let private EndOfBlock = 256

    // The bits of the 16 that hold a gzip header's method and, above it, its flags (RFC 1952 section 2.3.1).
    [<Literal>]
    let private GzipHasHeaderCrc = 0x0200u

    [<Literal>]
    let private GzipHasExtra = 0x0400u

    [<Literal>]
    let private GzipHasName = 0x0800u

    [<Literal>]
    let private GzipHasComment = 0x1000u

    [<Literal>]
    let private GzipReservedFlags = 0xE000u

    /// The compression method both headers call deflate.
    [<Literal>]
    let private Deflated = 8u

    /// `inflateInit2`, and equally `inflateReset2`, which keeps nothing of the stream it is given.
    let start (parameters : InflateParameters) : InflateState =
        {
            Format = parameters.Format
            WindowBits = parameters.WindowBits
            Mode = InflateMode.Header
            LastBlock = false
            Hold = 0UL
            HoldBits = 0
            Checksum = InflateChecksum.NoChecksum
            Check = 0u
            TotalOut = 0u
            Window = ImmutableArray.Empty
        }

    /// zlib's description of what is wrong with the stream, if something is.
    let message (state : InflateState) : string option =
        match state.Mode with
        | InflateMode.Bad message -> Some message
        | _ -> None

    let private checksumOf (checksum : InflateChecksum) (bytes : ImmutableArray<byte>) (check : uint32) : uint32 =
        match checksum with
        | InflateChecksum.NoChecksum -> check
        | InflateChecksum.Adler32 -> Adler32.update bytes check
        | InflateChecksum.Crc32 -> Crc32.update bytes check

    let private littleEndian (byteCount : int) (value : uint32) : ImmutableArray<byte> =
        Seq.init byteCount (fun i -> byte<uint32> (value >>> (8 * i)))
        |> ImmutableArray.CreateRange

    /// `inflate`, offered the `availableIn` bytes `input 0L`, `input 1L`, ... and room for
    /// `availableOut` bytes. `input` is asked once for each byte consumed, in order, and for no other.
    ///
    /// `finish` is whether the call's `flush` is `Z_FINISH`. Every other `flush` means the same as every other here,
    /// but for `Z_BLOCK` and `Z_TREES`, which this does not implement.
    let run
        (finish : bool)
        (input : int64 -> byte)
        (availableIn : uint32)
        (availableOut : uint32)
        (state : InflateState)
        : InflateOutcome
        =
        let run = InflateRun (state, input, availableIn, availableOut)
        let output = run.Output

        let mutable mode = state.Mode
        let mutable lastBlock = state.LastBlock
        let mutable windowBits = state.WindowBits
        let mutable checksum = state.Checksum
        let mutable check = state.Check
        // How much of `output` is already in `check`.
        let mutable checkedOutput = 0
        // What to answer, once there is nothing more this call can do.
        let mutable answer : InflateCode voption = ValueNone

        let stop () = answer <- ValueSome InflateCode.Ok
        let bad (message : string) = mode <- InflateMode.Bad message

        let checkOutput () =
            check <-
                checksumOf
                    checksum
                    (output.GetRange(checkedOutput, output.Count - checkedOutput).ToArray ()
                     |> ImmutableArray.CreateRange)
                    check

            checkedOutput <- output.Count

        let headerCrc (flags : uint32) (bytes : ImmutableArray<byte>) =
            if flags &&& GzipHasHeaderCrc <> 0u then
                check <- Crc32.update bytes check

        /// Consume a zero-terminated string of a gzip header, or as much of it as there is.
        let skipString (flags : uint32) (next : InflateMode) =
            let mutable terminated = false
            let consumed = ImmutableArray.CreateBuilder<byte> ()

            while not terminated && run.InputLeft > 0L do
                let b = run.NextByte ()
                consumed.Add b
                terminated <- b = 0uy

            headerCrc flags (consumed.ToImmutable ())

            if terminated then mode <- next else stop ()

        while answer.IsNone do
            match mode with
            | InflateMode.Header ->
                if state.Format = InflateFormat.Raw then
                    mode <- InflateMode.BlockHeader
                elif not (run.Need 16) then
                    stop ()
                else

                let header = run.Take 16

                let gzipAllowed, zlibAllowed =
                    match state.Format with
                    | InflateFormat.Raw -> false, false
                    | InflateFormat.Zlib -> false, true
                    | InflateFormat.Gzip -> true, false
                    | InflateFormat.ZlibOrGzip -> true, true

                if gzipAllowed && header = 0x8b1fu then
                    windowBits <- Some (defaultArg windowBits 15)
                    check <- Crc32.update (littleEndian 2 header) 0u
                    mode <- InflateMode.GzipFlags
                elif not zlibAllowed || (((header &&& 0xFFu) <<< 8) + (header >>> 8)) % 31u <> 0u then
                    bad "incorrect header check"
                elif header &&& 0xFu <> Deflated then
                    bad "unknown compression method"
                else

                let declared = int<uint32> ((header >>> 4) &&& 0xFu) + 8
                let bits = defaultArg windowBits declared
                windowBits <- Some bits

                if declared > 15 || declared > bits then
                    bad "invalid window size"
                else
                    checksum <- InflateChecksum.Adler32
                    check <- Adler32.Initial

                    mode <-
                        if header &&& 0x2000u <> 0u then
                            InflateMode.DictionaryId
                        else
                            InflateMode.BlockHeader

            | InflateMode.GzipFlags ->
                if not (run.Need 16) then
                    stop ()
                else

                let flags = run.Take 16

                if flags &&& 0xFFu <> Deflated then
                    bad "unknown compression method"
                elif flags &&& GzipReservedFlags <> 0u then
                    bad "unknown header flags set"
                else
                    headerCrc flags (littleEndian 2 flags)
                    mode <- InflateMode.GzipTime flags

            | InflateMode.GzipTime flags ->
                if not (run.Need 32) then
                    stop ()
                else
                    headerCrc flags (littleEndian 4 (run.Take 32))
                    mode <- InflateMode.GzipExtraFlagsAndOs flags

            | InflateMode.GzipExtraFlagsAndOs flags ->
                if not (run.Need 16) then
                    stop ()
                else
                    headerCrc flags (littleEndian 2 (run.Take 16))
                    mode <- InflateMode.GzipExtraLength flags

            | InflateMode.GzipExtraLength flags ->
                if flags &&& GzipHasExtra = 0u then
                    mode <- InflateMode.GzipName flags
                elif not (run.Need 16) then
                    stop ()
                else
                    let length = run.Take 16
                    headerCrc flags (littleEndian 2 length)
                    mode <- InflateMode.GzipExtra (flags, int<uint32> length)

            | InflateMode.GzipExtra (flags, remaining) ->
                let count = int<int64> (min (int64<int> remaining) run.InputLeft)

                Seq.init count (fun _ -> run.NextByte ())
                |> ImmutableArray.CreateRange
                |> headerCrc flags

                if count = remaining then
                    mode <- InflateMode.GzipName flags
                else
                    mode <- InflateMode.GzipExtra (flags, remaining - count)
                    stop ()

            | InflateMode.GzipName flags ->
                if flags &&& GzipHasName = 0u then
                    mode <- InflateMode.GzipComment flags
                else
                    skipString flags (InflateMode.GzipComment flags)

            | InflateMode.GzipComment flags ->
                if flags &&& GzipHasComment = 0u then
                    mode <- InflateMode.GzipHeaderCrc flags
                else
                    skipString flags (InflateMode.GzipHeaderCrc flags)

            | InflateMode.GzipHeaderCrc flags ->
                let hasCrc = flags &&& GzipHasHeaderCrc <> 0u

                if hasCrc && not (run.Need 16) then
                    stop ()
                elif hasCrc && run.Take 16 <> (check &&& 0xFFFFu) then
                    bad "header crc mismatch"
                else
                    checksum <- InflateChecksum.Crc32
                    check <- 0u
                    mode <- InflateMode.BlockHeader

            | InflateMode.DictionaryId ->
                if not (run.Need 32) then
                    stop ()
                else
                    run.Drop 32
                    mode <- InflateMode.AwaitingDictionary

            | InflateMode.AwaitingDictionary -> answer <- ValueSome InflateCode.NeedDictionary

            | InflateMode.BlockHeader ->
                if lastBlock then
                    run.DropToByteBoundary ()
                    mode <- InflateMode.CheckTrailer
                elif not (run.Need 3) then
                    stop ()
                else

                lastBlock <- run.Take 1 = 1u

                match run.Take 2 with
                | 0u -> mode <- InflateMode.StoredLength
                | 1u -> mode <- InflateMode.Symbol fixedCodes
                | 2u -> mode <- InflateMode.DynamicTableSizes
                | _ -> bad "invalid block type"

            | InflateMode.StoredLength ->
                run.DropToByteBoundary ()

                if not (run.Need 32) then
                    stop ()
                else

                let length = run.Take 16
                let complement = run.Take 16

                if length <> (complement ^^^ 0xFFFFu) then
                    bad "invalid stored block lengths"
                else
                    mode <- InflateMode.StoredBytes (int<uint32> length)

            | InflateMode.StoredBytes 0 -> mode <- InflateMode.BlockHeader
            | InflateMode.StoredBytes remaining ->
                if run.InputLeft = 0L || run.OutputFull then
                    stop ()
                else
                    let mutable remaining = remaining

                    while remaining > 0 && run.InputLeft > 0L && not run.OutputFull do
                        output.Add (run.NextByte ())
                        remaining <- remaining - 1

                    mode <- InflateMode.StoredBytes remaining

            | InflateMode.DynamicTableSizes ->
                if not (run.Need 14) then
                    stop ()
                else

                let literalLengthCount = int<uint32> (run.Take 5) + 257
                let distanceCount = int<uint32> (run.Take 5) + 1
                let codeLengthCount = int<uint32> (run.Take 4) + 4

                if literalLengthCount > 286 || distanceCount > 30 then
                    bad "too many length or distance symbols"
                else
                    mode <-
                        InflateMode.DynamicCodeLengthLengths (
                            {
                                LiteralLengthCount = literalLengthCount
                                DistanceCount = distanceCount
                                CodeLengthCount = codeLengthCount
                            },
                            []
                        )

            | InflateMode.DynamicCodeLengthLengths (sizes, lengths) ->
                if List.length lengths < sizes.CodeLengthCount then
                    if run.Need 3 then
                        mode <- InflateMode.DynamicCodeLengthLengths (sizes, int<uint32> (run.Take 3) :: lengths)
                    else
                        stop ()
                else

                let bySymbol = Array.zeroCreate<int> 19

                lengths
                |> List.rev
                |> List.iteri (fun i length -> bySymbol.[codeLengthOrder.[i]] <- length)

                match HuffmanCode.tryCreate false bySymbol with
                | Some code -> mode <- InflateMode.DynamicCodeLengths (sizes, code, [], 0)
                | None -> bad "invalid code lengths set"

            | InflateMode.DynamicCodeLengths (sizes, code, lengths, count) ->
                let wanted = sizes.LiteralLengthCount + sizes.DistanceCount

                if count = wanted then
                    let lengths = lengths |> List.rev |> Array.ofList

                    if lengths.[EndOfBlock] = 0 then
                        bad "invalid code -- missing end-of-block"
                    else

                    match HuffmanCode.tryCreate true lengths.[.. sizes.LiteralLengthCount - 1] with
                    | None -> bad "invalid literal/lengths set"
                    | Some literalLength ->

                    match HuffmanCode.tryCreate true lengths.[sizes.LiteralLengthCount ..] with
                    | None -> bad "invalid distances set"
                    | Some distance ->
                        mode <-
                            InflateMode.Symbol
                                {
                                    LiteralLength = literalLength
                                    Distance = distance
                                }
                else

                let repeat (codeLength : int) (extraBits : int) (least : int) (value : int option) =
                    if not (run.Need (codeLength + extraBits)) then
                        stop ()
                    else

                    run.Drop codeLength

                    match value with
                    | None -> bad "invalid bit length repeat"
                    | Some value ->

                    let times = least + int<uint32> (run.Take extraBits)

                    if count + times > wanted then
                        bad "invalid bit length repeat"
                    else
                        mode <-
                            InflateMode.DynamicCodeLengths (
                                sizes,
                                code,
                                List.replicate times value @ lengths,
                                count + times
                            )

                let one (codeLength : int) (length : int) =
                    run.Drop codeLength
                    mode <- InflateMode.DynamicCodeLengths (sizes, code, length :: lengths, count + 1)

                match run.Decode code with
                | Decoded.OutOfInput -> stop ()
                | Decoded.Symbol (16, codeLength) -> repeat codeLength 2 3 (List.tryHead lengths)
                | Decoded.Symbol (17, codeLength) -> repeat codeLength 3 3 (Some 0)
                | Decoded.Symbol (18, codeLength) -> repeat codeLength 7 11 (Some 0)
                | Decoded.Symbol (length, codeLength) -> one codeLength length
                // Only a code of no symbols gets here, since any other must be complete. zlib marks its
                // entries invalid, but this reader does not look at the mark, and takes each as a length of 0.
                | Decoded.NoCode codeLength -> one codeLength 0

            | InflateMode.Symbol codes ->
                match run.Decode codes.LiteralLength with
                | Decoded.OutOfInput -> stop ()
                | Decoded.NoCode _ -> bad "invalid literal/length code"
                | Decoded.Symbol (symbol, codeLength) ->

                run.Drop codeLength

                if symbol < EndOfBlock then
                    mode <- InflateMode.Literal (codes, byte<int> symbol)
                elif symbol = EndOfBlock then
                    mode <- InflateMode.BlockHeader
                elif symbol - EndOfBlock > lengthCodes.Length then
                    bad "invalid literal/length code"
                else
                    let struct (lengthBase, extraBits) = lengthCodes.[symbol - EndOfBlock - 1]
                    mode <- InflateMode.LengthExtra (codes, lengthBase, extraBits)

            | InflateMode.Literal (codes, literal) ->
                if run.OutputFull then
                    stop ()
                else
                    output.Add literal
                    mode <- InflateMode.Symbol codes

            | InflateMode.LengthExtra (codes, lengthBase, extraBits) ->
                if run.Need extraBits then
                    mode <- InflateMode.Distance (codes, lengthBase + int<uint32> (run.Take extraBits))
                else
                    stop ()

            | InflateMode.Distance (codes, length) ->
                match run.Decode codes.Distance with
                | Decoded.OutOfInput -> stop ()
                | Decoded.NoCode _ -> bad "invalid distance code"
                | Decoded.Symbol (symbol, codeLength) ->

                run.Drop codeLength

                if symbol >= distanceCodes.Length then
                    bad "invalid distance code"
                else
                    let struct (distanceBase, extraBits) = distanceCodes.[symbol]
                    mode <- InflateMode.DistanceExtra (codes, length, distanceBase, extraBits)

            | InflateMode.DistanceExtra (codes, length, distanceBase, extraBits) ->
                if run.Need extraBits then
                    mode <- InflateMode.Match (codes, length, distanceBase + int<uint32> (run.Take extraBits))
                else
                    stop ()

            | InflateMode.Match (codes, length, distance) ->
                if run.OutputFull then
                    stop ()
                elif distance > output.Count + state.Window.Length then
                    bad "invalid distance too far back"
                else

                let mutable remaining = length

                while remaining > 0 && not run.OutputFull do
                    let source = output.Count - distance

                    output.Add (
                        if source >= 0 then
                            output.[source]
                        else
                            state.Window.[state.Window.Length + source]
                    )

                    remaining <- remaining - 1

                mode <-
                    if remaining = 0 then
                        InflateMode.Symbol codes
                    else
                        InflateMode.Match (codes, remaining, distance)

            | InflateMode.CheckTrailer ->
                match checksum with
                | InflateChecksum.NoChecksum -> mode <- InflateMode.Done
                | InflateChecksum.Adler32
                | InflateChecksum.Crc32 ->

                if not (run.Need 32) then
                    stop ()
                else

                checkOutput ()
                let trailer = run.Take 32

                match checksum with
                | InflateChecksum.Crc32 when trailer = check -> mode <- InflateMode.LengthTrailer
                | InflateChecksum.Adler32 when Buffers.Binary.BinaryPrimitives.ReverseEndianness trailer = check ->
                    mode <- InflateMode.Done
                | _ -> bad "incorrect data check"

            | InflateMode.LengthTrailer ->
                if not (run.Need 32) then
                    stop ()
                elif run.Take 32 <> state.TotalOut + uint32<int> output.Count then
                    bad "incorrect length check"
                else
                    mode <- InflateMode.Done

            | InflateMode.Done -> answer <- ValueSome InflateCode.StreamEnd
            | InflateMode.Bad _ -> answer <- ValueSome InflateCode.DataError

        checkOutput ()

        let code =
            match answer with
            | ValueSome InflateCode.Ok when finish || (run.Consumed = 0L && output.Count = 0) -> InflateCode.BufferError
            | ValueSome code -> code
            | ValueNone -> failwith "BUG: Inflate.run stopped without an answer"

        let output = ImmutableArray.CreateRange output

        let window =
            // Absent only while the header is unread, when there has been no output.
            let size = 1 <<< defaultArg windowBits 15

            if output.Length >= size then
                output.Slice (output.Length - size, size)
            elif output.IsEmpty then
                state.Window
            else
                let kept = min state.Window.Length (size - output.Length)

                state.Window.Slice(state.Window.Length - kept, kept).AddRange output

        {
            State =
                {
                    Format = state.Format
                    WindowBits = windowBits
                    Mode = mode
                    LastBlock = lastBlock
                    Hold = run.Hold
                    HoldBits = run.HoldBits
                    Checksum = checksum
                    Check = check
                    TotalOut = state.TotalOut + uint32<int> output.Length
                    Window = window
                }
            Code = code
            Consumed = run.Consumed
            Output = output
        }
