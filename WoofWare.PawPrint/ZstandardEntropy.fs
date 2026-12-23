namespace WoofWare.PawPrint

open System
open System.Buffers.Binary
open System.Collections.Immutable
open System.Numerics

/// How `ZstandardBits.Reload` left a reader.
[<RequireQualifiedAccess>]
type internal ZstandardBitsStatus =
    /// At least 57 bits are ready to be read.
    | Unfinished
    /// Fewer may be, because the start of the bits is near.
    | EndOfBuffer
    /// Every bit has been read, and no more.
    | Completed
    /// More bits have been read than there were.
    | Overflow

/// Reads a run of bits from its last byte to its first, as Zstandard's `BIT_DStream_t` does on a 64-bit machine.
///
/// It gives the C's answers after the bits have run out, too: which bits those are decides which error a corrupted
/// block reports, and in the Huffman decoder whether it is accepted.
[<Sealed>]
type internal ZstandardBits private (data : byte[], start : int, position : int, container : uint64, consumed : int) =
    let mutable position = position
    let mutable container = container
    let mutable consumed = consumed

    static member private Word (data : byte[], position : int) : uint64 =
        BinaryPrimitives.ReadUInt64LittleEndian (ReadOnlySpan<byte> (data, position, 8))

    /// Reads all of `length` bytes from `start`. None if there are none, or if the last byte is zero, and so has no
    /// marker of where the bits end.
    static member TryCreate (data : byte[], start : int, length : int) : ZstandardBits option =
        if length < 1 || data.[start + length - 1] = 0uy then
            None
        else

        let marker = 8 - BitOperations.Log2 (uint32<byte> data.[start + length - 1])

        if length >= 8 then
            let position = start + length - 8
            Some (ZstandardBits (data, start, position, ZstandardBits.Word (data, position), marker))
        else

        let mutable container = 0UL

        for i in 0 .. length - 1 do
            container <- container ||| (uint64<byte> data.[start + i] <<< (8 * i))

        Some (ZstandardBits (data, start, start, container, marker + (8 - length) * 8))

    /// Goes on from the middle of the bits that begin at `start`, with the eight bytes at `position` loaded and
    /// `consumed` of their bits read.
    static member Resume (data : byte[], start : int, position : int, consumed : int) : ZstandardBits =
        ZstandardBits (data, start, position, ZstandardBits.Word (data, position), consumed)

    member _.Consumed : int = consumed

    /// `BIT_endOfDStream`: every bit has been read, and no more.
    member _.IsAtEnd : bool = position = start && consumed = 64

    /// `BIT_lookBitsFast`, for 1 bit or more.
    member _.Peek (count : int) : int =
        int<uint64> ((container <<< (consumed &&& 63)) >>> ((64 - count) &&& 63))

    member _.Skip (count : int) : unit = consumed <- consumed + count

    /// Says that no more bits have been read than there were.
    member _.ClampToEnd () : unit = consumed <- min consumed 64

    /// `BIT_readBitsFast`, for 1 bit or more.
    member this.TakeFast (count : int) : int =
        let answer = this.Peek count
        consumed <- consumed + count
        answer

    /// `BIT_readBits`, which differs from `TakeFast` in that it allows no bits, and in what it answers once they have
    /// run out.
    member _.Take (count : int) : int =
        let answer =
            (container >>> ((64 - consumed - count) &&& 63)) &&& ((1UL <<< count) - 1UL)

        consumed <- consumed + count
        int<uint64> answer

    /// `BIT_reloadDStream`.
    member _.Reload () : ZstandardBitsStatus =
        if consumed > 64 then
            ZstandardBitsStatus.Overflow
        elif position >= start + 8 then
            position <- position - (consumed >>> 3)
            consumed <- consumed &&& 7
            container <- ZstandardBits.Word (data, position)
            ZstandardBitsStatus.Unfinished
        elif position = start then
            if consumed < 64 then
                ZstandardBitsStatus.EndOfBuffer
            else
                ZstandardBitsStatus.Completed
        else

        let wanted = consumed >>> 3
        let bytes = min wanted (position - start)
        position <- position - bytes
        consumed <- consumed - bytes * 8
        container <- ZstandardBits.Word (data, position)

        if bytes < wanted then
            ZstandardBitsStatus.EndOfBuffer
        else
            ZstandardBitsStatus.Unfinished

