namespace WoofWare.PawPrint.Test

open System.Security.Cryptography
open NUnit.Framework
open WoofWare.PawPrint

/// Which of the digests PawPrint models the test host has too. SHA-3 is missing from .NET on some hosts,
/// macOS among them.
[<RequireQualifiedAccess>]
module HostDigest =
    let isSupported (algorithm : EvpDigestAlgorithm) : bool =
        match algorithm with
        | EvpDigestAlgorithm.Md5
        | EvpDigestAlgorithm.Sha1
        | EvpDigestAlgorithm.Sha256
        | EvpDigestAlgorithm.Sha384
        | EvpDigestAlgorithm.Sha512 -> true
        | EvpDigestAlgorithm.Sha3_256 -> SHA3_256.IsSupported
        | EvpDigestAlgorithm.Sha3_384 -> SHA3_384.IsSupported
        | EvpDigestAlgorithm.Sha3_512 -> SHA3_512.IsSupported

    /// Skips the running test if the host lacks `algorithm`, and so cannot be the oracle for it.
    /// `TestSha3` compares SHA-3 with recorded answers on every host.
    let require (algorithm : EvpDigestAlgorithm) : unit =
        if not (isSupported algorithm) then
            Assert.Ignore $"this host's .NET has no %O{algorithm} to compare with"
