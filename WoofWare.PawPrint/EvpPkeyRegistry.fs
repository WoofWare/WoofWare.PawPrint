namespace WoofWare.PawPrint

/// The object behind an `EVP_PKEY*`, whose key never changes.
type EvpPkey =
    {
        Key : RsaKey
        /// How many times it must be freed before it is gone. At least 1.
        References : int
    }

type EvpPkeyRegistry = OpenSslObjectTable<EvpPkeyHandle, EvpPkey>
