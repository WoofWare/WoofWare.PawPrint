namespace WoofWare.PawPrint

open System
open System.Buffers.Binary
open System.Collections.Immutable

/// Why Zstandard refused something: the cases of `ZSTD_ErrorCode` that its decoder answers.
[<RequireQualifiedAccess>]
type ZstandardError =
    | PrefixUnknown
    | FrameParameterUnsupported
    | WindowTooLarge
    | CorruptionDetected
    | ChecksumWrong
    | LiteralsHeaderWrong
    | DictionaryCorrupted
    | DictionaryWrong
    | ParameterUnsupported
    | ParameterOutOfBound
    | StageWrong
    | DestinationTooSmall
    | SourceSizeWrong
    | DestinationNull
    | NoProgressDestinationFull
    | NoProgressInputEmpty

/// Why it cannot be said what Zstandard would do, though it would do something.
[<RequireQualifiedAccess>]
type ZstandardUndecidable =
    /// A match refers this many bytes back, which is more than the frame's window, and to where Zstandard may already have
    /// written something else.
    | MatchBeyondWindow of distance : int64
    /// A block outputs more than it may, and Zstandard may have written that over literals that it had yet to read.
    | BlockTooLong of written : int64 * allowed : int
    /// A corrupted block is the first compressed one since the decoder turned to a dictionary. Zstandard answers `error` or
    /// `ZstandardError.CorruptionDetected`, depending on where in memory that dictionary and the one before it are.
    | ErrorAfterDictionary of error : ZstandardError
    /// A decoder that is within a frame was given whole frames to decode, and would write over what it knows of the first.
    | WithinFrame

[<RequireQualifiedAccess>]
module ZstandardUndecidable =
    /// What the call was asked to do, and why that cannot be decided, to follow words such as "cannot decode".
    let describe (undecidable : ZstandardUndecidable) : string =
        match undecidable with
        | ZstandardUndecidable.MatchBeyondWindow distance ->
            $"a match that refers %d{distance} bytes back, which is further than any encoder writes because it is more than the frame's window. Zstandard does not reject it, but may already have reused that part of its buffer, and what it leaves there is not modelled here."
        | ZstandardUndecidable.BlockTooLong (written, allowed) ->
            $"a block that outputs %d{written} bytes, where the frame allows no more than %d{allowed}. Zstandard does not reject it here, but may have written that output over literals that it had yet to read."
        | ZstandardUndecidable.ErrorAfterDictionary error ->
            $"a corrupted block, which is the first compressed one since the decoder turned to a dictionary. Zstandard answers %O{error} or %O{ZstandardError.CorruptionDetected}, depending on whether that dictionary ends at the same address as the one before it, or, if it has no bytes and there was none before it, on whether its address is null. None of that is known here."
        | ZstandardUndecidable.WithinFrame ->
            "whole frames with a decoder that is within another, whose state Zstandard would write over."

/// Why decoding stopped.
[<RequireQualifiedAccess>]
type private ZstandardFailure =
    | Error of ZstandardError
    | Undecidable of ZstandardUndecidable

/// Some of what a decoder has output, kept in pieces so that adding to it need not copy it all.
type private ZstandardSegment =
    {
        /// Each of `ZstandardSegment.ChunkSize` bytes.
        Chunks : ImmutableList<byte[]>
        /// What is left over, which is less than a chunk.
        Rest : byte[]
    }

[<RequireQualifiedAccess>]
module private ZstandardSegment =
    [<Literal>]
    let ChunkSize = 65536

    let empty : ZstandardSegment =
        {
            Chunks = ImmutableList.Empty
            Rest = [||]
        }

    let length (segment : ZstandardSegment) : int64 =
        int64<int> segment.Chunks.Count * int64<int> ChunkSize
        + int64<int> segment.Rest.Length

    let append (bytes : ReadOnlySpan<byte>) (segment : ZstandardSegment) : ZstandardSegment =
        if bytes.IsEmpty then
            segment
        else

        let all = Array.zeroCreate<byte> (segment.Rest.Length + bytes.Length)
        segment.Rest.CopyTo (all, 0)
        bytes.CopyTo (Span<byte> (all, segment.Rest.Length, bytes.Length))
        let whole = all.Length / ChunkSize

        {
            Chunks = segment.Chunks.AddRange (Array.init whole (fun i -> Array.sub all (i * ChunkSize) ChunkSize))
            Rest = Array.sub all (whole * ChunkSize) (all.Length - whole * ChunkSize)
        }

    /// Fills `target` from `position` on.
    let copyTo (position : int64) (target : Span<byte>) (segment : ZstandardSegment) : unit =
        let mutable position = position
        let mutable filled = 0

        while filled < target.Length do
            let index = int<int64> (position / int64<int> ChunkSize)
            let offset = int<int64> (position % int64<int> ChunkSize)

            let chunk =
                if index < segment.Chunks.Count then
                    segment.Chunks.[index]
                else
                    segment.Rest

            let count = min (target.Length - filled) (chunk.Length - offset)
            ReadOnlySpan<byte>(chunk, offset, count).CopyTo (target.Slice (filled, count))
            filled <- filled + count
            position <- position + int64<int> count

/// What matches refer to when they refer to further back than where the current segment begins.
[<RequireQualifiedAccess>]
type private ZstandardPast =
    | Nothing
    | Dictionary of ZstandardDictionary
    /// The segment before.
    | Output of ZstandardSegment

[<RequireQualifiedAccess>]
module private ZstandardPast =
    let length (past : ZstandardPast) : int64 =
        match past with
        | ZstandardPast.Nothing -> 0L
        | ZstandardPast.Dictionary dictionary -> Checked.int64 dictionary.Size
        | ZstandardPast.Output segment -> ZstandardSegment.length segment

/// `ddictIsCold`, which the C sets if the dictionary of the frame that it begins does not end at the same address as
/// where the last frame ended up looking for what was before its output. It then reads sequences ahead in the next
/// compressed block.
[<RequireQualifiedAccess>]
type private DictionaryCold =
    | Yes
    | No
    /// It depends on addresses that are not known: whether two dictionaries end at the same one, or whether a dictionary
    /// of no bytes is anywhere.
    | Unknown

/// The output that matches may refer to, as the C keeps it: the segment that it is adding to, and what is before.
///
/// When the C's output buffer is nearly full, it begins a segment at the start of the buffer, and so writes over the
/// one before.
type private ZstandardHistory =
    {
        Past : ZstandardPast
        Current : ZstandardSegment
        /// Where in the C's output buffer the current segment begins.
        CurrentStart : int64
        /// Whether there is a current segment at all.
        IsBegun : bool
        IsCold : DictionaryCold
    }

[<RequireQualifiedAccess>]
module private ZstandardHistory =
    let empty : ZstandardHistory =
        {
            Past = ZstandardPast.Nothing
            Current = ZstandardSegment.empty
            CurrentStart = 0L
            IsBegun = false
            IsCold = DictionaryCold.No
        }

    /// `ZSTD_decompressBegin_usingDDict`: that of a new frame, where `last` is that of the decoder's last.
    let start (dictionary : ZstandardDictionary option) (last : ZstandardHistory) : ZstandardHistory =
        match dictionary with
        | None ->
            { empty with
                IsCold = last.IsCold
            }
        | Some dictionary ->
            { empty with
                Past = ZstandardPast.Dictionary dictionary
                IsCold =
                    match last.Past with
                    | ZstandardPast.Dictionary last when Object.ReferenceEquals (last, dictionary) -> DictionaryCold.No
                    | ZstandardPast.Dictionary _ -> DictionaryCold.Unknown
                    // One of no bytes may be nowhere, which is where the C has nothing.
                    | ZstandardPast.Nothing when dictionary.Size = 0UL -> DictionaryCold.Unknown
                    | ZstandardPast.Nothing
                    | ZstandardPast.Output _ -> DictionaryCold.Yes
            }

