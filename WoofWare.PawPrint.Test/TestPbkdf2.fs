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

/// PBKDF2 over every modelled digest, against the host.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestPbkdf2 =

    /// RFC 8018's definition, over the host's HMAC-MD5: the BCL offers no PBKDF2 over MD5.
    let private hostMd5 (password : byte[]) (salt : byte[]) (iterations : int) (length : int) : byte[] =
        let mac (message : byte[]) : byte[] = HMACMD5.HashData (password, message)

        let block (index : int) : byte[] =
            let first =
                mac (
                    Array.append
                        salt
                        [|
                            byte (index >>> 24)
                            byte (index >>> 16)
                            byte (index >>> 8)
                            byte index
                        |]
                )

            List.scan (fun link _ -> mac link) first [ 2..iterations ]
            |> List.reduce (Array.map2 (^^^))

        Seq.initInfinite (fun i -> block (i + 1))
        |> Seq.concat
        |> Seq.take length
        |> Seq.toArray

    let private host
        (algorithm : EvpDigestAlgorithm)
        (password : byte[])
        (salt : byte[])
        (iterations : int)
        (length : int)
        : byte[]
        =
        let viaBcl (name : HashAlgorithmName) : byte[] =
            Rfc2898DeriveBytes.Pbkdf2 (password, salt, iterations, name, length)

        match algorithm with
        | EvpDigestAlgorithm.Md5 -> hostMd5 password salt iterations length
        | EvpDigestAlgorithm.Sha1 -> viaBcl HashAlgorithmName.SHA1
        | EvpDigestAlgorithm.Sha256 -> viaBcl HashAlgorithmName.SHA256
        | EvpDigestAlgorithm.Sha384 -> viaBcl HashAlgorithmName.SHA384
        | EvpDigestAlgorithm.Sha512 -> viaBcl HashAlgorithmName.SHA512
        | EvpDigestAlgorithm.Sha3_256 -> viaBcl HashAlgorithmName.SHA3_256
        | EvpDigestAlgorithm.Sha3_384 -> viaBcl HashAlgorithmName.SHA3_384
        | EvpDigestAlgorithm.Sha3_512 -> viaBcl HashAlgorithmName.SHA3_512

    /// Every case of the union, so that a digest cannot be modelled without its PBKDF2 being tested.
    let private algorithms : EvpDigestAlgorithm list =
        FSharpType.GetUnionCases typeof<EvpDigestAlgorithm>
        |> Seq.map (fun case -> FSharpValue.MakeUnion (case, [||]) |> unbox<EvpDigestAlgorithm>)
        |> List.ofSeq

    let private hex (bytes : byte seq) : string =
        Convert.ToHexString(Seq.toArray bytes).ToLowerInvariant ()

    let private derive
        (algorithm : EvpDigestAlgorithm)
        (password : byte[])
        (salt : byte[])
        (iterations : int)
        (length : int)
        : string
        =
        Pbkdf2.derive
            algorithm
            (ImmutableArray.CreateRange password)
            (ImmutableArray.CreateRange salt)
            iterations
            length
        |> hex

    /// RFC 6070's test vectors, except the one of 16777216 iterations.
    [<TestCase("password", "salt", 1, 20, "0c60c80f961f0e71f3a9b524af6012062fe037a6")>]
    [<TestCase("password", "salt", 2, 20, "ea6c014dc72d6f8ccd1ed92ace1d41f0d8de8957")>]
    [<TestCase("password", "salt", 4096, 20, "4b007901b765489abead49d926f721d065a429c1")>]
    [<TestCase("passwordPASSWORDpassword",
               "saltSALTsaltSALTsaltSALTsaltSALTsalt",
               4096,
               25,
               "3d2eec4fe41c849b80c8d83662c0e44a8b291a964cf2f07038")>]
    [<TestCase("pass\000word", "sa\000lt", 4096, 16, "56fa6aa75548099dcc37d7f03425e0c3")>]
    let ``known answers for HMAC-SHA-1``
        (password : string, salt : string, iterations : int, length : int, key : string)
        =
        let password = Text.Encoding.ASCII.GetBytes password
        let salt = Text.Encoding.ASCII.GetBytes salt

        derive EvpDigestAlgorithm.Sha1 password salt iterations length
        |> shouldEqual key

    /// The parts of an implementation the comparison with the host must be seen to reach.
    [<RequireQualifiedAccess>]
    type private Pbkdf2Path =
        | OneIteration
        | ManyIterations
        /// A key that takes several blocks, the last cut short.
        | PartialLastBlock
        /// A key that is a whole number of blocks.
        | WholeBlocks

    let private genBytes : Gen<byte[]> =
        Gen.choose (0, 200)
        >>= fun length -> Gen.arrayOfLength length (Gen.choose (0, 255) |> Gen.map byte)

    [<TestCaseSource(nameof algorithms)>]
    let ``a derived key is the host's`` (algorithm : EvpDigestAlgorithm) : unit =
        HostDigest.require algorithm
        let digestSize = EvpDigestAlgorithm.digestSize algorithm

        let genLength =
            Gen.oneof
                [
                    Gen.choose (1, 4) |> Gen.map (fun blocks -> blocks * digestSize)
                    Gen.choose (1, 200)
                ]

        let genIterations = Gen.oneof [ Gen.constant 1 ; Gen.choose (2, 30) ]

        let property
            (cover : Pbkdf2Path -> unit)
            ((password : byte[], salt : byte[]), (iterations : int, length : int))
            : unit
            =
            derive algorithm password salt iterations length
            |> shouldEqual (hex (host algorithm password salt iterations length))

            cover (
                if iterations = 1 then
                    Pbkdf2Path.OneIteration
                else
                    Pbkdf2Path.ManyIterations
            )

            if length % digestSize = 0 then
                cover Pbkdf2Path.WholeBlocks
            elif length > digestSize then
                cover Pbkdf2Path.PartialLastBlock

        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 300)
                (Arb.fromGen (Gen.zip (Gen.zip genBytes genBytes) (Gen.zip genIterations genLength)))
                property

        for path in
            [
                Pbkdf2Path.OneIteration
                Pbkdf2Path.ManyIterations
                Pbkdf2Path.PartialLastBlock
                Pbkdf2Path.WholeBlocks
            ] do
            coverage.Count path |> shouldBeGreaterThan 30