/// How often each symbol occurs in a finite state entropy table, out of `1 <<< Log`. -1 stands for less than once.
type internal FseCounts =
    {
        Log : int
        Counts : int[]
        /// How many bytes described them.
        Size : int
    }

/// One state of a finite state entropy decoder.
[<Struct>]
type internal FseState =
    {
        Symbol : int
        /// The next state is this, plus the number read from `Bits` bits.
        Next : int
        Bits : int
    }

/// The bits that describe a table of counts, read from the first byte on, 32 of them at once.
[<Sealed>]
type private FseCountBits (bytes : byte[]) =
    let last = bytes.Length
    let mutable position = 0
    let mutable used = 0

    let mutable bits =
        BinaryPrimitives.ReadUInt32LittleEndian (ReadOnlySpan<byte> bytes)

    let load () : unit =
        bits <-
            BinaryPrimitives.ReadUInt32LittleEndian (ReadOnlySpan<byte> (bytes, position, 4))
            >>> used

    member _.Bits : uint32 = bits

    member _.BytesUsed : int = position + ((used + 7) >>> 3)

    /// Uses bits without looking at more.
    member _.Skip (count : int) : unit = used <- used + count

    /// Uses bits, and shifts them out.
    member _.Drop (count : int) : unit =
        used <- used + count
        bits <- bits >>> count

    /// Looks at the bits that follow those used. Near the end of the bytes the C stops moving on, and shifts further
    /// instead.
    member _.Reload () : unit =
        if position <= last - 7 || position + (used >>> 3) <= last - 4 then
            position <- position + (used >>> 3)
            used <- used &&& 7
        else
            used <- (used - 8 * (last - 4 - position)) &&& 31
            position <- last - 4

        load ()

    /// Moves on by three bytes.
    member _.SkipBytes () : unit =
        if position <= last - 7 then
            position <- position + 3
        else
            used <- (used - 8 * (last - 7 - position)) &&& 31
            position <- last - 4

        load ()

    /// How many times the code for three more zeros is repeated.
    member _.Repeats : int =
        BitOperations.TrailingZeroCount (~~~bits ||| 0x80000000u) >>> 1

