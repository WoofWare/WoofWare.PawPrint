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

/// HMAC over every modelled digest, against the host's implementation of the same function.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestHmacState =

    /// One of a standard's test cases.
    type private KnownAnswer =
        {
            Key : byte[]
            Message : byte[]
            Mac : string
        }

    /// What a test needs to know of an algorithm, stated independently of the implementation.
    type private Expected =
        {
            Host : byte[] -> byte[] -> byte[]
            /// Bytes in a block of the digest, beyond which a key is replaced by its digest.
            BlockSize : int
            KnownAnswers : KnownAnswer list
        }

    let private ascii (s : string) : byte[] = Text.Encoding.ASCII.GetBytes s

    let private expected (algorithm : EvpDigestAlgorithm) : Expected =
        // Test cases 2 ("Jefe"), 3 (0xaa and 0xdd) and 6 (a key longer than the block), which RFC
        // 2202 and RFC 4231 state for each algorithm.
        let knownAnswers (keyLength : int) (longKey : int) (jefe : string) (repeated : string) (hashed : string) =
            [
                {
                    Key = ascii "Jefe"
                    Message = ascii "what do ya want for nothing?"
                    Mac = jefe
                }
                {
                    Key = Array.create keyLength 0xAAuy
                    Message = Array.create 50 0xDDuy
                    Mac = repeated
                }
                {
                    Key = Array.create longKey 0xAAuy
                    Message = ascii "Test Using Larger Than Block-Size Key - Hash Key First"
                    Mac = hashed
                }
            ]

        match algorithm with
        | EvpDigestAlgorithm.Md5 ->
            {
                Host = fun key message -> HMACMD5.HashData (key, message)
                BlockSize = 64
                KnownAnswers =
                    knownAnswers
                        16
                        80
                        "750c783e6ab0b503eaa86e310a5db738"
                        "56be34521d144c88dbb8c733f0e8b3f6"
                        "6b1ab7fe4bd7bf8f0b62e6ce61b9d0cd"
            }
        | EvpDigestAlgorithm.Sha1 ->
            {
                Host = fun key message -> HMACSHA1.HashData (key, message)
                BlockSize = 64
                KnownAnswers =
                    knownAnswers
                        20
                        80
                        "effcdf6ae5eb2fa2d27416d5f184df9c259a7c79"
                        "125d7342b9ac11cd91a39af48aa17b4f63f175d3"
                        "aa4ae5e15272d00e95705637ce8a3b55ed402112"
            }
        | EvpDigestAlgorithm.Sha256 ->
            {
                Host = fun key message -> HMACSHA256.HashData (key, message)
                BlockSize = 64
                KnownAnswers =
                    knownAnswers
                        20
                        131
                        "5bdcc146bf60754e6a042426089575c75a003f089d2739839dec58b964ec3843"
                        "773ea91e36800e46854db8ebd09181a72959098b3ef8c122d9635514ced565fe"
                        "60e431591ee0b67f0d8a26aacbf5b77f8e0bc6213728c5140546040f0ee37f54"
            }
        | EvpDigestAlgorithm.Sha384 ->
            {
                Host = fun key message -> HMACSHA384.HashData (key, message)
                BlockSize = 128
                KnownAnswers =
                    knownAnswers
                        20
                        131
                        "af45d2e376484031617f78d2b58a6b1b9c7ef464f5a01b47e42ec3736322445e8e2240ca5e69e2c78b3239ecfab21649"
                        "88062608d3e6ad8a0aa2ace014c8a86f0aa635d947ac9febe83ef4e55966144b2a5ab39dc13814b94e3ab6e101a34f27"
                        "4ece084485813e9088d2c63a041bc5b44f9ef1012a2b588f3cd11f05033ac4c60c2ef6ab4030fe8296248df163f44952"
            }
        | EvpDigestAlgorithm.Sha512 ->
            {
                Host = fun key message -> HMACSHA512.HashData (key, message)
                BlockSize = 128
                KnownAnswers =
                    knownAnswers
                        20
                        131
                        "164b7a7bfcf819e2e395fbe73b56e0a387bd64222e831fd610270cd7ea2505549758bf75c05a994a6d034f65f8f0e6fdcaeab1a34d4a6b4b636e070a38bce737"
                        "fa73b0089d56a284efb0f0756c890be9b1b5dbdd8ee81a3655f83e33b2279d39bf3e848279a722c806b485a47e67c807b946a337bee8942674278859e13292fb"
                        "80b24263c7c1a3ebb71493c1dd7be8b49b46d1f41b4aeec1121b013783f8f3526b56d037e05f2598bd0fd2215d6a1e5295e64f73f63f0aec8b915a985d786598"
            }
        | EvpDigestAlgorithm.Sha3_256 ->
            {
                Host = fun key message -> HMACSHA3_256.HashData (key, message)
                BlockSize = 136
                // The RFCs predate SHA-3. `TestSha3` has recorded answers.
                KnownAnswers = []
            }
        | EvpDigestAlgorithm.Sha3_384 ->
            {
                Host = fun key message -> HMACSHA3_384.HashData (key, message)
                BlockSize = 104
                // The RFCs predate SHA-3. `TestSha3` has recorded answers.
                KnownAnswers = []
            }
        | EvpDigestAlgorithm.Sha3_512 ->
            {
                Host = fun key message -> HMACSHA3_512.HashData (key, message)
                BlockSize = 72
                // The RFCs predate SHA-3. `TestSha3` has recorded answers.
                KnownAnswers = []
            }

    /// Every case of the union, so that a digest cannot be modelled without its HMAC being tested.
    let private algorithms : EvpDigestAlgorithm list =
        FSharpType.GetUnionCases typeof<EvpDigestAlgorithm>
        |> Seq.map (fun case -> FSharpValue.MakeUnion (case, [||]) |> unbox<EvpDigestAlgorithm>)
        |> List.ofSeq

    let private hex (bytes : byte seq) : string =
        Convert.ToHexString(Seq.toArray bytes).ToLowerInvariant ()

    let private create (algorithm : EvpDigestAlgorithm) (key : byte[]) : HmacState =
        HmacState.create algorithm (ImmutableArray.CreateRange key)

    let private feed (bytes : byte[]) (state : HmacState) : HmacState =
        HmacState.update (ImmutableArray.CreateRange bytes) state

    let private mac (state : HmacState) : string = hex (HmacState.mac state)

    [<TestCaseSource(nameof algorithms)>]
    let ``known answers`` (algorithm : EvpDigestAlgorithm) : unit =
        let expected = expected algorithm

        for case in expected.KnownAnswers do
            create algorithm case.Key |> feed case.Message |> mac |> shouldEqual case.Mac
            hex (expected.Host case.Key case.Message) |> shouldEqual case.Mac

    /// The parts of an implementation the comparison with the host must be seen to reach.
    [<RequireQualifiedAccess>]
    type private HmacPath =
        | EmptyKey
        /// A key padded with zeros to a block.
        | PaddedKey
        /// A key of exactly one block, which is used as it is.
        | WholeBlockKey
        /// A key replaced by its digest.
        | HashedKey

    let private genBytes (length : Gen<int>) : Gen<byte[]> =
        length
        >>= fun length -> Gen.arrayOfLength length (Gen.choose (0, 255) |> Gen.map byte)

    let private genKey (blockSize : int) : Gen<byte[]> =
        Gen.frequency
            [
                1, Gen.constant 0
                2, Gen.constant blockSize
                2, Gen.elements [ blockSize - 1 ; blockSize + 1 ]
                4, Gen.choose (1, 3 * blockSize)
            ]
        |> genBytes

    let private genMessage : Gen<byte[]> = Gen.choose (0, 400) |> genBytes

    /// The message in two pieces covers `HmacState`'s part in chunking; `TestEvpDigestState` covers
    /// the digest's. A state is used three times: for the MAC of the first piece, to continue to the
    /// second, and to start again.
    [<TestCaseSource(nameof algorithms)>]
    let ``every use of a state agrees with the host`` (algorithm : EvpDigestAlgorithm) : unit =
        HostDigest.require algorithm
        let expected = expected algorithm

        let property (cover : HmacPath -> unit) (key : byte[], first : byte[], second : byte[]) : unit =
            let fresh = create algorithm key
            mac fresh |> shouldEqual (hex (expected.Host key [||]))

            let prefix = feed first fresh
            mac prefix |> shouldEqual (hex (expected.Host key first))

            let whole = feed second prefix
            mac whole |> shouldEqual (hex (expected.Host key (Array.append first second)))

            HmacState.restart whole
            |> feed second
            |> mac
            |> shouldEqual (hex (expected.Host key second))

            cover (
                if key.Length = 0 then
                    HmacPath.EmptyKey
                elif key.Length < expected.BlockSize then
                    HmacPath.PaddedKey
                elif key.Length = expected.BlockSize then
                    HmacPath.WholeBlockKey
                else
                    HmacPath.HashedKey
            )

        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 500)
                (Arb.fromGen (Gen.zip3 (genKey expected.BlockSize) genMessage genMessage))
                property

        for path in
            [
                HmacPath.EmptyKey
                HmacPath.PaddedKey
                HmacPath.WholeBlockKey
                HmacPath.HashedKey
            ] do
            coverage.Count path |> shouldBeGreaterThan 20

    let private handle : HmacCtxHandle = HmacCtxHandle 7L

    [<Test>]
    let ``a finalised context refuses everything but a reset`` () : unit =
        let key = ascii "key"
        let message = ImmutableArray.CreateRange (ascii "message")

        let _, finalised =
            HmacContext.Running (create EvpDigestAlgorithm.Sha256 key)
            |> HmacContext.update "update" handle message
            |> HmacContext.finalise "final" handle

        let refused (operation : string) (f : unit -> unit) : unit =
            let exn = Assert.Throws<Exception> (fun () -> f ())
            exn.Message |> shouldContainText operation
            exn.Message |> shouldContainText (string<HmacCtxHandle> handle)

        refused
            "CryptoNative_HmacUpdate"
            (fun () ->
                HmacContext.update "CryptoNative_HmacUpdate" handle message finalised
                |> ignore<HmacContext>
            )

        refused
            "CryptoNative_HmacFinal"
            (fun () ->
                HmacContext.finalise "CryptoNative_HmacFinal" handle finalised
                |> ignore<ImmutableArray<byte> * HmacContext>
            )

        let answer, _ =
            HmacContext.reset finalised
            |> HmacContext.update "update" handle message
            |> HmacContext.finalise "final" handle

        hex answer |> shouldEqual (hex (HMACSHA256.HashData (key, ascii "message")))
