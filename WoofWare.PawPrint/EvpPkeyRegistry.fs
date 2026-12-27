namespace WoofWare.PawPrint

open WoofWare.DeterministicCrypto

/// What an `EC_KEY` has.
[<RequireQualifiedAccess>]
type EcKeyContent =
    /// Its curve, and no numbers yet.
    | OnlyCurve of EcCurve
    | Public of EcPublicKey
    | Private of EcPrivateKey

[<RequireQualifiedAccess>]
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module EcKeyContent =
    let curve (content : EcKeyContent) : EcCurve =
        match content with
        | EcKeyContent.OnlyCurve curve -> curve
        | EcKeyContent.Public key -> EcPublicKey.curve key
        | EcKeyContent.Private key -> EcPrivateKey.curve key

/// The object behind an `EC_KEY*`.
type EcKeyObject =
    {
        Key : EcKeyContent
        /// How many times it must be freed before it is gone. At least 1.
        References : int
    }

type EcKeyRegistry = OpenSslObjectTable<EcKeyHandle, EcKeyObject>

/// An RSA key, which OpenSSL holds in the same structure whether or not there is a private half. These are the numbers and
/// not a key, because the shim imports some that do not make one.
[<RequireQualifiedAccess>]
type RsaKeyContent =
    | Public of RsaPublicNumbers
    | Private of RsaPrivateNumbers

[<RequireQualifiedAccess>]
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module RsaKeyContent =
    /// The public half.
    let publicNumbers (key : RsaKeyContent) : RsaPublicNumbers =
        match key with
        | RsaKeyContent.Public key -> key
        | RsaKeyContent.Private key -> key.Public

/// The key that an `EVP_PKEY` has.
[<RequireQualifiedAccess>]
type EvpPkeyContent =
    /// `EVP_PKEY_new` makes one without a key.
    | Empty
    | Rsa of RsaKeyContent
    /// This `EC_KEY`, to which the `EVP_PKEY` has one reference of its own.
    | Ec of EcKeyHandle

/// The object behind an `EVP_PKEY*`.
type EvpPkey =
    {
        Content : EvpPkeyContent
        /// How many times it must be freed before it is gone. At least 1.
        References : int
    }

type EvpPkeyRegistry = OpenSslObjectTable<EvpPkeyHandle, EvpPkey>

/// The `BIGNUM`s that the guest has to free.
type BigNumRegistry = OpenSslObjectTable<BigNumHandle, System.Numerics.BigInteger>