/// Finite state entropy codes (RFC 8878 section 4.1).
[<RequireQualifiedAccess>]
module internal Fse =
    /// `FSE_readNCount`: the counts of symbols up to `maxSymbol` that `length` bytes from `start` begin with. None if
    /// they describe no table.
    let readCounts (data : byte[]) (start : int) (length : int) (maxSymbol : int) : FseCounts option =
        let bytes = Array.zeroCreate<byte> (max length 8)
        Array.blit data start bytes 0 length
        let bits = FseCountBits bytes
        let log = int<uint32> (bits.Bits &&& 0xFu) + 5

        if log > 15 then
            None
        else

        bits.Drop 4
        let counts = Array.zeroCreate<int> (maxSymbol + 1)
        let mutable remaining = (1 <<< log) + 1
        let mutable threshold = 1 <<< log
        let mutable width = log + 1
        let mutable symbol = 0
        let mutable previousWasZero = false
        let mutable running = true

        while running do
            if previousWasZero then
                while bits.Repeats >= 12 do
                    symbol <- symbol + 36
                    bits.SkipBytes ()

                let repeats = bits.Repeats
                bits.Drop (2 * repeats)
                symbol <- symbol + 3 * repeats + int<uint32> (bits.Bits &&& 3u)
                bits.Skip 2

                if symbol > maxSymbol then
                    running <- false
                else
                    bits.Reload ()

            if running then
                let max = 2 * threshold - 1 - remaining
                let low = int<uint32> bits.Bits &&& (threshold - 1)

                let count =
                    if low < max then
                        bits.Skip (width - 1)
                        low - 1
                    else
                        bits.Skip width
                        let count = int<uint32> bits.Bits &&& (2 * threshold - 1)
                        (if count >= threshold then count - max else count) - 1

                remaining <- remaining - abs count
                counts.[symbol] <- count
                symbol <- symbol + 1
                previousWasZero <- (count = 0)

                if remaining < threshold && remaining > 1 then
                    width <- BitOperations.Log2 (uint32<int> remaining) + 1
                    threshold <- 1 <<< (width - 1)

                if remaining <= 1 || symbol > maxSymbol then
                    running <- false
                else
                    bits.Reload ()

        if remaining <> 1 || bits.BytesUsed > length then
            None
        else

        Some
            {
                Log = log
                Counts = Array.truncate symbol counts
                Size = bits.BytesUsed
            }

    /// The decoding table for `counts`.
    let build (log : int) (counts : int[]) : FseState[] =
        let size = 1 <<< log
        let symbols = Array.zeroCreate<int> size
        let next = counts |> Array.map abs
        let mutable high = size - 1

        for symbol in 0 .. counts.Length - 1 do
            if counts.[symbol] = -1 then
                symbols.[high] <- symbol
                high <- high - 1

        let step = (size >>> 1) + (size >>> 3) + 3
        let mutable position = 0

        for symbol in 0 .. counts.Length - 1 do
            for _ in 1 .. counts.[symbol] do
                symbols.[position] <- symbol
                position <- (position + step) &&& (size - 1)

                while position > high do
                    position <- (position + step) &&& (size - 1)

        symbols
        |> Array.map (fun symbol ->
            let number = next.[symbol]
            next.[symbol] <- number + 1
            let bits = log - BitOperations.Log2 (uint32<int> number)

            {
                Symbol = symbol
                Next = (number <<< bits) - size
                Bits = bits
            }
        )

    /// `FSE_decompress_usingDTable`: the symbols of two interleaved states, of which there may be no more than `limit`.
    let private decode (table : FseState[]) (log : int) (bits : ZstandardBits) (limit : int) : int[] option =
        let output = ResizeArray<int> ()
        let mutable first = bits.Take log
        bits.Reload () |> ignore<ZstandardBitsStatus>
        let mutable second = bits.Take log

        if bits.Reload () = ZstandardBitsStatus.Overflow then
            None
        else

        /// Outputs the symbol of a state, and answers the state after it.
        let step (state : int) : int =
            let entry = table.[state]
            output.Add entry.Symbol
            entry.Next + bits.Take entry.Bits

        while bits.Reload () = ZstandardBitsStatus.Unfinished && output.Count < limit - 3 do
            first <- step first
            second <- step second
            first <- step first
            second <- step second

        let mutable answer = ValueNone

        // The states take turns until one runs out of bits, and then the other has one symbol left.
        while answer.IsNone do
            if output.Count > limit - 2 then
                answer <- ValueSome None
            else
                first <- step first

                if bits.Reload () = ZstandardBitsStatus.Overflow then
                    output.Add table.[second].Symbol
                    answer <- ValueSome (Some (output.ToArray ()))
                elif output.Count > limit - 2 then
                    answer <- ValueSome None
                else
                    second <- step second

                    if bits.Reload () = ZstandardBitsStatus.Overflow then
                        output.Add table.[first].Symbol
                        answer <- ValueSome (Some (output.ToArray ()))

        answer.Value

    /// `FSE_decompress_wksp`, as it is called for the weights of a Huffman code: a table and then what it codes, of up
    /// to 255 symbols.
    let decompressWeights (data : byte[]) (start : int) (length : int) : int[] option =
        match readCounts data start length 255 with
        | Some counts when
            // The table must fit in the C's workspace, whose size (`FSE_DECOMPRESS_WKSP_SIZE_U32`) is that for a log of
            // 6 and symbols up to 11. No table with a larger log does.
            (1 <<< counts.Log) + (2 * counts.Counts.Length + (1 <<< counts.Log) + 11) / 4
            <= 88
            ->
            ZstandardBits.TryCreate (data, start + counts.Size, length - counts.Size)
            |> Option.bind (fun bits -> decode (build counts.Log counts.Counts) counts.Log bits 255)
        | _ -> None

/// A Huffman code, as a table of what the next `Log` bits begin with.
type internal HuffmanTable =
    {
        Log : int
        /// Whether an entry holds as many as two symbols. The C has a decoder for each kind, which differ in which
        /// corrupted data they accept.
        IsDouble : bool
        /// The first symbol, the second in the next byte, then how many bits they take, and how many of them there are.
        Entries : uint32[]
    }