/// Adds to a `ZstandardHistory`, of which `dictionary` is the content of any dictionary. Never outlives the call.
[<Sealed>]
type private ZstandardWindow (history : ZstandardHistory, dictionary : ByteSource) =
    let mutable history = history
    // What follows the current segment.
    let mutable fresh = Array.zeroCreate<byte> 256
    let mutable count = 0

    let reserve (more : int) : unit =
        if count + more > fresh.Length then
            let larger = Array.zeroCreate<byte> (max (count + more) (fresh.Length * 2))
            Array.blit fresh 0 larger 0 count
            fresh <- larger

    let settled () : ZstandardHistory =
        { history with
            Current = ZstandardSegment.append (ReadOnlySpan<byte> (fresh, 0, count)) history.Current
        }

    member _.History : ZstandardHistory = settled ()

    /// The history without the current segment's bytes, for when no match will refer to them again.
    member _.HistoryWithoutOutput : ZstandardHistory =
        { history with
            Current = ZstandardSegment.empty
        }

    /// Where in the C's buffer the current segment begins.
    member _.Start : int64 = history.CurrentStart

    /// How much of the current segment there is.
    member _.Length : int64 = ZstandardSegment.length history.Current + int64<int> count

    /// How far back a match may refer.
    member this.Reach : int64 = ZstandardPast.length history.Past + this.Length

    member _.IsCold : DictionaryCold = history.IsCold

    /// Has the C decode what follows without regard to whether the dictionary was cold.
    member _.Warm () : unit =
        history <-
            { history with
                IsCold = DictionaryCold.No
            }

    /// `ZSTD_checkContinuity`: begins a segment at `position` of the buffer, unless the current one ends there or there
    /// is no room.
    member this.Continue (position : int64) (room : uint64) : unit =
        if
            room > 0UL
            && not (history.IsBegun && history.CurrentStart + this.Length = position)
        then
            let settled = settled ()

            history <-
                { settled with
                    Past =
                        if settled.IsBegun then
                            ZstandardPast.Output settled.Current
                        else
                            settled.Past
                    Current = ZstandardSegment.empty
                    CurrentStart = position
                    IsBegun = true
                }

            count <- 0

    member _.Add (bytes : ReadOnlySpan<byte>) : unit =
        reserve bytes.Length
        bytes.CopyTo (Span<byte> (fresh, count, bytes.Length))
        count <- count + bytes.Length

    member _.AddRepeated (value : byte) (times : int) : unit =
        reserve times
        Array.fill fresh count times value
        count <- count + times

    /// Goes back to when `Length` was `length`, which was during this call.
    member this.Truncate (length : int64) : unit =
        count <- count - int<int64> (this.Length - length)

    /// Adds `length` bytes from `distance` back, which is within `Reach`. The C's current block begins at `blockStart`
    /// of the segment, and it may have written anything to `scratch` bytes from there. Not all of them are
    /// added if it cannot be said what they are.
    member this.Match
        (distance : int64)
        (length : int)
        (blockStart : int64)
        (scratch : int64)
        : ZstandardUndecidable option
        =
        reserve length
        let current = ZstandardSegment.length history.Current
        let mutable left = length
        let mutable undecidable = None

        while left > 0 && undecidable.IsNone do
            // Where to copy from, in the current segment if it is not negative.
            let source = this.Length - distance

            if source >= current then
                let source = int<int64> (source - current)

                for i in 0 .. left - 1 do
                    fresh.[count + i] <- fresh.[source + i]

                count <- count + left
                left <- 0
            elif source >= 0L then
                let copied = int<int64> (min (int64<int> left) (current - source))
                ZstandardSegment.copyTo source (Span<byte> (fresh, count, copied)) history.Current
                count <- count + copied
                left <- left - copied
            else

            let copied = int<int64> (min (int64<int> left) -source)
            let first = ZstandardPast.length history.Past + source

            match history.Past with
            // The segment before began at the start of the buffer, as every one does that a match can refer to.
            | ZstandardPast.Output _ when first < history.CurrentStart + blockStart + scratch ->
                undecidable <- Some (ZstandardUndecidable.MatchBeyondWindow distance)
            | past ->

            let target = Span<byte> (fresh, count, copied)

            match past with
            | ZstandardPast.Nothing -> failwith "BUG: a match refers further back than the window reaches"
            | ZstandardPast.Dictionary _ -> (dictionary.Read first copied).CopyTo target
            | ZstandardPast.Output previous -> ZstandardSegment.copyTo first target previous

            count <- count + copied
            left <- left - copied

        undecidable

    /// `length` bytes of the current segment.
    member _.Slice (position : int64) (length : int) : byte[] =
        let answer = Array.zeroCreate<byte> length
        let current = ZstandardSegment.length history.Current
        let old = int<int64> (max 0L (min (int64<int> length) (current - position)))
        ZstandardSegment.copyTo position (Span<byte> (answer, 0, old)) history.Current

        if old < length then
            Array.blit fresh (int<int64> (position + int64<int> old - current)) answer old (length - old)

        answer

/// Where the C puts a block's literals, which limits where it may put its output.
[<RequireQualifiedAccess>]
type private LiteralsPlace =
    | OwnBuffer
    /// After the most that the block may output.
    | AfterOutput
    /// The last 64 KiB in a buffer of its own, and the rest before the end of the room for the block, from this offset.
    | SplitAt of int64

type private ZstandardLiterals =
    {
        Bytes : byte[]
        Place : LiteralsPlace
        /// How much of the block they took.
        Size : int
        Table : HuffmanTable option
    }

/// `blockType_e`, of the blocks that there may be.
[<RequireQualifiedAccess>]
type private BlockKind =
    | Raw
    | Repeated
    | Compressed

