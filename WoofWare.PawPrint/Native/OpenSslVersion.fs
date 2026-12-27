namespace WoofWare.PawPrint

open WoofWare.DeterministicCrypto

/// The OpenSSL that `libSystem.Security.Cryptography.Native.OpenSsl` loads on the simulated machine.
/// Only a release that real .NET has been run against is a case, and
/// `docs/plans/2026-12-22-crypto-primitives.md` records what it did there. A case stands for the release
/// as Debian and Ubuntu package it, with the `legacy` provider installed.
[<RequireQualifiedAccess>]
type OpenSslVersion =
    /// 1.1.1w, Debian bullseye's.
    | V1_1_1w
    /// 3.0.2, Ubuntu jammy's.
    | V3_0_2
    /// 3.0.22, Debian bookworm's.
    | V3_0_22
    /// 3.5.10, Debian trixie's.
    | V3_5_10
    /// 3.6.5, Debian sid's in December 2026.
    | V3_6_5

[<RequireQualifiedAccess>]
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module OpenSslVersion =
    /// `OpenSSL_version_num ()`.
    let number (version : OpenSslVersion) : int64 =
        match version with
        | OpenSslVersion.V1_1_1w -> 0x1010117fL
        | OpenSslVersion.V3_0_2 -> 0x30000020L
        | OpenSslVersion.V3_0_22 -> 0x30000160L
        | OpenSslVersion.V3_5_10 -> 0x305000a0L
        | OpenSslVersion.V3_6_5 -> 0x30600050L

    /// Whether it has `EVP_DigestSqueeze`.
    let hasDigestSqueeze (version : OpenSslVersion) : bool =
        match version with
        | OpenSslVersion.V1_1_1w
        | OpenSslVersion.V3_0_2
        | OpenSslVersion.V3_0_22 -> false
        | OpenSslVersion.V3_5_10
        | OpenSslVersion.V3_6_5 -> true

    /// Whether it is OpenSSL 3 or later, whose keys providers make (`EVP_PKEY_fromdata`).
    let hasProviders (version : OpenSslVersion) : bool =
        match version with
        | OpenSslVersion.V1_1_1w -> false
        | OpenSslVersion.V3_0_2
        | OpenSslVersion.V3_0_22
        | OpenSslVersion.V3_5_10
        | OpenSslVersion.V3_6_5 -> true

    /// Whether it has `EVP_KDF_fetch`, and with it HKDF and KBKDF.
    let hasEvpKdf (version : OpenSslVersion) : bool =
        match version with
        | OpenSslVersion.V1_1_1w -> false
        | OpenSslVersion.V3_0_2
        | OpenSslVersion.V3_0_22
        | OpenSslVersion.V3_5_10
        | OpenSslVersion.V3_6_5 -> true

    /// Whether `EVP_KDF_derive` reports an error for a parameter that is a null pointer, rather than only
    /// failing. False where there is no `EVP_KDF_derive`.
    let kdfReportsNullParameter (version : OpenSslVersion) : bool =
        match version with
        | OpenSslVersion.V1_1_1w
        | OpenSslVersion.V3_0_2
        | OpenSslVersion.V3_0_22 -> false
        | OpenSslVersion.V3_5_10
        | OpenSslVersion.V3_6_5 -> true

    /// Whether signing with an elliptic curve key reports an error for a buffer that is too short, rather than
    /// only failing.
    let reportsShortSignatureBuffer (version : OpenSslVersion) : bool =
        match version with
        | OpenSslVersion.V3_0_2
        | OpenSslVersion.V3_0_22 -> false
        | OpenSslVersion.V1_1_1w
        | OpenSslVersion.V3_5_10
        | OpenSslVersion.V3_6_5 -> true

    /// Whether `EVP_PKEY2PKCS8` makes something of an RSA key that has no private half, rather than fail.
    let writesPkcs8WithoutPrivateKey (version : OpenSslVersion) : bool =
        match version with
        | OpenSslVersion.V1_1_1w -> true
        | OpenSslVersion.V3_0_2
        | OpenSslVersion.V3_0_22
        | OpenSslVersion.V3_5_10
        | OpenSslVersion.V3_6_5 -> false

    /// Whether the shim looks for an RSA key's private half before OpenSSL is given anything to sign
    /// or decrypt.
    let checksPrivateKeyFirst (version : OpenSslVersion) : bool =
        match version with
        | OpenSslVersion.V1_1_1w -> true
        | OpenSslVersion.V3_0_2
        | OpenSslVersion.V3_0_22
        | OpenSslVersion.V3_5_10
        | OpenSslVersion.V3_6_5 -> false

    /// How it makes an RSA key of `bits` bits.
    let rsaKeyGeneration (bits : int) (version : OpenSslVersion) : RsaKeyGenerationMethod =
        match version with
        | OpenSslVersion.V1_1_1w -> RsaKeyGenerationMethod.Traditional
        | OpenSslVersion.V3_0_2
        | OpenSslVersion.V3_0_22
        | OpenSslVersion.V3_5_10
        | OpenSslVersion.V3_6_5 when bits < 2048 -> RsaKeyGenerationMethod.Traditional
        | OpenSslVersion.V3_0_2 -> RsaKeyGenerationMethod.Sp80056B false
        | OpenSslVersion.V3_0_22
        | OpenSslVersion.V3_5_10
        | OpenSslVersion.V3_6_5 -> RsaKeyGenerationMethod.Sp80056B true

    /// Whether its HKDF takes an info of `length` bytes. False where it has no HKDF. Throws for a length
    /// on which the version has not been measured.
    let hkdfAcceptsInfo (length : int) (version : OpenSslVersion) : bool =
        match version with
        | OpenSslVersion.V1_1_1w -> false
        | OpenSslVersion.V3_0_2 -> length <= 2048
        | OpenSslVersion.V3_0_22
        | OpenSslVersion.V3_5_10 -> length <= 32768
        | OpenSslVersion.V3_6_5 ->
            if length > 300_000_000 then
                failwith
                    $"OpenSSL 3.6.5's HKDF has been measured with an info of up to 300000000 bytes, and took them all. PawPrint does not know whether it takes %d{length}. Use a shorter info."

            true
