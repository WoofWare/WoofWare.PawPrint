namespace WoofWare.PawPrint

open System
open System.Buffers.Binary
open System.Collections.Immutable

/// Bytes that a call is given, of which only what it asks for is read.
type ZstandardInput =
    {
        Size : uint64
        /// Some of the bytes: how many, from which.
        Read : int64 -> int -> ImmutableArray<byte>
    }

/// One state of the decoder of a sequence's literal lengths, match lengths or offsets.
[<Struct>]
type internal SequenceState =
    {
        /// The least value it stands for, to which is added what is read from `ExtraBits` bits.
        Base : uint32
        ExtraBits : int
        Next : int
        Bits : int
    }

type internal SequenceTable =
    {
        Log : int
        States : SequenceState[]
    }

/// One of the three numbers that make up a sequence, and how it is coded (RFC 8878 section 3.1.1.3.2).
type internal SequenceField =
    {
        Bases : uint32[]
        ExtraBits : int[]
        MaxLog : int
        Default : SequenceTable
    }

[<RequireQualifiedAccess>]
module internal SequenceField =
    let table (bases : uint32[]) (extraBits : int[]) (log : int) (counts : int[]) : SequenceTable =
        {
            Log = log
            States =
                Fse.build log counts
                |> Array.map (fun state ->
                    {
                        Base = bases.[state.Symbol]
                        ExtraBits = extraBits.[state.Symbol]
                        Next = state.Next
                        Bits = state.Bits
                    }
                )
        }

    let private create
        (bases : uint32[])
        (extraBits : int[])
        (maxLog : int)
        (defaultLog : int)
        (defaultCounts : int[])
        : SequenceField
        =
        {
            Bases = bases
            ExtraBits = extraBits
            MaxLog = maxLog
            Default = table bases extraBits defaultLog defaultCounts
        }

    /// Each base is the one before and all that its extra bits can add to it.
    let private basesFrom (first : uint32) (extraBits : int[]) : uint32[] =
        extraBits
        |> Array.scan (fun value bits -> value + (1u <<< bits)) first
        |> Array.take extraBits.Length

    let literalLengths : SequenceField =
        let extraBits =
            Array.concat
                [
                    Array.zeroCreate<int> 16
                    [|
                        1
                        1
                        1
                        1
                        2
                        2
                        3
                        3
                        4
                        6
                        7
                        8
                        9
                        10
                        11
                        12
                        13
                        14
                        15
                        16
                    |]
                ]

        Array.concat
            [
                [| 4 ; 3 |]
                Array.replicate 11 2
                [| 1 ; 1 ; 1 |]
                Array.replicate 9 2
                [| 3 ; 2 ; 1 ; 1 ; 1 ; 1 ; 1 ; -1 ; -1 ; -1 ; -1 |]
            ]
        |> create (basesFrom 0u extraBits) extraBits 9 6

    let matchLengths : SequenceField =
        let extraBits =
            Array.concat
                [
                    Array.zeroCreate<int> 32
                    [|
                        1
                        1
                        1
                        1
                        2
                        2
                        3
                        3
                        4
                        4
                        5
                        7
                        8
                        9
                        10
                        11
                        12
                        13
                        14
                        15
                        16
                    |]
                ]

        Array.concat
            [
                [| 1 ; 4 ; 3 |]
                Array.replicate 6 2
                Array.replicate 37 1
                Array.replicate 7 -1
            ]
        |> create (basesFrom 3u extraBits) extraBits 9 6

    /// A code of 0 or 1 stands for one of the recent offsets, and any other for its base and extra bits.
    let offsets : SequenceField =
        let bases =
            Array.init
                32
                (fun code ->
                    match code with
                    | 0 -> 0u
                    | 1 -> 1u
                    | _ -> (1u <<< code) - 3u
                )

        Array.concat
            [
                Array.replicate 6 1
                Array.replicate 3 2
                Array.replicate 15 1
                Array.replicate 5 -1
            ]
        |> create bases (Array.init 32 id) 8 5

    /// `ZSTD_buildFSETable`, of the table that `source` describes at `position`, and how many bytes described it. None if
    /// that is corrupted, or is of a table that is too large.
    let read (field : SequenceField) (source : byte[]) (position : int) : struct (SequenceTable * int) option =
        match Fse.readCounts source position (source.Length - position) (field.Bases.Length - 1) with
        | Some counts when counts.Log <= field.MaxLog ->
            Some (struct (table field.Bases field.ExtraBits counts.Log counts.Counts, counts.Size))
        | _ -> None

