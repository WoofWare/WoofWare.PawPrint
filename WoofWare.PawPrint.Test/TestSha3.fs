namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// SHA-3 against answers recorded from real .NET 10.0.15 on Linux, on which OpenSSL 1.1.1w and 3.5.10
/// agree. Some hosts have no SHA-3 to compare with directly, as the digests' other fixtures do.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestSha3 =

    let private hex (bytes : byte seq) : string =
        Convert.ToHexString(Seq.toArray bytes).ToLowerInvariant ()

    let private data (length : int) : byte[] =
        Array.init length (fun i -> byte (((i * 31 + (i >>> 5)) ^^^ 0x5A) &&& 0xFF))

    /// The empty message, and every length from a digest and a byte to several blocks: each digest is of
    /// the one before it followed by the next prefix of the data, and the last is what was recorded. The
    /// message is fed in pieces of up to 200 bytes, which start and end everywhere in a block.
    let private chained : TestCaseData list =
        [
            DigestAlgorithm.Sha3_256, "70e4dac2ca8537c3e30da2e61150a69b4deab8e662da740097f26040d99ef5f8"
            DigestAlgorithm.Sha3_384,
            "2ca418e1689e07ade3c06a97cbcaf37dd048f95c4bacdc9faf653b1aa48eacf7c26e56390712a36eca393952488b24ec"
            DigestAlgorithm.Sha3_512,
            "53b5691a18ce883e18f813522d1240e8a7ac08caa33d05f75568fa27de4c4d3826b68c2e78e356778c29ba16d77299d8e9fe1c86e994323a77ab4d853002b05d"
        ]
        |> List.map (fun (algorithm, last) -> TestCaseData (algorithm, last))

    [<TestCaseSource(nameof chained)>]
    let ``every length of message has the recorded digest`` (algorithm : DigestAlgorithm, last : string) : unit =
        let all = data 600

        let digest (piece : int) (message : byte[]) : byte[] =
            (DigestState.fresh algorithm, Array.chunkBySize piece message)
            ||> Array.fold (fun state chunk -> DigestState.update (ImmutableArray.CreateRange chunk) state)
            |> DigestState.digest
            |> Seq.toArray

        ([||], [ 0..600 ])
        ||> List.fold (fun previous length ->
            digest (1 + 37 * length % 200) (Array.append previous (Array.truncate length all))
        )
        |> hex
        |> shouldEqual last
