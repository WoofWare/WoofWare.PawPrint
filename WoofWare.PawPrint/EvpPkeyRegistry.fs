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

/// The numbers of an RSA key, or of half of one, which make a key or do not.
[<RequireQualifiedAccess>]
type ImportedRsa<'key, 'numbers> =
    | Key of 'key
    /// They do not, for this reason.
    | NotKey of 'numbers * RsaKeyFault

/// An RSA key, which OpenSSL holds in the same structure whether or not there is a private half. The shim imports numbers
/// that do not make a key, so neither half has to be one.
type RsaKeyContent =
    private
        {
            PublicHalf : ImportedRsa<RsaPublicKey, RsaPublicNumbers>
            PrivateHalf : ImportedRsa<RsaPrivateKey, RsaPrivateNumbers> option
        }

[<RequireQualifiedAccess>]
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module RsaKeyContent =
    let private publicHalfOf (numbers : RsaPublicNumbers) : ImportedRsa<RsaPublicKey, RsaPublicNumbers> =
        match RsaPublicKey.ofNumbers numbers with
        | Ok key -> ImportedRsa.Key key
        | Error fault -> ImportedRsa.NotKey (numbers, fault)

    /// A key with these numbers and no private half. If they do not make a key, `refusal` says whether that is an error.
    /// To find whether they do takes much longer than to use one.
    let ofPublicNumbers
        (refusal : RsaKeyFault -> 'refusal option)
        (numbers : RsaPublicNumbers)
        : Result<RsaKeyContent, 'refusal>
        =
        let content =
            {
                PublicHalf = publicHalfOf numbers
                PrivateHalf = None
            }

        match content.PublicHalf with
        | ImportedRsa.Key _ -> Ok content
        | ImportedRsa.NotKey (_, fault) ->
            match refusal fault with
            | Some refusal -> Error refusal
            | None -> Ok content

    let ofPrivateKey (key : RsaPrivateKey) : RsaKeyContent =
        {
            PublicHalf = ImportedRsa.Key (RsaPrivateKey.publicKey key)
            PrivateHalf = Some (ImportedRsa.Key key)
        }

    /// A key with these numbers. If they do not make a key, `refusal` says whether that is an error. To find whether they
    /// do takes much longer than to use one.
    let ofPrivateNumbers
        (refusal : RsaKeyFault -> 'refusal option)
        (numbers : RsaPrivateNumbers)
        : Result<RsaKeyContent, 'refusal>
        =
        match RsaPrivateKey.ofNumbers numbers with
        | Ok key -> Ok (ofPrivateKey key)
        | Error fault ->

        match refusal fault with
        | Some refusal -> Error refusal
        | None ->
            // Only now, because it takes long for a large modulus.
            Ok
                {
                    PublicHalf = publicHalfOf numbers.Public
                    PrivateHalf = Some (ImportedRsa.NotKey (numbers, fault))
                }

    let publicHalf (content : RsaKeyContent) : ImportedRsa<RsaPublicKey, RsaPublicNumbers> = content.PublicHalf

    /// `None` if there is none.
    let privateHalf (content : RsaKeyContent) : ImportedRsa<RsaPrivateKey, RsaPrivateNumbers> option =
        content.PrivateHalf

    let publicNumbers (content : RsaKeyContent) : RsaPublicNumbers =
        match content.PublicHalf with
        | ImportedRsa.Key key -> RsaPublicKey.numbers key
        | ImportedRsa.NotKey (numbers, _) -> numbers

    /// `None` if there is no private half.
    let privateNumbers (content : RsaKeyContent) : RsaPrivateNumbers option =
        content.PrivateHalf
        |> Option.map (fun half ->
            match half with
            | ImportedRsa.Key key -> RsaPrivateKey.numbers key
            | ImportedRsa.NotKey (numbers, _) -> numbers
        )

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
