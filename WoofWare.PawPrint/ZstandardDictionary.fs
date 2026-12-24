namespace WoofWare.PawPrint

open System.Collections.Immutable

/// The input of one call, of which only what the decoder asks for is read.
type ZstandardInput =
    {
        Size : uint64
        /// Some of the input's bytes: how many, from which.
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
