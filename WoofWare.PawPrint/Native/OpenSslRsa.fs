namespace WoofWare.PawPrint

open System
open System.Collections.Immutable
open System.Formats.Asn1
open System.Numerics
open WoofWare.DeterministicCrypto

/// What the shim's `QuickRsaCheck` can find wrong with a key. All but the first are faults that `RsaKeyFault` has too, and
/// mean what they do there.
[<RequireQualifiedAccess>]
type OpenSslRsaKeyFault =
    | ModulusTooLarge
    | OutOfRange
    | BadPublicExponent
    | ModulusIsNotProduct
    | PrimeIsOne
    | ExponentsAreNotInverse
    | BadDP
    | BadDQ
    | PrimesNotCoprime
    | BadInverseQ

/// Why OpenSSL does not use a public key that the shim has imported.
[<RequireQualifiedAccess>]
type OpenSslRsaPublicKeyFault =
    /// The public exponent is not below the modulus, or has more than 64 bits where the modulus has more than
    /// 3072.
    | BadExponent
    | EvenModulus

/// Why OpenSSL does not sign a hash with an RSA key.
[<RequireQualifiedAccess>]
type OpenSslRsaSigningFailure =
    | NoPrivateKey
    /// The hash is not as long as the digest it is said to be of.
    | WrongHashLength
    /// There is no room in the modulus for the encoded hash.
    | KeyTooSmall of RsaSignatureScheme

/// An `RsaEncryptionScheme` without its digest.
[<RequireQualifiedAccess>]
type RsaEncryptionPadding =
    | Pkcs1
    | Oaep

/// Why OpenSSL does not encrypt a message with an RSA key.
[<RequireQualifiedAccess>]
type OpenSslRsaEncryptionFailure =
    /// `OpenSslRsaPublicKeyFault.BadExponent`.
    | BadPublicExponent
    /// There is no room in the modulus for the message, or for any.
    | MessageTooLong of RsaEncryptionPadding
    /// `OpenSslRsaPublicKeyFault.EvenModulus`.
    | EvenModulus

/// Why OpenSSL does not decrypt a ciphertext as long as the modulus of an RSA key.
[<RequireQualifiedAccess>]
type OpenSslRsaDecryptionFailure =
    | NoPrivateKey of RsaEncryptionPadding
    /// The number it makes is not below the modulus.
    | CiphertextTooLarge of RsaEncryptionPadding
    /// The modulus is even, and there is no private key either.
    | EvenModulus of RsaEncryptionPadding
    | BadPadding of RsaEncryptionPadding

