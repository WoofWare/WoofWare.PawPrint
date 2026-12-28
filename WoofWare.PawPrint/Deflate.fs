namespace WoofWare.PawPrint

open System
open System.Collections.Immutable
open System.Runtime.InteropServices

/// What zlib's `deflate` answers.
[<RequireQualifiedAccess>]
type DeflateCode =
    /// `Z_OK`: input was consumed or output written, and the stream goes on.
    | Ok
    /// `Z_STREAM_END`: the stream, and its trailer if its format has one, has been written whole.
    | StreamEnd
    /// `Z_STREAM_ERROR`: the arguments make no sense, or ask an ended stream to go on.
    | StreamError
    /// `Z_BUF_ERROR`: there was no room for output, or nothing to do.
    | BufferError

/// What a caller of zlib's `deflate` asks it to do with the input that it is still holding.
[<RequireQualifiedAccess>]
type DeflateFlush =
    /// `Z_NO_FLUSH`: hold it for as long as is useful.
    | NoFlush
    /// `Z_BLOCK`: end the block, and hold back the bits after its last whole byte.
    | Block
    /// `Z_PARTIAL_FLUSH`: end the block, and add an empty block of the fixed code.
    | Partial
    /// `Z_SYNC_FLUSH`: end the block, and add an empty stored block, which ends on a byte.
    | Sync
    /// `Z_FULL_FLUSH`: as `Sync`, and refer to nothing before this point from now on.
    | Full
    /// `Z_FINISH`: end the stream.
    | Finish

[<RequireQualifiedAccess>]
module internal DeflateFlush =
    /// How much is asked for. A flush does nothing just after one that asked for as much.
    let rank (flush : DeflateFlush) : int =
        match flush with
        | DeflateFlush.NoFlush -> 0
        | DeflateFlush.Block -> 1
        | DeflateFlush.Partial -> 2
        | DeflateFlush.Sync -> 3
        | DeflateFlush.Full -> 4
        | DeflateFlush.Finish -> 5

/// Which build of zlib-ng this is, which the header of a gzip stream says.
[<RequireQualifiedAccess>]
type DeflateBuild =
    | Apple
    /// Any other Unix.
    | Unix

/// How the compressed data is wrapped.
[<RequireQualifiedAccess>]
type DeflateFormat =
    /// Not at all (RFC 1951).
    | Raw
    /// RFC 1950.
    | Zlib
    /// RFC 1952.
    | Gzip

/// What kind of data a compressor is to expect, and so how it looks for repeats and writes what it finds. Whichever it is,
/// the data can be read back.
[<RequireQualifiedAccess>]
type DeflateStrategy =
    /// `Z_DEFAULT_STRATEGY`.
    | Default
    /// `Z_FILTERED`: small values that look random, such as differences, so that short repeats are of less use.
    | Filtered
    /// `Z_HUFFMAN_ONLY`: do not look for repeats.
    | HuffmanOnly
    /// `Z_RLE`: look only for repeats of the last byte.
    | RunLength
    /// `Z_FIXED`: do not give any block codes of its own.
    | Fixed

/// What a caller of zlib's `deflateInit2` chooses. `DeflateParameters.create` says which choices are valid.
type DeflateSettings =
    {
        Format : DeflateFormat
        /// How hard to look for repeats, from 0, which does not compress, to 9.
        Level : int
        Strategy : DeflateStrategy
        /// One of 256 bytes is only for `DeflateFormat.Zlib`, and comes to the same as one of 512.
        Window : WindowBits
        /// How much to hold before writing a block, from 1 to 9: `1 <<< (MemoryLevel + 6)` symbols, less one.
        MemoryLevel : int
    }

/// Why there is no compressor for some `DeflateSettings`.
[<RequireQualifiedAccess>]
type DeflateSettingsError =
    /// `Level` is not from 0 to 9.
    | LevelOutOfRange
    /// `MemoryLevel` is not from 1 to 9.
    | MemoryLevelOutOfRange
    /// `Window` is of 256 bytes, and `Format` is not `Zlib`. zlib uses one of 512 instead, which a zlib header can say, and the
    /// other formats cannot.
    | WindowTooSmall
    /// zlib has a compressor for the settings, and this does not: level 9 with a strategy that looks for any repeat.
    | LevelNotImplemented

/// How hard a method that looks for a repeat at several places tries.
type private DeflateEffort =
    {
        /// How many places to look at.
        Places : int
        /// The length of a repeat that is taken without looking at any more places.
        LongEnough : int
        /// Whether to go on past a place that looked better than the best so far and was not, and, for `DeflateMethod.Medium`,
        /// to look for the next repeat before settling where this one ends.
        IsThorough : bool
    }

/// How `DeflateMethod.Slow` looks for a longer repeat a byte after one that it has found.
type private DeflateLaziness =
    {
        /// The length from which on a repeat makes it look at only a quarter as many places for a longer one.
        GoodEnough : int
        /// The length from which on a repeat is taken without looking for a longer one.
        Improvable : int
        /// Whether not to take a repeat of 5 bytes or fewer. (`Z_FILTERED`)
        RefusesShort : bool
    }

/// How a compressor looks for repeats.
[<RequireQualifiedAccess>]
type private DeflateMethod =
    /// Not at all, and the input is not compressed. (`deflate_stored.c`)
    | Stored
    /// Not at all. (`deflate_huff.c`)
    | HuffmanOnly
    /// Only repeats of the last byte. (`deflate_rle.c`)
    | RunLength
    /// Only at the latest place with the same hash, and writes each symbol as it is found, in the fixed codes.
    /// (`deflate_quick.c`)
    | Quick
    /// At the latest few places with the same hash, and takes the best repeat there without looking for a better one a byte
    /// later. Indexes the place of every byte of a repeat of up to `indexedWhole` bytes, and just of the last of a longer one.
    /// (`deflate_fast.c`)
    | Fast of DeflateEffort * indexedWhole : int
    /// As `Fast`, but a thorough one may shorten a repeat, almost to nothing, to begin the next one earlier.
    /// (`deflate_medium.c`)
    | Medium of DeflateEffort * indexedWhole : int
    /// Takes a repeat only if there is no longer one a byte later. (`deflate_slow.c`)
    | Slow of DeflateEffort * DeflateLaziness

