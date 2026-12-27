namespace WoofWare.PawPrint

open System.Collections.Immutable
open WoofWare.DeterministicCrypto

/// How far one `EVP_CIPHER_CTX` for a block cipher without authentication has got.
[<RequireQualifiedAccess>]
type EvpCipherProgress =
    /// Accepts updates.
    | Running
    /// After `EVP_CipherFinal_ex`. OpenSSL permits no further `EVP_CipherUpdate` on such a context,
    /// only a re-initialisation.
    | Finalised

/// An `EVP_CIPHER_CTX` for a block cipher in one of the `BlockCipherMode`s.
type EvpBlockCipherContext =
    {
        State : BlockCipherState
        /// Whether OpenSSL applies PKCS#7 padding itself, as it does until told not to.
        Padding : bool
        Progress : EvpCipherProgress
    }

/// How far one `EVP_CIPHER_CTX` for an `AeadCipher` has got.
[<RequireQualifiedAccess>]
type EvpAeadPhase =
    | AwaitingKey
    /// Has a key, but no nonce to use it with.
    | AwaitingNonce of AeadKey
    /// Part of the way through a message. A decryption may have been given the tag to check.
    | Running of AeadMessage * expectedTag : ImmutableArray<byte> option
    /// After `EVP_CipherFinal_ex`, with the whole tag if it was encrypting. A nonce is good for one
    /// message, so nothing more can be fed until there is another.
    | Finalised of AeadKey * tag : ImmutableArray<byte> option

[<RequireQualifiedAccess>]
module EvpAeadPhase =
    let key (phase : EvpAeadPhase) : AeadKey option =
        match phase with
        | EvpAeadPhase.AwaitingKey -> None
        | EvpAeadPhase.AwaitingNonce key
        | EvpAeadPhase.Finalised (key, _) -> Some key
        | EvpAeadPhase.Running (message, _) -> Some (AeadMessage.key message)

/// What one `EVP_CIPHER_CTX` holds.
[<RequireQualifiedAccess>]
type EvpCipherContext =
    | Block of EvpBlockCipherContext
    | Aead of AeadCipher * EvpAeadPhase

/// Every live `EVP_CIPHER_CTX`, keyed by the handle the guest holds.
type EvpCipherRegistry = OpenSslObjectTable<EvpCipherCtxHandle, EvpCipherContext>
