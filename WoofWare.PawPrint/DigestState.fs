namespace WoofWare.PawPrint

open System.Collections.Immutable

/// A hash algorithm whose digests are all of one length.
[<RequireQualifiedAccess>]
type DigestAlgorithm =
    | Md5
    | Sha1
    | Sha256
    | Sha384
    | Sha512
    | Sha3_256
    | Sha3_384
    | Sha3_512

    override this.ToString () =
        match this with
        | DigestAlgorithm.Md5 -> "MD5"
        | DigestAlgorithm.Sha1 -> "SHA-1"
        | DigestAlgorithm.Sha256 -> "SHA-256"
        | DigestAlgorithm.Sha384 -> "SHA-384"
        | DigestAlgorithm.Sha512 -> "SHA-512"
        | DigestAlgorithm.Sha3_256 -> "SHA3-256"
        | DigestAlgorithm.Sha3_384 -> "SHA3-384"
        | DigestAlgorithm.Sha3_512 -> "SHA3-512"

[<RequireQualifiedAccess>]
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module DigestAlgorithm =
    /// The byte length of a finished digest.
    let digestSize (algorithm : DigestAlgorithm) : int =
        match algorithm with
        | DigestAlgorithm.Md5 -> Md5.DigestSize
        | DigestAlgorithm.Sha1 -> Sha1.DigestSize
        | DigestAlgorithm.Sha256 -> Sha256.DigestSize
        | DigestAlgorithm.Sha384 -> Sha384.DigestSize
        | DigestAlgorithm.Sha512 -> Sha512.DigestSize
        | DigestAlgorithm.Sha3_256 -> Sha3.digestSize Sha3Size.Bits256
        | DigestAlgorithm.Sha3_384 -> Sha3.digestSize Sha3Size.Bits384
        | DigestAlgorithm.Sha3_512 -> Sha3.digestSize Sha3Size.Bits512

    /// The byte length of the blocks the algorithm divides a message into.
    let blockSize (algorithm : DigestAlgorithm) : int =
        match algorithm with
        | DigestAlgorithm.Md5
        | DigestAlgorithm.Sha1
        | DigestAlgorithm.Sha256 -> 64
        | DigestAlgorithm.Sha384
        | DigestAlgorithm.Sha512 -> 128
        | DigestAlgorithm.Sha3_256 -> Sha3.blockSize Sha3Size.Bits256
        | DigestAlgorithm.Sha3_384 -> Sha3.blockSize Sha3Size.Bits384
        | DigestAlgorithm.Sha3_512 -> Sha3.blockSize Sha3Size.Bits512

/// A running digest computation: the algorithm and its state, kept together so that they
/// cannot disagree.
[<RequireQualifiedAccess>]
type DigestState =
    | Md5 of Md5State
    | Sha1 of Sha1State
    | Sha256 of Sha256State
    | Sha384 of Sha384State
    | Sha512 of Sha512State
    | Sha3 of Sha3State

[<RequireQualifiedAccess>]
module DigestState =
    /// A computation for `algorithm` that has been fed nothing.
    let fresh (algorithm : DigestAlgorithm) : DigestState =
        match algorithm with
        | DigestAlgorithm.Md5 -> DigestState.Md5 Md5.empty
        | DigestAlgorithm.Sha1 -> DigestState.Sha1 Sha1.empty
        | DigestAlgorithm.Sha256 -> DigestState.Sha256 Sha256.empty
        | DigestAlgorithm.Sha384 -> DigestState.Sha384 Sha384.empty
        | DigestAlgorithm.Sha512 -> DigestState.Sha512 Sha512.empty
        | DigestAlgorithm.Sha3_256 -> DigestState.Sha3 (Sha3.empty Sha3Size.Bits256)
        | DigestAlgorithm.Sha3_384 -> DigestState.Sha3 (Sha3.empty Sha3Size.Bits384)
        | DigestAlgorithm.Sha3_512 -> DigestState.Sha3 (Sha3.empty Sha3Size.Bits512)

    let algorithm (state : DigestState) : DigestAlgorithm =
        match state with
        | DigestState.Md5 _ -> DigestAlgorithm.Md5
        | DigestState.Sha1 _ -> DigestAlgorithm.Sha1
        | DigestState.Sha256 _ -> DigestAlgorithm.Sha256
        | DigestState.Sha384 _ -> DigestAlgorithm.Sha384
        | DigestState.Sha512 _ -> DigestAlgorithm.Sha512
        | DigestState.Sha3 sha ->
            match Sha3.size sha with
            | Sha3Size.Bits256 -> DigestAlgorithm.Sha3_256
            | Sha3Size.Bits384 -> DigestAlgorithm.Sha3_384
            | Sha3Size.Bits512 -> DigestAlgorithm.Sha3_512

    /// Feed `bytes`, in any chunking.
    let update (bytes : ImmutableArray<byte>) (state : DigestState) : DigestState =
        match state with
        | DigestState.Md5 md5 -> DigestState.Md5 (Md5.update bytes md5)
        | DigestState.Sha1 sha -> DigestState.Sha1 (Sha1.update bytes sha)
        | DigestState.Sha256 sha -> DigestState.Sha256 (Sha256.update bytes sha)
        | DigestState.Sha384 sha -> DigestState.Sha384 (Sha384.update bytes sha)
        | DigestState.Sha512 sha -> DigestState.Sha512 (Sha512.update bytes sha)
        | DigestState.Sha3 sha -> DigestState.Sha3 (Sha3.update bytes sha)

    /// The digest of everything fed so far, of length `DigestAlgorithm.digestSize`. The state may
    /// continue afterwards.
    let digest (state : DigestState) : ImmutableArray<byte> =
        match state with
        | DigestState.Md5 md5 -> Md5.finish md5
        | DigestState.Sha1 sha -> Sha1.finish sha
        | DigestState.Sha256 sha -> Sha256.finish sha
        | DigestState.Sha384 sha -> Sha384.finish sha
        | DigestState.Sha512 sha -> Sha512.finish sha
        | DigestState.Sha3 sha -> Sha3.finish sha