/// `DeflateSettings` that are valid.
type DeflateParameters =
    private
        {
            Version : ZlibVersion
            Format : DeflateFormat
            Level : int
            Method : DeflateMethod
            /// The base-two logarithm of the window's size.
            WindowBits : int
            /// How many symbols a block may have, plus one.
            SymbolBufferSize : int
            /// Whether a block may not have codes of its own. (`Z_FIXED`)
            FixedCodesOnly : bool
            /// Whether the header of the stream says that this was the fastest way to compress.
            SaysFastest : bool
        }

[<RequireQualifiedAccess>]
module DeflateParameters =
    /// If several things are wrong with `settings`, the error is the first of them in the order of `DeflateSettingsError`.
    let create (version : ZlibVersion) (settings : DeflateSettings) : Result<DeflateParameters, DeflateSettingsError> =
        // What each level does is the library's own choice.
        match version with
        | ZlibVersion.ZlibNg_2_2_5 ->

        let level = settings.Level

        if level < 0 || level > 9 then
            Error DeflateSettingsError.LevelOutOfRange
        elif settings.MemoryLevel < 1 || settings.MemoryLevel > 9 then
            Error DeflateSettingsError.MemoryLevelOutOfRange
        elif settings.Window = WindowBits.smallest && settings.Format <> DeflateFormat.Zlib then
            Error DeflateSettingsError.WindowTooSmall
        else

        let effort (places : int) (longEnough : int) : DeflateEffort =
            {
                Places = places
                LongEnough = longEnough
                IsThorough = (level >= 5)
            }

        let laziness (goodEnough : int) (improvable : int) : DeflateLaziness =
            {
                GoodEnough = goodEnough
                Improvable = improvable
                RefusesShort = (settings.Strategy = DeflateStrategy.Filtered)
            }

        let fastest, fixedCodesOnly =
            match settings.Strategy with
            | DeflateStrategy.Default
            | DeflateStrategy.Filtered -> level < 2, false
            | DeflateStrategy.HuffmanOnly
            | DeflateStrategy.RunLength -> true, false
            | DeflateStrategy.Fixed -> true, true

        let withMethod (method : DeflateMethod) : Result<DeflateParameters, DeflateSettingsError> =
            Ok
                {
                    Version = version
                    Format = settings.Format
                    Level = level
                    Method = method
                    WindowBits = max (WindowBits.exponent settings.Window) 9
                    SymbolBufferSize = 1 <<< (settings.MemoryLevel + 6)
                    FixedCodesOnly = fixedCodesOnly
                    SaysFastest = fastest
                }

        match level, settings.Strategy with
        | 0, _ -> withMethod DeflateMethod.Stored
        | _, DeflateStrategy.HuffmanOnly -> withMethod DeflateMethod.HuffmanOnly
        | _, DeflateStrategy.RunLength -> withMethod DeflateMethod.RunLength
        | _, DeflateStrategy.Default
        | _, DeflateStrategy.Filtered
        | _, DeflateStrategy.Fixed ->

        match level with
        | 1 -> withMethod DeflateMethod.Quick
        | 2 -> withMethod (DeflateMethod.Fast (effort 4 8, 4))
        | 3 -> withMethod (DeflateMethod.Medium (effort 6 16, 96))
        | 4 -> withMethod (DeflateMethod.Medium (effort 24 32, 192))
        | 5 -> withMethod (DeflateMethod.Medium (effort 32 32, 256))
        | 6 -> withMethod (DeflateMethod.Medium (effort 128 128, 256))
        | 7 -> withMethod (DeflateMethod.Slow (effort 256 128, laziness 8 32))
        | 8 -> withMethod (DeflateMethod.Slow (effort 1024 258, laziness 32 128))
        | _ -> Error DeflateSettingsError.LevelNotImplemented

/// How far a compressor has got.
[<RequireQualifiedAccess>]
type private DeflatePhase =
    /// Nothing has been written.
    | Header
    | Blocks
    /// The last block has been made, and the trailer has not.
    | Trailer
    /// All that is left is to output what has been made.
    | Ended

/// What `DeflateMethod.Medium` is to write next: a repeat, or, if it is not long enough to be one, that many literals.
[<Struct>]
type private DeflateFind =
    {
        Start : int
        Length : int
        /// Where the bytes that it repeats begin.
        Earlier : int
        /// Where it began when it was found, which is the last place in it that has been indexed.
        FoundAt : int
    }

/// What `DeflateMethod.Slow` is to write from the byte before the current one on, unless there is a longer repeat from the
/// current one on.
[<RequireQualifiedAccess>]
[<Struct>]
type private DeflateHeld =
    /// Nothing, because that byte is in a symbol or there is none.
    | Nothing
    | Literal
    /// `earlier` is where the bytes that it repeats begin.
    | Repeat of length : int * earlier : int

/// The block that `DeflateMethod.Quick` has begun and not ended.
[<RequireQualifiedAccess>]
type private DeflateOpenBlock =
    | None
    /// One whose header says that another follows.
    | Ordinary
    /// One whose header says that it is the last.
    | Last

/// A compressor between two calls of `Deflate.run`. An immutable value.
type DeflateState =
    private
        {
            Parameters : DeflateParameters
            Build : DeflateBuild
            Phase : DeflatePhase
            /// The last call's flush, or `None` if whatever the next one asks for is worth doing.
            LastFlush : DeflateFlush option
            /// The input held, and as much of what came before it as there is room for.
            Window : ImmutableArray<byte>
            /// Where in `Window` the first byte is that is in no symbol and not in `Held`, or, for `DeflateMethod.Stored`, just
            /// past the last byte held.
            Position : int
            /// Where in `Window` the block being made begins. Negative if that has gone from it.
            BlockStart : int
            /// How many bytes of input there are in `Window` from `Position` on.
            Lookahead : int
            /// `None` if the method does not look for repeats by their hash.
            Chains : DeflateChains option
            /// How many of the bytes just before `Position` are to be indexed in `Chains` once more input has come, because
            /// there were too few after them.
            Unindexed : int
            OpenBlock : DeflateOpenBlock
            Held : DeflateHeld
            /// The block's symbols: the distance of each, or 0 if it is a literal.
            Distances : ImmutableArray<uint16>
            /// The block's symbols: each literal, or each length less 3.
            Values : ImmutableArray<byte>
            /// Bytes made and not output.
            Pending : ImmutableArray<byte>
            /// Bits made that do not fill a byte, the first in the lowest place.
            BitBuffer : uint64
            BitCount : int
            /// The checksum of the input consumed.
            Check : uint32
            /// Bytes of input consumed, modulo 2^32.
            TotalIn : uint32
        }

