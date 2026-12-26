namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.Security.Cryptography
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// KBKDF in counter mode over HMAC, which is `SP800108HmacCounterKdf`, against the host's.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestKbkdf =

    let private hex (bytes : byte seq) : string =
        Convert.ToHexString(Seq.toArray bytes).ToLowerInvariant ()

    /// The digests `SP800108HmacCounterKdf` takes.
    let private algorithms : TestCaseData list =
        [
            DigestAlgorithm.Sha1, HashAlgorithmName.SHA1
            DigestAlgorithm.Sha256, HashAlgorithmName.SHA256
            DigestAlgorithm.Sha384, HashAlgorithmName.SHA384
            DigestAlgorithm.Sha512, HashAlgorithmName.SHA512
            DigestAlgorithm.Sha3_256, HashAlgorithmName.SHA3_256
            DigestAlgorithm.Sha3_384, HashAlgorithmName.SHA3_384
            DigestAlgorithm.Sha3_512, HashAlgorithmName.SHA3_512
        ]
        |> List.map (fun (algorithm, name) -> TestCaseData (algorithm, name))

    /// The parts of an implementation the comparison with the host must be seen to reach.
    [<RequireQualifiedAccess>]
    type private KbkdfPath =
        | NoKey
        | NoLabel
        | NoContext
        /// An output that takes several blocks, the last cut short.
        | PartialLastBlock
        | WholeBlocks

    let private genBytes : Gen<byte[]> =
        Gen.oneof [ Gen.constant 0 ; Gen.choose (1, 200) ]
        >>= fun length -> Gen.arrayOfLength length (Gen.choose (0, 255) |> Gen.map byte)

    [<TestCaseSource(nameof algorithms)>]
    let ``derived keys are the host's`` (algorithm : DigestAlgorithm, name : HashAlgorithmName) : unit =
        HostDigest.require algorithm
        let digestSize = DigestAlgorithm.digestSize algorithm

        let genLength =
            Gen.oneof
                [
                    Gen.choose (1, 4) |> Gen.map (fun blocks -> blocks * digestSize)
                    Gen.choose (1, 300)
                    // The counter goes past one byte.
                    Gen.choose (256 * digestSize, 258 * digestSize)
                ]

        let property
            (cover : KbkdfPath -> unit)
            ((key : byte[], label : byte[]), (context : byte[], length : int))
            : unit
            =
            Kbkdf.derive
                algorithm
                (ImmutableArray.CreateRange key)
                (ImmutableArray.CreateRange label)
                (ImmutableArray.CreateRange context)
                length
            |> hex
            |> shouldEqual (hex (SP800108HmacCounterKdf.DeriveBytes (key, name, label, context, length)))

            if key.Length = 0 then
                cover KbkdfPath.NoKey

            if label.Length = 0 then
                cover KbkdfPath.NoLabel

            if context.Length = 0 then
                cover KbkdfPath.NoContext

            if length % digestSize = 0 then
                cover KbkdfPath.WholeBlocks
            elif length > digestSize then
                cover KbkdfPath.PartialLastBlock

        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 300)
                (Arb.fromGen (Gen.zip (Gen.zip genBytes genBytes) (Gen.zip genBytes genLength)))
                property

        for path in
            [
                KbkdfPath.NoKey
                KbkdfPath.NoLabel
                KbkdfPath.NoContext
                KbkdfPath.PartialLastBlock
                KbkdfPath.WholeBlocks
            ] do
            coverage.Count path |> shouldBeGreaterThan 30
