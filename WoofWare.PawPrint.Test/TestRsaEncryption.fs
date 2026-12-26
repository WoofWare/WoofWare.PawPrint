namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.Security.Cryptography
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// RSA encryption. The host's `RSA` is one oracle. The other is what real .NET 10 and 11 were measured to answer on Linux
/// over OpenSSL 1.1.1w, 3.0.2, 3.0.22, 3.5.10 and 3.6.5, whose verdicts were all the same.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestRsaEncryption =

    /// A key of 1024 bits.
    let private key : RsaPrivateKey =
        "30820276020100300D06092A864886F70D0101010500048202603082025C0201000281810095925060D3B3A25B28F142"
        + "BE5554AEEB0C88BD454089074CC058DA8328900BED1605035CBF74AF4B581BD5B7ED6A15C446E8C5314BAD6AEE61B2CF"
        + "CF65D8E3D4EB83E228E5F567A4B18D74AE068BFD936255D301FC716110B72DC36D743CB669268A407228C89D2AFA5F18"
        + "83376C891810B261869DBA321CBA6999908843362F020301000102818024C4EE4B8F5F96A7105E9708D1535B18DF60F2"
        + "1E8729E8887EB4992B2B1A9643F768CE15CBDF3484B2294D95C4A092AF48BB4A56BF02E7C9A86CDBD761733B36A9657B"
        + "C16D69B1EBA7CA20B0462A7227F90E004998BD4230DB2ADE6EAD7D70827B2F62985D1E9A32926355DA70D62350D19A81"
        + "BCFBFD51DE28DB58C4633FC3F1024100C436BACD611013B62C6D3850C7B51C55D37F9B29F42391066424AC6DF6656BB4"
        + "FF8EF2E5F3ED96DBB64349D073F8D9634D5E013CDA1889E732497415EB3F2247024100C32558F36C2F6EB34DB0A266E4"
        + "92F63D75928DD87E291FD22E1CB032CD048FCF3FC9A6A1338D9ACBF5A98E614D34FBA0CA757C26A6F213D2A773BF9916"
        + "F398D9024027EEE391CD0152A1AEE503A31D21F5045AA90BD13C08C9093DF460CB786C27C18C897151EF951930DA2553"
        + "AE830BD0626F6A8461F8192A67CD4A39C00442B31D02407C059961A34905EED89A40AC69EA68AAA8B54A86E3AF5934E7"
        + "EF7D9FDBA2618F52B7E2B9A29D055B48B6C8F157F32B548637627EE22D09A220A0348DA4038F090241009EEACE03F2F8"
        + "612D96AC7F0C266BB418FB7B1B7FE18E826A44F86032DC00C97DC30DEE284034BEFE2D92F092DBFCA96D8AC2F1F39B38"
        + "8F0F534D43215E8E2D23"
        |> Convert.FromHexString
        |> ImmutableArray.CreateRange
        |> RsaPrivateKey.tryOfPkcs8
        |> Option.get

    let private ofBytes (bytes : byte[]) : ImmutableArray<byte> = ImmutableArray.CreateRange bytes

    let private decrypt
        (scheme : RsaEncryptionScheme)
        (key : RsaPrivateKey)
        (ciphertext : byte[])
        : Result<byte[], RsaDecryptionFailure>
        =
        RsaEncryption.decrypt scheme (ofBytes ciphertext) key |> Result.map Seq.toArray

    /// The longest message each scheme takes with that key, but for PKCS#1 one of a byte, and the SHA-256 of
    /// what real OpenSSL decrypted to it. Every byte of the message is 1, and the random ones are 0x55 for
    /// PKCS#1 and 0x33 for OAEP.
    let private recorded : TestCaseData list =
        [
            RsaEncryptionScheme.Pkcs1, 1, "5c236156ed0a1c1a54cdff333113ec916b4dfcdc6bce38029c5552cad9e22429"
            RsaEncryptionScheme.Oaep DigestAlgorithm.Sha1,
            86,
            "59b713484b13074060679fad58492290e53e21c29a8c698470c0514528877071"
            RsaEncryptionScheme.Oaep DigestAlgorithm.Sha256,
            62,
            "5b9d397b204bec1b336d041a951b9fbdcabf833796be5ff622867778d580628d"
            RsaEncryptionScheme.Oaep DigestAlgorithm.Sha384,
            30,
            "e2feb7b23f2f9dbe5cacf47c777f2a855b158590f5616869bff5105a573c1930"
            RsaEncryptionScheme.Oaep DigestAlgorithm.Md5,
            94,
            "c93dfd8fe415469df9a569cf0232f23f3e4fd00cb670354b8001a4a516c2f43b"
            RsaEncryptionScheme.Oaep DigestAlgorithm.Sha3_256,
            62,
            "32c1a108dff38dfb20a90f41b8b0c2441a0d24cdca0d2684cbe7139e6fe21f19"
        ]
        |> List.map (fun (scheme, length, expected) -> TestCaseData (scheme, length, expected))

    [<TestCaseSource(nameof recorded)>]
    let ``ciphertexts are the recorded ones`` (scheme : RsaEncryptionScheme, length : int, expected : string) : unit =
        let message = Array.create length 1uy

        let random =
            match scheme with
            | RsaEncryptionScheme.Pkcs1 -> 0x55uy
            | RsaEncryptionScheme.Oaep _ -> 0x33uy
            |> Array.create (RsaEncryption.randomLength scheme length key.Public)

        let ciphertext =
            RsaEncryption.encryptWith scheme (ofBytes random) (ofBytes message) key.Public
            |> Option.get
            |> Seq.toArray

        ciphertext
        |> SHA256.HashData
        |> Convert.ToHexString
        |> shouldEqual (expected.ToUpperInvariant ())

        decrypt scheme key ciphertext |> shouldEqual (Ok message)

        match scheme with
        | RsaEncryptionScheme.Pkcs1 -> ()
        | RsaEncryptionScheme.Oaep _ -> RsaEncryption.maxMessageLength scheme key.Public |> shouldEqual length

    let private schemes : (RsaEncryptionScheme * RSAEncryptionPadding) list =
        [
            RsaEncryptionScheme.Pkcs1, RSAEncryptionPadding.Pkcs1
            RsaEncryptionScheme.Oaep DigestAlgorithm.Sha1, RSAEncryptionPadding.OaepSHA1
            RsaEncryptionScheme.Oaep DigestAlgorithm.Sha256, RSAEncryptionPadding.OaepSHA256
            RsaEncryptionScheme.Oaep DigestAlgorithm.Sha384, RSAEncryptionPadding.OaepSHA384
            RsaEncryptionScheme.Oaep DigestAlgorithm.Sha512, RSAEncryptionPadding.OaepSHA512
        ]

    let private genBytes (least : int) (length : int) : Gen<byte[]> =
        Gen.arrayOfLength length (Gen.choose (least, 255) |> Gen.map byte<int>)

    [<Test>]
    let ``the host decrypts our messages, and we the host's`` () : unit =
        use rsa = RSA.Create 2048

        let key =
            rsa.ExportPkcs8PrivateKey ()
            |> ofBytes
            |> RsaPrivateKey.tryOfPkcs8
            |> Option.get

        let property
            ((scheme : RsaEncryptionScheme, padding : RSAEncryptionPadding), message : byte[], random : byte[])
            =
            let random =
                Array.truncate (RsaEncryption.randomLength scheme message.Length key.Public) random

            let ciphertext =
                RsaEncryption.encryptWith scheme (ofBytes random) (ofBytes message) key.Public
                |> Option.get

            rsa.Decrypt (Seq.toArray ciphertext, padding) |> shouldEqual message

            rsa.Encrypt (message, padding) |> decrypt scheme key |> shouldEqual (Ok message)

        let gen =
            gen {
                let! scheme, padding = Gen.elements schemes
                // SHA-512's OAEP has room for 126.
                let! length = Gen.frequency [ 4, Gen.choose (0, 126) ; 1, Gen.constant 0 ]
                let! message = genBytes 0 length
                let! random = genBytes 1 256
                return (scheme, padding), message, random
            }

        Check.One (Config.QuickThrowOnFailure.WithMaxTest 60, Prop.forAll (Arb.fromGen gen) property)

    let private sha256 : RsaEncryptionScheme =
        RsaEncryptionScheme.Oaep DigestAlgorithm.Sha256

    /// EME-OAEP in 128 bytes, by the host's SHA-256: `first`, and then `rest` behind the digest of `label`.
    let private oaep (first : byte) (label : byte[]) (rest : byte[]) : byte[] =
        let mask (seed : byte[]) (bytes : byte[]) : byte[] =
            let stream =
                Array.concat
                    [
                        for i in 0uy .. 3uy do
                            SHA256.HashData (Array.append seed [| 0uy ; 0uy ; 0uy ; i |])
                    ]

            Array.map2 (^^^) bytes (Array.truncate bytes.Length stream)

        rest.Length |> shouldEqual 63
        let seed = Array.create 32 0x33uy
        let block = Array.append (SHA256.HashData label) rest |> mask seed
        Array.concat [ [| first |] ; mask block seed ; block ]

    /// What each encoding decrypted to.
    let private measured : TestCaseData list =
        let fill (count : int) (value : byte) : byte[] = Array.create count value
        let message = [| 109uy ; 115uy ; 103uy |]

        [
            "eight bytes of padding",
            RsaEncryptionScheme.Pkcs1,
            Array.concat [ [| 0uy ; 2uy |] ; fill 8 5uy ; [| 0uy |] ; fill 117 6uy ],
            Some (fill 117 6uy)
            "seven bytes of padding",
            RsaEncryptionScheme.Pkcs1,
            Array.concat [ [| 0uy ; 2uy |] ; fill 7 5uy ; [| 0uy |] ; fill 118 6uy ],
            None
            "no padding", RsaEncryptionScheme.Pkcs1, Array.concat [ [| 0uy ; 2uy ; 0uy |] ; fill 125 6uy ], None
            "nothing after the padding",
            RsaEncryptionScheme.Pkcs1,
            Array.concat [ [| 0uy ; 2uy |] ; fill 126 5uy ],
            None
            "an empty message",
            RsaEncryptionScheme.Pkcs1,
            Array.concat [ [| 0uy ; 2uy |] ; fill 125 5uy ; [| 0uy |] ],
            Some [||]
            "type 1",
            RsaEncryptionScheme.Pkcs1,
            Array.concat [ [| 0uy ; 1uy |] ; fill 124 0xFFuy ; [| 0uy ; 97uy |] ],
            None
            "type 0",
            RsaEncryptionScheme.Pkcs1,
            Array.concat [ [| 0uy ; 0uy |] ; fill 124 5uy ; [| 0uy ; 97uy |] ],
            None
            "a first byte of 1",
            RsaEncryptionScheme.Pkcs1,
            Array.concat [ [| 1uy ; 2uy |] ; fill 124 5uy ; [| 0uy ; 97uy |] ],
            None
            "zero", RsaEncryptionScheme.Pkcs1, fill 128 0uy, None

            "good", sha256, oaep 0uy [||] (Array.concat [ fill 59 0uy ; [| 1uy |] ; message ]), Some message
            "a first byte of 1", sha256, oaep 1uy [||] (Array.concat [ fill 59 0uy ; [| 1uy |] ; message ]), None
            "a label", sha256, oaep 0uy [| 120uy |] (Array.concat [ fill 59 0uy ; [| 1uy |] ; message ]), None
            "a 2 before the message", sha256, oaep 0uy [||] (Array.concat [ fill 59 0uy ; [| 2uy |] ; message ]), None
            "a 3 in the padding",
            sha256,
            oaep 0uy [||] (Array.concat [ fill 50 0uy ; [| 3uy |] ; fill 8 0uy ; [| 1uy |] ; message ]),
            None
            // The first 1 is what ends the padding.
            "a 1 in the padding",
            sha256,
            oaep 0uy [||] (Array.concat [ fill 50 0uy ; [| 1uy |] ; fill 8 0uy ; [| 1uy |] ; message ]),
            Some (Array.concat [ fill 8 0uy ; [| 1uy |] ; message ])
            "nothing after the padding", sha256, oaep 0uy [||] (fill 63 0uy), None
            "another digest",
            RsaEncryptionScheme.Oaep DigestAlgorithm.Sha1,
            oaep 0uy [||] (Array.concat [ fill 59 0uy ; [| 1uy |] ; message ]),
            None
            "zero", sha256, fill 128 0uy, None
            "a digest that the modulus has no room for",
            RsaEncryptionScheme.Oaep DigestAlgorithm.Sha512,
            fill 128 1uy,
            None
        ]
        |> List.map (fun (name, scheme, encoded, expected) ->
            TestCaseData(scheme, encoded, expected).SetArgDisplayNames ($"%O{scheme}, %s{name}")
        )

    [<TestCaseSource(nameof measured)>]
    let ``only what is padded as it should be is decrypted``
        (scheme : RsaEncryptionScheme, encoded : byte[], expected : byte[] option)
        : unit
        =
        encoded.Length |> shouldEqual 128

        let ciphertext =
            RsaOctets.toInteger encoded
            |> RsaPublicKey.operation key.Public
            |> Option.get
            |> RsaOctets.ofInteger 128

        decrypt scheme key ciphertext
        |> shouldEqual (
            match expected with
            | Some message -> Ok message
            | None -> Error RsaDecryptionFailure.BadPadding
        )

    [<Test>]
    let ``the longest message depends on the modulus`` () : unit =
        let sha1 = RsaEncryptionScheme.Oaep DigestAlgorithm.Sha1

        for scheme, bits, expected in
            [
                RsaEncryptionScheme.Pkcs1, 1024, 117
                RsaEncryptionScheme.Pkcs1, 1025, 118
                RsaEncryptionScheme.Pkcs1, 88, 0
                RsaEncryptionScheme.Pkcs1, 80, -1
                sha1, 336, 0
                sha1, 328, -1
                sha256, 512, -2
            ] do
            let key : RsaPublicKey =
                {
                    Modulus = bigint.Pow (2I, bits - 1) + 1I
                    PublicExponent = 65537I
                }

            RsaEncryption.maxMessageLength scheme key |> shouldEqual expected

            // Whatever the random bytes, a message that is too long is not encrypted.
            let tooLong = ofBytes (Array.zeroCreate<byte> (max 0 (expected + 1)))

            RsaEncryption.encryptWith scheme ImmutableArray<byte>.Empty tooLong key
            |> shouldEqual None

    [<Test>]
    let ``random bytes that the scheme cannot use are refused`` () : unit =
        let message = ofBytes [| 1uy ; 2uy |]

        for scheme, random in
            [
                RsaEncryptionScheme.Pkcs1, Array.create 122 1uy
                RsaEncryptionScheme.Pkcs1, Array.create 124 1uy
                RsaEncryptionScheme.Pkcs1, Array.updateAt 122 0uy (Array.create 123 1uy)
                RsaEncryptionScheme.Pkcs1, Array.updateAt 0 0uy (Array.create 123 1uy)
                sha256, Array.create 31 1uy
                sha256, Array.create 33 1uy
            ] do
            Assert.Throws<ArgumentException> (fun () ->
                RsaEncryption.encryptWith scheme (ofBytes random) message key.Public
                |> ignore<ImmutableArray<byte> option>
            )
            |> ignore<ArgumentException>

    [<Test>]
    let ``what is not a ciphertext is not decrypted`` () : unit =
        let modulus = RsaOctets.ofInteger 128 key.Public.Modulus
        let outOfRange : Result<byte[], _> = Error RsaDecryptionFailure.CiphertextOutOfRange

        for scheme in [ RsaEncryptionScheme.Pkcs1 ; sha256 ] do
            for ciphertext in
                [
                    [||]
                    Array.zeroCreate 127
                    Array.zeroCreate 129
                    modulus
                    Array.create 128 0xFFuy
                ] do
                decrypt scheme key ciphertext |> shouldEqual outOfRange

            // The greatest that there is.
            decrypt scheme key (RsaOctets.ofInteger 128 (key.Public.Modulus - 1I))
            |> shouldEqual (Error RsaDecryptionFailure.BadPadding)

            // 15 is not prime, though `check` does not say so.
            let composite =
                {
                    Public =
                        {
                            Modulus = 255I
                            PublicExponent = 5I
                        }
                    Exponent = 45I
                    P = 15I
                    Q = 17I
                    DP = 3I
                    DQ = 13I
                    InverseQ = 8I
                }

            RsaPrivateKey.check composite |> shouldEqual (Ok ())

            decrypt scheme composite [| 7uy |]
            |> shouldEqual (Error RsaDecryptionFailure.PrimesNotOddPrimes)

    [<Test>]
    let ``OAEP takes any seed as long as the digest`` () : unit =
        let message = ofBytes [| 1uy ; 2uy |]
        let algorithm = DigestAlgorithm.Sha256

        for seed in [ Array.zeroCreate<byte> 32 ; Array.init 32 byte ] do
            let encrypted =
                RsaEncryption.encryptOaep algorithm (ofBytes seed) message key.Public
                |> Option.get

            decrypt sha256 key (Seq.toArray encrypted) |> shouldEqual (Ok [| 1uy ; 2uy |])

        for length in [ 0 ; 31 ; 33 ] do
            Assert.Throws<ArgumentException> (fun () ->
                RsaEncryption.encryptOaep algorithm (ofBytes (Array.create length 1uy)) message key.Public
                |> ignore<ImmutableArray<byte> option>
            )
            |> ignore<ArgumentException>

        let tooLong =
            ofBytes (Array.zeroCreate<byte> (RsaEncryption.maxMessageLength sha256 key.Public + 1))

        RsaEncryption.encryptOaep algorithm (ofBytes (Array.zeroCreate<byte> 32)) tooLong key.Public
        |> shouldEqual None