/// What one call of `Deflate.run` did.
type DeflateOutcome =
    {
        State : DeflateState
        Code : DeflateCode
        /// How many bytes of the input were consumed.
        Consumed : int64
        Output : ImmutableArray<byte>
    }

/// What compressing as much as could be compressed came to.
[<RequireQualifiedAccess>]
type private DeflateProgress =
    /// Either there is no more room for output, or not enough input to be worth going on with.
    | NeedMore
    /// All input is in a block that has been ended, and there is still room for output.
    | BlockDone
    /// The last block has been made, and may not all have been output.
    | FinishStarted
    /// The last block has been made and output.
    | FinishDone

/// The registers of one call of `Deflate.run`. Never outlives the call.
[<Sealed>]
type private DeflateRun (state : DeflateState, input : ByteSource, availableOut : uint32) =
    static let maxStored = 65535

    // A repeat is from 3 to 258 bytes long.
    static let minMatch = 3
    static let maxMatch = 258

    /// The bytes that a place is looked up by, and so how many there must be from there on.
    static let minIndexed = 4

    /// How much input there should be to look at, unless there is no more.
    static let minLookahead = maxMatch + minMatch + 1

    static let lengthSymbols : ImmutableArray<byte> =
        let symbols = Array.zeroCreate<byte> (maxMatch - minMatch + 1)

        for code = 0 to DeflateTables.lengthCodes.Length - 1 do
            let struct (lengthBase, _) = DeflateTables.lengthCodes.[code]

            // Each code runs up to the next one's base.
            for length = lengthBase to maxMatch do
                symbols.[length - minMatch] <- byte<int> code

        ImmutableArray.CreateRange symbols

    static let distanceSymbols : ImmutableArray<byte> =
        let symbols = Array.zeroCreate<byte> 32769

        for code = 0 to DeflateTables.distanceCodes.Length - 1 do
            let struct (distanceBase, extraBits) = DeflateTables.distanceCodes.[code]

            for distance = distanceBase to distanceBase + (1 <<< extraBits) - 1 do
                symbols.[distance] <- byte<int> code

        ImmutableArray.CreateRange symbols

    let parameters = state.Parameters
    let windowSize = 1 <<< parameters.WindowBits
    let pendingSize = 4 * parameters.SymbolBufferSize

    /// How far back a repeat that is found by its hash may be.
    let maxDistance = windowSize - minLookahead

    let window = Array.zeroCreate<byte> state.Window.Length
    do state.Window.CopyTo window
    let mutable position = state.Position
    let mutable blockStart = state.BlockStart
    let mutable lookahead = state.Lookahead

    let chains =
        state.Chains |> Option.map (fun chains -> DeflateChainsBuilder (chains, window))

    let mutable unindexed = state.Unindexed
    let mutable openBlock = state.OpenBlock
    let mutable held = state.Held

    /// What `DeflateMethod.Medium` has found to come after what it has written. zlib-ng forgets this at the end of a call,
    /// though it has been indexed by then.
    let mutable nextFind : DeflateFind voption = ValueNone

    let distances = Array.zeroCreate<uint16> parameters.SymbolBufferSize
    let values = Array.zeroCreate<byte> parameters.SymbolBufferSize
    let mutable symbolCount = state.Distances.Length
    do state.Distances.CopyTo distances
    do state.Values.CopyTo values

    let pending = ResizeArray<byte> state.Pending
    /// How much of the front of `pending` has been output.
    let mutable pendingTaken = 0
    let mutable bitBuffer = state.BitBuffer
    let mutable bitCount = state.BitCount

    let mutable availableIn = ByteSource.length32 input
    let mutable consumed = 0L
    let mutable availableOut = availableOut
    let output = ResizeArray<byte> ()

    let mutable phase = state.Phase
    let mutable lastFlush = state.LastFlush
    let mutable check = state.Check
    let mutable totalIn = state.TotalIn

    let pendingLeft () : int = pending.Count - pendingTaken

    let put (value : byte) : unit =
        // zlib-ng writes at an offset that is right only while nothing has been output from the front of its buffer.
        if pendingTaken <> 0 then
            failwith "BUG: the compressor added to its output while part of that was still waiting for room"

        pending.Add value

    let putLittleEndian (count : int) (value : uint64) : unit =
        for i = 0 to count - 1 do
            put (byte<uint64> (value >>> (8 * i)))

    let putBigEndian (count : int) (value : uint64) : unit =
        for i = count - 1 downto 0 do
            put (byte<uint64> (value >>> (8 * i)))

    /// Appends the low `count` bits of `value`, whose others are 0. There are fewer than 64.
    let sendBits (value : uint64) (count : int) : unit =
        bitBuffer <- bitBuffer ||| (value <<< bitCount)

        if bitCount + count < 64 then
            bitCount <- bitCount + count
        else
            putLittleEndian 8 bitBuffer
            let sent = 64 - bitCount
            bitBuffer <- value >>> sent
            bitCount <- count - sent

    let sendSymbol (book : DeflateCodeBook) (symbol : int) : unit =
        sendBits (uint64<int> book.Bits.[symbol]) book.Lengths.[symbol]

    /// Moves whole bytes from the bit buffer to `pending`.
    let flushBits () : unit =
        let bytes = bitCount / 8
        putLittleEndian bytes bitBuffer
        bitBuffer <- bitBuffer >>> (8 * bytes)
        bitCount <- bitCount - 8 * bytes

    /// Fills up the last byte with zeros.
    let alignBits () : unit =
        putLittleEndian ((bitCount + 7) / 8) bitBuffer
        bitBuffer <- 0UL
        bitCount <- 0

    /// Outputs as much of what has been made as there is room for.
    let flushPending () : unit =
        flushBits ()

        let count =
            int<int64> (min (int64<int> (pendingLeft ())) (int64<uint32> availableOut))

        if count > 0 then
            output.AddRange (pending.GetRange (pendingTaken, count))
            availableOut <- availableOut - uint32<int> count
            pendingTaken <- pendingTaken + count

            if pendingLeft () = 0 then
                pending.Clear ()
                pendingTaken <- 0

    /// Consumes up to `limit` bytes of input.
    let readInput (limit : int) : ImmutableArray<byte> =
        let count = int<int64> (min (int64<int> limit) (int64<uint32> availableIn))

        if count = 0 then
            ImmutableArray.Empty
        else
            let bytes = input.Read consumed count
            availableIn <- availableIn - uint32<int> count
            consumed <- consumed + int64<int> count
            totalIn <- totalIn + uint32<int> count

            match parameters.Format with
            | DeflateFormat.Raw -> ()
            | DeflateFormat.Zlib -> check <- Adler32.update bytes check
            | DeflateFormat.Gzip -> check <- Crc32.update bytes check

            bytes

    /// Moves the upper half of the window down over the lower.
    let slideWindow () : unit =
        Array.Copy (window, windowSize, window, 0, windowSize)
        position <- position - windowSize
        blockStart <- blockStart - windowSize
        chains |> Option.iter _.Slide()

        match held with
        | DeflateHeld.Nothing
        | DeflateHeld.Literal -> ()
        | DeflateHeld.Repeat (length, earlier) ->
            held <-
                if earlier >= windowSize then
                    DeflateHeld.Repeat (length, earlier - windowSize)
                else
                    DeflateHeld.Literal

    /// Indexes what could not be before more input came. zlib-ng does so whenever some has come, and begins one byte
    /// further back, whether or not that byte has been indexed.
    let indexHeld (chains : DeflateChainsBuilder) : unit =
        if lookahead + unindexed >= minMatch then
            let first = position - unindexed

            if first >= 1 then
                chains.Insert (first - 1) |> ignore<int>

            // The last is left until there are two bytes to come after it.
            let count = if lookahead = 1 then unindexed - 1 else unindexed

            for i = first to first + count - 1 do
                chains.Insert i |> ignore<int>

            unindexed <- unindexed - count

    /// Reads as much input as there is room for. There is then `minLookahead` of it, or no more: there is always room for
    /// that much, once the window has moved.
    let fillWindow () : unit =
        if position >= window.Length - minLookahead then
            slideWindow ()

        let bytes = readInput (window.Length - lookahead - position)
        bytes.CopyTo (window, position + lookahead)
        lookahead <- lookahead + bytes.Length

        if bytes.Length > 0 then
            chains |> Option.iter indexHeld

    let blockHeader (kind : int) (last : bool) : unit =
        sendBits (uint64<int> ((kind <<< 1) + (if last then 1 else 0))) 3

    let storedBlockHeader (length : int) (last : bool) : unit =
        blockHeader 0 last
        alignBits ()
        putLittleEndian 2 (uint64<int> length)
        putLittleEndian 2 (uint64<int> (~~~length &&& 0xFFFF))

    /// The `length` bytes of the window from `blockStart`, as a stored block.
    let storedBlock (length : int) (last : bool) : unit =
        storedBlockHeader length last

        for i = blockStart to blockStart + length - 1 do
            put window.[i]

    let sendRepeat
        (literals : DeflateCodeBook)
        (distanceBook : DeflateCodeBook)
        (distance : int)
        (length : int)
        : unit
        =
        let code = int<byte> lengthSymbols.[length - minMatch]
        let struct (lengthBase, extraBits) = DeflateTables.lengthCodes.[code]
        sendSymbol literals (DeflateTables.EndOfBlock + 1 + code)
        sendBits (uint64<int> (length - lengthBase)) extraBits

        let code = int<byte> distanceSymbols.[distance]
        let struct (distanceBase, extraBits) = DeflateTables.distanceCodes.[code]
        sendSymbol distanceBook code
        sendBits (uint64<int> (distance - distanceBase)) extraBits

    let sendSymbols (literals : DeflateCodeBook) (distanceBook : DeflateCodeBook) : unit =
        for i = 0 to symbolCount - 1 do
            let distance = int<uint16> distances.[i]

            if distance = 0 then
                sendSymbol literals (int<byte> values.[i])
            else
                sendRepeat literals distanceBook distance (int<byte> values.[i] + minMatch)

        sendSymbol literals DeflateTables.EndOfBlock

    /// Ends the block being made, in whichever way is shortest, and begins another. Outputs what there is room for.
    let flushBlock (last : bool) : unit =
        let length = position - blockStart

        if symbolCount = 0 then
            blockHeader 1 last
            sendSymbol DeflateHuffman.fixedLiterals DeflateTables.EndOfBlock
        else
            let literalFrequencies = Array.zeroCreate<int> DeflateHuffman.LiteralSymbols
            let distanceFrequencies = Array.zeroCreate<int> DeflateHuffman.DistanceSymbols
            literalFrequencies.[DeflateTables.EndOfBlock] <- 1

            for i = 0 to symbolCount - 1 do
                let distance = int<uint16> distances.[i]

                if distance = 0 then
                    let literal = int<byte> values.[i]
                    literalFrequencies.[literal] <- literalFrequencies.[literal] + 1
                else
                    let symbol =
                        DeflateTables.EndOfBlock + 1 + int<byte> lengthSymbols.[int<byte> values.[i]]

                    literalFrequencies.[symbol] <- literalFrequencies.[symbol] + 1
                    let symbol = int<byte> distanceSymbols.[distance]
                    distanceFrequencies.[symbol] <- distanceFrequencies.[symbol] + 1

            let literalFrequencies = ImmutableArray.CreateRange literalFrequencies
            let distanceFrequencies = ImmutableArray.CreateRange distanceFrequencies

            let codes = DeflateHuffman.dynamicCodes literalFrequencies distanceFrequencies

            let fixedBits =
                DeflateHuffman.symbolBits
                    literalFrequencies
                    DeflateHuffman.fixedLiterals
                    distanceFrequencies
                    DeflateHuffman.fixedDistances

            // In bytes, with the three bits that open a block.
            let byteCount (bits : int64) : int64 = (bits + 10L) / 8L

            let shortest =
                if parameters.FixedCodesOnly then
                    byteCount fixedBits
                else
                    min (byteCount codes.BitCount) (byteCount fixedBits)

            if blockStart >= 0 && int64<int> length + 4L <= shortest then
                storedBlock length last
            elif byteCount fixedBits = shortest then
                blockHeader 1 last
                sendSymbols DeflateHuffman.fixedLiterals DeflateHuffman.fixedDistances
            else
                blockHeader 2 last
                sendBits (uint64<int> (codes.LiteralCount - 257)) 5
                sendBits (uint64<int> (codes.DistanceCount - 1)) 5
                sendBits (uint64<int> (codes.CodeLengthCount - 4)) 4

                for i = 0 to codes.CodeLengthCount - 1 do
                    sendBits (uint64<int> codes.CodeLengths.Lengths.[DeflateTables.codeLengthOrder.[i]]) 3

                for symbol in codes.Description do
                    sendSymbol codes.CodeLengths symbol.Symbol
                    sendBits (uint64<int> symbol.Extra) symbol.ExtraBits

                sendSymbols codes.Literals codes.Distances

        symbolCount <- 0

        if last then
            alignBits ()

        blockStart <- position
        flushPending ()

    /// Adds a symbol to the block. Whether the block is now full.
    let tally (distance : int) (value : byte) : bool =
        distances.[symbolCount] <- uint16<int> distance
        values.[symbolCount] <- value
        symbolCount <- symbolCount + 1
        symbolCount = parameters.SymbolBufferSize - 1

    /// What it comes to that a block has been ended and output as far as there was room, with all input in it.
    let blockEnded (last : bool) : DeflateProgress =
        match availableOut = 0u, last with
        | true, true -> DeflateProgress.FinishStarted
        | true, false -> DeflateProgress.NeedMore
        | false, true -> DeflateProgress.FinishDone
        | false, false -> DeflateProgress.BlockDone

    /// Takes the end of the input to be here. The hashes of the last bytes before it depend on what may yet come.
    let endInput () : unit =
        unindexed <- min position (minMatch - 1)

    /// Compresses with `step`, which compresses some of the lookahead, ends the block if it is then full, and answers whether
    /// to stop if there is no room for output, for as long as there are `enough` bytes to look at, or the end of the input is
    /// among them.
    let compressBy (enough : int) (step : unit -> bool) (flush : DeflateFlush) : DeflateProgress =
        let mutable progress = ValueNone

        while progress.IsNone do
            if lookahead < enough then
                fillWindow ()

            if lookahead < enough && flush = DeflateFlush.NoFlush then
                progress <- ValueSome DeflateProgress.NeedMore
            elif lookahead = 0 then
                let last = (flush = DeflateFlush.Finish)

                match held with
                | DeflateHeld.Nothing -> ()
                | DeflateHeld.Literal
                | DeflateHeld.Repeat _ ->
                    // The block is ended below, whether or not this fills it.
                    tally 0 window.[position - 1] |> ignore<bool>
                    held <- DeflateHeld.Nothing

                endInput ()

                if last || symbolCount <> 0 then
                    flushBlock last
                    progress <- ValueSome (blockEnded last)
                else
                    progress <- ValueSome DeflateProgress.BlockDone
            elif step () && availableOut = 0u then
                progress <- ValueSome DeflateProgress.NeedMore

        progress.Value

    /// Adds a symbol to the block, which it ends if it is then full. Whether it was.
    let addSymbol (distance : int) (value : byte) : bool =
        let isFull = tally distance value

        if isFull then
            flushBlock false

        isFull

    let literalStep () : bool =
        let value = window.[position]
        position <- position + 1
        lookahead <- lookahead - 1
        addSymbol 0 value

    let runLengthStep () : bool =
        let mutable length = 0

        if lookahead >= minMatch && position > 0 then
            let limit = min lookahead maxMatch
            let value = window.[position - 1]

            while length < limit && window.[position + length] = value do
                length <- length + 1

        if length >= minMatch then
            position <- position + length
            lookahead <- lookahead - length
            addSymbol 1 (byte<int> (length - minMatch))
        else
            literalStep ()

    /// How many bytes from `earlier` on are the same as those from `start` on, up to as many as a repeat can have. This may
    /// count some that are past the end of the input.
    let repeatLength (start : int) (earlier : int) : int =
        ReadOnlySpan<byte>(window, start, maxMatch).CommonPrefixLength (ReadOnlySpan<byte> (window, earlier, maxMatch))

    /// Whether a repeat from `start` on may be of something from `earlier` on.
    let isInReach (start : int) (earlier : int) : bool =
        earlier < start && start - earlier <= maxDistance

    /// Whether zlib-ng compares the whole of what is from `start` on with what is from `earlier` on, which are the same for
    /// `length` bytes. It looks first at a few bytes there, and at a few about where a longer repeat than `best` would end.
    /// Until the best is 16 bytes long, that shows whether this is a longer one.
    let looksBetter (best : int) (start : int) (earlier : int) (length : int) : bool =
        length > best
        || (length >= 8
            && ReadOnlySpan<byte>(window, start + best - 7, 8)
                .SequenceEqual (ReadOnlySpan<byte> (window, earlier + best - 7, 8)))

    /// The longest repeat from `start` on of something at the latest places indexed by the hash that `latest` was, and where
    /// that is. Both are garbage if it is no longer than `toBeat`. (`match_tpl.h`)
    let longestRepeat
        (chains : DeflateChainsBuilder)
        (effort : DeflateEffort)
        (toBeat : int)
        (start : int)
        (latest : int)
        : struct (int * int)
        =
        // Only the latest may be as far away as this.
        let furthest = max 0 (start - maxDistance)
        let mutable best = toBeat
        let mutable bestStart = 0
        let mutable candidate = latest
        let mutable left = effort.Places
        let mutable lookedBetter = true

        while left > 0 do
            // A place that was indexed and then forgotten can have a later one before it, or itself. zlib-ng notices only
            // straight after a place that looked better.
            if lookedBetter && candidate >= start then
                left <- 0
            else

            let length = repeatLength start candidate
            lookedBetter <- looksBetter best start candidate length
            let isBetter = length > best

            // Past the end of the input, bytes that are there from before can make a later candidate look longer than one that
            // is as long as the input. zlib-ng goes by them.
            if isBetter then
                bestStart <- candidate
                best <- min length lookahead

            candidate <- chains.Before candidate

            if
                length > lookahead
                || best >= effort.LongEnough
                || (lookedBetter && not isBetter && not effort.IsThorough)
                || candidate <= furthest
            then
                left <- 0
            else
                left <- left - 1

        struct (best, bestStart)

    let fastStep (chains : DeflateChainsBuilder) (effort : DeflateEffort) (indexedWhole : int) () : bool =
        let struct (length, start) =
            if lookahead < minIndexed then
                struct (0, 0)
            else
                let latest = chains.Insert position

                if latest <> 0 && isInReach position latest then
                    longestRepeat chains effort (minMatch - 1) position latest
                else
                    struct (0, 0)

        if length < minIndexed then
            literalStep ()
        else
            let distance = position - start
            lookahead <- lookahead - length
            position <- position + length

            if length <= indexedWhole && lookahead >= minIndexed then
                for i = position - length + 1 to position - 1 do
                    chains.Insert i |> ignore<int>
            else
                // This may be by bytes that are past the end of the input.
                chains.Insert (position - 1) |> ignore<int>

            addSymbol distance (byte<int> (length - minMatch))

    let literalAt (start : int) : DeflateFind =
        {
            Start = start
            Length = 1
            Earlier = 0
            FoundAt = start
        }

    /// Indexes `start`, and finds what to write from there.
    let find (chains : DeflateChainsBuilder) (effort : DeflateEffort) (start : int) : DeflateFind =
        let latest = chains.Insert start

        let struct (length, earlier) =
            if latest <> 0 && isInReach start latest then
                longestRepeat chains effort (minMatch - 1) start latest
            else
                struct (1, 0)

        if length >= minIndexed && earlier < start then
            {
                Start = start
                Length = length
                Earlier = earlier
                FoundAt = start
            }
        else
            literalAt start

    /// `next` begun as much earlier as leaves no more than a byte of `current`, which it follows, if it can be.
    /// (`fizzle_matches`)
    let absorb (current : DeflateFind) (next : DeflateFind) : struct (DeflateFind * DeflateFind) =
        // zlib-ng also stops at `maxDistance`, but cannot get there. All of `current` but its first byte would then repeat what
        // is as far back as `next` repeats, and so would the byte after it. That makes that byte the same as the one that
        // `current` would have repeated there, and `current` would not have ended before it.
        let most = min current.Length (min (256 - next.Length) (next.Earlier - 1))

        let mutable moved = 0

        while moved < most
              && window.[next.Earlier - moved - 1] = window.[next.Start - moved - 1] do
            moved <- moved + 1

        if next.Length >= minIndexed && current.Length > 1 && moved >= current.Length - 1 then
            struct ({ current with
                        Length = current.Length - moved
                    },
                    { next with
                        Start = next.Start - moved
                        Length = next.Length + moved
                        Earlier = next.Earlier - moved
                    })
        else
            struct (current, next)

    let mediumStep (chains : DeflateChainsBuilder) (effort : DeflateEffort) (indexedWhole : int) () : bool =
        let current =
            match nextFind with
            | ValueSome found -> found
            | ValueNone ->
                if lookahead >= minIndexed then
                    find chains effort position
                else
                    literalAt position

        let ends = current.Start + current.Length

        if current.Length >= minIndexed && lookahead > current.Length + minIndexed then
            if current.Length <= indexedWhole then
                for i = current.FoundAt + 1 to ends - 1 do
                    chains.Insert i |> ignore<int>
            else
                chains.Insert (ends - 1) |> ignore<int>

        let struct (current, next) =
            if
                effort.IsThorough
                && lookahead > minLookahead
                && ends < window.Length - minLookahead
            then
                // This may find a repeat that goes on past the end of the input, but is then forgotten below.
                let struct (current, next) = absorb current (find chains effort ends)
                struct (current, ValueSome next)
            else
                struct (current, ValueNone)

        position <- current.Start + current.Length
        lookahead <- lookahead - current.Length

        // More input is to be read first, which can move the window.
        nextFind <- if lookahead < minLookahead then ValueNone else next

        if current.Length >= minIndexed then
            addSymbol (current.Start - current.Earlier) (byte<int> (current.Length - minMatch))
        elif current.Length = 1 then
            addSymbol 0 window.[current.Start]
        else
            false

    let slowStep (chains : DeflateChainsBuilder) (effort : DeflateEffort) (laziness : DeflateLaziness) () : bool =
        let latest =
            if lookahead >= minIndexed then
                chains.Insert position
            else
                0

        let toBeat =
            match held with
            | DeflateHeld.Repeat (length, _) -> length
            | DeflateHeld.Nothing
            | DeflateHeld.Literal -> minMatch - 1

        let found =
            if latest <> 0 && isInReach position latest && toBeat < laziness.Improvable then
                let effort =
                    if toBeat >= laziness.GoodEnough then
                        { effort with
                            Places = effort.Places / 4
                        }
                    else
                        effort

                let struct (length, earlier) = longestRepeat chains effort toBeat position latest

                if length <= toBeat || (laziness.RefusesShort && length <= 5) then
                    DeflateHeld.Literal
                else
                    DeflateHeld.Repeat (length, earlier)
            else
                DeflateHeld.Literal

        let advance (count : int) : unit =
            position <- position + count
            lookahead <- lookahead - count

        match held, found with
        | DeflateHeld.Nothing, _ ->
            held <- found
            advance 1
            false
        | DeflateHeld.Literal, _
        | DeflateHeld.Repeat _, DeflateHeld.Repeat _ ->
            addSymbol 0 window.[position - 1] |> ignore<bool>
            held <- found
            advance 1
            // zlib-ng asks whether there is room after each of these. There may be none before a block is ended, if the stream's
            // header took it all.
            true
        | DeflateHeld.Repeat (length, earlier), _ ->
            let distance = position - 1 - earlier

            // Its first two places have been indexed.
            for i = position + 1 to min (position + length - 2) (position + lookahead - minMatch) do
                chains.Insert i |> ignore<int>

            held <- DeflateHeld.Nothing
            advance (length - 1)
            addSymbol distance (byte<int> (length - minMatch))

    let quick (chains : DeflateChainsBuilder) (flush : DeflateFlush) : DeflateProgress =
        let literals = DeflateHuffman.fixedLiterals
        let last = (flush = DeflateFlush.Finish)

        let beginBlock () : unit =
            blockHeader 1 last
            blockStart <- position

            openBlock <-
                if last then
                    DeflateOpenBlock.Last
                else
                    DeflateOpenBlock.Ordinary

        let endBlock (last : bool) : DeflateProgress =
            if openBlock = DeflateOpenBlock.None then
                DeflateProgress.BlockDone
            else
                sendSymbol literals DeflateTables.EndOfBlock

                if last then
                    alignBits ()

                openBlock <- DeflateOpenBlock.None
                flushPending ()
                blockEnded last

        let mutable progress = ValueNone

        if last && openBlock <> DeflateOpenBlock.Last then
            match endBlock false with
            | DeflateProgress.BlockDone -> beginBlock ()
            | noRoom -> progress <- ValueSome noRoom
        elif openBlock = DeflateOpenBlock.None && lookahead > 0 then
            beginBlock ()

        while progress.IsNone do
            let isFull = pendingLeft () + 8 >= pendingSize

            if isFull then
                flushPending ()

            if isFull && availableOut = 0u then
                progress <- ValueSome DeflateProgress.NeedMore
            else

            if lookahead < minLookahead then
                fillWindow ()

            if lookahead < minLookahead && flush = DeflateFlush.NoFlush then
                progress <- ValueSome DeflateProgress.NeedMore
            elif lookahead = 0 then
                endInput ()
                progress <- ValueSome (endBlock last)
            else

            if openBlock = DeflateOpenBlock.None then
                beginBlock ()

            let struct (length, distance) =
                if lookahead < minIndexed then
                    struct (0, 0)
                else
                    let latest = chains.Insert position

                    if isInReach position latest then
                        struct (min (repeatLength position latest) lookahead, position - latest)
                    else
                        struct (0, 0)

            if length < minIndexed then
                sendSymbol literals (int<byte> window.[position])
                position <- position + 1
                lookahead <- lookahead - 1
            else
                sendRepeat literals DeflateHuffman.fixedDistances distance length
                position <- position + length
                lookahead <- lookahead - length

        progress.Value

    /// Stores as much input as there is room for in blocks of its own, and holds or stores the rest.
    let store (flush : DeflateFlush) : DeflateProgress =
        let finishing = (flush = DeflateFlush.Finish)

        /// How long the header of a stored block would be, with the bits held before it.
        let headerLength () : int = (bitCount + 42) >>> 3

        let held () : int = position - blockStart

        /// Whether `length` bytes are all that is held and all of the input.
        let isEverything (length : int) : bool =
            // zlib-ng adds the two as 32-bit integers.
            uint32<int> length = uint32<int> (held ()) + availableIn

        // Blocks are written straight to the output while one of a worthwhile size fits there.
        let consumedBefore = consumed
        let worthwhile = min (pendingSize - 5) windowSize
        let mutable last = false
        let mutable go = true

        while go do
            let room = int64<uint32> availableOut - int64<int> (headerLength ())

            if room < 0L then
                go <- false
            else
                let length =
                    min (int64<int> maxStored) (int64<int> (held ()) + int64<uint32> availableIn)
                    |> min room
                    |> int<int64>

                if
                    length < worthwhile
                    && ((length = 0 && not finishing)
                        || flush = DeflateFlush.NoFlush
                        || not (isEverything length))
                then
                    go <- false
                else
                    last <- finishing && isEverything length
                    storedBlockHeader length last
                    flushPending ()

                    let fromWindow = min (held ()) length
                    output.AddRange (ArraySegment<byte> (window, blockStart, fromWindow))
                    blockStart <- blockStart + fromWindow
                    output.AddRange (readInput (length - fromWindow))
                    availableOut <- availableOut - uint32<int> length
                    go <- not last

        // The window moves on past input that went straight to the output. Nothing refers to its bytes again, because the
        // level of a stream cannot be changed, so they are not put there; but how far on it is decides how much is held later.
        let direct = consumed - consumedBefore

        if direct > 0L then
            if direct >= int64<int> windowSize then
                position <- windowSize
            else
                if int64<int> (window.Length - position) <= direct then
                    position <- position - windowSize

                position <- position + int<int64> direct

            blockStart <- position

        if last then
            DeflateProgress.FinishDone
        elif
            flush <> DeflateFlush.NoFlush
            && not finishing
            && availableIn = 0u
            && held () = 0
        then
            DeflateProgress.BlockDone
        else

        // What is left is held, and becomes a block once there is enough of it.
        if
            int64<uint32> availableIn > int64<int> (window.Length - position)
            && blockStart >= windowSize
        then
            slideWindow ()

        let bytes = readInput (window.Length - position)
        bytes.CopyTo (window, position)
        position <- position + bytes.Length

        let room = min (pendingSize - headerLength ()) maxStored
        let left = held ()

        // If there is still input, the window is full, and holds enough.
        if
            left >= min room windowSize
            || ((left > 0 || finishing) && flush <> DeflateFlush.NoFlush)
        then
            let length = min left room
            last <- finishing && availableIn = 0u && length = left
            storedBlock length last
            blockStart <- blockStart + length
            flushPending ()

        if last then
            DeflateProgress.FinishStarted
        else
            DeflateProgress.NeedMore

    let writeHeader () : unit =
        match parameters.Format with
        | DeflateFormat.Raw -> ()
        | DeflateFormat.Zlib ->
            // RFC 1950 section 2.2.
            let level =
                if parameters.SaysFastest then 0
                elif parameters.Level < 6 then 1
                elif parameters.Level = 6 then 2
                else 3

            let header = ((8 + ((parameters.WindowBits - 8) <<< 4)) <<< 8) + (level <<< 6)

            putBigEndian 2 (uint64<int> (header + 31 - header % 31))
        | DeflateFormat.Gzip ->
            // RFC 1952 section 2.3: no optional fields, and no time.
            List.iter put [ 31uy ; 139uy ; 8uy ; 0uy ; 0uy ; 0uy ; 0uy ; 0uy ]

            put (
                if parameters.Level = 9 then 2uy
                elif parameters.SaysFastest then 4uy
                else 0uy
            )

            match state.Build with
            | DeflateBuild.Apple -> 19uy
            | DeflateBuild.Unix -> 3uy
            |> put

    let writeTrailer () : unit =
        match parameters.Format with
        | DeflateFormat.Raw -> ()
        | DeflateFormat.Zlib -> putBigEndian 4 (uint64<uint32> check)
        | DeflateFormat.Gzip ->
            putLittleEndian 4 (uint64<uint32> check)
            putLittleEndian 4 (uint64<uint32> totalIn)

    /// There is no more room, though there may be no more to do either: the next call is not an error in any case.
    let outOfRoom () : DeflateCode =
        lastFlush <- None
        DeflateCode.Ok

    /// The end of a call that has compressed all it can.
    let finishCall (flush : DeflateFlush) : DeflateCode =
        if flush <> DeflateFlush.Finish then
            DeflateCode.Ok
        else
            if phase = DeflatePhase.Trailer then
                writeTrailer ()
                phase <- DeflatePhase.Ended

            flushPending ()

            if pendingLeft () = 0 then
                DeflateCode.StreamEnd
            else
                DeflateCode.Ok

    let compress (flush : DeflateFlush) : DeflateCode =
        let requireChains () : DeflateChainsBuilder =
            match chains with
            | Some chains -> chains
            | None -> failwith $"BUG: the compressor has no hash chains, for method %O{parameters.Method}"

        let progress =
            match parameters.Method with
            | DeflateMethod.Stored -> store flush
            | DeflateMethod.HuffmanOnly -> compressBy 1 literalStep flush
            | DeflateMethod.RunLength -> compressBy (maxMatch + 1) runLengthStep flush
            | DeflateMethod.Quick -> quick (requireChains ()) flush
            | DeflateMethod.Fast (effort, indexedWhole) ->
                compressBy minLookahead (fastStep (requireChains ()) effort indexedWhole) flush
            | DeflateMethod.Medium (effort, indexedWhole) ->
                compressBy minLookahead (mediumStep (requireChains ()) effort indexedWhole) flush
            | DeflateMethod.Slow (effort, laziness) ->
                compressBy minLookahead (slowStep (requireChains ()) effort laziness) flush

        match progress with
        | DeflateProgress.NeedMore -> if availableOut = 0u then outOfRoom () else DeflateCode.Ok
        | DeflateProgress.FinishStarted ->
            phase <- DeflatePhase.Trailer
            DeflateCode.Ok
        | DeflateProgress.FinishDone ->
            phase <- DeflatePhase.Trailer
            finishCall flush
        | DeflateProgress.BlockDone ->
            match flush with
            | DeflateFlush.Block -> ()
            | DeflateFlush.Partial ->
                blockHeader 1 false
                sendSymbol DeflateHuffman.fixedLiterals DeflateTables.EndOfBlock
            | DeflateFlush.Sync -> storedBlockHeader 0 false
            | DeflateFlush.Full ->
                storedBlockHeader 0 false
                chains |> Option.iter _.Clear()

                if lookahead = 0 then
                    position <- 0
                    blockStart <- 0
                    unindexed <- 0
            | DeflateFlush.NoFlush
            | DeflateFlush.Finish -> failwith $"BUG: the compressor ended a block for no reason, on flush %O{flush}"

            flushPending ()

            if availableOut = 0u then outOfRoom () else finishCall flush

    member _.Run (flush : DeflateFlush) : DeflateCode =
        let ended = phase = DeflatePhase.Trailer || phase = DeflatePhase.Ended

        if ended && flush <> DeflateFlush.Finish then
            DeflateCode.StreamError
        elif availableOut = 0u then
            DeflateCode.BufferError
        else

        let nothingNew =
            match lastFlush with
            | Some last -> DeflateFlush.rank flush <= DeflateFlush.rank last
            | None -> false

        lastFlush <- Some flush
        let wasPending = pendingLeft () <> 0

        if wasPending then
            flushPending ()

        if wasPending && availableOut = 0u then
            outOfRoom ()
        elif not wasPending && availableIn = 0u && nothingNew && flush <> DeflateFlush.Finish then
            DeflateCode.BufferError
        elif ended && availableIn <> 0u then
            DeflateCode.BufferError
        else

        if phase = DeflatePhase.Header then
            writeHeader ()
            phase <- DeflatePhase.Blocks
            flushPending ()

        if pendingLeft () <> 0 then
            DeflateCode.Ok
        elif
            availableIn <> 0u
            || lookahead <> 0
            || (flush <> DeflateFlush.NoFlush && not ended)
        then
            compress flush
        else
            finishCall flush

    member _.Outcome (code : DeflateCode) : DeflateOutcome =
        {
            State =
                { state with
                    Phase = phase
                    LastFlush = lastFlush
                    Window = ImmutableCollectionsMarshal.AsImmutableArray window
                    Position = position
                    BlockStart = blockStart
                    Lookahead = lookahead
                    Chains = chains |> Option.map _.Build()
                    Unindexed = unindexed
                    OpenBlock = openBlock
                    Held = held
                    Distances = ImmutableArray.Create<uint16> (distances, 0, symbolCount)
                    Values = ImmutableArray.Create<byte> (values, 0, symbolCount)
                    Pending = ImmutableArray.CreateRange (pending.GetRange (pendingTaken, pendingLeft ()))
                    BitBuffer = bitBuffer
                    BitCount = bitCount
                    Check = check
                    TotalIn = totalIn
                }
            Code = code
            Consumed = consumed
            Output = output.ToImmutableArray ()
        }

