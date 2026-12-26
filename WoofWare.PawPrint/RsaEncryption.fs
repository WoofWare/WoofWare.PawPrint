namespace WoofWare.PawPrint

open System
open System.Collections.Immutable

/// The two encryption schemes of PKCS#1 (RFC 8017).
[<RequireQualifiedAccess>]
type RsaEncryptionScheme =
    /// RSAES-PKCS1-v1_5.
    | Pkcs1
    /// RSAES-OAEP with MGF1, this digest throughout, and an empty label.
    | Oaep of DigestAlgorithm

/// Why a ciphertext cannot be decrypted.
[<RequireQualifiedAccess>]
type RsaDecryptionFailure =
    /// It is not as long as the modulus, or the number it makes is not below it.
    | CiphertextOutOfRange
    /// The primes of the key are not two odd primes.
    | PrimesNotOddPrimes
    /// What it decrypts to is not padded as the scheme pads. Whoever sent the ciphertext must not learn of this:
    /// from enough such answers they can decrypt other messages.
    | BadPadding

[<RequireQualifiedAccess>]
module RsaEncryption =
    /// How many bytes of the modulus are not the message's, at least.
    let private overhead (scheme : RsaEncryptionScheme) : int =
        match scheme with
        | RsaEncryptionScheme.Pkcs1 -> 11
        | RsaEncryptionScheme.Oaep algorithm -> 2 * DigestAlgorithm.digestSize algorithm + 2

    /// The length in bytes of the longest message that `key` can encrypt. Negative if it can encrypt none.
    let maxMessageLength (scheme : RsaEncryptionScheme) (key : RsaPublicKey) : int =
        RsaPublicKey.size key - overhead scheme

    /// How many random bytes the encryption of a message of `messageLength` bytes takes. For PKCS#1 none of them
    /// may be 0.
    let internal randomLength (scheme : RsaEncryptionScheme) (messageLength : int) (key : RsaPublicKey) : int =
        match scheme with
        | RsaEncryptionScheme.Pkcs1 -> RsaPublicKey.size key - messageLength - 3
        | RsaEncryptionScheme.Oaep algorithm -> DigestAlgorithm.digestSize algorithm

    /// `message`, encrypted, which is as long as the modulus. `random` must be as `randomLength` says, and the key must
    /// pass `RsaPublicKey.check`. `None` if the message is longer than `maxMessageLength`.
    let internal encryptWith
        (scheme : RsaEncryptionScheme)
        (random : ImmutableArray<byte>)
        (message : ImmutableArray<byte>)
        (key : RsaPublicKey)
        : ImmutableArray<byte> option
        =
        if message.Length > maxMessageLength scheme key then
            None
        else

        let randomLength = randomLength scheme message.Length key

        if random.Length <> randomLength then
            invalidArg (nameof random) $"the encryption takes %d{randomLength} random bytes, not %d{random.Length}"

        match scheme with
        | RsaEncryptionScheme.Pkcs1 when random.Contains 0uy ->
            invalidArg (nameof random) "none of the random bytes for PKCS#1 may be 0"
        | RsaEncryptionScheme.Pkcs1
        | RsaEncryptionScheme.Oaep _ -> ()

        let size = RsaPublicKey.size key
        let random = Seq.toArray random
        let message = Seq.toArray message

        let encoded =
            match scheme with
            | RsaEncryptionScheme.Pkcs1 -> Array.concat [ [| 0uy ; 2uy |] ; random ; [| 0uy |] ; message ]
            | RsaEncryptionScheme.Oaep algorithm ->
                let label = RsaOctets.digest algorithm []

                let block =
                    Array.concat
                        [
                            label
                            Array.zeroCreate (size - message.Length - 2 * label.Length - 2)
                            [| 1uy |]
                            message
                        ]
                    |> RsaOctets.mask algorithm random

                Array.concat [ [| 0uy |] ; RsaOctets.mask algorithm block random ; block ]

        match RsaPublicKey.operation key (RsaOctets.toInteger encoded) with
        | Some encrypted -> RsaOctets.ofInteger size encrypted |> ImmutableArray.CreateRange |> Some
        | None -> failwith "logic error: the encoding starts with a 0, and the modulus of as many bytes does not"

    /// `message`, encrypted by `RsaEncryptionScheme.Pkcs1`, which is as long as the modulus. The key must pass
    /// `RsaPublicKey.check`. `None`, with nothing drawn, if the message is longer than `maxMessageLength`.
    let encryptPkcs1
        (message : ImmutableArray<byte>)
        (key : RsaPublicKey)
        (source : RandomSource<'state>)
        (state : 'state)
        : ImmutableArray<byte> option * 'state
        =
        let scheme = RsaEncryptionScheme.Pkcs1

        if message.Length > maxMessageLength scheme key then
            None, state
        else

        let length = randomLength scheme message.Length key

        /// Draws again in place of each byte that is 0.
        let rec drawNonZero (drawn : ImmutableArray<byte>) (state : 'state) : ImmutableArray<byte> * 'state =
            if drawn.Length = length then
                drawn, state
            else

            let bytes, state = RandomSource.draw source (length - drawn.Length) state
            drawNonZero (drawn.AddRange (bytes.RemoveAll (fun b -> b = 0uy))) state

        let random, state = drawNonZero ImmutableArray<byte>.Empty state
        encryptWith scheme random message key, state

    /// `message`, encrypted by `RsaEncryptionScheme.Oaep`, which is as long as the modulus. `seed` must be random, and as
    /// long as the digest. The key must pass `RsaPublicKey.check`. `None` if the message is longer than
    /// `maxMessageLength`.
    let encryptOaep
        (algorithm : DigestAlgorithm)
        (seed : ImmutableArray<byte>)
        (message : ImmutableArray<byte>)
        (key : RsaPublicKey)
        : ImmutableArray<byte> option
        =
        encryptWith (RsaEncryptionScheme.Oaep algorithm) seed message key

    /// The message in `encoded`, which is what a ciphertext decrypts to, or `None` if it is not padded as
    /// `scheme` pads.
    let private decode (scheme : RsaEncryptionScheme) (encoded : byte[]) : ImmutableArray<byte> option =
        let message =
            match scheme with
            | RsaEncryptionScheme.Pkcs1 ->
                if encoded.Length < 11 || encoded.[0] <> 0uy || encoded.[1] <> 2uy then
                    None
                else

                match Array.IndexOf (encoded, 0uy, 2) with
                // None, or fewer than eight bytes of padding before it.
                | zero when zero < 10 -> None
                | zero -> Some (Array.skip (zero + 1) encoded)
            | RsaEncryptionScheme.Oaep algorithm ->
                if encoded.Length < overhead scheme || encoded.[0] <> 0uy then
                    None
                else

                let digestSize = DigestAlgorithm.digestSize algorithm
                let seed, block = Array.splitAt digestSize (Array.skip 1 encoded)
                let seed = RsaOctets.mask algorithm block seed
                let label, rest = Array.splitAt digestSize (RsaOctets.mask algorithm seed block)

                match Array.tryFindIndex (fun b -> b <> 0uy) rest with
                | Some one when rest.[one] = 1uy && label = RsaOctets.digest algorithm [] ->
                    Some (Array.skip (one + 1) rest)
                | Some _
                | None -> None

        message |> Option.map ImmutableArray.CreateRange

    /// The message that `ciphertext` is the encryption of. The key must pass `RsaPrivateKey.check`.
    let decrypt
        (scheme : RsaEncryptionScheme)
        (ciphertext : ImmutableArray<byte>)
        (key : RsaPrivateKey)
        : Result<ImmutableArray<byte>, RsaDecryptionFailure>
        =
        let size = RsaPublicKey.size key.Public

        if ciphertext.Length <> size then
            Error RsaDecryptionFailure.CiphertextOutOfRange
        else

        let number = RsaOctets.toInteger (Seq.toArray ciphertext)

        if number >= key.Public.Modulus then
            Error RsaDecryptionFailure.CiphertextOutOfRange
        else

        match RsaPrivateKey.operation key number with
        | None -> Error RsaDecryptionFailure.PrimesNotOddPrimes
        | Some encoded ->

        match decode scheme (RsaOctets.ofInteger size encoded) with
        | None -> Error RsaDecryptionFailure.BadPadding
        | Some message -> Ok message
