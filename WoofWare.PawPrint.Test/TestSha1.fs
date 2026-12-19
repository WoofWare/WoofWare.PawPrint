namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.Security.Cryptography
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// `Sha1` against the host's `SHA1.HashData`, which is the oracle throughout: the
/// implementation is never compared with itself.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestSha1 =

    let private hex (bytes : ImmutableArray<byte>) : string =
        Convert.ToHexString (bytes.AsSpan ()) |> fun s -> s.ToLowerInvariant ()

    let private oracle (bytes : byte[]) : string =
        Convert.ToHexString (SHA1.HashData bytes) |> fun s -> s.ToLowerInvariant ()

    /// FIPS 180-4's own worked examples, pinned from outside PawPrint.
    [<TestCase("", "da39a3ee5e6b4b0d3255bfef95601890afd80709")>]
    [<TestCase("abc", "a9993e364706816aba3e25717850c26c9cd0d89d")>]
    [<TestCase("abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq", "84983e441c3bd26ebaae4aa1f95129e5e54670f1")>]
    let ``known answers`` (message : string, expected : string) : unit =
        Text.Encoding.ASCII.GetBytes message
        |> ImmutableArray.CreateRange
        |> Sha1.hash
        |> hex
        |> shouldEqual expected

    /// Lengths at which the padding changes shape: the message plus the 0x80 byte and the
    /// 8-byte length fits one block up to 55 bytes and spills into a second from 56; 63/64/65
    /// straddle a block boundary; 119/120/121 do both at once; 4096 is what
    /// `HashAlgorithm.ComputeHash(Stream)` reads at a time.
    let private boundaryLengths : int list =
        [
            0
            1
            55
            56
            57
            63
            64
            65
            119
            120
            121
            127
            128
            129
            191
            192
            4095
            4096
            4097
        ]

    /// `Gen.choose` throughout rather than the size-bounded default int generator, so that the
    /// large lengths are actually reached.
    let private genLength : Gen<int> =
        Gen.frequency
            [
                3, Gen.elements boundaryLengths
                3, Gen.choose (0, 200)
                2, Gen.choose (0, 3000)
                1, Gen.choose (0, 6) |> Gen.map (fun blocks -> blocks * Sha1.BlockSize)
            ]

    let private genBytes (length : int) : Gen<byte[]> =
        Gen.arrayOfLength length (Gen.choose (0, 255) |> Gen.map byte)

    /// A chunking of `total` bytes. The chunk-size ceiling is itself drawn, so that the runs
    /// cover byte-at-a-time feeding, a handful of bytes, block-sized-ish chunks and one big
    /// chunk; and an empty chunk is thrown in now and then, since `ReadOnlySpan.IsEmpty` guards
    /// in CoreLib are the only thing keeping those away from the real implementation.
    let private genChunks (total : int) : Gen<int list> =
        gen {
            let! maxChunk =
                Gen.frequency
                    [
                        1, Gen.constant 1
                        2, Gen.choose (1, 8)
                        3, Gen.choose (1, 100)
                        2, Gen.choose (1, 5000)
                    ]

            let rec go (remaining : int) (acc : int list) : Gen<int list> =
                gen {
                    let! emptyFirst = Gen.frequency [ 7, Gen.constant false ; 1, Gen.constant true ]
                    let acc = if emptyFirst then 0 :: acc else acc

                    if remaining = 0 then
                        return List.rev acc
                    else
                        let! chunk = Gen.choose (1, min remaining maxChunk)
                        return! go (remaining - chunk) (chunk :: acc)
                }

            return! go total []
        }

    let private genCase : Gen<byte[] * int list> =
        gen {
            let! length = genLength
            let! bytes = genBytes length
            let! chunks = genChunks length
            return bytes, chunks
        }

    /// Feed `chunks` of `bytes` through `update`, returning the state after each chunk.
    let private feed (bytes : byte[]) (chunks : int list) : (int * Sha1State) list =
        let _, states =
            chunks
            |> List.fold
                (fun (offset, states : (int * Sha1State) list) chunk ->
                    let _, previous = List.head states

                    let next = Sha1.update (ImmutableArray.Create<byte> (bytes, offset, chunk)) previous

                    offset + chunk, (offset + chunk, next) :: states
                )
                (0, [ 0, Sha1.empty ])

        List.rev states

    /// Whether some chunk boundary falls strictly inside a block, which is the case
    /// `Sha1.update`'s pending-bytes carry exists for.
    let private straddlesABlock (chunks : int list) : bool =
        chunks
        |> List.scan (+) 0
        |> List.exists (fun offset -> offset % Sha1.BlockSize <> 0)

    /// The parts of `Sha1` the incremental property must be seen to reach.
    [<RequireQualifiedAccess>]
    type private Sha1Path =
        /// A chunk boundary strictly inside a block: the pending-bytes carry.
        | Straddling
        /// A message whose padding needs a second block.
        | TwoBlockPadding
        /// A message of at least one whole block.
        | MultiBlock

    [<Test>]
    let ``incremental feeding in any chunking agrees with the host on the whole message`` () : unit =
        let property (cover : Sha1Path -> unit) (bytes : byte[], chunks : int list) : unit =
            List.sum chunks |> shouldEqual bytes.Length

            let states = feed bytes chunks
            let _, final = List.last states

            Sha1.length final |> shouldEqual (uint64 bytes.Length)
            hex (Sha1.finish final) |> shouldEqual (oracle bytes)

            if straddlesABlock chunks then
                cover Sha1Path.Straddling

            if bytes.Length % Sha1.BlockSize >= 56 then
                cover Sha1Path.TwoBlockPadding

            if bytes.Length >= Sha1.BlockSize then
                cover Sha1Path.MultiBlock

        let coverage =
            CoverageSample.check (Config.QuickThrowOnFailure.WithMaxTest 1000) (Arb.fromGen genCase) property

        // The generator's job is to reach the carry, the second padding block and the
        // multi-block compressions; these bounds sit far below the counts of the fixed sample
        // they are asserted over.
        coverage.Count Sha1Path.Straddling |> shouldBeGreaterThan 300
        coverage.Count Sha1Path.TwoBlockPadding |> shouldBeGreaterThan 60
        coverage.Count Sha1Path.MultiBlock |> shouldBeGreaterThan 300

    /// `finish` is a pure function of the state: finishing after any prefix of the chunks gives
    /// the host's digest of that prefix, and the same state then continues to the whole
    /// message. This is what lets `EvpDigestCurrent` be answered from the live context without a
    /// copy.
    [<Test>]
    let ``finishing a prefix does not disturb the computation`` () : unit =
        let property (bytes : byte[], chunks : int list) : unit =
            let states = feed bytes chunks

            for offset, state in states do
                hex (Sha1.finish state) |> shouldEqual (oracle bytes.[0 .. offset - 1])

            let _, final = List.last states
            hex (Sha1.finish final) |> shouldEqual (oracle bytes)

        Check.One (Config.QuickThrowOnFailure.WithMaxTest 500, Prop.forAll (Arb.fromGen genCase) property)

    /// A state is a value: two continuations from one state are independent of each other.
    [<Test>]
    let ``a state can be continued in two directions independently`` () : unit =
        let genBranching : Gen<byte[] * int * byte[] * byte[]> =
            gen {
                let! prefixLength = genLength
                let! prefix = genBytes prefixLength
                let! left = genLength >>= genBytes
                let! right = genLength >>= genBytes
                return prefix, prefixLength, left, right
            }

        let property (prefix : byte[], _prefixLength : int, left : byte[], right : byte[]) : unit =
            let shared = Sha1.update (ImmutableArray.CreateRange prefix) Sha1.empty
            let leftState = Sha1.update (ImmutableArray.CreateRange left) shared
            let rightState = Sha1.update (ImmutableArray.CreateRange right) shared

            hex (Sha1.finish leftState) |> shouldEqual (oracle (Array.append prefix left))

            hex (Sha1.finish rightState) |> shouldEqual (oracle (Array.append prefix right))

            hex (Sha1.finish shared) |> shouldEqual (oracle prefix)

        Check.One (Config.QuickThrowOnFailure.WithMaxTest 300, Prop.forAll (Arb.fromGen genBranching) property)
