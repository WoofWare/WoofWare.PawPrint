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

/// HKDF against the host's.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestHkdf =

    let private hex (bytes : byte seq) : string =
        Convert.ToHexString(Seq.toArray bytes).ToLowerInvariant ()

    let private host (algorithm : DigestAlgorithm) : HashAlgorithmName =
        match algorithm with
        | DigestAlgorithm.Md5 -> HashAlgorithmName.MD5
        | DigestAlgorithm.Sha1 -> HashAlgorithmName.SHA1
        | DigestAlgorithm.Sha256 -> HashAlgorithmName.SHA256
        | DigestAlgorithm.Sha384 -> HashAlgorithmName.SHA384
        | DigestAlgorithm.Sha512 -> HashAlgorithmName.SHA512
        | DigestAlgorithm.Sha3_256 -> HashAlgorithmName.SHA3_256
        | DigestAlgorithm.Sha3_384 -> HashAlgorithmName.SHA3_384
        | DigestAlgorithm.Sha3_512 -> HashAlgorithmName.SHA3_512

    /// Every case of the union, so that a digest cannot be modelled without its HKDF being tested.
    let private algorithms : DigestAlgorithm list =
        FSharpType.GetUnionCases typeof<DigestAlgorithm>
        |> Seq.map (fun case -> FSharpValue.MakeUnion (case, [||]) |> unbox<DigestAlgorithm>)
        |> List.ofSeq

    /// RFC 5869's first and third test cases: the pseudorandom key, then the output.
    [<TestCase("0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b",
               "000102030405060708090a0b0c",
               "f0f1f2f3f4f5f6f7f8f9",
               "077709362c2e32df0ddc3f0dc47bba6390b6c73bb50f9c3122ec844ad7c2b3e5",
               "3cb25f25faacd57a90434f64d0362f2a2d2d0a90cf1a5a4c5db02d56ecc4c5bf34007208d5b887185865")>]
    [<TestCase("0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b",
               "",
               "",
               "19ef24a32c717b167f33a91d6f648bdf96596776afdb6377ac434c1c293ccb04",
               "8da4e775a563c18f715f802a063c5a31b8a11f5c5ee1879ec3454e5f3c738d2d9d201395faa4b61a96c8")>]
    let ``known answers for SHA-256`` (key : string, salt : string, info : string, prk : string, output : string) =
        let bytes (hex : string) : ImmutableArray<byte> =
            ImmutableArray.CreateRange (Convert.FromHexString hex)

        let extracted = Hkdf.extract DigestAlgorithm.Sha256 (bytes salt) (bytes key)
        hex extracted |> shouldEqual prk

        Hkdf.expand DigestAlgorithm.Sha256 extracted (bytes info) (output.Length / 2)
        |> hex
        |> shouldEqual output

    /// The parts of an implementation the comparison with the host must be seen to reach.
    [<RequireQualifiedAccess>]
    type private HkdfPath =
        | NoSalt
        | NoInfo
        /// An output that takes several blocks, the last cut short.
        | PartialLastBlock
        | WholeBlocks

    let private genBytes : Gen<byte[]> =
        Gen.oneof [ Gen.constant 0 ; Gen.choose (1, 200) ]
        >>= fun length -> Gen.arrayOfLength length (Gen.choose (0, 255) |> Gen.map byte)

    [<TestCaseSource(nameof algorithms)>]
    let ``extracted and expanded keys are the host's`` (algorithm : DigestAlgorithm) : unit =
        HostDigest.require algorithm
        let digestSize = DigestAlgorithm.digestSize algorithm

        let genLength =
            Gen.oneof
                [
                    Gen.choose (1, 4) |> Gen.map (fun blocks -> blocks * digestSize)
                    Gen.choose (1, 300)
                    Gen.constant (255 * digestSize)
                ]

        let property (cover : HkdfPath -> unit) ((key : byte[], salt : byte[]), (info : byte[], length : int)) : unit =
            let prk =
                Hkdf.extract algorithm (ImmutableArray.CreateRange salt) (ImmutableArray.CreateRange key)

            hex prk |> shouldEqual (hex (HKDF.Extract (host algorithm, key, salt)))

            Hkdf.expand algorithm prk (ImmutableArray.CreateRange info) length
            |> hex
            |> shouldEqual (hex (HKDF.Expand (host algorithm, Seq.toArray prk, length, info)))

            if salt.Length = 0 then
                cover HkdfPath.NoSalt

            if info.Length = 0 then
                cover HkdfPath.NoInfo

            if length % digestSize = 0 then
                cover HkdfPath.WholeBlocks
            elif length > digestSize then
                cover HkdfPath.PartialLastBlock

        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 300)
                (Arb.fromGen (Gen.zip (Gen.zip genBytes genBytes) (Gen.zip genBytes genLength)))
                property

        for path in
            [
                HkdfPath.NoSalt
                HkdfPath.NoInfo
                HkdfPath.PartialLastBlock
                HkdfPath.WholeBlocks
            ] do
            coverage.Count path |> shouldBeGreaterThan 30
