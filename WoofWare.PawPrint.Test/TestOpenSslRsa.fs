namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.Numerics
open System.Security.Cryptography
open FsUnitTyped
open NUnit.Framework
open WoofWare.DeterministicCrypto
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

    let private numbers : RsaPrivateNumbers = RsaPrivateKey.numbers key

    let private imported (key : Result<RsaKeyContent, OpenSslRsaKeyFault>) : RsaKeyContent =
        match key with
        | Ok key -> key
        | Error fault -> failwith $"Not imported: %O{fault}"

    /// That key, and its public half alone.
    let private ours : RsaKeyContent = RsaKeyContent.ofPrivateKey key

    let private theirs : RsaKeyContent =
        imported (OpenSslRsa.importPublic numbers.Public)

    /// .NET imports this, although 15 is not prime.
    let private composite : RsaPrivateNumbers =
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

    let private publicKey (bits : int) (exponent : BigInteger) : RsaPublicNumbers =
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
        let faultOf (imported : Result<RsaKeyContent, OpenSslRsaKeyFault>) : OpenSslRsaKeyFault option =
            match imported with
            | Ok _ -> None
            | Error fault -> Some fault

        let import (key : RsaPublicNumbers) : OpenSslRsaKeyFault option = faultOf (OpenSslRsa.importPublic key)

        let tooLarge = Some OpenSslRsaKeyFault.ModulusTooLarge
        // The shim does not mind this exponent, and the package looks no further, which for so many bits would take long.
        import (publicKey 16384 (publicKey 16384 f4).Modulus) |> shouldEqual None
        import (publicKey 16385 f4) |> shouldEqual tooLarge
        import (publicKey 16385 two) |> shouldEqual tooLarge

        import (publicKey 16384 two)
        |> shouldEqual (Some OpenSslRsaKeyFault.BadPublicExponent)

        OpenSslRsa.importPrivate numbers
        |> shouldEqual (Ok (RsaKeyContent.ofPrivateKey key))

        { numbers with
            Public =
                { numbers.Public with
                    Modulus = (publicKey 16385 f4).Modulus
                }
        }
        |> OpenSslRsa.importPrivate
        |> faultOf
        |> shouldEqual tooLarge

        { numbers with
            DP = numbers.DP + BigInteger.One
        }
        |> OpenSslRsa.importPrivate
        |> faultOf
        |> shouldEqual (Some OpenSslRsaKeyFault.BadDP)

    [<Test>]
    let ``a public key is used within limits that import does not check`` () : unit =
        let e65 = BigInteger.Pow (two, 64) + BigInteger.One
        let e64 = BigInteger.Pow (two, 63) + BigInteger.One
        let badExponent = Some OpenSslRsaPublicKeyFault.BadExponent

        let withExponent (exponent : BigInteger) : RsaPublicNumbers =
            { numbers.Public with
                PublicExponent = exponent
            }

        for key, expected in
            [
                publicKey 3072 e65, None
                publicKey 3101 e64, None
                publicKey 3101 e65, badExponent
                numbers.Public, None
                withExponent (numbers.Public.Modulus - two), None
                withExponent numbers.Public.Modulus, badExponent
                { numbers.Public with
                    Modulus = numbers.Public.Modulus + BigInteger.One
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
            let p, q = numbers.P - BigInteger.One, numbers.Q - BigInteger.One
            p * q / BigInteger.GreatestCommonDivisor (p, q)

        // This exponent does the same as the key's own.
        let tooLarge =
            { numbers.Public with
                PublicExponent = f4 + lambda * (numbers.Public.Modulus / lambda + BigInteger.One)
            }

        let recovered =
            BigInteger.ModPow (BigInteger 2, tooLarge.PublicExponent, tooLarge.Modulus)

        recovered
        |> shouldEqual (BigInteger.ModPow (BigInteger 2, f4, tooLarge.Modulus))

        OpenSslRsa.verify
            "test"
            algorithm
            RsaSignatureScheme.Pkcs1
            hash
            signature
            (imported (OpenSslRsa.importPublic tooLarge))
        |> shouldEqual false

        OpenSslRsa.verify "test" algorithm RsaSignatureScheme.Pkcs1 hash signature theirs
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
                OpenSslRsa.verify "test" algorithm scheme hash signature theirs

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
        let composite = imported (OpenSslRsa.importPrivate composite)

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
                failure algorithm 32 (imported (OpenSslRsa.importPublic (publicKey 480 f4)))
                |> shouldEqual noPrivateKey

                // OpenSSL finds these before it uses the numbers, so that they are not a key makes no difference.
                failure algorithm 31 composite |> shouldEqual wrongLength

                failure algorithm 32 composite
                |> shouldEqual (Some (OpenSslRsaSigningFailure.KeyTooSmall scheme))

            // 1024 bits have room for PKCS#1 with SHA-512, and not for PSS.
            OpenSslRsa.signingFailure version DigestAlgorithm.Sha512 RsaSignatureScheme.Pss 64 ours
            |> shouldEqual (Some (OpenSslRsaSigningFailure.KeyTooSmall RsaSignatureScheme.Pss))

            OpenSslRsa.signingFailure version DigestAlgorithm.Sha512 RsaSignatureScheme.Pss 63 ours
            |> shouldEqual wrongLength

            OpenSslRsa.signingFailure version DigestAlgorithm.Sha512 RsaSignatureScheme.Pkcs1 64 ours
            |> shouldEqual None

    [<Test>]
    let ``a modulus has room for a hash when the package says so`` () : unit =
        let algorithms =
            [
                DigestAlgorithm.Md5
                DigestAlgorithm.Sha1
                DigestAlgorithm.Sha256
                DigestAlgorithm.Sha384
                DigestAlgorithm.Sha512
                DigestAlgorithm.Sha3_256
                DigestAlgorithm.Sha3_384
                DigestAlgorithm.Sha3_512
            ]

        let outcomes =
            [
                // The byte lengths of the two encodings change at 1 and at 2 more than a multiple of 8.
                for bits in Seq.filter (fun bits -> bits % 8 < 3) (seq { 200..1100 }) do
                    let modulus = publicKey bits f4

                    let packages =
                        match RsaPublicKey.ofNumbers modulus with
                        | Ok key -> key
                        | Error fault -> failwith $"%d{bits}: %O{fault}"

                    let content =
                        { numbers with
                            Public = modulus
                        }
                        // The shim would not import this, whose primes are another modulus's.
                        |> RsaKeyContent.ofPrivateNumbers (fun _ -> None)
                        |> imported

                    for algorithm in algorithms do
                        for scheme in [ RsaSignatureScheme.Pkcs1 ; RsaSignatureScheme.Pss ] do
                            let hasRoom = RsaSignature.hasRoom algorithm scheme packages
                            let length = DigestAlgorithm.digestSize algorithm

                            OpenSslRsa.signingFailure OpenSslVersion.V3_5_10 algorithm scheme length content
                            |> shouldEqual (
                                if hasRoom then
                                    None
                                else
                                    Some (OpenSslRsaSigningFailure.KeyTooSmall scheme)
                            )

                            algorithm, scheme, hasRoom
            ]

        // Every algorithm with each scheme has moduli of both kinds.
        outcomes
        |> List.distinct
        |> List.length
        |> shouldEqual (2 * 2 * algorithms.Length)

    [<Test>]
    let ``the first reason not to encrypt depends on the scheme`` () : unit =
        let key = numbers.Public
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
        let key =
            {
                Modulus = 3233I
                PublicExponent = 17I
            }

        let written = OpenSslRsa.publicKeyAsPkcs8 key

        // The outer version and the algorithm, and then an OCTET STRING of the inner version and the two numbers.
        written
        |> Seq.toArray
        |> Convert.ToHexString
        |> shouldEqual "3020020100300D06092A864886F70D0101010500040C300A02010002020CA1020111"

        RsaPrivateNumbers.tryOfPkcs8 written |> shouldEqual None

    /// .NET imports each of these, and none is a key.
    [<Test>]
    let ``what is imported and is not a key is refused by name`` () : unit =
        let refused (fault : string) (f : unit -> unit) : unit =
            let exn = Assert.Catch (fun () -> f ())
            exn.Message |> shouldContainText "CryptoNative_Test"
            exn.Message |> shouldContainText fault

        let composite = imported (OpenSslRsa.importPrivate composite)

        refused
            "PrimeIsComposite"
            (fun () ->
                OpenSslRsa.usablePrivateKey "CryptoNative_Test" composite
                |> ignore<RsaPrivateKey>
            )

        // What can be seen of its public half is good.
        RsaKeyContent.publicHalf composite
        |> shouldEqual (ImportedRsa.Key (OpenSslRsa.usablePublicKey "CryptoNative_Test" composite))

        let prime =
            { numbers.Public with
                Modulus = numbers.P
            }

        OpenSslRsa.publicKeyFault prime |> shouldEqual None
        let primeModulus = prime.Modulus
        let prime = imported (OpenSslRsa.importPublic prime)

        // The answers that do not need the key are OpenSSL's. The modulus has 512 bits: room for PKCS#1 with SHA-256, and
        // not for PSS.
        let verify (scheme : RsaSignatureScheme) (signature : BigInteger) : bool =
            let signature =
                signature.ToByteArray (isUnsigned = true, isBigEndian = true)
                |> ImmutableArray.CreateRange

            let hash = hashOf DigestAlgorithm.Sha256 [||]
            OpenSslRsa.verify "CryptoNative_Test" DigestAlgorithm.Sha256 scheme hash signature prime

        verify RsaSignatureScheme.Pkcs1 primeModulus |> shouldEqual false

        verify RsaSignatureScheme.Pkcs1 (BigInteger.Pow (two, 512) - BigInteger.One)
        |> shouldEqual false

        verify RsaSignatureScheme.Pss (primeModulus - BigInteger.One)
        |> shouldEqual false

        refused
            "ModulusIsPrimePower"
            (fun () -> verify RsaSignatureScheme.Pkcs1 (primeModulus - BigInteger.One) |> ignore<bool>)

        refused
            "ModulusIsPrimePower"
            (fun () -> OpenSslRsa.usablePublicKey "CryptoNative_Test" prime |> ignore<RsaPublicKey>)

    /// To check it takes far longer than to use it.
    [<Test>]
    let ``a key is checked once, and not at each use`` () : unit =
        let isTheSame (use' : unit -> obj) : unit =
            Object.ReferenceEquals (use' (), use' ()) |> shouldEqual true

        for content in [ ours ; theirs ] do
            isTheSame (fun () -> OpenSslRsa.usablePublicKey "CryptoNative_Test" content |> box)

        isTheSame (fun () -> OpenSslRsa.usablePrivateKey "CryptoNative_Test" ours |> box)
