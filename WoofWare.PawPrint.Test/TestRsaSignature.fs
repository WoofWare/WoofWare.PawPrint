namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.Globalization
open System.Numerics
open System.Security.Cryptography
open System.Text
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// RSA signatures. The host's `RSA` is one oracle. The other is what real .NET 10 and 11 were measured to answer on Linux
/// over OpenSSL 1.1.1w, 3.0.2, 3.0.22, 3.5.10 and 3.6.5, which all gave the same signatures and the same verdicts.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestRsaSignature =

    let private parse (hex : string) : BigInteger =
        BigInteger.Parse ("0" + hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture)

    /// The private key with these primes and the public exponent `e`.
    let private ofPrimes (p : BigInteger) (q : BigInteger) (e : BigInteger) : RsaPrivateKey =
        let one = BigInteger.One

        let rec inverse (a : BigInteger, x : BigInteger) (b : BigInteger, y : BigInteger) : BigInteger =
            if b.IsZero then
                x
            else
                inverse (b, y) (a % b, x - a / b * y)

        let inverseMod (n : BigInteger) (a : BigInteger) : BigInteger =
            let x = inverse (a % n, one) (n, BigInteger.Zero)
            (x % n + n) % n

        let lambda =
            (p - one) * (q - one) / BigInteger.GreatestCommonDivisor (p - one, q - one)

        let d = inverseMod lambda e

        {
            Public =
                {
                    Modulus = p * q
                    PublicExponent = e
                }
            Exponent = d
            P = p
            Q = q
            DP = d % (p - one)
            DQ = d % (q - one)
            InverseQ = inverseMod p q
        }

    let private get (result : Result<ImmutableArray<byte>, RsaSigningFailure>) : ImmutableArray<byte> =
        match result with
        | Ok signature -> signature
        | Error failure -> failwith $"No signature: %O{failure}"

    let private f4 = BigInteger 65537

    /// Primes, by the bits in their product, and the SHA-256 of the PSS signature by that key of the SHA-256 of
    /// "message", with a salt of 32 bytes that are all 's'.
    let private keys : (int * (string * string * string)) list =
        [
            1024,
            ("E221EE6E99DBCF2405E43518E1A1C8E67061D352739B298C038897AB93601470E268609BCA7969678C1DB41F70883EFFC87EEABA089720BCE7CB9BC2AE42C83D",
             "E12B48D817D9E65E6C16E7C362C11C1BBAF84CCADBCDB2377F329EA9BF8033900A34A2EF31641290D66838626F1CD87D26085A76ECD32642C5DC8B5116EF7DC1",
             "c871ff5756efb68a6d8bd041ae199efb3d64ee14c0f4bf2899ed6d62485c40a9")
            1025,
            ("1BD8D0FF58FCF8C64B2391D76AAA3E70F5FE5FD923218D2736CC1BAFFAF666351641B07CF645ED62AF5CD091FF543B03430EC148DE560C7090B0A45EA6B6BDBE3",
             "E36905AFA24AFF28378971343B6ECD440C6F402BCD7018B531A4970A4E34375B8332233F2F75D36560606A903401A1E4A6EB04F5D16E3968C22E74F685E3ED3B",
             "824675121784ff805a1ae4e06679b8107255817cf5606c9856df6cde15b1c824")
            1031,
            ("E79666C6A74529EDE75317827FE202EEAB2E4E79A10117F042AE1321D614FD2A97E668D1B9894BAD694C2EDA9620DDC92058289913D4C8049B497B4EAC7848445",
             "623D487B92FFF89EACD52FE2171FE24EBED6F68AF1D4DBA11DF4788A399E80218383F146C02C6D5569D26CED95BCD3CC010858E753F1E4A3C2328FB7FD32D348D",
             "368cfc43619bdff519d43e1177c30b145c41a9590d913a30abdec6964cec6404")
        ]

    let private keyOf (bits : int) : RsaPrivateKey =
        let p, q, _ = keys |> List.find (fst >> (=) bits) |> snd
        ofPrimes (parse p) (parse q) f4

    let private key : RsaPrivateKey = keyOf 1024

    let private ofBytes (bytes : byte[]) : ImmutableArray<byte> = ImmutableArray.CreateRange bytes

    let private sha256 (bytes : byte seq) : string =
        bytes
        |> Seq.toArray
        |> SHA256.HashData
        |> Convert.ToHexString
        |> (fun s -> s.ToLowerInvariant ())

    let private hashOf (algorithm : DigestAlgorithm) (bytes : byte[]) : ImmutableArray<byte> =
        DigestState.fresh algorithm
        |> DigestState.update (ofBytes bytes)
        |> DigestState.digest

    let private message : byte[] = Encoding.ASCII.GetBytes "message"

    /// The SHA-256 of the PKCS#1 signature of "message" by the key of 1024 bits.
    let private recorded : TestCaseData list =
        [
            DigestAlgorithm.Md5, "1d597481f85216fda987d33c520235fd4365363f8b0a860d81a5aba574ffcb4a"
            DigestAlgorithm.Sha1, "9bd26f3ee34ceb629cd115bfd72dbb5782cd64579f4aebc9808a3d427967965d"
            DigestAlgorithm.Sha256, "140f328776cd2ecddc46285e4fd115ed16bd6e9b41c37e842c9f72dbed185071"
            DigestAlgorithm.Sha384, "1db5ccb2fbd3a48b7b0976de5ddb10b1daadaa64285cfe93b5892b4630bfaa41"
            DigestAlgorithm.Sha512, "26b3bc57fc125ba31904123dcb2c69be7151d4afd6b0d26f55dea147a4d1793e"
            DigestAlgorithm.Sha3_256, "69a8053e96ecab9f62e7f6f425d770de60f67f768be21ba91d928c5d7be9cc69"
            DigestAlgorithm.Sha3_384, "c9c3108dd1f029041acf9307a04e6b133eb7864b0d9e61674dcb093ef7d16080"
            DigestAlgorithm.Sha3_512, "6e0852d0d4c0c3a0ca910e634c76676e16c9108cc5ccea54ef36c32379bc8331"
        ]
        |> List.map (fun (algorithm, signature) -> TestCaseData (algorithm, signature))

    [<TestCaseSource(nameof recorded)>]
    let ``PKCS#1 signatures are the recorded ones`` (algorithm : DigestAlgorithm, expected : string) : unit =
        let hash = hashOf algorithm message
        let signature = RsaSignature.signPkcs1 algorithm hash key |> get
        sha256 signature |> shouldEqual expected

        RsaSignature.verify algorithm RsaSignatureScheme.Pkcs1 hash signature key.Public
        |> shouldEqual true

    let private bitLengths : int list = List.map fst keys

    /// The encoding of a modulus of 1025 bits is a byte shorter than the modulus.
    [<TestCaseSource(nameof bitLengths)>]
    let ``PSS signatures are the recorded ones`` (bits : int) : unit =
        let key = keyOf bits
        RsaPublicKey.bits key.Public |> shouldEqual bits
        let hash = hashOf DigestAlgorithm.Sha256 message
        let salt = ofBytes (Array.create 32 (byte<char> 's'))

        let signature = RsaSignature.signPss DigestAlgorithm.Sha256 hash salt key |> get

        let _, _, expected = keys |> List.find (fst >> (=) bits) |> snd
        sha256 signature |> shouldEqual expected

        RsaSignature.verify DigestAlgorithm.Sha256 RsaSignatureScheme.Pss hash signature key.Public
        |> shouldEqual true

    let private config : Config = Config.QuickThrowOnFailure.WithMaxTest 40

    let private hostAlgorithms : (DigestAlgorithm * HashAlgorithmName) list =
        [
            DigestAlgorithm.Sha1, HashAlgorithmName.SHA1
            DigestAlgorithm.Sha256, HashAlgorithmName.SHA256
            DigestAlgorithm.Sha384, HashAlgorithmName.SHA384
            DigestAlgorithm.Sha512, HashAlgorithmName.SHA512
        ]

    /// 2048 bits, so that there is room for PSS with SHA-512.
    [<Test>]
    let ``the host and PawPrint accept each other's signatures`` () : unit =
        use rsa = RSA.Create 2048

        let key =
            rsa.ExportPkcs8PrivateKey ()
            |> ofBytes
            |> RsaPrivateKey.tryOfPkcs8
            |> Option.get

        let property ((algorithm : DigestAlgorithm, name : HashAlgorithmName), seed : byte[]) : unit =
            let size = DigestAlgorithm.digestSize algorithm
            let hash = hashOf algorithm seed
            let hostHash = Seq.toArray hash
            let salt = hashOf algorithm (Array.append seed [| 1uy |])
            salt.Length |> shouldEqual size

            let pkcs1 = RsaSignature.signPkcs1 algorithm hash key |> get

            Seq.toArray pkcs1
            |> shouldEqual (rsa.SignHash (hostHash, name, RSASignaturePadding.Pkcs1))

            let pss = RsaSignature.signPss algorithm hash salt key |> get

            rsa.VerifyHash (hostHash, Seq.toArray pss, name, RSASignaturePadding.Pss)
            |> shouldEqual true

            let hostPss = rsa.SignHash (hostHash, name, RSASignaturePadding.Pss)

            RsaSignature.verify algorithm RsaSignatureScheme.Pss hash (ofBytes hostPss) key.Public
            |> shouldEqual true

            // One bit wrong, in the signature or in the hash.
            let flip (bytes : byte[]) : ImmutableArray<byte> =
                let i = int<byte> seed.[0] % bytes.Length
                Array.updateAt i (bytes.[i] ^^^ 1uy) bytes |> ofBytes

            for scheme, good in
                [
                    RsaSignatureScheme.Pkcs1, Seq.toArray pkcs1
                    RsaSignatureScheme.Pss, hostPss
                ] do
                RsaSignature.verify algorithm scheme hash (flip good) key.Public
                |> shouldEqual false

                RsaSignature.verify algorithm scheme (flip hostHash) (ofBytes good) key.Public
                |> shouldEqual false

        let gen =
            Gen.zip (Gen.elements hostAlgorithms) (Gen.arrayOfLength 16 (Gen.choose (0, 255) |> Gen.map byte<int>))

        Check.One (config, Prop.forAll (Arb.fromGen gen) property)

    /// The number that `encoded` makes, to the private exponent, as a signature.
    let private signRaw (encoded : byte[]) : byte[] =
        encoded.Length |> shouldEqual 128

        let i =
            BigInteger (ReadOnlySpan<byte> encoded, isUnsigned = true, isBigEndian = true)

        let signed =
            (RsaPrivateKey.operation key i |> Option.get).ToByteArray (isUnsigned = true, isBigEndian = true)

        Array.append (Array.zeroCreate (128 - signed.Length)) signed

    let private digestInfo (prefix : string) (hash : byte[]) : byte[] =
        Array.append (Convert.FromHexString prefix) hash

    let private sha256Prefix = "3031300D060960864801650304020105000420"

    /// EMSA-PKCS1-v1_5 of `contents` in 128 bytes.
    let private pkcs1 (contents : byte[]) : byte[] =
        Array.concat
            [
                [| 0uy ; 1uy |]
                Array.create (125 - contents.Length) 0xFFuy
                [| 0uy |]
                contents
            ]

    /// EMSA-PSS with SHA-256 in 128 bytes, by the host's SHA-256. `padding` comes before the salt.
    let private pss (padding : byte[]) (salt : byte[]) (trailer : byte) (hash : byte[]) : byte[] =
        let inner = SHA256.HashData (Array.concat [ Array.zeroCreate 8 ; hash ; salt ])
        let block = Array.append padding salt
        block.Length |> shouldEqual 95

        let mask =
            Array.concat
                [
                    for i in 0uy .. 2uy do
                        SHA256.HashData (Array.append inner [| 0uy ; 0uy ; 0uy ; i |])
                ]

        let masked = Array.map2 (^^^) block (Array.truncate 95 mask)
        masked.[0] <- masked.[0] &&& 0x7Fuy
        Array.concat [ masked ; inner ; [| trailer |] ]

    let private pssPadding (saltLength : int) : byte[] =
        Array.append (Array.zeroCreate (94 - saltLength)) [| 1uy |]

    /// Each signature of the SHA-256 of "message" with whether it was accepted.
    let private measured : TestCaseData list =
        let hash = SHA256.HashData message
        let info = digestInfo sha256Prefix hash
        let good = pkcs1 info
        let salt = Array.create 32 7uy
        let goodPss = signRaw (pss (pssPadding 32) salt 0xBCuy hash)

        let modulus = key.Public.Modulus.ToByteArray (isUnsigned = true, isBigEndian = true)

        let plusModulus (signature : byte[]) : byte[] =
            let i =
                BigInteger (ReadOnlySpan<byte> signature, isUnsigned = true, isBigEndian = true)

            (i + key.Public.Modulus).ToByteArray (isUnsigned = true, isBigEndian = true)

        let pkcs1Cases =
            [
                "good", signRaw good, true
                "first byte of the block 1", signRaw (Array.updateAt 0 1uy good), false
                "a block of type 2", signRaw (Array.updateAt 1 2uy good), false
                "a wrong byte of padding", signRaw (Array.updateAt 20 0xFEuy good), false
                "eight fewer bytes of padding, and as many after",
                signRaw (
                    Array.concat
                        [
                            [| 0uy ; 1uy |]
                            Array.create (125 - info.Length - 8) 0xFFuy
                            [| 0uy |]
                            info
                            Array.zeroCreate 8
                        ]
                ),
                false
                "a byte after the hash", signRaw (pkcs1 (Array.append info [| 0uy |])), false
                "nothing but padding", signRaw (Array.concat [ [| 0uy ; 1uy |] ; Array.create 126 0xFFuy ]), false
                "the hash alone", signRaw (pkcs1 hash), false
                "SHA3-256's identifier",
                signRaw (pkcs1 (digestInfo "3031300D060960864801650304020805000420" hash)),
                false
                "an identifier without parameters",
                signRaw (pkcs1 (digestInfo "302F300B06096086480165030402010420" hash)),
                false
                "a length in more bytes than it needs",
                signRaw (pkcs1 (digestInfo "308131300D060960864801650304020105000420" hash)),
                false
                "a byte too few", Array.tail (signRaw good), false
                "a zero before it", Array.append [| 0uy |] (signRaw good), false
                "the modulus added", plusModulus (signRaw good), false
                "nothing", [||], false
                "the modulus", modulus, false
                "all ones", Array.create 128 0xFFuy, false
                "zero", Array.zeroCreate 128, false
                "one", Array.append (Array.zeroCreate 127) [| 1uy |], false
            ]
            |> List.map (fun (name, signature, accepted) -> RsaSignatureScheme.Pkcs1, name, signature, accepted)

        let pssCases =
            [
                "good", goodPss, true
                for length in [ 0 ; 1 ; 20 ; 31 ; 33 ; 62 ] do
                    $"a salt of %d{length} bytes",
                    signRaw (pss (pssPadding length) (Array.create length 7uy) 0xBCuy hash),
                    false
                "another trailer", signRaw (pss (pssPadding 32) salt 0xBBuy hash), false
                "a 2 before the salt", signRaw (pss (Array.updateAt 62 2uy (pssPadding 32)) salt 0xBCuy hash), false
                "a 1 in the padding", signRaw (pss (Array.updateAt 5 1uy (pssPadding 32)) salt 0xBCuy hash), false
                "a zero before it", Array.append [| 0uy |] goodPss, false
                "the modulus added", plusModulus goodPss, false
                "nothing", [||], false
                "the modulus", modulus, false
                "zero", Array.zeroCreate 128, false
            ]
            |> List.map (fun (name, signature, accepted) -> RsaSignatureScheme.Pss, name, signature, accepted)

        pkcs1Cases @ pssCases
        |> List.map (fun (scheme, name, signature, accepted) ->
            TestCaseData(scheme, signature, accepted).SetArgDisplayNames ($"%O{scheme}, %s{name}")
        )

    [<TestCaseSource(nameof measured)>]
    let ``a signature is accepted when it is encoded as it should be``
        (scheme : RsaSignatureScheme, signature : byte[], accepted : bool)
        : unit
        =
        RsaSignature.verify
            DigestAlgorithm.Sha256
            scheme
            (hashOf DigestAlgorithm.Sha256 message)
            (ofBytes signature)
            key.Public
        |> shouldEqual accepted

    /// Signs one hash after another until a signature starts with a zero.
    [<Test>]
    let ``a zero that a signature starts with cannot be left out`` () : unit =
        let algorithm = DigestAlgorithm.Sha256
        let salt = ofBytes (Array.create 32 7uy)

        for scheme, sign in
            [
                RsaSignatureScheme.Pkcs1, (fun hash -> RsaSignature.signPkcs1 algorithm hash key)
                RsaSignatureScheme.Pss, (fun hash -> RsaSignature.signPss algorithm hash salt key)
            ] do
            let hash, signature =
                Seq.initInfinite (fun i ->
                    let hash = hashOf algorithm (BitConverter.GetBytes i)
                    hash, get (sign hash)
                )
                |> Seq.find (fun (_, signature) -> signature.[0] = 0uy)

            RsaSignature.verify algorithm scheme hash signature key.Public
            |> shouldEqual true

            RsaSignature.verify algorithm scheme hash (signature.RemoveAt 0) key.Public
            |> shouldEqual false

    /// Takes a PSS signature apart, sets a bit of the encoding that must be zero, and signs that.
    [<TestCase(1024, 0x80uy)>]
    // Here the first byte is one that the encoding does not reach, and must be zero.
    [<TestCase(1025, 0x01uy)>]
    let ``a bit above a PSS encoding must be zero`` (bits : int, bit : byte) : unit =
        let algorithm = DigestAlgorithm.Sha256
        let key = keyOf bits
        let hash = hashOf algorithm message

        let toInteger (bytes : byte[]) : BigInteger =
            BigInteger (ReadOnlySpan<byte> bytes, isUnsigned = true, isBigEndian = true)

        let toBytes (i : BigInteger) : byte[] =
            let bytes = i.ToByteArray (isUnsigned = true, isBigEndian = true)
            Array.append (Array.zeroCreate (RsaPublicKey.size key.Public - bytes.Length)) bytes

        let changed =
            Seq.initInfinite (fun i ->
                let salt = hashOf algorithm (BitConverter.GetBytes i)
                let signature = RsaSignature.signPss algorithm hash salt key |> get

                let encoded =
                    signature
                    |> Seq.toArray
                    |> toInteger
                    |> RsaPublicKey.operation key.Public
                    |> Option.get
                    |> toBytes

                encoded.[0] &&& bit |> shouldEqual 0uy
                Array.updateAt 0 (encoded.[0] ||| bit) encoded |> toInteger
            )
            // It has to be a number that can be signed.
            |> Seq.find (fun encoded -> encoded < key.Public.Modulus)

        let signature =
            RsaPrivateKey.operation key changed |> Option.get |> toBytes |> ofBytes

        RsaSignature.verify algorithm RsaSignatureScheme.Pss hash signature key.Public
        |> shouldEqual false

    /// The least modulus that each digest can be signed with, in bits, and one that is too small.
    [<Test>]
    let ``a key can be too small`` () : unit =
        for scheme, algorithm, tooSmall, enough in
            [
                RsaSignatureScheme.Pkcs1, DigestAlgorithm.Sha256, 488, 496
                RsaSignatureScheme.Pkcs1, DigestAlgorithm.Sha384, 512, 768
                RsaSignatureScheme.Pss, DigestAlgorithm.Sha256, 520, 522
                RsaSignatureScheme.Pss, DigestAlgorithm.Sha512, 1033, 1040
                RsaSignatureScheme.Pss, DigestAlgorithm.Sha3_512, 1031, 2048
            ] do
            for bits, expected in [ tooSmall, false ; enough, true ] do
                let key =
                    {
                        Modulus = BigInteger.Pow (BigInteger 2, bits - 1) + BigInteger.One
                        PublicExponent = f4
                    }

                RsaSignature.hasRoom algorithm scheme key |> shouldEqual expected
                let hash = hashOf algorithm message
                let signature = ofBytes (Array.zeroCreate<byte> (RsaPublicKey.size key))
                RsaSignature.verify algorithm scheme hash signature key |> shouldEqual false

    [<Test>]
    let ``what cannot be signed is refused`` () : unit =
        let hash = hashOf DigestAlgorithm.Sha512 message
        let sha256 = DigestAlgorithm.Sha256
        let salt (length : int) : ImmutableArray<byte> = ofBytes (Array.create length 7uy)
        let short = hash.RemoveRange (31, 33)

        for hash in [ short ; hash.RemoveRange (33, 31) ; ImmutableArray<byte>.Empty ] do
            RsaSignature.signPkcs1 sha256 hash key
            |> shouldEqual (Error RsaSigningFailure.WrongHashLength)

            RsaSignature.signPss sha256 hash (salt 32) key
            |> shouldEqual (Error RsaSigningFailure.WrongHashLength)

        // 1024 bits are too few for PSS with SHA-512, and enough for PKCS#1.
        RsaSignature.signPss DigestAlgorithm.Sha512 hash (salt 64) key
        |> shouldEqual (Error RsaSigningFailure.KeyTooSmall)

        (RsaSignature.signPkcs1 DigestAlgorithm.Sha512 hash key |> get).Length
        |> shouldEqual 128

        // A salt of another length would make a signature that is not accepted.
        for length in [ 0 ; 31 ; 33 ] do
            Assert.Throws<ArgumentException> (fun () ->
                RsaSignature.signPss sha256 (hash.Slice (0, 32)) (salt length) key
                |> ignore<Result<ImmutableArray<byte>, RsaSigningFailure>>
            )
            |> ignore<ArgumentException>

    [<Test>]
    let ``the public operation takes numbers below the modulus`` () : unit =
        let key = key.Public
        let operation (i : BigInteger) : bool = (RsaPublicKey.operation key i).IsSome
        operation BigInteger.Zero |> shouldEqual true
        operation (key.Modulus - BigInteger.One) |> shouldEqual true
        operation key.Modulus |> shouldEqual false
        operation BigInteger.MinusOne |> shouldEqual false

    let private smallPrimes : int list =
        [ 3..2..2000 ]
        |> List.filter (fun n -> Seq.forall (fun d -> d * d > n || n % d <> 0) (seq { 3..2..45 }))

    [<Test>]
    let ``the private operation is the private exponent's, for a key whose primes are prime`` () : unit =
        let odd = Gen.choose (1, 1000) |> Gen.map (fun n -> 2 * n + 1)

        let gen =
            gen {
                let! p = Gen.frequency [ 3, Gen.elements smallPrimes ; 1, odd ]
                let! q = Gen.frequency [ 3, Gen.elements smallPrimes ; 1, odd ]
                let! e = odd
                let! i = Gen.choose (0, p * q - 1)
                return BigInteger p, BigInteger q, BigInteger e, BigInteger i
            }
            |> Gen.filter (fun (p, q, e, _) ->
                let coprime (a : BigInteger) (b : BigInteger) =
                    (BigInteger.GreatestCommonDivisor (a, b)).IsOne

                coprime p q && coprime e (p - BigInteger.One) && coprime e (q - BigInteger.One)
            )

        let isPrime (n : BigInteger) : bool =
            List.contains (int<BigInteger> n) smallPrimes

        let property (p : BigInteger, q : BigInteger, e : BigInteger, i : BigInteger) : unit =
            let key = ofPrimes p q e
            RsaPrivateKey.check key |> shouldEqual (Ok ())

            let expected =
                if isPrime p && isPrime q then
                    Some (BigInteger.ModPow (i, key.Exponent, key.Public.Modulus))
                else
                    None

            RsaPrivateKey.operation key i |> shouldEqual expected

        Check.One (config.WithMaxTest 1000, Prop.forAll (Arb.fromGen gen) property)

        // Composite, although it passes the strong test to the base 2, as every number does that is one less than
        // a prime power of 2.
        let mersenne = BigInteger.Pow (BigInteger 2, 509) - BigInteger.One
        let withMersenne = ofPrimes mersenne (BigInteger 7919) f4
        RsaPrivateKey.check withMersenne |> shouldEqual (Ok ())
        RsaPrivateKey.operation withMersenne (BigInteger 3) |> shouldEqual None

        // An even prime, and with it an even modulus.
        let withTwo = ofPrimes (BigInteger 7) (BigInteger 2) (BigInteger 5)
        RsaPrivateKey.check withTwo |> shouldEqual (Ok ())
        RsaPrivateKey.operation withTwo (BigInteger 3) |> shouldEqual None

        // Nor is either signed with.
        for key in [ withMersenne ; ofPrimes mersenne (BigInteger 2) (BigInteger 5) ] do
            RsaSignature.signPkcs1 DigestAlgorithm.Sha256 (hashOf DigestAlgorithm.Sha256 message) key
            |> shouldEqual (Error RsaSigningFailure.PrimesNotOddPrimes)
