namespace WoofWare.PawPrint

open System.Collections.Immutable
open System.Numerics

/// What the shim's `QuickRsaCheck` can find wrong with a key.
[<RequireQualifiedAccess>]
type OpenSslRsaKeyFault =
    | ModulusTooLarge
    | Numbers of RsaKeyFault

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

    /// What the shim's `QuickRsaCheck` finds wrong with a key none of whose numbers is negative, or the first of the
    /// things wrong with it in the order the shim looks for them. It does not look at whether the primes are prime.
    let importFault (key : RsaKeyContent) : OpenSslRsaKeyFault option =
        if RsaPublicKey.bits (RsaKeyContent.publicKey key) > MaxModulusBits then
            Some OpenSslRsaKeyFault.ModulusTooLarge
        else

        match key with
        | RsaKeyContent.Public key -> RsaPublicKey.check key
        | RsaKeyContent.Private key -> RsaPrivateKey.check key
        |> function
            | Ok () -> None
            | Error fault -> Some (OpenSslRsaKeyFault.Numbers fault)

    /// Why OpenSSL does not use the key, or the first reason in the order it looks for them.
    let publicKeyFault (key : RsaPublicKey) : OpenSslRsaPublicKeyFault option =
        // `OPENSSL_RSA_SMALL_MODULUS_BITS` and `OPENSSL_RSA_MAX_PUBEXP_BITS`.
        let exponentIsTooLarge =
            RsaPublicKey.bits key > 3072 && key.PublicExponent.GetBitLength () > 64L

        if key.PublicExponent >= key.Modulus || exponentIsTooLarge then
            Some OpenSslRsaPublicKeyFault.BadExponent
        elif key.Modulus.IsEven then
            Some OpenSslRsaPublicKeyFault.EvenModulus
        else
            None

    /// The PKCS#8 that OpenSSL 1.1.1 writes for a key without a private half, which is not a valid one: it leaves out
    /// the numbers there are not. Later versions write none.
    let publicKeyAsPkcs8 (key : RsaPublicKey) : ImmutableArray<byte> =
        Der.sequence
            [
                Der.integer BigInteger.Zero
                // The `AlgorithmIdentifier` for `rsaEncryption`.
                System.Convert.FromHexString "300D06092A864886F70D0101010500"
                Der.value
                    Der.OctetStringTag
                    (Der.sequence
                        [
                            Der.integer BigInteger.Zero
                            Der.integer key.Modulus
                            Der.integer key.PublicExponent
                        ])
            ]
        |> ImmutableArray.CreateRange

    /// Why OpenSSL does not sign a hash of `hashLength` bytes by `algorithm`, or the first reason in the order that
    /// `version` looks for them.
    let signingFailure
        (version : OpenSslVersion)
        (algorithm : DigestAlgorithm)
        (scheme : RsaSignatureScheme)
        (hashLength : int)
        (key : RsaKeyContent)
        : OpenSslRsaSigningFailure option
        =
        let noPrivateKey =
            match key with
            | RsaKeyContent.Public _ -> Some OpenSslRsaSigningFailure.NoPrivateKey
            | RsaKeyContent.Private _ -> None

        let wrongHashLength =
            if hashLength <> DigestAlgorithm.digestSize algorithm then
                Some OpenSslRsaSigningFailure.WrongHashLength
            else
                None

        let keyTooSmall =
            if RsaSignature.hasRoom algorithm scheme (RsaKeyContent.publicKey key) then
                None
            else
                Some (OpenSslRsaSigningFailure.KeyTooSmall scheme)

        if OpenSslVersion.checksPrivateKeyFirst version then
            [ noPrivateKey ; wrongHashLength ; keyTooSmall ]
        else
            [ wrongHashLength ; noPrivateKey ; keyTooSmall ]
        |> List.tryPick id

    /// Whether OpenSSL looks at a signature of `signatureLength` bytes by `key`. It takes a PSS signature with fewer
    /// bytes than the modulus as the number they make, so that zeros at its start can be left out.
    let canHaveLength (scheme : RsaSignatureScheme) (signatureLength : int) (key : RsaPublicKey) : bool =
        match scheme with
        | RsaSignatureScheme.Pkcs1 -> signatureLength = RsaPublicKey.size key
        | RsaSignatureScheme.Pss -> signatureLength > 0 && signatureLength <= RsaPublicKey.size key

    /// Whether OpenSSL accepts `signature` as one of `hash` by `key`, which must have no `importFault`.
    let verify
        (algorithm : DigestAlgorithm)
        (scheme : RsaSignatureScheme)
        (hash : ImmutableArray<byte>)
        (signature : ImmutableArray<byte>)
        (key : RsaPublicKey)
        : bool
        =
        if not (canHaveLength scheme signature.Length key) || (publicKeyFault key).IsSome then
            false
        else

        // Put back the zeros that were left out.
        let zeros = Array.zeroCreate<byte> (RsaPublicKey.size key - signature.Length)
        RsaSignature.verify algorithm scheme hash (signature.InsertRange (0, zeros)) key

    let padding (scheme : RsaEncryptionScheme) : RsaEncryptionPadding =
        match scheme with
        | RsaEncryptionScheme.Pkcs1 -> RsaEncryptionPadding.Pkcs1
        | RsaEncryptionScheme.Oaep _ -> RsaEncryptionPadding.Oaep

    /// Why OpenSSL does not encrypt a message of `messageLength` bytes, or the first reason in the order it looks for
    /// them.
    let encryptionFailure
        (scheme : RsaEncryptionScheme)
        (messageLength : int)
        (key : RsaPublicKey)
        : OpenSslRsaEncryptionFailure option
        =
        let tooLong =
            if messageLength > RsaEncryption.maxMessageLength scheme key then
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
