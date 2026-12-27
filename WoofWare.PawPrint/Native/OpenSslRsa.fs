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

    /// What the shim's `QuickRsaCheck` says of numbers with this fault, or nothing if it does not look for it.
    let private importFault (fault : RsaKeyFault) : OpenSslRsaKeyFault option =
        match fault with
        | RsaKeyFault.OutOfRange -> Some OpenSslRsaKeyFault.OutOfRange
        | RsaKeyFault.BadPublicExponent -> Some OpenSslRsaKeyFault.BadPublicExponent
        | RsaKeyFault.ModulusIsNotProduct -> Some OpenSslRsaKeyFault.ModulusIsNotProduct
        | RsaKeyFault.PrimeIsOne -> Some OpenSslRsaKeyFault.PrimeIsOne
        | RsaKeyFault.ExponentsAreNotInverse -> Some OpenSslRsaKeyFault.ExponentsAreNotInverse
        | RsaKeyFault.BadDP -> Some OpenSslRsaKeyFault.BadDP
        | RsaKeyFault.BadDQ -> Some OpenSslRsaKeyFault.BadDQ
        | RsaKeyFault.PrimesNotCoprime -> Some OpenSslRsaKeyFault.PrimesNotCoprime
        | RsaKeyFault.BadInverseQ -> Some OpenSslRsaKeyFault.BadInverseQ
        // The package looks for these after all the others, so numbers with one of these have none of those.
        | RsaKeyFault.PublicExponentNotBelowModulus
        | RsaKeyFault.ModulusIsEven
        | RsaKeyFault.PrimeIsComposite
        | RsaKeyFault.ModulusIsPrimePower -> None

    let private import
        (publicNumbers : RsaPublicNumbers)
        (check : unit -> RsaKeyContent * RsaKeyFault option)
        : Result<RsaKeyContent, OpenSslRsaKeyFault>
        =
        // First, as the shim does it, and because the rest takes long for a large modulus.
        if bits publicNumbers > MaxModulusBits then
            Error OpenSslRsaKeyFault.ModulusTooLarge
        else

        let content, fault = check ()

        match Option.bind importFault fault with
        | Some fault -> Error fault
        | None -> Ok content

    let private faultOf (half : ImportedRsa<'key, 'numbers>) : RsaKeyFault option =
        match half with
        | ImportedRsa.Key _ -> None
        | ImportedRsa.NotKey (_, fault) -> Some fault

    /// The key that the shim imports for these numbers, none of which can be negative, or the first thing that its
    /// `QuickRsaCheck` finds wrong with them.
    let importPublic (numbers : RsaPublicNumbers) : Result<RsaKeyContent, OpenSslRsaKeyFault> =
        import
            numbers
            (fun () ->
                let content = RsaKeyContent.ofPublicNumbers numbers
                content, faultOf (RsaKeyContent.publicHalf content)
            )

    /// The key that the shim imports for these numbers, none of which can be negative, or the first thing that its
    /// `QuickRsaCheck` finds wrong with them. It does not look at whether the primes are prime.
    let importPrivate (numbers : RsaPrivateNumbers) : Result<RsaKeyContent, OpenSslRsaKeyFault> =
        import
            numbers.Public
            (fun () ->
                let content = RsaKeyContent.ofPrivateNumbers numbers
                content, RsaKeyContent.privateHalf content |> Option.bind faultOf
            )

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

    let private usable (operation : string) (half : ImportedRsa<'key, 'numbers>) : 'key =
        match half with
        | ImportedRsa.Key key -> key
        | ImportedRsa.NotKey (_, fault) ->
            failwith
                $"%s{operation}: the numbers of this RSA key have the fault %O{fault}. .NET imports such a key without a word, but it is not one, and PawPrint does not model what OpenSSL does with it. Use a key that `openssl pkey -check` finds valid."

    /// The public half, for `operation` to use. Refuses by name numbers that do not make a key. OpenSSL has its own answer
    /// for some of those, so look at `publicKeyFault` first.
    let usablePublicKey (operation : string) (key : RsaKeyContent) : RsaPublicKey =
        usable operation (RsaKeyContent.publicHalf key)

    /// The private half, which there must be, for `operation` to use. Refuses by name numbers that do not make a key.
    let usablePrivateKey (operation : string) (key : RsaKeyContent) : RsaPrivateKey =
        match RsaKeyContent.privateHalf key with
        | Some half -> usable operation half
        | None -> failwith $"logic error: %s{operation}: a public key passed for one with a private half"

    /// Whether the modulus of `key` has room for the encoding of a hash by `algorithm`.
    let private hasRoom (algorithm : DigestAlgorithm) (scheme : RsaSignatureScheme) (key : RsaPublicNumbers) : bool =
        let digestSize = DigestAlgorithm.digestSize algorithm

        match scheme with
        | RsaSignatureScheme.Pkcs1 ->
            // How much longer the DigestInfo is than the digest in it.
            let overhead =
                match algorithm with
                | DigestAlgorithm.Sha1 -> 15
                | DigestAlgorithm.Md5 -> 18
                | DigestAlgorithm.Sha256
                | DigestAlgorithm.Sha384
                | DigestAlgorithm.Sha512
                | DigestAlgorithm.Sha3_256
                | DigestAlgorithm.Sha3_384
                | DigestAlgorithm.Sha3_512 -> 19

            // And `RSA_PKCS1_PADDING_SIZE`.
            size key >= overhead + digestSize + 11
        // A salt as long as the digest, and two bytes, in one bit less than the modulus has.
        | RsaSignatureScheme.Pss -> (bits key - 1 + 7) / 8 >= 2 * digestSize + 2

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
            match RsaKeyContent.privateHalf key with
            | None -> Some OpenSslRsaSigningFailure.NoPrivateKey
            | Some _ -> None

        let wrongHashLength =
            if hashLength <> DigestAlgorithm.digestSize algorithm then
                Some OpenSslRsaSigningFailure.WrongHashLength
            else
                None

        let keyTooSmall =
            if hasRoom algorithm scheme (RsaKeyContent.publicNumbers key) then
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
    let canHaveLength (scheme : RsaSignatureScheme) (signatureLength : int) (key : RsaPublicNumbers) : bool =
        match scheme with
        | RsaSignatureScheme.Pkcs1 -> signatureLength = size key
        | RsaSignatureScheme.Pss -> signatureLength > 0 && signatureLength <= size key

    /// Whether OpenSSL accepts `signature` as one of `hash` by `key`, for `operation`. Refuses by name a key that
    /// `usablePublicKey` does, unless OpenSSL has its own reason not to use it.
    let verify
        (operation : string)
        (algorithm : DigestAlgorithm)
        (scheme : RsaSignatureScheme)
        (hash : ImmutableArray<byte>)
        (signature : ImmutableArray<byte>)
        (key : RsaKeyContent)
        : bool
        =
        let numbers = RsaKeyContent.publicNumbers key

        if
            not (canHaveLength scheme signature.Length numbers)
            || (publicKeyFault numbers).IsSome
        then
            false
        else

        // Put back the zeros that were left out.
        let zeros = Array.zeroCreate<byte> (size numbers - signature.Length)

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