/// The Huffman codes of literals (RFC 8878 section 4.2), decoded as the C's `huf_decompress.c` does.
///
/// On a 64-bit Arm machine, or an x64 one with BMI2, data in four streams is mostly decoded by a fast loop which does
/// not check that each stream ends where the next begins. The C has a slower one that does. An x64 machine without BMI2
/// uses only the slower, so it rejects some corrupted data that the others accept. This decodes as those others do.
[<RequireQualifiedAccess>]
module internal Huffman =
    [<Literal>]
    let private MaxLog = 12

    [<Literal>]
    let private FastLog = 11

    /// `HUF_readStats`: the weight of each symbol, the length of the longest code, and how many bytes described them.
    let private readWeights (data : byte[]) (start : int) (length : int) : struct (int[] * int * int) option =
        if length < 1 then
            None
        else

        let header = int<byte> data.[start]

        let described =
            if header >= 128 then
                let count = header - 127
                let size = (count + 1) / 2

                if size + 1 > length then
                    None
                else
                    let weights =
                        Array.init
                            count
                            (fun i ->
                                let b = int<byte> data.[start + 1 + i / 2]
                                if i % 2 = 0 then b >>> 4 else b &&& 15
                            )

                    Some (struct (weights, size + 1))
            elif header + 1 > length then
                None
            else
                Fse.decompressWeights data (start + 1) header
                |> Option.map (fun weights -> struct (weights, header + 1))

        match described with
        | None -> None
        | Some (struct (weights, size)) ->

        // They may be anything up to 91 if they were compressed.
        if weights |> Array.exists (fun weight -> weight > MaxLog) then
            None
        else

        let total = weights |> Array.sumBy (fun weight -> (1 <<< weight) >>> 1)

        if total = 0 then
            None
        else

        let log = BitOperations.Log2 (uint32<int> total) + 1
        let rest = (1 <<< log) - total

        if log > MaxLog || not (BitOperations.IsPow2 rest) then
            None
        else

        // The last weight is whatever makes the code complete.
        let weights = Array.append weights [| BitOperations.Log2 (uint32<int> rest) + 1 |]

        // As the code is complete, an even number of symbols have the longest code, and there must be some.
        if not (Array.contains 1 weights) then
            None
        else
            Some (struct (weights, log, size))

    /// The code that `length` bytes from `start` begin with, and how many bytes described it.
    let readTable (isDouble : bool) (data : byte[]) (start : int) (length : int) : struct (HuffmanTable * int) option =
        match readWeights data start length with
        | None -> None
        | Some (struct (weights, codeLog, size)) ->

        let log = max codeLog FastLog
        let single = Array.zeroCreate<uint32> (1 <<< log)
        let mutable next = 0

        for weight in 1..codeLog do
            let bits = codeLog + 1 - weight

            for symbol in 0 .. weights.Length - 1 do
                if weights.[symbol] = weight then
                    let entries = 1 <<< (log - bits)

                    Array.fill single next entries (uint32<int> symbol ||| (uint32<int> bits <<< 16) ||| (1u <<< 24))

                    next <- next + entries

        let entries =
            if not isDouble then
                single
            else
                single
                |> Array.mapi (fun index first ->
                    let bits = int<uint32> (first >>> 16) &&& 0xFF
                    let second = single.[(index <<< bits) &&& (single.Length - 1)]
                    let both = bits + (int<uint32> (second >>> 16) &&& 0xFF)

                    if both > log then
                        first
                    else
                        (first &&& 0xFFu)
                        ||| ((second &&& 0xFFu) <<< 8)
                        ||| (uint32<int> both <<< 16)
                        ||| (2u <<< 24)
                )

        Some (
            struct ({
                        Log = log
                        IsDouble = isDouble
                        Entries = entries
                    },
                    size)
        )

    let private bitsOf (entry : uint32) : int = int<uint32> (entry >>> 16) &&& 0xFF

    /// Outputs the symbols of the next entry, and answers where the output then goes on.
    let private step (table : HuffmanTable) (bits : ZstandardBits) (output : byte[]) (position : int) : int =
        let entry = table.Entries.[bits.Peek table.Log]
        output.[position] <- byte<uint32> entry

        if entry >>> 24 = 2u then
            output.[position + 1] <- byte<uint32> (entry >>> 8)

        bits.Skip (bitsOf entry)
        position + int<uint32> (entry >>> 24)

    /// `HUF_decodeStreamX1`, which fills the output from `position` to `last`.
    let private singles
        (table : HuffmanTable)
        (bits : ZstandardBits)
        (output : byte[])
        (position : int)
        (last : int)
        : unit
        =
        let mutable position = position

        if last - position > 3 then
            while bits.Reload () = ZstandardBitsStatus.Unfinished && position < last - 3 do
                for _ in 1..4 do
                    position <- step table bits output position
        else
            bits.Reload () |> ignore<ZstandardBitsStatus>

        while position < last do
            position <- step table bits output position

    /// `HUF_decodeStreamX2`, which fills the output from `position` to `last`.
    let private pairs
        (table : HuffmanTable)
        (bits : ZstandardBits)
        (output : byte[])
        (position : int)
        (last : int)
        : unit
        =
        let mutable position = position

        if last - position >= 8 then
            let atOnce = if table.Log <= 11 then 5 else 4

            while bits.Reload () = ZstandardBitsStatus.Unfinished
                  && position < last - (2 * atOnce - 1) do
                for _ in 1..atOnce do
                    position <- step table bits output position
        else
            bits.Reload () |> ignore<ZstandardBitsStatus>

        if last - position >= 2 then
            while bits.Reload () = ZstandardBitsStatus.Unfinished && position <= last - 2 do
                position <- step table bits output position

            while position <= last - 2 do
                position <- step table bits output position

        // There is room for only the first symbol of an entry that may hold two. The C does not know how many of the
        // bits are the second's, so it allows them to run out.
        if position < last then
            let entry = table.Entries.[bits.Peek table.Log]
            output.[position] <- byte<uint32> entry

            if entry >>> 24 = 1u then
                bits.Skip (bitsOf entry)
            elif bits.Consumed < 64 then
                bits.Skip (bitsOf entry)
                bits.ClampToEnd ()

    let private fill (table : HuffmanTable) =
        if table.IsDouble then pairs table else singles table

    /// Decodes a stream that must end exactly where `length` bytes from `start` do.
    let private decodeStream
        (table : HuffmanTable)
        (data : byte[])
        (start : int)
        (length : int)
        (output : byte[])
        (position : int)
        (last : int)
        : bool
        =
        match ZstandardBits.TryCreate (data, start, length) with
        | None -> false
        | Some bits ->
            fill table bits output position last
            bits.IsAtEnd

    /// The `size` bytes that one stream of `length` bytes from `start` codes. None if it is corrupted.
    let decodeOne (table : HuffmanTable) (data : byte[]) (start : int) (length : int) (size : int) : byte[] option =
        let output = Array.zeroCreate<byte> size

        if decodeStream table data start length output 0 size then
            Some output
        else
            None

    /// The `size` bytes, at least 6, that four streams code, in `length` bytes from `start` which begin with the
    /// lengths of the first three streams. None if they are corrupted.
    let decodeFour (table : HuffmanTable) (data : byte[]) (start : int) (length : int) (size : int) : byte[] option =
        if length < 10 then
            None
        else

        let lengthAt (offset : int) : int =
            int<uint16> (BinaryPrimitives.ReadUInt16LittleEndian (ReadOnlySpan<byte> (data, start + offset, 2)))

        let lengths = [| lengthAt 0 ; lengthAt 2 ; lengthAt 4 ; 0 |]
        lengths.[3] <- length - 6 - Array.sum lengths

        if lengths.[3] < 0 then
            None
        else

        let starts =
            [|
                start + 6
                start + 6 + lengths.[0]
                start + 6 + lengths.[0] + lengths.[1]
                start + 6 + lengths.[0] + lengths.[1] + lengths.[2]
            |]

        let segment = (size + 3) / 4
        let output = Array.zeroCreate<byte> size

        if
            table.Log <> FastLog
            || Array.exists (fun length -> length < 8) lengths
            || 3 * segment >= size
        then
            // The C decodes the four side by side. That could matter only to one that outputs too much, which is then
            // rejected, as it is here for not ending where it should.
            let isSound =
                Seq.init
                    4
                    (fun i ->
                        decodeStream
                            table
                            data
                            starts.[i]
                            lengths.[i]
                            output
                            (i * segment)
                            (min size ((i + 1) * segment))
                    )
                |> Seq.forall id

            if isSound then Some output else None
        else

        // The fast loop. `bits` holds the unread bits at its top, above a 1 that marks where they end.
        let load (position : int) (shift : int) : uint64 =
            (BinaryPrimitives.ReadUInt64LittleEndian (ReadOnlySpan<byte> (data, position, 8))
             ||| 1UL)
            <<< shift

        let positions = Array.init 4 (fun i -> starts.[i] + lengths.[i] - 8)

        let bits =
            positions
            |> Array.map (fun position ->
                match data.[position + 7] with
                | 0uy -> load position 0
                | last -> load position (8 - BitOperations.Log2 (uint32<byte> last))
            )

        let outputs = Array.init 4 (fun i -> i * segment)
        let ends = Array.init 4 (fun i -> min size ((i + 1) * segment))

        /// How many rounds of 5 entries a stream are safe, before looking again.
        let rounds () : int =
            let byInput = (positions.[0] - start) / 7

            let byOutput =
                if table.IsDouble then
                    Seq.init 4 (fun i -> (ends.[i] - outputs.[i]) / 10) |> Seq.min
                else
                    (size - outputs.[3]) / 5

            min byInput byOutput

        let mutable running = true

        while running do
            let limit = outputs.[3] + 5 * rounds ()

            if
                outputs.[3] = limit
                || positions.[1] < positions.[0]
                || positions.[2] < positions.[1]
                || positions.[3] < positions.[2]
            then
                running <- false
            else
                while outputs.[3] < limit do
                    for i in 0..3 do
                        for _ in 1..5 do
                            let entry = table.Entries.[int<uint64> (bits.[i] >>> (64 - FastLog))]
                            output.[outputs.[i]] <- byte<uint32> entry

                            if entry >>> 24 = 2u then
                                output.[outputs.[i] + 1] <- byte<uint32> (entry >>> 8)

                            bits.[i] <- bits.[i] <<< bitsOf entry
                            outputs.[i] <- outputs.[i] + int<uint32> (entry >>> 24)

                        let used = BitOperations.TrailingZeroCount bits.[i]
                        positions.[i] <- positions.[i] - (used >>> 3)
                        bits.[i] <- load positions.[i] (used &&& 7)

        /// Finishes one stream, which is not corrupted as far as the C can tell unless the loop took it too far.
        let finish (i : int) : bool =
            if outputs.[i] > ends.[i] || positions.[i] < starts.[i] - 8 then
                false
            else
                let bits =
                    ZstandardBits.Resume (data, start, positions.[i], BitOperations.TrailingZeroCount bits.[i])

                fill table bits output outputs.[i] ends.[i]
                true

        if Seq.forall finish (seq { 0..3 }) then
            Some output
        else
            None

    /// `HUF_selectDecoder`: whether the C expects its decoder of two symbols at a time to be the faster, for `length`
    /// bytes that code `size`.
    let prefersDouble (size : int) (length : int) : bool =
        // For each sixteenth that the data might be compressed to: the time to build a table of single symbols, and
        // that to decode 256 bytes with it, and the same for pairs.
        let struct (singleTable, singleDecode, doubleTable, doubleDecode) =
            match (if length >= size then 15 else length * 16 / size) with
            | 0
            | 1 -> struct (0, 0, 1, 1)
            | 2 -> struct (150, 216, 381, 119)
            | 3 -> struct (170, 205, 514, 112)
            | 4 -> struct (177, 199, 539, 110)
            | 5 -> struct (197, 194, 644, 107)
            | 6 -> struct (221, 192, 735, 107)
            | 7 -> struct (256, 189, 881, 106)
            | 8 -> struct (359, 188, 1167, 109)
            | 9 -> struct (582, 187, 1570, 114)
            | 10 -> struct (688, 187, 1712, 122)
            | 11 -> struct (825, 186, 1965, 136)
            | 12 -> struct (976, 185, 2131, 150)
            | 13 -> struct (1180, 186, 2070, 175)
            | 14 -> struct (1377, 185, 1731, 202)
            | _ -> struct (1412, 185, 1695, 202)

        let single = singleTable + singleDecode * (size >>> 8)
        let double = doubleTable + doubleDecode * (size >>> 8)
        double + (double >>> 5) < single

