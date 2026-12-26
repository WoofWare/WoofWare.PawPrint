namespace WoofWare.PawPrint.Test

open System.Security.Cryptography
open NUnit.Framework
open WoofWare.PawPrint

/// Which of the digests PawPrint models the test host has too. SHA-3 is missing from .NET on some hosts,
/// macOS among them.
[<RequireQualifiedAccess>]
module HostDigest =
    let isSupported (algorithm : DigestAlgorithm) : bool =
        match algorithm with
        | DigestAlgorithm.Md5
        | DigestAlgorithm.Sha1
        | DigestAlgorithm.Sha256
        | DigestAlgorithm.Sha384
        | DigestAlgorithm.Sha512 -> true
        | DigestAlgorithm.Sha3_256 -> SHA3_256.IsSupported
        | DigestAlgorithm.Sha3_384 -> SHA3_384.IsSupported
        | DigestAlgorithm.Sha3_512 -> SHA3_512.IsSupported

    /// Skips the running test if the host lacks `algorithm`, and so cannot be the oracle for it.
    /// `TestSha3` compares SHA-3 with recorded answers on every host.
    let require (algorithm : DigestAlgorithm) : unit =
        if not (isSupported algorithm) then
            Assert.Ignore $"this host's .NET has no %O{algorithm} to compare with"
