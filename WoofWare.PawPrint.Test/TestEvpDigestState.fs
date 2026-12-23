namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.Security.Cryptography
open FSharp.Reflection
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// Every modelled digest against the host's implementation of the same algorithm, which is the
/// oracle throughout: an implementation is never compared with itself.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestEvpDigestState =

    /// What a test needs to know of an algorithm, stated independently of the implementation.
    type private Expected =
        {
            Host : byte[] -> byte[]
            DigestSize : int
            /// Bytes in a block, to which the message is padded.
            BlockSize : int
            /// Bytes the message length takes at the end of the padding, which for SHA-3 is none.
            LengthSize : int
            /// Messages and digests from the algorithm's standard.
            KnownAnswers : (string * string) list
        }

    let private expected (algorithm : EvpDigestAlgorithm) : Expected =
        match algorithm with
        | EvpDigestAlgorithm.Md5 ->
            {
                Host = MD5.HashData
                DigestSize = 16
                BlockSize = 64
                LengthSize = 8
                // RFC 1321 appendix A.5.
                KnownAnswers =
                    [
                        "", "d41d8cd98f00b204e9800998ecf8427e"
                        "a", "0cc175b9c0f1b6a831c399e269772661"
                        "abc", "900150983cd24fb0d6963f7d28e17f72"
                        "message digest", "f96b697d7cb7938d525a2f31aaf161d0"
                        "abcdefghijklmnopqrstuvwxyz", "c3fcd3d76192e4007dfb496cca67e13b"
                        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789",
                        "d174ab98d277d9f5a5611c2c9f419d9f"
                        "12345678901234567890123456789012345678901234567890123456789012345678901234567890",
                        "57edf4a22be3c955ac49da2e2107b67a"
                    ]
            }
        | EvpDigestAlgorithm.Sha1 ->
            {
                Host = SHA1.HashData
                DigestSize = 20
                BlockSize = 64
                LengthSize = 8
                // FIPS 180-4's worked examples.
                KnownAnswers =
                    [
                        "", "da39a3ee5e6b4b0d3255bfef95601890afd80709"
                        "abc", "a9993e364706816aba3e25717850c26c9cd0d89d"
                        "abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq",
                        "84983e441c3bd26ebaae4aa1f95129e5e54670f1"
                    ]
            }
        | EvpDigestAlgorithm.Sha256 ->
            {
                Host = SHA256.HashData
                DigestSize = 32
                BlockSize = 64
                LengthSize = 8
                // FIPS 180-4's worked examples.
                KnownAnswers =
                    [
                        "", "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"
                        "abc", "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
                        "abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq",
                        "248d6a61d20638b8e5c026930c3e6039a33ce45964ff2167f6ecedd419db06c1"
                    ]
            }
        | EvpDigestAlgorithm.Sha384 ->
            {
                Host = SHA384.HashData
                DigestSize = 48
                BlockSize = 128
                LengthSize = 16
                // FIPS 180-4's worked examples.
                KnownAnswers =
                    [
                        "",
                        "38b060a751ac96384cd9327eb1b1e36a21fdb71114be07434c0cc7bf63f6e1da274edebfe76f65fbd51ad2f14898b95b"
                        "abc",
                        "cb00753f45a35e8bb5a03d699ac65007272c32ab0eded1631a8b605a43ff5bed8086072ba1e7cc2358baeca134c825a7"
                        "abcdefghbcdefghicdefghijdefghijkefghijklfghijklmghijklmnhijklmnoijklmnopjklmnopqklmnopqrlmnopqrsmnopqrstnopqrstu",
                        "09330c33f71147e83d192fc782cd1b4753111b173b3b05d22fa08086e3b0f712fcc7c71a557e2db966c3e9fa91746039"
                    ]
            }
        | EvpDigestAlgorithm.Sha512 ->
            {
                Host = SHA512.HashData
                DigestSize = 64
                BlockSize = 128
                LengthSize = 16
                // FIPS 180-4's worked examples.
                KnownAnswers =
                    [
                        "",
                        "cf83e1357eefb8bdf1542850d66d8007d620e4050b5715dc83f4a921d36ce9ce47d0d13c5d85f2b0ff8318d2877eec2f63b931bd47417a81a538327af927da3e"
                        "abc",
                        "ddaf35a193617abacc417349ae20413112e6fa4e89a97ea20a9eeee64b55d39a2192992a274fc1a836ba3c23a3feebbd454d4423643ce80e2a9ac94fa54ca49f"
                        "abcdefghbcdefghicdefghijdefghijkefghijklfghijklmghijklmnhijklmnoijklmnopjklmnopqklmnopqrlmnopqrsmnopqrstnopqrstu",
                        "8e959b75dae313da8cf4f72814fc143f8f7779c6eb9f7fa17299aeadb6889018501d289e4900f7e4331b99dec4b5433ac7d329eeb6dd26545e96e55b874be909"
                    ]
            }
        | EvpDigestAlgorithm.Sha3_256 ->
            {
                Host = SHA3_256.HashData
                DigestSize = 32
                BlockSize = 136
                LengthSize = 0
                // NIST's FIPS 202 examples, and "abc" as real .NET gives it.
                KnownAnswers =
                    [
                        "", "a7ffc6f8bf1ed76651c14756a061d662f580ff4de43b49fa82d80a4b80f8434a"
                        "abc", "3a985da74fe225b2045c172d6bd390bd855f086e3e9d525b46bfe24511431532"
                    ]
            }
        | EvpDigestAlgorithm.Sha3_384 ->
            {
                Host = SHA3_384.HashData
                DigestSize = 48
                BlockSize = 104
                LengthSize = 0
                // NIST's FIPS 202 examples, and "abc" as real .NET gives it.
                KnownAnswers =
                    [
                        "",
                        "0c63a75b845e4f7d01107d852e4c2485c51a50aaaa94fc61995e71bbee983a2ac3713831264adb47fb6bd1e058d5f004"
                        "abc",
                        "ec01498288516fc926459f58e2c6ad8df9b473cb0fc08c2596da7cf0e49be4b298d88cea927ac7f539f1edf228376d25"
                    ]
            }
        | EvpDigestAlgorithm.Sha3_512 ->
            {
                Host = SHA3_512.HashData
                DigestSize = 64
                BlockSize = 72
                LengthSize = 0
                // NIST's FIPS 202 examples, and "abc" as real .NET gives it.
                KnownAnswers =
                    [
                        "",
                        "a69f73cca23a9ac5c8b567dc185a756e97c982164fe25859e0d1dcc1475c80a615b2123af1f5f94c11e3e9402c3ac558f500199d95b6d3e301758586281dcd26"
                        "abc",
                        "b751850b1a57168a5693cd924b6b096e08f621827444f70d884f5d0240d2712e10e116e9192af3c91a7ec57647e3934057340b4cf408d5a56592f8274eec53f0"
                    ]
            }

    /// Every case of the union, so that an algorithm cannot be modelled without being tested.
    let private algorithms : EvpDigestAlgorithm list =
        FSharpType.GetUnionCases typeof<EvpDigestAlgorithm>
        |> Seq.map (fun case -> FSharpValue.MakeUnion (case, [||]) |> unbox<EvpDigestAlgorithm>)
        |> List.ofSeq

    let private hex (bytes : byte seq) : string =
        Convert.ToHexString(Seq.toArray bytes).ToLowerInvariant ()

    let private oracle (algorithm : EvpDigestAlgorithm) (bytes : byte[]) : string =
        hex ((expected algorithm).Host bytes)

    let private digest (state : EvpDigestState) : string = hex (EvpDigestState.digest state)

    [<TestCaseSource(nameof algorithms)>]
    let ``known answers`` (algorithm : EvpDigestAlgorithm) : unit =
        for message, answer in (expected algorithm).KnownAnswers do
            let bytes = Text.Encoding.ASCII.GetBytes message

            EvpDigestState.fresh algorithm
            |> EvpDigestState.update (ImmutableArray.CreateRange bytes)
            |> digest
            |> shouldEqual answer

            if HostDigest.isSupported algorithm then
                oracle algorithm bytes |> shouldEqual answer

    [<TestCaseSource(nameof algorithms)>]
    let ``a state knows its algorithm, whose sizes are the standard's`` (algorithm : EvpDigestAlgorithm) =
        let state = EvpDigestState.fresh algorithm
        EvpDigestState.algorithm state |> shouldEqual algorithm

        (EvpDigestState.digest state).Length
        |> shouldEqual (expected algorithm).DigestSize

        EvpDigestAlgorithm.digestSize algorithm
        |> shouldEqual (expected algorithm).DigestSize

        EvpDigestAlgorithm.blockSize algorithm
        |> shouldEqual (expected algorithm).BlockSize

    /// Lengths at which the padding changes shape. The message, a 0x80 byte and the length fit
    /// one block until `BlockSize - LengthSize - 1` bytes, and spill into a second from the next;
    /// the lengths either side of a block boundary are the other edge. 4096 is what
    /// `HashAlgorithm.ComputeHash(Stream)` reads at a time.
    let private boundaryLengths (expected : Expected) : int list =
        [
            yield 0
            yield 1

            for blocks in 0..2 do
                let start = blocks * expected.BlockSize
                let lastFitting = start + expected.BlockSize - expected.LengthSize - 1
                yield! [ lastFitting ; lastFitting + 1 ; lastFitting + 2 ]
                let next = start + expected.BlockSize
                yield! [ next - 1 ; next ; next + 1 ]

            yield! [ 4095 ; 4096 ; 4097 ]
        ]

    /// `Gen.choose` throughout rather than the size-bounded default int generator, so that the
    /// large lengths are actually reached.
    let private genLength (expected : Expected) : Gen<int> =
        Gen.frequency
            [
                3, Gen.elements (boundaryLengths expected)
                3, Gen.choose (0, 200)
                2, Gen.choose (0, 3000)
                1, Gen.choose (0, 6) |> Gen.map (fun blocks -> blocks * expected.BlockSize)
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

    let private genCase (expected : Expected) : Gen<byte[] * int list> =
        gen {
            let! length = genLength expected
            let! bytes = genBytes length
            let! chunks = genChunks length
            return bytes, chunks
        }

    /// Feed `chunks` of `bytes` through `update`, returning the state after each chunk with the
    /// number of bytes fed by then.
    let private feed
        (algorithm : EvpDigestAlgorithm)
        (bytes : byte[])
        (chunks : int list)
        : (int * EvpDigestState) list
        =
        chunks
        |> List.scan
            (fun (offset, state) chunk ->
                offset + chunk, EvpDigestState.update (ImmutableArray.Create<byte> (bytes, offset, chunk)) state
            )
            (0, EvpDigestState.fresh algorithm)

    /// The parts of an implementation the incremental property must be seen to reach.
    [<RequireQualifiedAccess>]
    type private DigestPath =
        /// A chunk boundary strictly inside a block, which carries pending bytes between updates.
        | Straddling
        /// A message whose padding needs a second block.
        | TwoBlockPadding
        /// A message of at least one whole block.
        | MultiBlock

    [<TestCaseSource(nameof algorithms)>]
    let ``incremental feeding in any chunking agrees with the host on the whole message``
        (algorithm : EvpDigestAlgorithm)
        : unit
        =
        HostDigest.require algorithm
        let expected = expected algorithm

        let property (cover : DigestPath -> unit) (bytes : byte[], chunks : int list) : unit =
            List.sum chunks |> shouldEqual bytes.Length

            let states = feed algorithm bytes chunks
            digest (snd (List.last states)) |> shouldEqual (oracle algorithm bytes)

            if states |> List.exists (fun (offset, _) -> offset % expected.BlockSize <> 0) then
                cover DigestPath.Straddling

            if bytes.Length % expected.BlockSize >= expected.BlockSize - expected.LengthSize then
                cover DigestPath.TwoBlockPadding

            if bytes.Length >= expected.BlockSize then
                cover DigestPath.MultiBlock

        let coverage =
            CoverageSample.check (Config.QuickThrowOnFailure.WithMaxTest 1000) (Arb.fromGen (genCase expected)) property

        // The generator's job is to reach the carry, the second padding block and the
        // multi-block compressions; these bounds sit far below the counts of the fixed sample
        // they are asserted over.
        coverage.Count DigestPath.Straddling |> shouldBeGreaterThan 300

        if expected.LengthSize > 0 then
            coverage.Count DigestPath.TwoBlockPadding |> shouldBeGreaterThan 60

        coverage.Count DigestPath.MultiBlock |> shouldBeGreaterThan 300

    /// `digest` is a pure function of the state: taking it after any prefix of the chunks gives
    /// the host's digest of that prefix, and the same state then continues to the whole
    /// message. This is what lets `EvpDigestCurrent` be answered from the live context without a
    /// copy.
    [<TestCaseSource(nameof algorithms)>]
    let ``taking the digest of a prefix does not disturb the computation`` (algorithm : EvpDigestAlgorithm) : unit =
        HostDigest.require algorithm

        let property (bytes : byte[], chunks : int list) : unit =
            let states = feed algorithm bytes chunks

            for offset, state in states do
                digest state |> shouldEqual (oracle algorithm bytes.[0 .. offset - 1])

            digest (snd (List.last states)) |> shouldEqual (oracle algorithm bytes)

        Check.One (
            Config.QuickThrowOnFailure.WithMaxTest 500,
            Prop.forAll (Arb.fromGen (genCase (expected algorithm))) property
        )

    /// A state is a value: two continuations from one state are independent of each other.
    [<TestCaseSource(nameof algorithms)>]
    let ``a state can be continued in two directions independently`` (algorithm : EvpDigestAlgorithm) : unit =
        HostDigest.require algorithm
        let genMessage = genLength (expected algorithm) >>= genBytes

        let property (prefix : byte[], left : byte[], right : byte[]) : unit =
            let feedAll (bytes : byte[]) (state : EvpDigestState) : EvpDigestState =
                EvpDigestState.update (ImmutableArray.CreateRange bytes) state

            let shared = EvpDigestState.fresh algorithm |> feedAll prefix
            let leftState = feedAll left shared
            let rightState = feedAll right shared

            digest leftState |> shouldEqual (oracle algorithm (Array.append prefix left))
            digest rightState |> shouldEqual (oracle algorithm (Array.append prefix right))
            digest shared |> shouldEqual (oracle algorithm prefix)

        Check.One (
            Config.QuickThrowOnFailure.WithMaxTest 300,
            Prop.forAll (Arb.fromGen (Gen.zip3 genMessage genMessage genMessage)) property
        )