/// Where OpenSSL, or the shim over it, is laxer or stricter with RSA than the algorithms are, and the order in which it
/// looks for what is wrong. Every version in `OpenSslVersion` agrees, unless a function says otherwise.
[<RequireQualifiedAccess>]
module OpenSslRsa =
    /// `OPENSSL_RSA_MAX_MODULUS_BITS`.
    [<Literal>]
    let private MaxModulusBits = 16384

    /// The number of bits in the modulus.
    let bits (key : RsaPublicNumbers) : int =
        int<int64> (key.Modulus.GetBitLength ())

    /// The number of bytes in the modulus, which a signature or a ciphertext has too.
    let size (key : RsaPublicNumbers) : int = (bits key + 7) / 8

    /// What the shim's `QuickRsaCheck` finds wrong with a key none of whose numbers is negative, or the first of the
    /// things wrong with it in the order the shim looks for them. It does not look at whether the primes are prime.
    let importFault (key : RsaKeyContent) : OpenSslRsaKeyFault option =
        if bits (RsaKeyContent.publicNumbers key) > MaxModulusBits then
            Some OpenSslRsaKeyFault.ModulusTooLarge
        else

        let fault =
            match key with
            | RsaKeyContent.Public key ->
                match RsaPublicKey.ofNumbers key with
                | Ok _ -> None
                | Error fault -> Some fault
            | RsaKeyContent.Private key ->
                match RsaPrivateKey.ofNumbers key with
                | Ok _ -> None
                | Error fault -> Some fault

        match fault with
        | None -> None
        | Some RsaKeyFault.OutOfRange -> Some OpenSslRsaKeyFault.OutOfRange
        | Some RsaKeyFault.BadPublicExponent -> Some OpenSslRsaKeyFault.BadPublicExponent
        | Some RsaKeyFault.ModulusIsNotProduct -> Some OpenSslRsaKeyFault.ModulusIsNotProduct
        | Some RsaKeyFault.PrimeIsOne -> Some OpenSslRsaKeyFault.PrimeIsOne
        | Some RsaKeyFault.ExponentsAreNotInverse -> Some OpenSslRsaKeyFault.ExponentsAreNotInverse
        | Some RsaKeyFault.BadDP -> Some OpenSslRsaKeyFault.BadDP
        | Some RsaKeyFault.BadDQ -> Some OpenSslRsaKeyFault.BadDQ
        | Some RsaKeyFault.PrimesNotCoprime -> Some OpenSslRsaKeyFault.PrimesNotCoprime
        | Some RsaKeyFault.BadInverseQ -> Some OpenSslRsaKeyFault.BadInverseQ
        // The shim does not look for these. `ofNumbers` looks for them after all the others, so there are none of those.
        | Some RsaKeyFault.PublicExponentNotBelowModulus
        | Some RsaKeyFault.ModulusIsEven
        | Some RsaKeyFault.PrimeIsComposite
        | Some RsaKeyFault.ModulusIsPrimePower -> None

    /// Why OpenSSL does not use the key, or the first reason in the order it looks for them.
    let publicKeyFault (key : RsaPublicNumbers) : OpenSslRsaPublicKeyFault option =
        // `OPENSSL_RSA_SMALL_MODULUS_BITS` and `OPENSSL_RSA_MAX_PUBEXP_BITS`.
        let exponentIsTooLarge = bits key > 3072 && key.PublicExponent.GetBitLength () > 64L

        if key.PublicExponent >= key.Modulus || exponentIsTooLarge then
            Some OpenSslRsaPublicKeyFault.BadExponent
        elif key.Modulus.IsEven then
            Some OpenSslRsaPublicKeyFault.EvenModulus
        else
            None

    /// The PKCS#8 that OpenSSL 1.1.1 writes for a key without a private half, which is not a valid one: it leaves out
    /// the numbers there are not. Later versions write none.
    let publicKeyAsPkcs8 (key : RsaPublicNumbers) : ImmutableArray<byte> =
        let sequence (writer : AsnWriter) (contents : unit -> unit) : unit =
            let scope = writer.PushSequence ()
            contents ()
            scope.Dispose ()

        let numbers = AsnWriter AsnEncodingRules.DER

        sequence
            numbers
            (fun () ->
                numbers.WriteInteger BigInteger.Zero
                numbers.WriteInteger key.Modulus
                numbers.WriteInteger key.PublicExponent
            )

        let writer = AsnWriter AsnEncodingRules.DER

        sequence
            writer
            (fun () ->
                writer.WriteInteger BigInteger.Zero

                sequence
                    writer
                    (fun () ->
                        // `rsaEncryption`.
                        writer.WriteObjectIdentifier "1.2.840.113549.1.1.1"
                        writer.WriteNull ()
                    )

                writer.WriteOctetString (ReadOnlySpan<byte> (numbers.Encode ()))
            )

        ImmutableArray.CreateRange (writer.Encode ())

    let private refuseKey (operation : string) (fault : RsaKeyFault) : 'a =
        failwith
            $"%s{operation}: the numbers of this RSA key have the fault %O{fault}. .NET imports such a key without a word, but it is not one, and PawPrint does not model what OpenSSL does with it. Use a key that `openssl pkey -check` finds valid."

    /// The key with these numbers, which must have no `importFault` and no `publicKeyFault`. Refuses by name the rest of
    /// those that do not make a key, for `operation`.
    let usablePublicKey (operation : string) (key : RsaPublicNumbers) : RsaPublicKey =
        match RsaPublicKey.ofNumbers key with
        | Ok key -> key
        | Error fault -> refuseKey operation fault

    /// The key with these numbers, which must have no `importFault`. Refuses by name the rest of those that do not make a
    /// key, for `operation`.
    let usablePrivateKey (operation : string) (key : RsaPrivateNumbers) : RsaPrivateKey =
        match RsaPrivateKey.ofNumbers key with
        | Ok key -> key
        | Error fault -> refuseKey operation fault

    /// Why OpenSSL does not sign a hash of `hashLength` bytes by `algorithm`, or the first reason in the order that
    /// `version` looks for them. There is no `key` if the guest's has no private half.
    let signingFailure
        (version : OpenSslVersion)
        (algorithm : DigestAlgorithm)
        (scheme : RsaSignatureScheme)
        (hashLength : int)
        (key : RsaPrivateKey option)
        : OpenSslRsaSigningFailure option
        =
        let noPrivateKey =
            match key with
            | None -> Some OpenSslRsaSigningFailure.NoPrivateKey
            | Some _ -> None

        let wrongHashLength =
            if hashLength <> DigestAlgorithm.digestSize algorithm then
                Some OpenSslRsaSigningFailure.WrongHashLength
            else
                None

        let keyTooSmall =
            match key with
            | Some key when not (RsaSignature.hasRoom algorithm scheme (RsaPrivateKey.publicKey key)) ->
                Some (OpenSslRsaSigningFailure.KeyTooSmall scheme)
            | Some _
            | None -> None

        if OpenSslVersion.checksPrivateKeyFirst version then
            [ noPrivateKey ; wrongHashLength ; keyTooSmall ]
        else
            [ wrongHashLength ; noPrivateKey ; keyTooSmall ]
        |> List.tryPick id

    /// Whether OpenSSL looks at a signature of `signatureLength` bytes by `key`. It takes a PSS signature with fewer
    /// bytes than the modulus as the number they make, so that zeros at its start can be left out.
    let canHaveLength (scheme : RsaSignatureScheme) (signatureLength : int) (key : RsaPublicNumbers) : bool =
        match scheme with
        | RsaSignatureScheme.Pkcs1 -> signatureLength = size key
        | RsaSignatureScheme.Pss -> signatureLength > 0 && signatureLength <= size key

    /// Whether OpenSSL accepts `signature` as one of `hash` by `key`, which must have no `importFault`. Refuses by name a
    /// key that `usablePublicKey` does, for `operation`.
    let verify
        (operation : string)
        (algorithm : DigestAlgorithm)
        (scheme : RsaSignatureScheme)
        (hash : ImmutableArray<byte>)
        (signature : ImmutableArray<byte>)
        (key : RsaPublicNumbers)
        : bool
        =
        if not (canHaveLength scheme signature.Length key) || (publicKeyFault key).IsSome then
            false
        else

        // Put back the zeros that were left out.
        let zeros = Array.zeroCreate<byte> (size key - signature.Length)

        usablePublicKey operation key
        |> RsaSignature.verify algorithm scheme hash (signature.InsertRange (0, zeros))

    let padding (scheme : RsaEncryptionScheme) : RsaEncryptionPadding =
        match scheme with
        | RsaEncryptionScheme.Pkcs1 -> RsaEncryptionPadding.Pkcs1
        | RsaEncryptionScheme.Oaep _ -> RsaEncryptionPadding.Oaep

    /// Why OpenSSL does not encrypt a message of `messageLength` bytes, or the first reason in the order it looks for
    /// them.
    let encryptionFailure
        (scheme : RsaEncryptionScheme)
        (messageLength : int)
        (key : RsaPublicNumbers)
        : OpenSslRsaEncryptionFailure option
        =
        let tooLong =
            // The padding's shortest length: `RSA_PKCS1_PADDING_SIZE`, or two digests and two bytes.
            let overhead =
                match scheme with
                | RsaEncryptionScheme.Pkcs1 -> 11
                | RsaEncryptionScheme.Oaep algorithm -> 2 * DigestAlgorithm.digestSize algorithm + 2

            if messageLength > size key - overhead then
                Some (OpenSslRsaEncryptionFailure.MessageTooLong (padding scheme))
            else
                None

        match publicKeyFault key with
        | None -> tooLong
        | Some OpenSslRsaPublicKeyFault.EvenModulus ->
            tooLong |> Option.orElse (Some OpenSslRsaEncryptionFailure.EvenModulus)
        | Some OpenSslRsaPublicKeyFault.BadExponent ->
            match scheme with
            | RsaEncryptionScheme.Pkcs1 -> Some OpenSslRsaEncryptionFailure.BadPublicExponent
            // OAEP pads the message before it looks at the key.
            | RsaEncryptionScheme.Oaep _ ->
                tooLong |> Option.orElse (Some OpenSslRsaEncryptionFailure.BadPublicExponent)