[<RequireQualifiedAccess>]
module private ZstandardBlock =
    /// The most that any block may output.
    [<Literal>]
    let MaxSize = 131072

    [<Literal>]
    let HeaderSize = 3

    // `WILDCOPY_OVERLENGTH`: how far past the end of a copy the C may write.
    [<Literal>]
    let Overlength = 32

    // `ZSTD_LITBUFFEREXTRASIZE`.
    [<Literal>]
    let private OwnBufferSize = 65536

    let private corrupted : Result<'a, ZstandardError> =
        Error ZstandardError.CorruptionDetected

    /// `ZSTD_getcBlockSize`: whether the block is the last, its kind, how much input it has, and the size that its
    /// header gives.
    let header (bytes : ImmutableArray<byte>) : Result<struct (bool * BlockKind * int * int), ZstandardError> =
        let value =
            int<byte> bytes.[0]
            ||| (int<byte> bytes.[1] <<< 8)
            ||| (int<byte> bytes.[2] <<< 16)

        let isLast = value &&& 1 = 1
        let size = value >>> 3

        match (value >>> 1) &&& 3 with
        | 0 -> Ok (struct (isLast, BlockKind.Raw, size, size))
        | 1 -> Ok (struct (isLast, BlockKind.Repeated, 1, size))
        | 2 -> Ok (struct (isLast, BlockKind.Compressed, size, size))
        | _ -> corrupted

    /// `ZSTD_decodeLiteralsBlock`.
    let private literals
        (previous : HuffmanTable option)
        (source : byte[])
        (maxSize : int)
        (isStreaming : bool)
        (isNull : bool)
        (room : uint64)
        : Result<ZstandardLiterals, ZstandardError>
        =
        let at (index : int) : int = int<byte> source.[index]

        let place (size : int) : LiteralsPlace =
            if not isStreaming && room > uint64<int> (maxSize + Overlength + size + Overlength) then
                LiteralsPlace.AfterOutput
            elif size <= OwnBufferSize then
                LiteralsPlace.OwnBuffer
            else
                int64<uint64> (min room (uint64<int> maxSize)) - int64<int> size
                + int64<int> (OwnBufferSize - Overlength)
                |> LiteralsPlace.SplitAt

        if source.Length < 2 then
            corrupted
        else

        let format = (at 0 >>> 2) &&& 3

        /// What is wrong with literals of this size, in the order that the C looks.
        let check (size : int) (others : unit -> ZstandardError option) : ZstandardError option =
            if size > 0 && isNull then
                Some ZstandardError.DestinationTooSmall
            elif size > maxSize then
                Some ZstandardError.CorruptionDetected
            else

            match others () with
            | Some error -> Some error
            | None ->
                if min (uint64<int> maxSize) room < uint64<int> size then
                    Some ZstandardError.DestinationTooSmall
                else
                    None

        match at 0 &&& 3 with
        | 0
        | 1 as kind ->
            let isRaw = kind = 0

            let headerSize =
                match format with
                | 1 -> 2
                | 3 -> 3
                | _ -> 1

            if source.Length < (if isRaw then headerSize else headerSize + 1) then
                corrupted
            else

            let size =
                match format with
                | 1 -> (at 0 ||| (at 1 <<< 8)) >>> 4
                | 3 -> (at 0 ||| (at 1 <<< 8) ||| (at 2 <<< 16)) >>> 4
                | _ -> at 0 >>> 3

            match check size (fun () -> None) with
            | Some error -> Error error
            | None ->

            if not isRaw then
                Ok
                    {
                        Bytes = Array.replicate size source.[headerSize]
                        Place = place size
                        Size = headerSize + 1
                        Table = previous
                    }
            elif headerSize + size > source.Length then
                corrupted
            else
                Ok
                    {
                        Bytes = Array.sub source headerSize size
                        // Unless they are near the end of the input, the C leaves them there.
                        Place =
                            if headerSize + size + Overlength > source.Length then
                                place size
                            else
                                LiteralsPlace.OwnBuffer
                        Size = headerSize + size
                        Table = previous
                    }
        | kind ->

        let isRepeat = kind = 3

        if isRepeat && previous.IsNone then
            Error ZstandardError.DictionaryCorrupted
        elif source.Length < 5 then
            corrupted
        else

        let word =
            BinaryPrimitives.ReadUInt32LittleEndian (ReadOnlySpan<byte> (source, 0, 4))

        let struct (headerSize, size, compressedSize) =
            match format with
            | 0
            | 1 -> struct (3, int<uint32> (word >>> 4) &&& 0x3FF, int<uint32> (word >>> 14) &&& 0x3FF)
            | 2 -> struct (4, int<uint32> (word >>> 4) &&& 0x3FFF, int<uint32> (word >>> 18))
            | _ -> struct (5, int<uint32> (word >>> 4) &&& 0x3FFFF, int<uint32> (word >>> 22) + (at 4 <<< 10))

        let isSingle = format = 0

        let problem =
            check
                size
                (fun () ->
                    if not isSingle && size < 6 then
                        Some ZstandardError.LiteralsHeaderWrong
                    elif headerSize + compressedSize > source.Length then
                        Some ZstandardError.CorruptionDetected
                    else
                        None
                )

        match problem with
        | Some error -> Error error
        | None ->

        let table =
            if isRepeat then
                previous |> Option.map (fun table -> struct (table, 0))
            elif compressedSize = 0 then
                None
            else
                let isDouble = not isSingle && Huffman.prefersDouble size compressedSize

                match Huffman.readTable isDouble source headerSize compressedSize with
                | Some (struct (_, tableSize)) when tableSize >= compressedSize -> None
                | table -> table

        match table with
        | None -> corrupted
        | Some (struct (table, tableSize)) ->

        let decode = if isSingle then Huffman.decodeOne else Huffman.decodeFour

        match decode table source (headerSize + tableSize) (compressedSize - tableSize) size with
        | None -> corrupted
        | Some bytes ->
            Ok
                {
                    Bytes = bytes
                    Place = place size
                    Size = headerSize + compressedSize
                    Table = Some table
                }

    /// `ZSTD_buildSeqTable`: one of a block's tables, and how many bytes described it.
    let private sequenceTable
        (field : SequenceField)
        (kind : int)
        (previous : SequenceTable option)
        (source : byte[])
        (position : int)
        : struct (SequenceTable * int) option
        =
        match kind with
        | 0 -> Some (struct (field.Default, 0))
        | 1 ->
            if position < source.Length && int<byte> source.[position] < field.Bases.Length then
                let symbol = int<byte> source.[position]

                let state =
                    {
                        Base = field.Bases.[symbol]
                        ExtraBits = field.ExtraBits.[symbol]
                        Next = 0
                        Bits = 0
                    }

                Some (
                    struct ({
                                Log = 0
                                States = [| state |]
                            },
                            1)
                )
            else
                None
        | 2 -> SequenceField.read field source position
        | _ -> previous |> Option.map (fun table -> struct (table, 0))

    /// `ZSTD_decodeSeqHeaders`: how many sequences there are, where their bits begin, and the tables to read them with.
    let private sequencesHeader
        (entropy : ZstandardEntropy)
        (source : byte[])
        (start : int)
        : Result<struct (int * int * ZstandardEntropy), ZstandardError>
        =
        let at (index : int) : int = int<byte> source.[start + index]
        let left = source.Length - start

        if left < 1 then
            Error ZstandardError.SourceSizeWrong
        else

        let first = at 0

        let size =
            if first < 128 then 1
            elif first < 255 then 2
            else 3

        if left < size then
            Error ZstandardError.SourceSizeWrong
        else

        let count =
            match size with
            | 1 -> first
            | 2 -> ((first - 128) <<< 8) + at 1
            | _ -> (at 1 ||| (at 2 <<< 8)) + 0x7F00

        // There are two ways to write that there are none.
        if count = 0 then
            if left > size then
                corrupted
            else
                Ok (struct (0, start + size, entropy))
        elif left < size + 1 then
            Error ZstandardError.SourceSizeWrong
        elif at size &&& 3 <> 0 then
            corrupted
        else

        let kinds = at size

        let previous (table : SequenceTable) : SequenceTable option =
            if entropy.HasSequences then Some table else None

        let position = start + size + 1

        match
            sequenceTable SequenceField.literalLengths (kinds >>> 6) (previous entropy.LiteralLengths) source position
        with
        | None -> corrupted
        | Some (struct (literalLengths, used)) ->

        let position = position + used

        match sequenceTable SequenceField.offsets ((kinds >>> 4) &&& 3) (previous entropy.Offsets) source position with
        | None -> corrupted
        | Some (struct (offsets, used)) ->

        let position = position + used

        match
            sequenceTable
                SequenceField.matchLengths
                ((kinds >>> 2) &&& 3)
                (previous entropy.MatchLengths)
                source
                position
        with
        | None -> corrupted
        | Some (struct (matchLengths, used)) ->
            Ok (
                struct (count,
                        position + used,
                        { entropy with
                            LiteralLengths = literalLengths
                            Offsets = offsets
                            MatchLengths = matchLengths
                        })
            )

    /// `ZSTD_decodeSequence`, for each sequence: how many literals to copy, and then the length and offset of a match.
    /// Also the recent offsets afterwards, or none if the bits did not end where they should.
    let private sequences
        (entropy : ZstandardEntropy)
        (count : int)
        (bits : ZstandardBits)
        : struct (int64 * int * uint64)[] * struct (uint32 * uint32 * uint32) option
        =
        let struct (recent0, recent1, recent2) = entropy.Recent
        let mutable recent0 = uint64<uint32> recent0
        let mutable recent1 = uint64<uint32> recent1
        let mutable recent2 = uint64<uint32> recent2

        let reload () : unit =
            bits.Reload () |> ignore<ZstandardBitsStatus>

        let begin' (table : SequenceTable) : int =
            let state = bits.Take table.Log
            reload ()
            state

        let mutable literalState = begin' entropy.LiteralLengths
        let mutable offsetState = begin' entropy.Offsets
        let mutable matchState = begin' entropy.MatchLengths

        let answer = Array.zeroCreate<struct (int64 * int * uint64)> count

        for index in 0 .. count - 1 do
            let literal = entropy.LiteralLengths.States.[literalState]
            let offset = entropy.Offsets.States.[offsetState]
            let match' = entropy.MatchLengths.States.[matchState]

            let distance =
                if offset.ExtraBits > 1 then
                    let distance =
                        uint64<uint32> offset.Base + uint64<int> (bits.TakeFast offset.ExtraBits)

                    recent2 <- recent1
                    recent1 <- recent0
                    recent0 <- distance
                    distance
                else

                // A sequence with no literals would only go on from the match before if it had the same offset, so
                // the codes then mean others.
                let skipped = if literal.Base = 0u then 1 else 0

                if offset.ExtraBits = 0 then
                    if skipped = 1 then
                        let distance = recent1
                        recent1 <- recent0
                        recent0 <- distance

                    recent0
                else

                let which = 1 + skipped + bits.TakeFast 1

                let distance =
                    match which with
                    | 1 -> recent1
                    | 2 -> recent2
                    | _ -> recent0 - 1UL

                // No offset may be 0, and the C makes it one that is too far.
                let distance = if distance = 0UL then UInt64.MaxValue else distance

                if which <> 1 then
                    recent2 <- recent1

                recent1 <- recent0
                recent0 <- distance
                distance

            let matchLength =
                int<uint32> match'.Base
                + (if match'.ExtraBits > 0 then
                       bits.TakeFast match'.ExtraBits
                   else
                       0)

            // What the C reads between one refill and the next decides what it reads once the bits have run out.
            if literal.ExtraBits + match'.ExtraBits + offset.ExtraBits >= 31 then
                reload ()

            let literalLength =
                int64<uint32> literal.Base
                + (if literal.ExtraBits > 0 then
                       int64<int> (bits.TakeFast literal.ExtraBits)
                   else
                       0L)

            if index < count - 1 then
                literalState <- literal.Next + bits.Take literal.Bits
                matchState <- match'.Next + bits.Take match'.Bits
                offsetState <- offset.Next + bits.Take offset.Bits
                reload ()

            answer.[index] <- struct (literalLength, matchLength, distance)

        let after =
            if bits.IsAtEnd then
                Some (struct (uint32<uint64> recent0, uint32<uint64> recent1, uint32<uint64> recent2))
            else
                None

        answer, after

    /// `ZSTD_getOffsetInfo`, and what is done with it: whether the C reads eight sequences ahead of the one it is
    /// carrying out, which it does if many of the offsets may be long. It then notices some errors in another order.
    let private readsAhead (offsets : SequenceTable) (count : int) (reach : uint64) : bool =
        let share () : int =
            (offsets.States |> Seq.filter (fun state -> state.ExtraBits > 22) |> Seq.length)
            <<< (SequenceField.offsets.MaxLog - offsets.Log)

        reach > (1UL <<< 24) && count > 8 && share () >= 7

    let private failure (error : ZstandardError) : Result<'a, ZstandardFailure> = Error (ZstandardFailure.Error error)

    /// `ZSTD_decompressBlock_internal`: adds what a compressed block outputs to the window, where there is `room` for
    /// it, and answers what it leaves for the next. If it fails, the window is as it was.
    let decompress
        (entropy : ZstandardEntropy)
        (window : ZstandardWindow)
        (source : byte[])
        (maxSize : int)
        (isStreaming : bool)
        (isNull : bool)
        (room : uint64)
        : Result<ZstandardEntropy, ZstandardFailure>
        =
        if source.Length > maxSize then
            failure ZstandardError.SourceSizeWrong
        else

        match literals entropy.Literals source maxSize isStreaming isNull room with
        | Error error -> failure error
        | Ok literals ->

        match sequencesHeader entropy source literals.Size with
        | Error error -> failure error
        | Ok (struct (count, position, tables)) ->

        if count > 0 && (isNull || room = 0UL) then
            failure ZstandardError.DestinationTooSmall
        else

        let isCold = window.IsCold
        window.Warm ()

        let blockStart = window.Length

        let limit =
            match literals.Place with
            | LiteralsPlace.AfterOutput -> int64<int> (maxSize + Overlength)
            | LiteralsPlace.OwnBuffer
            | LiteralsPlace.SplitAt _ -> int64<uint64> (min room (uint64<int64> Int64.MaxValue))

        let written () : int64 = window.Length - blockStart
        let used = ref 0
        // How many of the literals are before the split.
        let beforeSplit =
            match literals.Place with
            | LiteralsPlace.SplitAt _ -> literals.Bytes.Length - OwnBufferSize
            | LiteralsPlace.AfterOutput
            | LiteralsPlace.OwnBuffer -> 0

        /// Whether the output has caught up with the literals that are next, which are before the split.
        let catchesUp (literalLength : int64) (matchLength : int) : bool =
            match literals.Place with
            | LiteralsPlace.SplitAt first when int64<int> used.Value + literalLength <= int64<int> beforeSplit ->
                let next = first + int64<int> used.Value
                let last = next + literalLength

                written () + literalLength + int64<int> matchLength > last - int64<int> Overlength
                && written () > next
                && written () < last
            | _ -> false

        /// `ZSTD_execSequence`.
        let carryOut (struct (literalLength, matchLength, distance)) : ZstandardFailure option =
            if literalLength + int64<int> matchLength > limit - written () then
                Some (ZstandardFailure.Error ZstandardError.DestinationTooSmall)
            elif literalLength > int64<int> (literals.Bytes.Length - used.Value) then
                Some (ZstandardFailure.Error ZstandardError.CorruptionDetected)
            elif catchesUp literalLength matchLength then
                Some (ZstandardFailure.Error ZstandardError.DestinationTooSmall)
            else

            window.Add (ReadOnlySpan<byte> (literals.Bytes, used.Value, int<int64> literalLength))
            used.Value <- used.Value + int<int64> literalLength

            if distance > uint64<int64> window.Reach then
                Some (ZstandardFailure.Error ZstandardError.CorruptionDetected)
            else
                window.Match (int64<uint64> distance) matchLength blockStart (int64<int> (maxSize + Overlength))
                |> Option.map ZstandardFailure.Undecidable

        let outcome =
            if count = 0 then
                Ok tables
            else

            match ZstandardBits.TryCreate (source, position, source.Length - position) with
            | None -> failure ZstandardError.CorruptionDetected
            | Some bits ->

            let reach = uint64<int64> window.Reach + min room (uint64<int> maxSize)

            let sequences, recent = sequences tables count bits

            // How many are carried out before the C looks at whether the bits ended where they should.
            let first =
                match isCold with
                | DictionaryCold.Yes -> max 0 (count - 8)
                | DictionaryCold.No
                | DictionaryCold.Unknown ->
                    if readsAhead tables.Offsets count reach then
                        count - 8
                    else
                        count

            let begun = ref 0

            let stopped =
                sequences
                |> Seq.take first
                |> Seq.tryPick (fun sequence ->
                    begun.Value <- begun.Value + 1
                    carryOut sequence
                )

            match stopped with
            | Some (ZstandardFailure.Error error) when
                isCold = DictionaryCold.Unknown
                && recent.IsNone
                && begun.Value > count - 8
                && error <> ZstandardError.CorruptionDetected
                ->
                ZstandardUndecidable.ErrorAfterDictionary error
                |> ZstandardFailure.Undecidable
                |> Error
            | Some failure -> Error failure
            | None ->

            match recent with
            | None -> failure ZstandardError.CorruptionDetected
            | Some recent ->

            match sequences |> Seq.skip first |> Seq.tryPick carryOut with
            | Some failure -> Error failure
            | None ->
                Ok
                    { tables with
                        Recent = recent
                        HasSequences = true
                    }

        let outcome =
            match outcome with
            | Error failure -> Error failure
            | Ok entropy ->
                let left = literals.Bytes.Length - used.Value

                if int64<int> left > limit - written () then
                    failure ZstandardError.DestinationTooSmall
                else
                    window.Add (ReadOnlySpan<byte> (literals.Bytes, used.Value, left))

                    { entropy with
                        Literals = literals.Table
                    }
                    |> Ok

        match outcome with
        | Error failure ->
            window.Truncate blockStart
            Error failure
        | Ok entropy ->

        match literals.Place with
        | LiteralsPlace.SplitAt _ when not isStreaming && written () > int64<int> maxSize ->
            ZstandardUndecidable.BlockTooLong (written (), maxSize)
            |> ZstandardFailure.Undecidable
            |> Error
        | _ -> Ok entropy

