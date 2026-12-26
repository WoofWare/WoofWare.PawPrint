namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.Security.Cryptography
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// SHAKE128 and SHAKE256 against answers recorded from real .NET 10.0.15 on Linux, on which every OpenSSL
/// measured agrees. Some hosts have no SHAKE to compare with directly.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestShake =

    let private strength (bits : int) : ShakeStrength =
        match bits with
        | 128 -> ShakeStrength.Bits128
        | 256 -> ShakeStrength.Bits256
        | other -> failwith $"unknown SHAKE %d{other}"

    let private hex (bytes : byte seq) : string =
        Convert.ToHexString(Seq.toArray bytes).ToLowerInvariant ()

    let private data (length : int) : byte[] =
        Array.init length (fun i -> byte (((i * 31 + (i >>> 5)) ^^^ 0x5A) &&& 0xFF))

    let private feed (piece : int) (message : byte[]) (state : ShakeState) : ShakeState =
        (state, Array.chunkBySize piece message)
        ||> Array.fold (fun state chunk -> Shake.update (ImmutableArray.CreateRange chunk) state)

    let private readAll (length : int) (state : ShakeState) : byte[] =
        fst (Shake.read length (Shake.output state)) |> Seq.toArray

    /// Every length of message from nothing to several blocks, and of output from nothing to several:
    /// each output of `n` bytes is of a message of `n`, the output before it and one byte more, and what
    /// was recorded is the SHA-256 of the last. The message is fed in pieces of up to 200 bytes.
    [<TestCase(128, "3b0057ef1331fd38fc538c43e9c176bd300a3aea407370442dc3d93beffbd2f1")>]
    [<TestCase(256, "b2e4a2aa8620269d5b2a78c30bcda1f5512ee207d10cfb4396f73e871f4105b6")>]
    let ``every length of message and output has the recorded bytes`` (bits : int, last : string) : unit =
        let message (previous : byte[]) (length : int) : byte[] =
            if length = 0 then [||] else Array.append previous (data 1)

        ([||], [ 0..600 ])
        ||> List.fold (fun previous length ->
            let message = message previous length
            message.Length |> shouldEqual length

            Shake.empty (strength bits)
            |> feed (1 + 37 * length % 200) message
            |> readAll length
        )
        |> SHA256.HashData
        |> hex
        |> shouldEqual last

    /// The first 32 bytes of output for the empty message, as NIST publishes them.
    [<TestCase(128, "7f9c2ba4e88f827d616045507605853ed73b8093f6efbc88eb1a6eacfa66ef26")>]
    [<TestCase(256, "46b9dd2b0ba88d13233b3feb743eeb243fcd52ea62b81b82b50c27646ed5762f")>]
    let ``the empty message has the published output`` (bits : int, expected : string) : unit =
        Shake.empty (strength bits) |> readAll 32 |> hex |> shouldEqual expected

    [<Test>]
    let ``neither how a message is fed nor how its output is read changes the output`` () : unit =
        let property
            (isWide : bool)
            (message : byte[])
            (PositiveInt piece : PositiveInt)
            (reads : NonNegativeInt list)
            : unit
            =
            let strength =
                if isWide then
                    ShakeStrength.Bits256
                else
                    ShakeStrength.Bits128

            let reads = reads |> List.map (fun (NonNegativeInt n) -> n)
            let whole = Shake.empty strength |> feed (max 1 message.Length) message

            let pieces, _ =
                (([], Shake.output (feed piece message (Shake.empty strength))), reads)
                ||> List.fold (fun (pieces, output) length ->
                    let bytes, output = Shake.read length output
                    bytes.Length |> shouldEqual length
                    Seq.toArray bytes :: pieces, output
                )

            pieces
            |> List.rev
            |> Array.concat
            |> shouldEqual (readAll (List.sum reads) whole)

        // A read that stops exactly at the end of a block, with more after it, from everywhere in the block.
        for isWide in [ false ; true ] do
            let strength =
                if isWide then
                    ShakeStrength.Bits256
                else
                    ShakeStrength.Bits128

            let blockSize = Shake.blockSize strength

            for first in 0..blockSize do
                [ first ; blockSize - first ; 1 ; blockSize ]
                |> List.map NonNegativeInt
                |> property isWide (data 10) (PositiveInt 3)

        let reads : Gen<NonNegativeInt list> =
            Gen.elements [ 0 ; 1 ; 7 ; 8 ; 100 ; 135 ; 136 ; 137 ; 167 ; 168 ; 169 ; 400 ]
            |> Gen.map NonNegativeInt
            |> Gen.listOf

        let inputs =
            Gen.zip
                (Gen.zip (ArbMap.defaults.ArbFor<bool> ()).Generator (ArbMap.defaults.ArbFor<byte[]> ()).Generator)
                (Gen.zip (ArbMap.defaults.ArbFor<PositiveInt> ()).Generator reads)

        Prop.forAll
            (Arb.fromGen inputs)
            (fun ((isWide, message), (piece, reads)) -> property isWide message piece reads)
        |> Check.QuickThrowOnFailure
