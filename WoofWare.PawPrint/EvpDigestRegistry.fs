namespace WoofWare.PawPrint

open System.Collections.Immutable

// The type itself is in `AbstractMachineDomain.fs`, early enough for `NativeIntSource` to
// name it; the module suffix is what lets the two live in different files.
[<RequireQualifiedAccess>]
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module EvpDigestAlgorithm =
    /// `EVP_MD_get_size`: the byte length of a finished digest.
    let digestSize (algorithm : EvpDigestAlgorithm) : int =
        match algorithm with
        | EvpDigestAlgorithm.Md5 -> Md5.DigestSize
        | EvpDigestAlgorithm.Sha1 -> Sha1.DigestSize
        | EvpDigestAlgorithm.Sha256 -> Sha256.DigestSize
        | EvpDigestAlgorithm.Sha384 -> Sha384.DigestSize
        | EvpDigestAlgorithm.Sha512 -> Sha512.DigestSize
        | EvpDigestAlgorithm.Sha3_256 -> Sha3.digestSize Sha3Size.Bits256
        | EvpDigestAlgorithm.Sha3_384 -> Sha3.digestSize Sha3Size.Bits384
        | EvpDigestAlgorithm.Sha3_512 -> Sha3.digestSize Sha3Size.Bits512

    /// `EVP_MD_get_block_size`: the byte length of the blocks the algorithm divides a message into.
    let blockSize (algorithm : EvpDigestAlgorithm) : int =
        match algorithm with
        | EvpDigestAlgorithm.Md5
        | EvpDigestAlgorithm.Sha1
        | EvpDigestAlgorithm.Sha256 -> 64
        | EvpDigestAlgorithm.Sha384
        | EvpDigestAlgorithm.Sha512 -> 128
        | EvpDigestAlgorithm.Sha3_256 -> Sha3.blockSize Sha3Size.Bits256
        | EvpDigestAlgorithm.Sha3_384 -> Sha3.blockSize Sha3Size.Bits384
        | EvpDigestAlgorithm.Sha3_512 -> Sha3.blockSize Sha3Size.Bits512

/// A running digest computation: the algorithm and its state, kept together so that they
/// cannot disagree.
[<RequireQualifiedAccess>]
type EvpDigestState =
    | Md5 of Md5State
    | Sha1 of Sha1State
    | Sha256 of Sha256State
    | Sha384 of Sha384State
    | Sha512 of Sha512State
    | Sha3 of Sha3State

[<RequireQualifiedAccess>]
module EvpDigestState =
    /// `EVP_DigestInit_ex`: a fresh computation for `algorithm`.
    let fresh (algorithm : EvpDigestAlgorithm) : EvpDigestState =
        match algorithm with
        | EvpDigestAlgorithm.Md5 -> EvpDigestState.Md5 Md5.empty
        | EvpDigestAlgorithm.Sha1 -> EvpDigestState.Sha1 Sha1.empty
        | EvpDigestAlgorithm.Sha256 -> EvpDigestState.Sha256 Sha256.empty
        | EvpDigestAlgorithm.Sha384 -> EvpDigestState.Sha384 Sha384.empty
        | EvpDigestAlgorithm.Sha512 -> EvpDigestState.Sha512 Sha512.empty
        | EvpDigestAlgorithm.Sha3_256 -> EvpDigestState.Sha3 (Sha3.empty Sha3Size.Bits256)
        | EvpDigestAlgorithm.Sha3_384 -> EvpDigestState.Sha3 (Sha3.empty Sha3Size.Bits384)
        | EvpDigestAlgorithm.Sha3_512 -> EvpDigestState.Sha3 (Sha3.empty Sha3Size.Bits512)

    let algorithm (state : EvpDigestState) : EvpDigestAlgorithm =
        match state with
        | EvpDigestState.Md5 _ -> EvpDigestAlgorithm.Md5
        | EvpDigestState.Sha1 _ -> EvpDigestAlgorithm.Sha1
        | EvpDigestState.Sha256 _ -> EvpDigestAlgorithm.Sha256
        | EvpDigestState.Sha384 _ -> EvpDigestAlgorithm.Sha384
        | EvpDigestState.Sha512 _ -> EvpDigestAlgorithm.Sha512
        | EvpDigestState.Sha3 sha ->
            match Sha3.size sha with
            | Sha3Size.Bits256 -> EvpDigestAlgorithm.Sha3_256
            | Sha3Size.Bits384 -> EvpDigestAlgorithm.Sha3_384
            | Sha3Size.Bits512 -> EvpDigestAlgorithm.Sha3_512

    /// `EVP_DigestUpdate`.
    let update (bytes : ImmutableArray<byte>) (state : EvpDigestState) : EvpDigestState =
        match state with
        | EvpDigestState.Md5 md5 -> EvpDigestState.Md5 (Md5.update bytes md5)
        | EvpDigestState.Sha1 sha -> EvpDigestState.Sha1 (Sha1.update bytes sha)
        | EvpDigestState.Sha256 sha -> EvpDigestState.Sha256 (Sha256.update bytes sha)
        | EvpDigestState.Sha384 sha -> EvpDigestState.Sha384 (Sha384.update bytes sha)
        | EvpDigestState.Sha512 sha -> EvpDigestState.Sha512 (Sha512.update bytes sha)
        | EvpDigestState.Sha3 sha -> EvpDigestState.Sha3 (Sha3.update bytes sha)

    /// The digest of everything fed so far, of length `EvpDigestAlgorithm.digestSize`. Pure:
    /// whether the context may continue is the context's business, not the computation's.
    let digest (state : EvpDigestState) : ImmutableArray<byte> =
        match state with
        | EvpDigestState.Md5 md5 -> Md5.finish md5
        | EvpDigestState.Sha1 sha -> Sha1.finish sha
        | EvpDigestState.Sha256 sha -> Sha256.finish sha
        | EvpDigestState.Sha384 sha -> Sha384.finish sha
        | EvpDigestState.Sha512 sha -> Sha512.finish sha
        | EvpDigestState.Sha3 sha -> Sha3.finish sha