/// How far an XXH64 checksum has got through its input.
type internal XxHash64State =
    {
        Length : uint64
        Lanes : ImmutableArray<uint64>
        /// What followed the last whole 32 bytes.
        Rest : ImmutableArray<byte>
    }

/// XXH64 with a seed of 0, whose low half is the checksum of a Zstandard frame.
[<RequireQualifiedAccess>]
module internal XxHash64 =
    [<Literal>]
    let private Prime1 = 0x9E3779B185EBCA87UL

    [<Literal>]
    let private Prime2 = 0xC2B2AE3D27D4EB4FUL

    [<Literal>]
    let private Prime3 = 0x165667B19E3779F9UL

    [<Literal>]
    let private Prime4 = 0x85EBCA77C2B2AE63UL

    [<Literal>]
    let private Prime5 = 0x27D4EB2F165667C5UL

    let start : XxHash64State =
        {
            Length = 0UL
            Lanes = ImmutableArray.Create<uint64> (Prime1 + Prime2, Prime2, 0UL, 0UL - Prime1)
            Rest = ImmutableArray.Empty
        }

    let private round (lane : uint64) (input : uint64) : uint64 =
        BitOperations.RotateLeft (lane + input * Prime2, 31) * Prime1

    let update (bytes : ReadOnlySpan<byte>) (state : XxHash64State) : XxHash64State =
        let pending = Array.zeroCreate<byte> (state.Rest.Length + bytes.Length)
        state.Rest.CopyTo pending
        bytes.CopyTo (Span<byte> (pending, state.Rest.Length, bytes.Length))
        let whole = pending.Length - pending.Length % 32
        let lanes = Seq.toArray state.Lanes

        for block in 0..32 .. whole - 32 do
            for i in 0..3 do
                lanes.[i] <-
                    BinaryPrimitives.ReadUInt64LittleEndian (ReadOnlySpan<byte> (pending, block + 8 * i, 8))
                    |> round lanes.[i]

        {
            Length = state.Length + uint64<int> bytes.Length
            Lanes = ImmutableArray.CreateRange lanes
            Rest = ImmutableArray.Create<byte> (pending, whole, pending.Length - whole)
        }

    let digest (state : XxHash64State) : uint64 =
        let mutable hash =
            if state.Length < 32UL then
                Prime5
            else
                let lanes = state.Lanes

                let mixed =
                    BitOperations.RotateLeft (lanes.[0], 1)
                    + BitOperations.RotateLeft (lanes.[1], 7)
                    + BitOperations.RotateLeft (lanes.[2], 12)
                    + BitOperations.RotateLeft (lanes.[3], 18)

                (mixed, lanes)
                ||> Seq.fold (fun hash lane -> (hash ^^^ round 0UL lane) * Prime1 + Prime4)

        hash <- hash + state.Length
        let rest = state.Rest.AsSpan ()
        let mutable position = 0

        while position + 8 <= rest.Length do
            let input = BinaryPrimitives.ReadUInt64LittleEndian (rest.Slice (position, 8))

            hash <- BitOperations.RotateLeft (hash ^^^ round 0UL input, 27) * Prime1 + Prime4

            position <- position + 8

        if position + 4 <= rest.Length then
            let input =
                uint64<uint32> (BinaryPrimitives.ReadUInt32LittleEndian (rest.Slice (position, 4)))

            hash <- BitOperations.RotateLeft (hash ^^^ (input * Prime1), 23) * Prime2 + Prime3

            position <- position + 4

        while position < rest.Length do
            hash <-
                BitOperations.RotateLeft (hash ^^^ (uint64<byte> rest.[position] * Prime5), 11)
                * Prime1

            position <- position + 1

        hash <- (hash ^^^ (hash >>> 33)) * Prime2
        hash <- (hash ^^^ (hash >>> 29)) * Prime3
        hash ^^^ (hash >>> 32)