/// What a frame's header says.
type private ZstandardFrame =
    {
        IsSkippable : bool
        HeaderSize : int
        /// `ZstandardFrame.UnknownSize` if the header does not say.
        ContentSize : uint64
        WindowSize : uint64
        MaxBlockSize : int
        DictionaryId : uint32
        HasChecksum : bool
    }

[<RequireQualifiedAccess>]
type private FrameHeaderAnswer =
    | Complete of ZstandardFrame
    /// The header is of at least this many bytes.
    | Needs of int
    | Invalid of ZstandardError

[<RequireQualifiedAccess>]
module private ZstandardFrame =
    [<Literal>]
    let UnknownSize = UInt64.MaxValue

    /// `ZSTD_CONTENTSIZE_ERROR`.
    [<Literal>]
    let InvalidSize = 18446744073709551614UL

    [<Literal>]
    let MaxHeaderSize = 18

    [<Literal>]
    let private Magic = 0xFD2FB528u

    [<Literal>]
    let private SkippableMagic = 0x184D2A50u

    [<Literal>]
    let SkippableHeaderSize = 8

    /// As many bytes as it takes to know how long the header is.
    [<Literal>]
    let PrefixSize = 5

    let word (bytes : ImmutableArray<byte>) (position : int) : uint32 =
        BinaryPrimitives.ReadUInt32LittleEndian (bytes.AsSpan().Slice (position, 4))

    let private isSkippableMagic (magic : uint32) : bool = magic &&& 0xFFFFFFF0u = SkippableMagic

    /// Whether what may be a frame begins as one that is to be skipped does.
    let isSkippable (bytes : ImmutableArray<byte>) : bool =
        bytes.Length >= 4 && isSkippableMagic (word bytes 0)

    /// `ZSTD_frameHeaderSize_internal`, of the byte after the magic number.
    let headerSize (descriptor : byte) : int =
        let descriptor = int<byte> descriptor
        let isSingleSegment = (descriptor >>> 5) &&& 1 = 1
        let sizeCode = descriptor >>> 6

        PrefixSize
        + (if isSingleSegment then 0 else 1)
        + [| 0 ; 1 ; 2 ; 4 |].[descriptor &&& 3]
        + [| 0 ; 2 ; 4 ; 8 |].[sizeCode]
        + (if isSingleSegment && sizeCode = 0 then 1 else 0)

    /// `ZSTD_getFrameHeader`, of a frame of which only the first bytes need be given.
    let read (bytes : ImmutableArray<byte>) : FrameHeaderAnswer =
        if bytes.Length < PrefixSize then
            /// The magic number, if the bytes that are missing are what they should be.
            let completed (magic : uint32) : uint32 =
                let known = min 4 bytes.Length
                let all = Array.zeroCreate<byte> 4
                BinaryPrimitives.WriteUInt32LittleEndian (Span<byte> all, magic)
                bytes.CopyTo (0, all, 0, known)
                BinaryPrimitives.ReadUInt32LittleEndian (ReadOnlySpan<byte> all)

            if completed Magic = Magic || isSkippableMagic (completed SkippableMagic) then
                FrameHeaderAnswer.Needs PrefixSize
            else
                FrameHeaderAnswer.Invalid ZstandardError.PrefixUnknown
        elif isSkippable bytes then
            if bytes.Length < SkippableHeaderSize then
                FrameHeaderAnswer.Needs SkippableHeaderSize
            else
                FrameHeaderAnswer.Complete
                    {
                        IsSkippable = true
                        HeaderSize = SkippableHeaderSize
                        ContentSize = uint64<uint32> (word bytes 4)
                        WindowSize = 0UL
                        MaxBlockSize = 0
                        DictionaryId = word bytes 0 - SkippableMagic
                        HasChecksum = false
                    }
        elif word bytes 0 <> Magic then
            FrameHeaderAnswer.Invalid ZstandardError.PrefixUnknown
        else

        let size = headerSize bytes.[4]

        if bytes.Length < size then
            FrameHeaderAnswer.Needs size
        else

        let descriptor = int<byte> bytes.[4]
        let isSingleSegment = (descriptor >>> 5) &&& 1 = 1

        /// A little-endian number.
        let number (position : int) (length : int) : uint64 =
            Seq.init length (fun i -> uint64<byte> bytes.[position + i] <<< (8 * i))
            |> Seq.sum

        let window =
            if isSingleSegment then
                0UL
            else
                let b = int<byte> bytes.[PrefixSize]
                let size = 1UL <<< ((b >>> 3) + 10)
                size + (size >>> 3) * uint64<int> (b &&& 7)

        if descriptor &&& 8 <> 0 then
            FrameHeaderAnswer.Invalid ZstandardError.FrameParameterUnsupported
        elif window >= (1UL <<< 32) then
            FrameHeaderAnswer.Invalid ZstandardError.WindowTooLarge
        else

        let position = PrefixSize + (if isSingleSegment then 0 else 1)
        let dictionarySize = [| 0 ; 1 ; 2 ; 4 |].[descriptor &&& 3]
        let dictionary = number position dictionarySize
        let position = position + dictionarySize

        let content =
            match descriptor >>> 6 with
            | 0 -> if isSingleSegment then number position 1 else UnknownSize
            | 1 -> number position 2 + 256UL
            | 2 -> number position 4
            | _ -> number position 8

        let window = if isSingleSegment then content else window

        FrameHeaderAnswer.Complete
            {
                IsSkippable = false
                HeaderSize = size
                ContentSize = content
                WindowSize = window
                MaxBlockSize = int<uint64> (min window (uint64<int> ZstandardBlock.MaxSize))
                DictionaryId = uint32<uint64> dictionary
                HasChecksum = (descriptor >>> 2) &&& 1 = 1
            }

    /// Whether the frame needs another dictionary than `dictionary`.
    let wantsAnother (dictionary : ZstandardDictionary option) (frame : ZstandardFrame) : bool =
        let id =
            match dictionary with
            | None -> 0u
            | Some dictionary -> dictionary.Id

        frame.DictionaryId <> 0u && frame.DictionaryId <> id

    /// As much as could be a header, of the `left` bytes of the input from `position`.
    let peek (input : ByteSource) (position : int64) (left : uint64) : ImmutableArray<byte> =
        if left = 0UL then
            ImmutableArray.Empty
        else
            // No more than the header needs, so that nothing is read which the C does not read.
            let prefix = input.Read position (int<uint64> (min left (uint64<int> PrefixSize)))

            match read prefix with
            | FrameHeaderAnswer.Needs size when uint64<int> size <= left && size > prefix.Length ->
                input.Read position size
            | FrameHeaderAnswer.Needs _
            | FrameHeaderAnswer.Complete _
            | FrameHeaderAnswer.Invalid _ -> prefix

    /// `readSkippableFrameSize`.
    let skippableSize (input : ByteSource) (position : int64) (left : uint64) : Result<uint64, ZstandardError> =
        if left < uint64<int> SkippableHeaderSize then
            Error ZstandardError.SourceSizeWrong
        else

        let content = word (input.Read (position + 4L) 4) 0
        let size = uint64<uint32> content + uint64<int> SkippableHeaderSize

        if size > uint64<uint32> UInt32.MaxValue then
            Error ZstandardError.FrameParameterUnsupported
        elif size > left then
            Error ZstandardError.SourceSizeWrong
        else
            Ok size

    /// `ZSTD_findFrameSizeInfo`: how much of the `left` bytes from `position` one frame takes, and the most it could
    /// output.
    let measure
        (input : ByteSource)
        (position : int64)
        (left : uint64)
        : Result<struct (uint64 * uint64), ZstandardError>
        =
        let header = peek input position left

        if left >= uint64<int> SkippableHeaderSize && isSkippable header then
            skippableSize input position left |> Result.map (fun size -> struct (size, 0UL))
        else

        match read header with
        | FrameHeaderAnswer.Invalid error -> Error error
        | FrameHeaderAnswer.Needs _ -> Error ZstandardError.SourceSizeWrong
        | FrameHeaderAnswer.Complete frame ->

        let rec blocks (taken : uint64) (count : uint64) : Result<struct (uint64 * uint64), ZstandardError> =
            if left - taken < uint64<int> ZstandardBlock.HeaderSize then
                Error ZstandardError.SourceSizeWrong
            else

            match
                input.Read (position + int64<uint64> taken) ZstandardBlock.HeaderSize
                |> ZstandardBlock.header
            with
            | Error error -> Error error
            | Ok (struct (isLast, _, size, _)) ->

            let taken = taken + uint64<int> ZstandardBlock.HeaderSize

            if uint64<int> size > left - taken then
                Error ZstandardError.SourceSizeWrong
            elif isLast then
                Ok (struct (taken + uint64<int> size, count + 1UL))
            else
                blocks (taken + uint64<int> size) (count + 1UL)

        match blocks (uint64<int> frame.HeaderSize) 0UL with
        | Error error -> Error error
        | Ok (struct (taken, count)) ->

        if frame.HasChecksum && left - taken < 4UL then
            Error ZstandardError.SourceSizeWrong
        else

        let bound =
            if frame.ContentSize = UnknownSize then
                count * uint64<int> frame.MaxBlockSize
            else
                frame.ContentSize

        Ok (struct ((if frame.HasChecksum then taken + 4UL else taken), bound))

