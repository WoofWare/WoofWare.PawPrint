namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.Formats.Asn1
open System.Numerics
open System.Security.Cryptography
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// Where OpenSSL, or .NET's shim over it, has rules for RSA of its own. Each was measured on real .NET 10 and 11 over
/// every OpenSSL that `OpenSslVersion` names, which all agreed.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestOpenSslRsa =

    let private everyVersion : OpenSslVersion list =
        [
            OpenSslVersion.V1_1_1w
            OpenSslVersion.V3_0_2
            OpenSslVersion.V3_0_22
            OpenSslVersion.V3_5_10
            OpenSslVersion.V3_6_5
        ]

    let private two = BigInteger 2
    let private f4 = BigInteger 65537

    /// A key of 1024 bits.
    let private key : RsaPrivateKey =
        // Unlimited bytes that are the same on every run: SHA-256 of a counter.
        let source : RandomSource<int> =
            fun length count ->
                let bytes =
                    Seq.initInfinite (fun block ->
                        SHA256.HashData (
                            Array.append (BitConverter.GetBytes count) (BitConverter.GetBytes (block : int))
                        )
                    )
                    |> Seq.concat
                    |> Seq.truncate length

                ImmutableArray.CreateRange bytes, count + 1

        fst (RsaKeyGeneration.generate RsaKeyGenerationMethod.Traditional 1024 source 0)

    let private publicKey (bits : int) (exponent : BigInteger) : RsaPublicKey =
        {
            Modulus = BigInteger.Pow (two, bits - 1) + BigInteger.One
            PublicExponent = exponent
        }

    let private hashOf (algorithm : DigestAlgorithm) (bytes : byte[]) : ImmutableArray<byte> =
        DigestState.fresh algorithm
        |> DigestState.update (ImmutableArray.CreateRange bytes)
        |> DigestState.digest

    [<Test>]
    let ``a key with too many bits is not imported, whatever else is wrong`` () : unit =
        let import (key : RsaPublicKey) =
            OpenSslRsa.importFault (RsaKeyContent.Public key)

        let tooLarge = Some OpenSslRsaKeyFault.ModulusTooLarge
        import (publicKey 16384 f4) |> shouldEqual None
        import (publicKey 16385 f4) |> shouldEqual tooLarge
        import (publicKey 16385 two) |> shouldEqual tooLarge

        import (publicKey 16384 two)
        |> shouldEqual (Some (OpenSslRsaKeyFault.Numbers RsaKeyFault.BadPublicExponent))

        OpenSslRsa.importFault (RsaKeyContent.Private key) |> shouldEqual None

        OpenSslRsa.importFault (
            RsaKeyContent.Private
                { key with
                    Public =
                        { key.Public with
                            Modulus = (publicKey 16385 f4).Modulus
                        }
                }
        )
        |> shouldEqual tooLarge

        OpenSslRsa.importFault (
            RsaKeyContent.Private
                { key with
                    DP = key.DP + BigInteger.One
                }
        )
        |> shouldEqual (Some (OpenSslRsaKeyFault.Numbers RsaKeyFault.BadDP))

    [<Test>]
    let ``a public key is used within limits that import does not check`` () : unit =
        let e65 = BigInteger.Pow (two, 64) + BigInteger.One
        let e64 = BigInteger.Pow (two, 63) + BigInteger.One
        let badExponent = Some OpenSslRsaPublicKeyFault.BadExponent

        let withExponent (exponent : BigInteger) : RsaPublicKey =
            { key.Public with
                PublicExponent = exponent
            }

        for key, expected in
            [
                publicKey 3072 e65, None
                publicKey 3101 e64, None
                publicKey 3101 e65, badExponent
                key.Public, None
                withExponent (key.Public.Modulus - two), None
                withExponent key.Public.Modulus, badExponent
                { key.Public with
                    Modulus = key.Public.Modulus + BigInteger.One
                },
                Some OpenSslRsaPublicKeyFault.EvenModulus
            ] do
            OpenSslRsa.publicKeyFault key |> shouldEqual expected

    /// The signature is a good one, but for the exponent.
    [<Test>]
    let ``no signature is accepted by a key that OpenSSL does not use`` () : unit =
        let algorithm = DigestAlgorithm.Sha256
        let hash = hashOf algorithm [| 1uy |]

        let signature =
            match RsaSignature.signPkcs1 algorithm hash key with
            | Ok signature -> signature
            | Error failure -> failwith $"No signature: %O{failure}"

        let lambda =
            let p, q = key.P - BigInteger.One, key.Q - BigInteger.One
            p * q / BigInteger.GreatestCommonDivisor (p, q)

        // This exponent does the same as the key's own.
        let tooLarge =
            { key.Public with
                PublicExponent = f4 + lambda * (key.Public.Modulus / lambda + BigInteger.One)
            }

        RsaSignature.verify algorithm RsaSignatureScheme.Pkcs1 hash signature tooLarge
        |> shouldEqual true

        OpenSslRsa.verify algorithm RsaSignatureScheme.Pkcs1 hash signature tooLarge
        |> shouldEqual false

        OpenSslRsa.verify algorithm RsaSignatureScheme.Pkcs1 hash signature key.Public
        |> shouldEqual true

    /// Signs one hash after another until a signature starts with two zeros.
    [<Test>]
    let ``only a PSS signature can leave out zeros that it starts with`` () : unit =
        let algorithm = DigestAlgorithm.Sha256
        let salt = ImmutableArray.CreateRange (Array.create 32 7uy)

        for scheme, sign in
            [
                RsaSignatureScheme.Pkcs1, (fun hash -> RsaSignature.signPkcs1 algorithm hash key)
                RsaSignatureScheme.Pss, (fun hash -> RsaSignature.signPss algorithm hash salt key)
            ] do
            let hash, signature =
                Seq.initInfinite (fun i ->
                    let hash = hashOf algorithm (BitConverter.GetBytes i)

                    match sign hash with
                    | Ok signature -> hash, signature
                    | Error failure -> failwith $"No signature: %O{failure}"
                )
                |> Seq.find (fun (_, signature) -> signature.[0] = 0uy)

            let verify (signature : ImmutableArray<byte>) : bool =
                OpenSslRsa.verify algorithm scheme hash signature key.Public

            verify signature |> shouldEqual true
            verify (signature.RemoveAt 0) |> shouldEqual (scheme = RsaSignatureScheme.Pss)
            verify (signature.RemoveRange (0, 2)) |> shouldEqual false
            verify (signature.Insert (0, 0uy)) |> shouldEqual false
            verify ImmutableArray<byte>.Empty |> shouldEqual false

    [<Test>]
    let ``the first reason not to sign depends on the version`` () : unit =
        let algorithm = DigestAlgorithm.Sha256
        let noPrivateKey = Some OpenSslRsaSigningFailure.NoPrivateKey
        let wrongLength = Some OpenSslRsaSigningFailure.WrongHashLength
        let ours = RsaKeyContent.Private key
        let theirs = RsaKeyContent.Public key.Public

        for version in everyVersion do
            for scheme in [ RsaSignatureScheme.Pkcs1 ; RsaSignatureScheme.Pss ] do
                let failure (algorithm : DigestAlgorithm) (length : int) (key : RsaKeyContent) =
                    OpenSslRsa.signingFailure version algorithm scheme length key

                failure algorithm 32 ours |> shouldEqual None
                failure algorithm 31 ours |> shouldEqual wrongLength
                failure algorithm 32 theirs |> shouldEqual noPrivateKey

                failure algorithm 31 theirs
                |> shouldEqual (
                    match version with
                    | OpenSslVersion.V1_1_1w -> noPrivateKey
                    | OpenSslVersion.V3_0_2
                    | OpenSslVersion.V3_0_22
                    | OpenSslVersion.V3_5_10
                    | OpenSslVersion.V3_6_5 -> wrongLength
                )

                // Too small for the hash as well.
                failure algorithm 32 (RsaKeyContent.Public (publicKey 480 f4))
                |> shouldEqual noPrivateKey

            // 1024 bits have room for PKCS#1 with SHA-512, and not for PSS.
            OpenSslRsa.signingFailure version DigestAlgorithm.Sha512 RsaSignatureScheme.Pss 64 ours
            |> shouldEqual (Some (OpenSslRsaSigningFailure.KeyTooSmall RsaSignatureScheme.Pss))

            OpenSslRsa.signingFailure version DigestAlgorithm.Sha512 RsaSignatureScheme.Pss 63 ours
            |> shouldEqual wrongLength

            OpenSslRsa.signingFailure version DigestAlgorithm.Sha512 RsaSignatureScheme.Pkcs1 64 ours
            |> shouldEqual None

    [<Test>]
    let ``the first reason not to encrypt depends on the scheme`` () : unit =
        let key = key.Public
        let sha256 = RsaEncryptionScheme.Oaep DigestAlgorithm.Sha256
        let pkcs1 = RsaEncryptionScheme.Pkcs1

        let tooLong =
            Some (OpenSslRsaEncryptionFailure.MessageTooLong RsaEncryptionPadding.Pkcs1)

        let oaepTooLong =
            Some (OpenSslRsaEncryptionFailure.MessageTooLong RsaEncryptionPadding.Oaep)

        let badExponent = Some OpenSslRsaEncryptionFailure.BadPublicExponent
        let sha1 = RsaEncryptionScheme.Oaep DigestAlgorithm.Sha1

        let even =
            { key with
                Modulus = key.Modulus + 1I
                PublicExponent = 3I
            }

        let noExponent =
            { key with
                PublicExponent = key.Modulus
            }

        for scheme, length, key, expected in
            [
                pkcs1, 117, key, None
                pkcs1, 118, key, tooLong
                pkcs1, 129, key, tooLong
                pkcs1, 0, publicKey 88 f4, None
                pkcs1, 0, publicKey 80 f4, tooLong
                sha1, 0, publicKey 336 f4, None
                sha1, 0, publicKey 328 f4, oaepTooLong
                sha256, 0, publicKey 512 f4, oaepTooLong
                pkcs1, 1, even, Some OpenSslRsaEncryptionFailure.EvenModulus
                pkcs1, 128, even, tooLong
                pkcs1, 1, noExponent, badExponent
                sha1, 1, noExponent, badExponent
                // PKCS#1 looks at the exponent before the length, and OAEP after it.
                pkcs1, 128, noExponent, badExponent
                sha1, 128, noExponent, oaepTooLong
                sha1, 1, even, Some OpenSslRsaEncryptionFailure.EvenModulus
                sha1, 128, even, oaepTooLong
                pkcs1, 1, publicKey 3101 (bigint.Pow (2I, 64) + 1I), badExponent
                pkcs1, 1, publicKey 3101 (bigint.Pow (2I, 63) + 1I), None
            ] do
            OpenSslRsa.encryptionFailure scheme length key |> shouldEqual expected

    /// What is written is a structure without the numbers there are not, and nothing reads it as a key.
    [<Test>]
    let ``OpenSSL 1.1.1 writes a PKCS#8 for a public key`` () : unit =
        let writer = AsnWriter AsnEncodingRules.DER
        let contents = AsnWriter AsnEncodingRules.DER

        do
            use _sequence = contents.PushSequence ()
            contents.WriteInteger BigInteger.Zero
            contents.WriteInteger key.Public.Modulus
            contents.WriteInteger key.Public.PublicExponent

        do
            use _sequence = writer.PushSequence ()
            writer.WriteInteger BigInteger.Zero

            do
                use _algorithm = writer.PushSequence ()
                writer.WriteObjectIdentifier "1.2.840.113549.1.1.1"
                writer.WriteNull ()

            writer.WriteOctetString (ReadOnlySpan<byte> (contents.Encode ()))

        let written = OpenSslRsa.publicKeyAsPkcs8 key.Public
        Seq.toArray written |> shouldEqual (writer.Encode ())
        RsaPrivateKey.tryOfPkcs8 written |> shouldEqual None