/// What one `EVP_MD_CTX` is doing.
[<RequireQualifiedAccess>]
type EvpDigestContext =
    /// Between `EVP_DigestInit_ex` and `EVP_DigestFinal_ex`: accepts updates.
    | Running of EvpDigestState
    /// After `EVP_DigestFinal_ex`. OpenSSL permits no further `EVP_DigestUpdate` on such a
    /// context, only a re-initialisation, so the only thing kept is which algorithm it ran.
    | Finalised of EvpDigestAlgorithm

[<RequireQualifiedAccess>]
module EvpDigestContext =
    /// `EVP_DigestInit_ex`: whatever the context was doing, it now runs a fresh `algorithm`.
    let reset (algorithm : EvpDigestAlgorithm) : EvpDigestContext =
        EvpDigestContext.Running (EvpDigestState.fresh algorithm)

    let algorithm (context : EvpDigestContext) : EvpDigestAlgorithm =
        match context with
        | EvpDigestContext.Running state -> EvpDigestState.algorithm state
        | EvpDigestContext.Finalised algorithm -> algorithm

    /// The running computation, for an operation OpenSSL defines only on an initialised,
    /// not-yet-finalised context. `operation` and `handle` name the offender when it is not.
    let private running (operation : string) (handle : EvpMdCtxHandle) (context : EvpDigestContext) : EvpDigestState =
        match context with
        | EvpDigestContext.Running state -> state
        | EvpDigestContext.Finalised algorithm ->
            failwith
                $"%s{operation}: %O{handle} has already been finalised (it ran %O{algorithm}). OpenSSL permits no further digest operation on such a context except EVP_DigestInit_ex; CoreLib always resets before reusing one, so this is a hand-rolled P/Invoke."

    /// `EVP_DigestUpdate`.
    let update
        (operation : string)
        (handle : EvpMdCtxHandle)
        (bytes : ImmutableArray<byte>)
        (context : EvpDigestContext)
        : EvpDigestContext
        =
        EvpDigestContext.Running (EvpDigestState.update bytes (running operation handle context))

    /// `EVP_DigestFinal_ex`: the digest, and the context as it is afterwards.
    let finalise
        (operation : string)
        (handle : EvpMdCtxHandle)
        (context : EvpDigestContext)
        : ImmutableArray<byte> * EvpDigestContext
        =
        let state = running operation handle context
        EvpDigestState.digest state, EvpDigestContext.Finalised (EvpDigestState.algorithm state)

    /// `EVP_DigestFinal_ex` on a copy of the context: the digest so far, with the context left
    /// running.
    let current (operation : string) (handle : EvpMdCtxHandle) (context : EvpDigestContext) : ImmutableArray<byte> =
        EvpDigestState.digest (running operation handle context)

/// Every live `EVP_MD_CTX`, keyed by the handle the guest holds.
type EvpDigestRegistry = OpenSslObjectTable<EvpMdCtxHandle, EvpDigestContext>

[<RequireQualifiedAccess>]
module EvpDigestRegistry =
    let empty () : EvpDigestRegistry = OpenSslObjectTable.empty ()

    /// `EVP_MD_CTX_new` followed by `EVP_DigestInit_ex`: a fresh context running `algorithm`.
    let create (algorithm : EvpDigestAlgorithm) (registry : EvpDigestRegistry) : EvpMdCtxHandle * EvpDigestRegistry =
        OpenSslObjectTable.add EvpMdCtxHandle (EvpDigestContext.reset algorithm) registry

    /// The context behind `handle`, which must be live: see `OpenSslObjectTable.get`.
    let get (operation : string) (handle : EvpMdCtxHandle) (registry : EvpDigestRegistry) : EvpDigestContext =
        OpenSslObjectTable.get operation handle registry

    /// Replace the context behind `handle`, which must be live.
    let set
        (operation : string)
        (handle : EvpMdCtxHandle)
        (context : EvpDigestContext)
        (registry : EvpDigestRegistry)
        : EvpDigestRegistry
        =
        OpenSslObjectTable.set operation handle context registry

    /// `EVP_MD_CTX_copy_ex` into a fresh context: a second handle whose computation continues
    /// independently of the original's.
    let copy
        (operation : string)
        (handle : EvpMdCtxHandle)
        (registry : EvpDigestRegistry)
        : EvpMdCtxHandle * EvpDigestRegistry
        =
        OpenSslObjectTable.add EvpMdCtxHandle (get operation handle registry) registry

    /// `EVP_MD_CTX_free`. Fails for a handle that is not live: that is a double free.
    let destroy (operation : string) (handle : EvpMdCtxHandle) (registry : EvpDigestRegistry) : EvpDigestRegistry =
        OpenSslObjectTable.remove operation handle registry

    /// Whether `handle` names a context that has been created and not yet destroyed.
    let isLive (handle : EvpMdCtxHandle) (registry : EvpDigestRegistry) : bool =
        OpenSslObjectTable.isLive handle registry