/// Decompresses frames that are all there, as `ZSTD_decompress` does.
[<RequireQualifiedAccess>]
module private ZstandardOneShot =
    let private failure (error : ZstandardError) : Result<'a, ZstandardFailure> = Error (ZstandardFailure.Error error)

    /// `ZSTD_decompressFrame`: how much of the `left` bytes of input from `position` one frame took. Its output is
    /// added to `output`, even if it fails, as far as the last whole block. `window` is new, and that of `dictionary`.
    let private frame
        (dictionary : ZstandardDictionary option)
        (window : ZstandardWindow)
        (input : ByteSource)
        (position : int64)
        (left : uint64)
        (output : ResizeArray<byte>)
        (isNull : bool)
        (room : uint64)
        : Result<uint64, ZstandardFailure>
        =
        let blockHeader = uint64<int> ZstandardBlock.HeaderSize

        if left < 6UL + blockHeader then
            failure ZstandardError.SourceSizeWrong
        else

        let headerSize =
            ZstandardFrame.headerSize (input.Read position ZstandardFrame.PrefixSize).[4]

        if left < uint64<int> headerSize + blockHeader then
            failure ZstandardError.SourceSizeWrong
        else

        match ZstandardFrame.read (input.Read position headerSize) with
        | FrameHeaderAnswer.Invalid error -> failure error
        | FrameHeaderAnswer.Needs _ -> failure ZstandardError.SourceSizeWrong
        | FrameHeaderAnswer.Complete frame ->

        if ZstandardFrame.wantsAnother dictionary frame then
            failure ZstandardError.DictionaryWrong
        else

        window.Continue 0L room

        let rec blocks (taken : uint64) (entropy : ZstandardEntropy) : Result<uint64, ZstandardFailure> =
            if left - taken < blockHeader then
                failure ZstandardError.SourceSizeWrong
            else

            match
                input.Read (position + int64<uint64> taken) ZstandardBlock.HeaderSize
                |> ZstandardBlock.header
            with
            | Error error -> failure error
            | Ok (struct (isLast, kind, size, regenerated)) ->

            let taken = taken + blockHeader

            if uint64<int> size > left - taken then
                failure ZstandardError.SourceSizeWrong
            else

            let room = room - uint64<int64> window.Length

            /// For a block that outputs `regenerated` bytes, whatever they are.
            let fits () : ZstandardError option =
                if uint64<int> regenerated > room then
                    Some ZstandardError.DestinationTooSmall
                elif isNull && regenerated > 0 then
                    Some ZstandardError.DestinationNull
                else
                    None

            let bytes () : ImmutableArray<byte> =
                if size = 0 then
                    ImmutableArray.Empty
                else
                    input.Read (position + int64<uint64> taken) size

            let outcome =
                match kind with
                | BlockKind.Raw ->
                    match fits () with
                    | Some error -> failure error
                    | None ->
                        window.Add (bytes().AsSpan ())
                        Ok entropy
                | BlockKind.Repeated ->
                    match fits () with
                    | Some error -> failure error
                    | None ->
                        window.AddRepeated (bytes ()).[0] regenerated
                        Ok entropy
                | BlockKind.Compressed ->
                    if size > frame.MaxBlockSize then
                        failure ZstandardError.SourceSizeWrong
                    else
                        ZstandardBlock.decompress
                            entropy
                            window
                            (Seq.toArray (bytes ()))
                            frame.MaxBlockSize
                            false
                            isNull
                            room

            match outcome with
            | Error failure -> Error failure
            | Ok entropy ->

            let taken = taken + uint64<int> size
            if isLast then Ok taken else blocks taken entropy

        let outcome =
            blocks (uint64<int> headerSize) (ZstandardDictionary.entropyOf dictionary)

        match outcome with
        // The output is of no use then, and there may be a great deal.
        | Error (ZstandardFailure.Undecidable _) -> outcome
        | Error (ZstandardFailure.Error _)
        | Ok _ ->

        let decoded = window.Slice 0L (Checked.int window.Length)
        output.AddRange decoded

        match outcome with
        | Error failure -> Error failure
        | Ok taken ->

        if
            frame.ContentSize <> ZstandardFrame.UnknownSize
            && uint64<int> decoded.Length <> frame.ContentSize
        then
            failure ZstandardError.CorruptionDetected
        elif not frame.HasChecksum then
            Ok taken
        elif left - taken < 4UL then
            failure ZstandardError.ChecksumWrong
        else

        let expected = ZstandardFrame.word (input.Read (position + int64<uint64> taken) 4) 0

        let actual =
            XxHash64.start
            |> XxHash64.update (ReadOnlySpan<byte> decoded)
            |> XxHash64.digest

        if uint32<uint64> actual = expected then
            Ok (taken + 4UL)
        else
            failure ZstandardError.ChecksumWrong

    /// `ZSTD_decompressMultiFrame`, of the `size` bytes of input from `position`, each frame of which may refer to
    /// `dictionary`. The output is what there was before any error. `last` is the history of the decoder's last frame,
    /// and is answered as it then is.
    let run
        (dictionary : ZstandardDictionary option)
        (content : ByteSource)
        (last : ZstandardHistory)
        (input : ByteSource)
        (position : int64)
        (size : uint64)
        (isNull : bool)
        (room : uint64)
        : Result<ImmutableArray<byte> * ZstandardError option * ZstandardHistory, ZstandardUndecidable>
        =
        let output = ResizeArray<byte> ()

        let rec go
            (last : ZstandardHistory)
            (taken : uint64)
            (hasFrame : bool)
            : Result<ZstandardError option * ZstandardHistory, ZstandardUndecidable>
            =
            let left = size - taken
            let position = position + int64<uint64> taken

            if left < uint64<int> ZstandardFrame.PrefixSize then
                if left > 0UL then
                    Ok (Some ZstandardError.SourceSizeWrong, last)
                else
                    Ok (None, last)
            elif ZstandardFrame.isSkippable (input.Read position 4) then
                match ZstandardFrame.skippableSize input position left with
                | Error error -> Ok (Some error, last)
                | Ok skipped -> go last (taken + skipped) hasFrame
            else

            let window = ZstandardWindow (ZstandardHistory.start dictionary last, content)

            let outcome =
                frame
                    dictionary
                    window
                    input
                    position
                    left
                    output
                    (isNull && output.Count = 0)
                    (room - uint64<int> output.Count)

            let last = window.HistoryWithoutOutput

            match outcome with
            // More likely to be something else that follows the frames than another that is corrupted.
            | Error (ZstandardFailure.Error ZstandardError.PrefixUnknown) when hasFrame ->
                Ok (Some ZstandardError.SourceSizeWrong, last)
            | Error (ZstandardFailure.Error error) -> Ok (Some error, last)
            | Error (ZstandardFailure.Undecidable undecidable) -> Error undecidable
            | Ok frame -> go last (taken + frame) true

        go last 0UL false
        |> Result.map (fun (error, last) -> ImmutableArray.CreateRange output, error, last)

