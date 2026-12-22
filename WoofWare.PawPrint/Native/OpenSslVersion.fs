namespace WoofWare.PawPrint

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
