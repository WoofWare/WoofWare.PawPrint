namespace WoofWare.PawPrint

/// The object behind an `EC_KEY*`.
type EcKeyObject =
    {
        Key : EcKey
        /// How many times it must be freed before it is gone. At least 1.
        References : int
    }

type EcKeyRegistry = OpenSslObjectTable<EcKeyHandle, EcKeyObject>

/// The key that an `EVP_PKEY` has.
[<RequireQualifiedAccess>]
type EvpPkeyContent =
    /// `EVP_PKEY_new` makes one without a key.
    | Empty
    | Rsa of RsaKey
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