/// `ZSTD_dStreamStage`: what a call of the streaming decoder begins by doing.
[<RequireQualifiedAccess>]
type private StreamStage =
    /// Begin a frame.
    | Start
    | LoadHeader
    /// Take what the frame needs next from the input, if it is all there.
    | Read
    /// Collect what the frame needs next.
    | Load
    | Flush

/// `ZSTD_dStage`: what a frame needs next.
[<RequireQualifiedAccess>]
type private FrameStage =
    | BlockHeader
    | Block of BlockKind * isLast : bool
    | Checksum
    | Skipped
    /// Nothing.
    | Ended

/// `dictUses`, and the dictionary: what the next frame may refer to.
[<RequireQualifiedAccess>]
type private DictionaryUse =
    | Never
    | Once of ZstandardDictionary
    | Always of ZstandardDictionary

/// A decoder between two calls: what of a `ZSTD_DCtx` decides what the next one does.
type ZstandardDecoderState =
    private
        {
            MaxWindowSize : uint64
            Dictionary : DictionaryUse
            StreamStage : StreamStage
            /// As much of the frame's header as there has been.
            Header : ImmutableArray<byte>
            Frame : ZstandardFrame option
            FrameStage : FrameStage
            /// How many bytes that needs.
            Expected : uint64
            /// How much a block of one byte repeated outputs.
            Repeats : int
            /// How much of `Expected` has been collected, and the bytes, unless they are of a frame to be skipped.
            Collected : uint64
            InputBuffer : ImmutableArray<byte>
            Decoded : uint64
            Checksum : XxHash64State
            Entropy : ZstandardEntropy
            History : ZstandardHistory
            /// The sizes of the C's two buffers, which it keeps from one frame to the next. How much it can decode
            /// before it must begin again at the start of the output buffer depends on them.
            InputBufferSize : uint64
            OutputBufferSize : uint64
            /// How many frames in a row have needed much less.
            OversizedFrames : int
            /// Which part of the output buffer is still to be output.
            FlushStart : int64
            FlushEnd : int64
            /// Whether the last byte of the frame has not been counted as consumed, because output remains.
            HoldsLastByte : bool
            /// How many calls in a row have done nothing.
            IdleCalls : int
        }

/// What a call has for its output.
[<RequireQualifiedAccess>]
type ZstandardOutput =
    /// Room for this many bytes.
    | Room of uint64
    /// A null pointer, which the caller says has room for this many bytes. Zstandard notices that it is null only in some of
    /// what it does.
    | Null of claimed : uint64

    member internal this.Size : uint64 =
        match this with
        | ZstandardOutput.Room size
        | ZstandardOutput.Null size -> size

/// What decompressing whole frames came to.
type ZstandardDecompressed =
    {
        /// What the frames output, up to any error.
        Output : ImmutableArray<byte>
        Error : ZstandardError option
    }

/// What one call of the streaming decoder did.
type ZstandardOutcome =
    {
        State : ZstandardDecoderState
        /// How much the input's position moves by. It is -1 when the last byte is held back and nothing else was
        /// consumed.
        Consumed : int64
        /// How much the output's position moves by.
        Produced : int64
        /// What was written from the output's position on. If the call failed, this may be more than `Produced`.
        Written : ImmutableArray<byte>
        /// How many bytes it would be best to offer next, or 0 at the end of a frame.
        Answer : Result<uint64, ZstandardError>
    }

/// Which of a decoder's settings `ZSTD_DCtx_reset` puts back.
[<RequireQualifiedAccess>]
type ZstandardReset =
    | Session
    | Parameters
    | SessionAndParameters

