namespace WoofWare.PawPrint

open System
open System.Collections.Immutable

/// The tables of RFC 7932, as arithmetic where they are regular.
[<RequireQualifiedAccess>]
module BrotliTables =
    /// The base and extra bits of successive codes, each beginning where the last ends.
    let private ranges (first : int) (extraBits : int list) : ImmutableArray<struct (int * int)> =
        let _, codes =
            ((first, []), extraBits)
            ||> List.fold (fun (first, codes) bits -> first + (1 <<< bits), struct (first, bits) :: codes)

        ImmutableArray.CreateRange (List.rev codes)

    /// Section 6: block lengths.
    let internal blockLengths : ImmutableArray<struct (int * int)> =
        ranges
            1
            [
                yield! List.replicate 4 2
                yield! List.replicate 4 3
                yield! List.replicate 4 4
                yield! List.replicate 4 5
                yield! [ 6 ; 6 ; 7 ; 8 ; 9 ; 10 ; 11 ; 12 ; 13 ; 24 ]
            ]

    /// Section 5: insert lengths.
    let internal insertLengths : ImmutableArray<struct (int * int)> =
        ranges
            0
            [
                yield! List.replicate 6 0
                yield! [ 1 ; 1 ; 2 ; 2 ; 3 ; 3 ; 4 ; 4 ; 5 ; 5 ; 6 ; 7 ; 8 ; 9 ; 10 ; 12 ; 14 ; 24 ]
            ]

    /// Section 5: copy lengths.
    let internal copyLengths : ImmutableArray<struct (int * int)> =
        ranges
            2
            [
                yield! List.replicate 8 0
                yield! [ 1 ; 1 ; 2 ; 2 ; 3 ; 3 ; 4 ; 4 ; 5 ; 5 ; 6 ; 7 ; 8 ; 9 ; 10 ; 24 ]
            ]

    /// Section 5: the first insert length code and copy length code of each 64 command symbols. The first two groups
    /// also say that the distance is the last one again.
    let internal commandGroups : ImmutableArray<struct (int * int)> =
        ImmutableArray.CreateRange
            [
                struct (0, 0)
                struct (0, 8)
                struct (0, 0)
                struct (0, 8)
                struct (8, 0)
                struct (8, 8)
                struct (0, 16)
                struct (16, 0)
                struct (8, 16)
                struct (16, 8)
                struct (16, 16)
            ]

    // A hexadecimal digit for each ASCII character, saying what sort of character it is.
    let private asciiClasses : ImmutableArray<int> =
        [
            "0000000001100100"
            "0000000000000000"
            "2343353467338393"
            "bbbbbbbbbb886a73"
            "3cdddcdddcdddddc"
            "dddddcddddd63733"
            "3efffefffefffffe"
            "fffffefffff63730"
        ]
        |> Seq.collect id
        |> Seq.map (fun digit -> Convert.ToInt32 (string<char> digit, 16))
        |> ImmutableArray.CreateRange

    /// Section 7.1's Lut0.
    let utf8Last (last : byte) : int =
        if last < 0x80uy then 4 * asciiClasses.[int<byte> last]
        elif last < 0xC0uy then int<byte> last &&& 1
        else 2 + (int<byte> last &&& 1)

    /// Section 7.1's Lut1.
    let utf8SecondLast (secondLast : byte) : int =
        if secondLast >= 0x80uy then
            if secondLast >= 0xE0uy then 2 else 0
        else

        match char<byte> secondLast with
        | c when c <= ' ' || c = '\127' -> 0
        | c when Char.IsAsciiDigit c || Char.IsAsciiLetterUpper c -> 2
        | c when Char.IsAsciiLetterLower c -> 3
        | _ -> 1

    /// Section 7.1's Lut2.
    let signedMagnitude (value : byte) : int =
        if value = 0uy then 0
        elif value < 16uy then 1
        elif value < 64uy then 2
        elif value < 128uy then 3
        elif value < 192uy then 4
        elif value < 240uy then 5
        elif value < 255uy then 6
        else 7

    /// Section 7.1: the context of a literal after `last` and, before that, `secondLast`.
    let internal literalContext (mode : int) (last : byte) (secondLast : byte) : int =
        match mode with
        | 0 -> int<byte> last &&& 0x3F
        | 1 -> int<byte> last >>> 2
        | 2 -> utf8Last last ||| utf8SecondLast secondLast
        | _ -> (signedMagnitude last <<< 3) ||| signedMagnitude secondLast

    /// Section 3.5: the order in which the lengths of the code length code are given.
    let internal codeLengthOrder : ImmutableArray<int> =
        ImmutableArray.CreateRange
            [
                1
                2
                3
                4
                0
                5
                17
                6
                16
                7
                8
                9
                10
                11
                12
                13
                14
                15
            ]

    /// Section 3.5: the fixed code of those lengths, by the next four bits: the length, and how many of the bits
    /// give it.
    let internal codeLengthLengths : ImmutableArray<struct (int * int)> =
        [
            for last in [ struct (1, 4) ; struct (5, 4) ] do
                for third in [ struct (2, 3) ; last ] do
                    struct (0, 2)
                    struct (4, 2)
                    struct (3, 2)
                    third
        ]
        |> ImmutableArray.CreateRange
