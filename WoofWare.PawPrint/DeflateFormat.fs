namespace WoofWare.PawPrint

open System.Collections.Immutable

/// The tables of the deflate format (RFC 1951), which its compressor and its decompressor share.
[<RequireQualifiedAccess>]
module internal DeflateFormat =
    /// The symbol that ends a block. Those below it are literals, and those above it lengths.
    [<Literal>]
    let EndOfBlock = 256

    /// RFC 1951 section 3.2.5: the base length and extra bits of length symbols 257 to 285.
    let lengthCodes : ImmutableArray<struct (int * int)> =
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
    let distanceCodes : ImmutableArray<struct (int * int)> =
        [
            for distance in 1..4 do
                struct (distance, 0)
            for extra in 1..13 do
                for step in 0..1 do
                    struct (((2 + step) <<< extra) + 1, extra)
        ]
        |> ImmutableArray.CreateRange

    /// RFC 1951 section 3.2.7: the order in which the lengths of the code length code are given.
    let codeLengthOrder : ImmutableArray<int> =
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

    /// RFC 1951 section 3.2.6: how long the fixed code of each literal or length symbol is.
    let fixedLiteralLengths : ImmutableArray<int> =
        Seq.concat
            [
                Seq.replicate 144 8
                Seq.replicate 112 9
                Seq.replicate 24 7
                Seq.replicate 8 8
            ]
        |> ImmutableArray.CreateRange