/// One call of `ZSTD_decompressStream`.
[<Sealed>]
type private ZstandardRun
    (state : ZstandardDecoderState, content : ByteSource, input : ByteSource, isNull : bool, availableOut : uint64)
    =
    let mutable dictionary = state.Dictionary
    let mutable streamStage = state.StreamStage
    let mutable header = state.Header
    let mutable frame = state.Frame
    let mutable frameStage = state.FrameStage
    let mutable expected = state.Expected
    let mutable repeats = state.Repeats
    let mutable collected = state.Collected
    let mutable inputBuffer = state.InputBuffer
    let mutable decoded = state.Decoded
    let mutable checksum = state.Checksum
    let mutable entropy = state.Entropy
    let mutable window = ZstandardWindow (state.History, content)
    let mutable inputBufferSize = state.InputBufferSize
    let mutable outputBufferSize = state.OutputBufferSize
    let mutable oversizedFrames = state.OversizedFrames
    let mutable flushStart = state.FlushStart
    let mutable flushEnd = state.FlushEnd
    let mutable holdsLastByte = state.HoldsLastByte
    let mutable idleCalls = state.IdleCalls
    let mutable consumed = 0UL
    // Whether the input's position moves even though the call fails.
    let mutable movesOnFailure = false
    let written = ResizeArray<byte> ()

    let left () : uint64 = input.Length - consumed

    let room () : uint64 =
        availableOut - uint64<int> written.Count

    /// The next bytes of the input.
    let take (count : uint64) : ImmutableArray<byte> =
        let bytes =
            if count = 0UL then
                ImmutableArray.Empty
            else
                input.Read (int64<uint64> consumed) (Checked.int count)

        consumed <- consumed + count
        bytes

    let failure (error : ZstandardError) : Result<'a, ZstandardFailure> = Error (ZstandardFailure.Error error)

    let currentFrame () : ZstandardFrame =
        match frame with
        | Some frame -> frame
        | None -> failwith "BUG: a Zstandard decoder has got past a frame's header without reading it"

    let endFrame () : unit =
        if (currentFrame ()).HasChecksum then
            frameStage <- FrameStage.Checksum
            expected <- 4UL
        else
            frameStage <- FrameStage.Ended
            expected <- 0UL

    let nextBlock () : unit =
        frameStage <- FrameStage.BlockHeader
        expected <- uint64<int> ZstandardBlock.HeaderSize

    /// `ZSTD_decompressContinue`: gives the frame the bytes it needs next. How much that output.
    let advance (bytes : ImmutableArray<byte>) (room : uint64) : Result<int, ZstandardFailure> =
        window.Continue flushStart room

        match frameStage with
        | FrameStage.BlockHeader ->
            match ZstandardBlock.header bytes with
            | Error error -> failure error
            | Ok (struct (isLast, kind, size, regenerated)) ->

            if size > (currentFrame ()).MaxBlockSize then
                failure ZstandardError.CorruptionDetected
            else

            repeats <- regenerated
            expected <- uint64<int> size

            if size > 0 then
                frameStage <- FrameStage.Block (kind, isLast)
            elif isLast then
                endFrame ()
            else
                nextBlock ()

            Ok 0
        | FrameStage.Block (kind, isLast) ->
            let maxSize = (currentFrame ()).MaxBlockSize
            let before = window.Length

            let outcome =
                match kind with
                | BlockKind.Raw ->
                    window.Add (bytes.AsSpan ())
                    expected <- expected - uint64<int> bytes.Length
                    Ok ()
                | BlockKind.Repeated ->
                    expected <- 0UL

                    if uint64<int> repeats > room then
                        failure ZstandardError.DestinationTooSmall
                    else
                        window.AddRepeated bytes.[0] repeats
                        Ok ()
                | BlockKind.Compressed ->
                    expected <- 0UL

                    match ZstandardBlock.decompress entropy window (Seq.toArray bytes) maxSize true false room with
                    | Error failure -> Error failure
                    | Ok after ->
                        entropy <- after
                        Ok ()

            match outcome with
            | Error failure -> Error failure
            | Ok () ->

            let size = int<int64> (window.Length - before)

            if size > maxSize then
                window.Truncate before
                failure ZstandardError.CorruptionDetected
            else

            decoded <- decoded + uint64<int> size

            if (currentFrame ()).HasChecksum then
                checksum <- XxHash64.update (ReadOnlySpan<byte> (window.Slice before size)) checksum

            if expected > 0UL then
                Ok size
            elif not isLast then
                nextBlock ()
                Ok size
            else

            let content = (currentFrame ()).ContentSize

            if content <> ZstandardFrame.UnknownSize && decoded <> content then
                failure ZstandardError.CorruptionDetected
            else
                endFrame ()
                Ok size
        | FrameStage.Checksum ->
            if ZstandardFrame.word bytes 0 <> uint32<uint64> (XxHash64.digest checksum) then
                failure ZstandardError.ChecksumWrong
            else
                frameStage <- FrameStage.Ended
                expected <- 0UL
                Ok 0
        | FrameStage.Skipped ->
            frameStage <- FrameStage.Ended
            expected <- 0UL
            Ok 0
        | FrameStage.Ended -> failwith "BUG: a Zstandard frame that has ended was given more input"

    /// How much of the C's output buffer is after what has been decoded.
    let roomInBuffer () : uint64 =
        outputBufferSize - uint64<int64> flushStart

    /// `ZSTD_decompressContinueStream`.
    let advanceStream (bytes : ImmutableArray<byte>) : ZstandardFailure option =
        let isSkipped = frameStage = FrameStage.Skipped

        let room = if isSkipped then 0UL else roomInBuffer ()

        match advance bytes room with
        | Error failure -> Some failure
        | Ok size ->
            if size = 0 && not isSkipped then
                streamStage <- StreamStage.Read
            else
                flushEnd <- flushStart + int64<int> size
                streamStage <- StreamStage.Flush

            None

    let isRaw () : bool =
        match frameStage with
        | FrameStage.Block (BlockKind.Raw, _) -> true
        | _ -> false

    /// `ZSTD_nextSrcSizeToDecompressWithInputSize`: how much of the input the frame can use at once.
    let wanted () : uint64 =
        if isRaw () then
            max 1UL (min (left ()) expected)
        else
            expected

    /// Makes the buffers as large as the frame needs, or smaller if they have long been much larger.
    let sizeBuffers (frame : ZstandardFrame) : unit =
        let neededInput = uint64<int> (max frame.MaxBlockSize 4)

        let neededOutput =
            frame.WindowSize
            + uint64<int> (2 * frame.MaxBlockSize + 2 * ZstandardBlock.Overlength)
            |> min frame.ContentSize

        oversizedFrames <-
            if inputBufferSize + outputBufferSize >= (neededInput + neededOutput) * 3UL then
                oversizedFrames + 1
            else
                0

        if
            inputBufferSize < neededInput
            || outputBufferSize < neededOutput
            || oversizedFrames >= 128
        then
            inputBufferSize <- neededInput
            outputBufferSize <- neededOutput

    /// `ZSTD_getDDict`: the dictionary of a frame that is about to begin.
    let takeDictionary () : ZstandardDictionary option =
        match dictionary with
        | DictionaryUse.Never -> None
        | DictionaryUse.Once taken ->
            dictionary <- DictionaryUse.Never
            Some taken
        | DictionaryUse.Always taken -> Some taken

    /// Begins a frame whose header is known, unless it can be decoded at once. An answer ends the call.
    let beginFrame (read : ZstandardFrame) : Result<uint64, ZstandardFailure> option =
        let atOnce =
            if
                read.ContentSize = ZstandardFrame.UnknownSize
                || read.IsSkippable
                || availableOut < read.ContentSize
            then
                None
            else
                // This looks for a frame at the start of this call's input, though the header may have come in an
                // earlier call.
                match ZstandardFrame.measure input 0L input.Length with
                | Ok (struct (size, _)) -> Some size
                | Error _ -> None

        // A frame that is skipped takes it too.
        let dictionary = takeDictionary ()

        match atOnce with
        | Some size ->
            match ZstandardOneShot.run dictionary content window.History input 0L size isNull availableOut with
            | Error undecidable -> Some (Error (ZstandardFailure.Undecidable undecidable))
            | Ok (output, error, last) ->

            window <- ZstandardWindow (last, content)
            written.AddRange output

            match error with
            | Some error -> Some (failure error)
            | None ->
                consumed <- size
                expected <- 0UL
                frameStage <- FrameStage.Ended
                streamStage <- StreamStage.Start
                Some (Ok 0UL)
        | None ->

        decoded <- 0UL
        entropy <- ZstandardDictionary.entropyOf dictionary
        checksum <- XxHash64.start
        window <- ZstandardWindow (ZstandardHistory.start dictionary window.History, content)

        if read.IsSkippable then
            frameStage <- FrameStage.Skipped
            expected <- read.ContentSize
        else
            nextBlock ()

        // A window of less than 1 KiB is as good as one.
        let read =
            { read with
                WindowSize = max read.WindowSize 1024UL
            }

        if not read.IsSkippable && ZstandardFrame.wantsAnother dictionary read then
            Some (failure ZstandardError.DictionaryWrong)
        elif read.WindowSize > state.MaxWindowSize then
            Some (failure ZstandardError.WindowTooLarge)
        else
            frame <- Some read
            sizeBuffers read
            streamStage <- StreamStage.Read
            None

    let loadHeader () : Result<uint64, ZstandardFailure> option =
        match ZstandardFrame.read header with
        | FrameHeaderAnswer.Invalid error -> Some (failure error)
        | FrameHeaderAnswer.Complete read -> beginFrame read
        | FrameHeaderAnswer.Needs size ->

        let missing = uint64<int> (size - header.Length)

        if missing <= left () then
            header <- header.AddRange (take missing)
            None
        else

        header <- header.AddRange (take (left ()))

        match ZstandardFrame.read header with
        | FrameHeaderAnswer.Invalid error ->
            movesOnFailure <- true
            Some (failure error)
        | FrameHeaderAnswer.Needs _
        | FrameHeaderAnswer.Complete _ ->
            uint64<int> (max 6 size - header.Length + ZstandardBlock.HeaderSize)
            |> Ok
            |> Some

    /// Runs the stages until one can go no further. An answer ends the call there.
    let rec go () : Result<uint64, ZstandardFailure> option =
        match streamStage with
        | StreamStage.Start ->
            streamStage <- StreamStage.LoadHeader
            header <- ImmutableArray.Empty
            collected <- 0UL
            inputBuffer <- ImmutableArray.Empty
            flushStart <- 0L
            flushEnd <- 0L
            holdsLastByte <- false
            go ()
        | StreamStage.LoadHeader ->
            match loadHeader () with
            | Some answer -> Some answer
            | None -> go ()
        | StreamStage.Read ->
            let wanted = wanted ()

            if wanted = 0UL then
                streamStage <- StreamStage.Start
                None
            elif left () >= wanted && isRaw () && wanted > roomInBuffer () then
                // Zstandard looks at none of the input, of which there may be a great deal: what is expected goes below
                // zero if a frame that had the wrong amount of content is gone on with.
                window.Continue flushStart (roomInBuffer ())
                Some (failure ZstandardError.DestinationTooSmall)
            elif left () >= wanted then
                let bytes =
                    if frameStage = FrameStage.Skipped then
                        consumed <- consumed + wanted
                        ImmutableArray.Empty
                    else
                        take wanted

                match advanceStream bytes with
                | Some failure -> Some (Error failure)
                | None -> go ()
            elif left () = 0UL then
                None
            else
                streamStage <- StreamStage.Load
                go ()
        | StreamStage.Load ->
            let missing = expected - collected
            let taken = min missing (left ())

            if frameStage = FrameStage.Skipped then
                consumed <- consumed + taken
            else
                inputBuffer <- inputBuffer.AddRange (take taken)

            collected <- collected + taken

            if taken < missing then
                None
            else

            // Nothing, if it is a compressed block that failed and is tried again.
            let bytes = inputBuffer
            inputBuffer <- ImmutableArray.Empty
            collected <- 0UL

            match advanceStream bytes with
            | Some failure -> Some (Error failure)
            | None -> go ()
        | StreamStage.Flush ->
            let count = min (uint64<int64> (flushEnd - flushStart)) (room ())
            let size = int<uint64> count

            if size > 0 then
                written.AddRange (window.Slice (flushStart - window.Start) size)

            flushStart <- flushStart + int64<int> size

            if flushStart < flushEnd then
                None
            else

            streamStage <- StreamStage.Read
            let frame = currentFrame ()

            if
                outputBufferSize < frame.ContentSize
                && uint64<int64> flushStart + uint64<int> frame.MaxBlockSize > outputBufferSize
            then
                flushStart <- 0L
                flushEnd <- 0L

            go ()

    /// What the call answers if nothing ended it early, and how much further the input's position moves.
    let conclude () : struct (int64 * Result<uint64, ZstandardError>) =
        if consumed = 0UL && written.Count = 0 then
            idleCalls <- idleCalls + 1
        else
            idleCalls <- 0

        if idleCalls >= 16 && room () = 0UL then
            struct (0L, Error ZstandardError.NoProgressDestinationFull)
        elif idleCalls >= 16 && left () = 0UL then
            struct (0L, Error ZstandardError.NoProgressInputEmpty)
        elif expected > 0UL then
            let next =
                match frameStage with
                | FrameStage.Block (_, false) -> expected + uint64<int> ZstandardBlock.HeaderSize
                | _ -> expected

            struct (0L, Ok (next - collected))
        elif flushStart = flushEnd then
            if not holdsLastByte then
                struct (0L, Ok 0UL)
            elif left () = 0UL then
                streamStage <- StreamStage.Read
                struct (0L, Ok 1UL)
            else
                struct (1L, Ok 0UL)
        elif holdsLastByte then
            struct (0L, Ok 1UL)
        else
            holdsLastByte <- true
            struct (-1L, Ok 1UL)

    member _.Run () : Result<ZstandardOutcome, ZstandardUndecidable> =
        let outcome (consumed : int64) (produced : int64) (answer : Result<uint64, ZstandardError>) : ZstandardOutcome =
            {
                Consumed = consumed
                Produced = produced
                Written = ImmutableArray.CreateRange written
                Answer = answer
                State =
                    { state with
                        Dictionary = dictionary
                        StreamStage = streamStage
                        Header = header
                        Frame = frame
                        FrameStage = frameStage
                        Expected = expected
                        Repeats = repeats
                        Collected = collected
                        InputBuffer = inputBuffer
                        Decoded = decoded
                        Checksum = checksum
                        Entropy = entropy
                        History = window.History
                        InputBufferSize = inputBufferSize
                        OutputBufferSize = outputBufferSize
                        OversizedFrames = oversizedFrames
                        FlushStart = flushStart
                        FlushEnd = flushEnd
                        HoldsLastByte = holdsLastByte
                        IdleCalls = idleCalls
                    }
            }

        match go () with
        | Some (Error (ZstandardFailure.Undecidable undecidable)) -> Error undecidable
        | Some (Error (ZstandardFailure.Error error)) ->
            outcome (if movesOnFailure then int64<uint64> consumed else 0L) 0L (Error error)
            |> Ok
        // Having decoded a whole frame at once ends the stages as any other end does.
        | None
        | Some (Ok 0UL) ->
            let struct (adjustment, answer) = conclude ()

            outcome (int64<uint64> consumed + adjustment) (int64<int> written.Count) answer
            |> Ok
        // Wanting more of a header.
        | Some (Ok hint) -> outcome (int64<uint64> consumed) 0L (Ok hint) |> Ok