/// zlib's compressor, as a `ZlibVersion` behaves on a 64-bit little-endian machine: which input it consumes, which output it
/// writes and what it answers are that library's for every division of the stream into calls.
[<RequireQualifiedAccess>]
module Deflate =
    /// `deflateInit2`.
    let start (build : DeflateBuild) (parameters : DeflateParameters) : DeflateState =
        {
            Parameters = parameters
            Build = build
            Phase = DeflatePhase.Header
            LastFlush = None
            Window = ImmutableCollectionsMarshal.AsImmutableArray (Array.zeroCreate<byte> (2 <<< parameters.WindowBits))
            Position = 0
            BlockStart = 0
            Lookahead = 0
            Chains =
                match parameters.Method with
                | DeflateMethod.Stored
                | DeflateMethod.HuffmanOnly
                | DeflateMethod.RunLength -> None
                | DeflateMethod.Quick
                | DeflateMethod.Fast _
                | DeflateMethod.Medium _
                | DeflateMethod.Slow _ -> Some (DeflateChains.Empty (1 <<< parameters.WindowBits))
            Unindexed = 0
            OpenBlock = DeflateOpenBlock.None
            Held = DeflateHeld.Nothing
            Distances = ImmutableArray.Empty
            Values = ImmutableArray.Empty
            Pending = ImmutableArray.Empty
            BitBuffer = 0UL
            BitCount = 0
            Check =
                match parameters.Format with
                | DeflateFormat.Raw
                | DeflateFormat.Gzip -> 0u
                | DeflateFormat.Zlib -> Adler32.Initial
            TotalIn = 0u
        }

    /// `deflateReset`: `state`, to make another stream with the same parameters. That stream need not be the one that a state
    /// from `start` would make, though both hold the same data.
    let reset (state : DeflateState) : DeflateState =
        { start state.Build state.Parameters with
            Window = state.Window
            OpenBlock =
                match state.Parameters.Version with
                // It clears its note of an unfinished block only in `deflateInit2` (*read*). So at level 1 a stream made after
                // one that was left in the middle of a block goes on with that block, and lacks its header. Later versions
                // clear it here too (zlib-ng/zlib-ng#2530).
                | ZlibVersion.ZlibNg_2_2_5 -> state.OpenBlock
        }

    /// Whether part of the stream has been made and not all of it, which `deflateEnd` answers with `Z_DATA_ERROR`.
    let isUnfinished (state : DeflateState) : bool = state.Phase = DeflatePhase.Blocks

    /// `deflate`, offered `input` and room for `availableOut` bytes. `input` is asked for each byte consumed once, in order,
    /// and for no other. It must have fewer than 2^32 bytes.
    let run
        (flush : DeflateFlush)
        (input : ByteSource)
        (availableOut : uint32)
        (state : DeflateState)
        : DeflateOutcome
        =
        let call = DeflateRun (state, input, availableOut)
        call.Run flush |> call.Outcome
