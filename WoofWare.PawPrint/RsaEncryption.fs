namespace WoofWare.PawPrint

open System
open System.Collections.Immutable
open System.Numerics

/// The two encryption schemes of PKCS#1 (RFC 8017).
[<RequireQualifiedAccess>]
type RsaEncryptionScheme =
    /// RSAES-PKCS1-v1_5.
    | Pkcs1
    /// RSAES-OAEP with MGF1, this digest throughout, and an empty label.
    | Oaep of EvpDigestAlgorithm

/// An `RsaEncryptionScheme` without its digest.
[<RequireQualifiedAccess>]
type RsaEncryptionPadding =
    | Pkcs1
    | Oaep

/// Why a message cannot be encrypted.
[<RequireQualifiedAccess>]
type RsaEncryptionFailure =
    /// `RsaPublicKeyFault.BadExponent`.
    | BadPublicExponent
    /// There is no room in the modulus for the message, or for any.
    | MessageTooLong of RsaEncryptionPadding
    /// `RsaPublicKeyFault.EvenModulus`.
    | EvenModulus

/// Why a ciphertext as long as the modulus cannot be decrypted.
[<RequireQualifiedAccess>]
type RsaDecryptionFailure =
    | NoPrivateKey of RsaEncryptionPadding
    /// The number it makes is not below the modulus.
    | CiphertextTooLarge of RsaEncryptionPadding
    /// The modulus is even, and there is no private key either.
    | EvenModulus of RsaEncryptionPadding
    | BadPadding of RsaEncryptionPadding

[<RequireQualifiedAccess>]
module RsaEncryption =
    let padding (scheme : RsaEncryptionScheme) : RsaEncryptionPadding =
        match scheme with
        | RsaEncryptionScheme.Pkcs1 -> RsaEncryptionPadding.Pkcs1
        | RsaEncryptionScheme.Oaep _ -> RsaEncryptionPadding.Oaep

    /// How many bytes of the modulus are not the message's, at least.
    let private overhead (scheme : RsaEncryptionScheme) : int =
        match scheme with
        | RsaEncryptionScheme.Pkcs1 -> 11
        | RsaEncryptionScheme.Oaep algorithm -> 2 * EvpDigestAlgorithm.digestSize algorithm + 2

    /// What stops `key` from encrypting a message of `messageLength` bytes, or the first of the things that do
    /// in the order OpenSSL looks for them.
    let failure (scheme : RsaEncryptionScheme) (messageLength : int) (key : RsaKey) : RsaEncryptionFailure option =
        let tooLong =
            if messageLength > RsaKey.size key - overhead scheme then
                Some (RsaEncryptionFailure.MessageTooLong (padding scheme))
            else
                None

        match RsaKey.publicKeyFault key with
        | None -> tooLong
        | Some RsaPublicKeyFault.EvenModulus -> tooLong |> Option.orElse (Some RsaEncryptionFailure.EvenModulus)
        | Some RsaPublicKeyFault.BadExponent ->
            match scheme with
            | RsaEncryptionScheme.Pkcs1 -> Some RsaEncryptionFailure.BadPublicExponent
            // OAEP pads the message before it looks at the key.
            | RsaEncryptionScheme.Oaep _ -> tooLong |> Option.orElse (Some RsaEncryptionFailure.BadPublicExponent)

    /// How many random bytes the encryption of a message of `messageLength` bytes takes. For PKCS#1 none of them
    /// may be 0.
    let randomLength (scheme : RsaEncryptionScheme) (messageLength : int) (key : RsaKey) : int =
        match scheme with
        | RsaEncryptionScheme.Pkcs1 -> RsaKey.size key - messageLength - 3
        | RsaEncryptionScheme.Oaep algorithm -> EvpDigestAlgorithm.digestSize algorithm

    /// `message`, encrypted. There must be no `failure`, and `random` must be as `randomLength` says.
    let encrypt
        (scheme : RsaEncryptionScheme)
        (random : ImmutableArray<byte>)
        (message : ImmutableArray<byte>)
        (key : RsaKey)
        : ImmutableArray<byte>
        =
        let size = RsaKey.size key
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

        match RsaKey.publicOperation key (RsaOctets.toInteger encoded) with
        | Some encrypted -> RsaOctets.ofInteger size encrypted |> ImmutableArray.CreateRange
        | None -> failwith "RsaEncryption.encrypt: the key cannot encrypt, which RsaEncryption.failure says."

    /// The message in `encoded`, which is what a ciphertext decrypts to, or `None` if it is not padded as
    /// `scheme` pads.
    let decode (scheme : RsaEncryptionScheme) (key : RsaKey) (encoded : BigInteger) : ImmutableArray<byte> option =
        let encoded = RsaOctets.ofInteger (RsaKey.size key) encoded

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

                let digestSize = EvpDigestAlgorithm.digestSize algorithm
                let seed, block = Array.splitAt digestSize (Array.skip 1 encoded)
                let seed = RsaOctets.mask algorithm block seed
                let label, rest = Array.splitAt digestSize (RsaOctets.mask algorithm seed block)

                match Array.tryFindIndex (fun b -> b <> 0uy) rest with
                | Some one when rest.[one] = 1uy && label = RsaOctets.digest algorithm [] ->
                    Some (Array.skip (one + 1) rest)
                | Some _
                | None -> None

        message |> Option.map ImmutableArray.CreateRange