/// What the blocks of a frame leave for those after them.
type internal ZstandardEntropy =
    {
        /// The last Huffman code, for a block that uses it again.
        Literals : HuffmanTable option
        LiteralLengths : SequenceTable
        Offsets : SequenceTable
        MatchLengths : SequenceTable
        /// Whether a block has had sequences, so that another may use its tables.
        HasSequences : bool
        /// The last three offsets.
        Recent : struct (uint32 * uint32 * uint32)
    }

[<RequireQualifiedAccess>]
module internal ZstandardEntropy =
    let start : ZstandardEntropy =
        {
            Literals = None
            LiteralLengths = SequenceField.literalLengths.Default
            Offsets = SequenceField.offsets.Default
            MatchLengths = SequenceField.matchLengths.Default
            HasSequences = false
            Recent = struct (1u, 4u, 8u)
        }

/// What a frame may begin with, besides itself: content that its matches may refer to as though it had been output
/// before the frame, and perhaps what to decode its first blocks with (RFC 8878 section 5).
///
/// This does not hold the content. Zstandard refers to the caller's, and reads it only when a match refers to it. So a
/// dictionary is equal only to itself, because another that is like it in everything here may have other content.
[<ReferenceEquality>]
type ZstandardDictionary =
    internal
        {
            /// What frames that need the dictionary call it, or 0 if it has no name.
            Id : uint32
            /// All of the dictionary, with any tables that it begins with, because matches may refer to those too.
            Size : uint64
            Entropy : ZstandardEntropy
        }

[<RequireQualifiedAccess>]
module ZstandardDictionary =
    [<Literal>]
    let private Magic = 0xEC30A437u

    /// The magic number and the dictionary's name.
    [<Literal>]
    let private HeaderSize = 8

    // Whatever the dictionary says, the weights of a Huffman code take no more than 128 bytes, and each of the three tables after them no
    // more than 2 bytes for each of its symbols, of which there are at most 53.
    [<Literal>]
    let private MostTables = 1024

    /// A dictionary of `size` bytes that are only content, whatever they begin with. This is what `ZSTD_DCtx_refPrefix`
    /// makes of a prefix.
    let ofContent (size : uint64) : ZstandardDictionary =
        {
            Id = 0u
            Size = size
            Entropy = ZstandardEntropy.start
        }

    /// What to decode the first blocks of a frame with.
    let internal entropyOf (dictionary : ZstandardDictionary option) : ZstandardEntropy =
        match dictionary with
        | None -> ZstandardEntropy.start
        | Some dictionary -> dictionary.Entropy

    /// `ZSTD_createDDict_byReference`: a dictionary, which is only content unless it begins as those with tables do. None
    /// if it has tables and they are corrupted.
    let read (dictionary : ZstandardInput) : ZstandardDictionary option =
        let hasTables =
            dictionary.Size >= uint64<int> HeaderSize
            && BinaryPrimitives.ReadUInt32LittleEndian ((dictionary.Read 0L 4).AsSpan ()) = Magic

        if not hasTables then
            Some (ofContent dictionary.Size)
        else

        let start =
            min dictionary.Size (uint64<int> MostTables)
            |> int<uint64>
            |> dictionary.Read 0L
            |> Seq.toArray

        let word (position : int) : uint32 =
            BinaryPrimitives.ReadUInt32LittleEndian (ReadOnlySpan<byte> (start, position, 4))

        match Huffman.readTable true start HeaderSize (start.Length - HeaderSize) with
        | None -> None
        | Some (struct (literals, used)) ->

        let position = HeaderSize + used

        match SequenceField.read SequenceField.offsets start position with
        | None -> None
        | Some (struct (offsets, used)) ->

        let position = position + used

        match SequenceField.read SequenceField.matchLengths start position with
        | None -> None
        | Some (struct (matchLengths, used)) ->

        let position = position + used

        match SequenceField.read SequenceField.literalLengths start position with
        | None -> None
        | Some (struct (literalLengths, used)) ->

        let position = position + used

        if position + 12 > start.Length then
            None
        else

        let recent = Array.init 3 (fun i -> word (position + 4 * i))
        let content = dictionary.Size - uint64<int> (position + 12)

        if
            recent
            |> Array.exists (fun distance -> distance = 0u || uint64<uint32> distance > content)
        then
            None
        else
            Some
                {
                    Id = word 4
                    Size = dictionary.Size
                    Entropy =
                        {
                            Literals = Some literals
                            LiteralLengths = literalLengths
                            Offsets = offsets
                            MatchLengths = matchLengths
                            HasSequences = true
                            Recent = struct (recent.[0], recent.[1], recent.[2])
                        }
                }