/// Zstandard's decoder, as a `ZstandardVersion` behaves: which input it consumes, which output it writes and what it answers
/// are that library's for every division of the input into calls.
[<RequireQualifiedAccess>]
module ZstandardDecoder =
    let private defaultMaxWindowSize = (1UL <<< 27) + 1UL

    /// What `ZSTD_createDCtx` creates.
    let start (version : ZstandardVersion) : ZstandardDecoderState =
        match version with
        | ZstandardVersion.Zstandard_1_5_7 ->

        {
            MaxWindowSize = defaultMaxWindowSize
            Dictionary = DictionaryUse.Never
            StreamStage = StreamStage.Start
            Header = ImmutableArray.Empty
            Frame = None
            FrameStage = FrameStage.Ended
            Expected = 0UL
            Repeats = 0
            Collected = 0UL
            InputBuffer = ImmutableArray.Empty
            Decoded = 0UL
            Checksum = XxHash64.start
            Entropy = ZstandardEntropy.start
            History = ZstandardHistory.empty
            InputBufferSize = 0UL
            OutputBufferSize = 0UL
            OversizedFrames = 0
            FlushStart = 0L
            FlushEnd = 0L
            HoldsLastByte = false
            IdleCalls = 0
        }

    /// Whether the decoder has begun a frame and not finished it, so that its settings may not change.
    let isWithinFrame (state : ZstandardDecoderState) : bool = state.StreamStage <> StreamStage.Start

    /// `ZSTD_DCtx_reset`.
    let reset (what : ZstandardReset) (state : ZstandardDecoderState) : Result<ZstandardDecoderState, ZstandardError> =
        let session (state : ZstandardDecoderState) : ZstandardDecoderState =
            { state with
                StreamStage = StreamStage.Start
                IdleCalls = 0
            }

        let parameters (state : ZstandardDecoderState) : ZstandardDecoderState =
            { state with
                MaxWindowSize = defaultMaxWindowSize
                Dictionary = DictionaryUse.Never
            }

        match what with
        | ZstandardReset.Session -> Ok (session state)
        | ZstandardReset.SessionAndParameters -> Ok (state |> session |> parameters)
        | ZstandardReset.Parameters ->
            if isWithinFrame state then
                Error ZstandardError.StageWrong
            else
                Ok (parameters state)

    /// Sets `ZSTD_d_windowLogMax`: refuse to stream a frame whose window is larger than `1 <<< log` bytes, or than the
    /// default if `log` is 0.
    let setMaxWindowLog (log : int) (state : ZstandardDecoderState) : Result<ZstandardDecoderState, ZstandardError> =
        let log = if log = 0 then 27 else log

        if isWithinFrame state then
            Error ZstandardError.StageWrong
        elif log < 10 || log > 31 then
            Error ZstandardError.ParameterOutOfBound
        else
            { state with
                MaxWindowSize = 1UL <<< log
            }
            |> Ok

    let private refer
        (use' : DictionaryUse)
        (state : ZstandardDecoderState)
        : Result<ZstandardDecoderState, ZstandardError>
        =
        if isWithinFrame state then
            Error ZstandardError.StageWrong
        else
            { state with
                Dictionary = use'
            }
            |> Ok

    /// `ZSTD_DCtx_refDDict`: has every frame from the next on refer to a dictionary, or to none, instead of to any that it
    /// would have.
    let setDictionary
        (dictionary : ZstandardDictionary option)
        (state : ZstandardDecoderState)
        : Result<ZstandardDecoderState, ZstandardError>
        =
        match dictionary with
        | None -> refer DictionaryUse.Never state
        | Some dictionary -> refer (DictionaryUse.Always dictionary) state

    /// `ZSTD_DCtx_refPrefix`: has the next frame refer to `size` bytes, or to none, instead of to any dictionary that it
    /// would have. The frames after it refer to nothing.
    let setPrefix (size : uint64) (state : ZstandardDecoderState) : Result<ZstandardDecoderState, ZstandardError> =
        if size = 0UL then
            refer DictionaryUse.Never state
        else
            refer (DictionaryUse.Once (ZstandardDictionary.ofContent size)) state

    /// `ZSTD_decompressStream`. `dictionary` is what the decoder last came to refer to, or empty if that is nothing. It is
    /// asked only for what a match refers to. That `output` is null is noticed only if a whole frame is
    /// decoded at once. Otherwise there may be output with nowhere to go.
    let run
        (dictionary : ByteSource)
        (input : ByteSource)
        (output : ZstandardOutput)
        (state : ZstandardDecoderState)
        : Result<ZstandardOutcome, ZstandardUndecidable>
        =
        ZstandardRun(state, dictionary, input, output.IsNull, output.Size).Run ()

    /// `ZSTD_decompress_usingDDict`, of whole frames one after another, which may each refer to `dictionary`, instead of
    /// to any that the decoder refers to: what they come to, and the decoder afterwards. `content` is what
    /// `dictionary` was read from, or empty if there is none.
    let decompressWith
        (dictionary : ZstandardDictionary option)
        (content : ByteSource)
        (input : ByteSource)
        (output : ZstandardOutput)
        (state : ZstandardDecoderState)
        : Result<ZstandardDecompressed * ZstandardDecoderState, ZstandardUndecidable>
        =
        let size =
            match dictionary with
            | None -> 0UL
            | Some dictionary -> dictionary.Size

        if content.Length <> size then
            invalidArg (nameof content) $"a dictionary of %d{size} bytes was not read from %d{content.Length}"

        if isWithinFrame state then
            Error ZstandardUndecidable.WithinFrame
        else

        ZstandardOneShot.run dictionary content state.History input 0L input.Length output.IsNull output.Size
        |> Result.map (fun (written, error, history) ->
            {
                Output = written
                Error = error
            },
            { state with
                History = history
            }
        )

    /// `ZSTD_decompress`, of whole frames one after another.
    let decompress
        (version : ZstandardVersion)
        (input : ByteSource)
        (output : ZstandardOutput)
        : Result<ZstandardDecompressed, ZstandardUndecidable>
        =
        decompressWith None ByteSource.empty input output (start version)
        |> Result.map fst

    /// `ZSTD_decompressBound`: the most that whole frames could output, modulo 2^64, or `None` if they are not whole
    /// frames.
    let bound (version : ZstandardVersion) (input : ByteSource) : uint64 option =
        match version with
        | ZstandardVersion.Zstandard_1_5_7 ->

        let rec go (taken : uint64) (total : uint64) : uint64 option =
            if taken = input.Length then
                Some total
            else

            match ZstandardFrame.measure input (int64<uint64> taken) (input.Length - taken) with
            // A frame that says it outputs so much is taken to be corrupted.
            | Ok (struct (_, bound)) when bound = ZstandardFrame.InvalidSize -> None
            | Ok (struct (size, bound)) -> go (taken + size) (total + bound)
            | Error _ -> None

        go 0UL 0UL
