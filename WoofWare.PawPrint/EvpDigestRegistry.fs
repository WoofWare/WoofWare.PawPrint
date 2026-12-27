namespace WoofWare.PawPrint

open System.Collections.Immutable
open WoofWare.DeterministicCrypto

[<RequireQualifiedAccess>]
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module EvpXofAlgorithm =
    let strength (algorithm : EvpXofAlgorithm) : ShakeStrength =
        match algorithm with
        | EvpXofAlgorithm.Shake128 -> ShakeStrength.Bits128
        | EvpXofAlgorithm.Shake256 -> ShakeStrength.Bits256

    let ofStrength (strength : ShakeStrength) : EvpXofAlgorithm =
        match strength with
        | ShakeStrength.Bits128 -> EvpXofAlgorithm.Shake128
        | ShakeStrength.Bits256 -> EvpXofAlgorithm.Shake256

/// What an `EVP_MD_CTX` initialised with an extendable-output function is doing.
[<RequireQualifiedAccess>]
type EvpXofContext =
    /// Between `EVP_DigestInit_ex` and the first request for output: accepts updates.
    | Absorbing of ShakeState
    /// After `EVP_DigestSqueeze`, which can be called again for the bytes that follow.
    | Squeezing of ShakeOutput
    /// After `EVP_DigestFinalXOF`: accepts only a re-initialisation.
    | Finalised of EvpXofAlgorithm

/// What one `EVP_MD_CTX` is doing.
[<RequireQualifiedAccess>]
type EvpDigestContext =
    /// Between `EVP_DigestInit_ex` and `EVP_DigestFinal_ex`: accepts updates.
    | Running of DigestState
    /// After `EVP_DigestFinal_ex`. OpenSSL permits no further `EVP_DigestUpdate` on such a
    /// context, only a re-initialisation, so the only thing kept is which algorithm it ran.
    | Finalised of DigestAlgorithm
    | Xof of EvpXofContext

[<RequireQualifiedAccess>]
module EvpDigestContext =
    /// `EVP_DigestInit_ex`: whatever the context was doing, it now runs a fresh `algorithm`.
    let reset (algorithm : EvpMdAlgorithm) : EvpDigestContext =
        match algorithm with
        | EvpMdAlgorithm.Digest algorithm -> EvpDigestContext.Running (DigestState.fresh algorithm)
        | EvpMdAlgorithm.Xof algorithm ->
            EvpXofAlgorithm.strength algorithm
            |> Shake.empty
            |> EvpXofContext.Absorbing
            |> EvpDigestContext.Xof

    let algorithm (context : EvpDigestContext) : EvpMdAlgorithm =
        match context with
        | EvpDigestContext.Running state -> EvpMdAlgorithm.Digest (DigestState.algorithm state)
        | EvpDigestContext.Finalised algorithm -> EvpMdAlgorithm.Digest algorithm
        | EvpDigestContext.Xof (EvpXofContext.Absorbing state) ->
            EvpMdAlgorithm.Xof (EvpXofAlgorithm.ofStrength (Shake.strength state))
        | EvpDigestContext.Xof (EvpXofContext.Squeezing output) ->
            EvpMdAlgorithm.Xof (EvpXofAlgorithm.ofStrength (Shake.outputStrength output))
        | EvpDigestContext.Xof (EvpXofContext.Finalised algorithm) -> EvpMdAlgorithm.Xof algorithm

    /// Fails, for an operation on a context `EVP_DigestFinal_ex` or `EVP_DigestFinalXOF` has ended.
    let private refuseFinalised (operation : string) (handle : EvpMdCtxHandle) (context : EvpDigestContext) : 'a =
        failwith
            $"%s{operation}: %O{handle} has already been finalised (it ran %O{algorithm context}). OpenSSL permits no further digest operation on such a context except EVP_DigestInit_ex; CoreLib always resets before reusing one, so this is a hand-rolled P/Invoke."

    /// Fails, for an operation OpenSSL does not define on a context that has begun to give output.
    let private refuseSqueezing (operation : string) (handle : EvpMdCtxHandle) (context : EvpDigestContext) : 'a =
        failwith
            $"%s{operation}: %O{handle} (running %O{algorithm context}) has already been read from with EVP_DigestSqueeze. OpenSSL then defines only another EVP_DigestSqueeze, a copy or a reset; CoreLib checks for this itself, so this is a hand-rolled P/Invoke."

    /// The running computation of a digest whose length is fixed, for an operation OpenSSL defines only
    /// on an initialised, not-yet-finalised context. `operation` and `handle` name the offender when it
    /// is not.
    let private running (operation : string) (handle : EvpMdCtxHandle) (context : EvpDigestContext) : DigestState =
        match context with
        | EvpDigestContext.Running state -> state
        | EvpDigestContext.Finalised _ -> refuseFinalised operation handle context
        | EvpDigestContext.Xof _ ->
            failwith
                $"%s{operation}: %O{handle} is running %O{algorithm context}, whose output has no length of its own, and PawPrint does not model what OpenSSL gives when it is not told one. CryptoNative_EvpDigestFinalXOF and CryptoNative_EvpDigestCurrentXOF take a length."

    /// The extendable-output computation still being fed, for an operation that ends its message.
    let private absorbing (operation : string) (handle : EvpMdCtxHandle) (context : EvpDigestContext) : ShakeState =
        match context with
        | EvpDigestContext.Xof (EvpXofContext.Absorbing state) -> state
        | EvpDigestContext.Xof (EvpXofContext.Squeezing _) -> refuseSqueezing operation handle context
        | EvpDigestContext.Xof (EvpXofContext.Finalised _)
        | EvpDigestContext.Finalised _ -> refuseFinalised operation handle context
        | EvpDigestContext.Running _ ->
            failwith
                $"%s{operation}: %O{handle} is running %O{algorithm context}, whose digest is of one length only. CoreLib asks for a length only of SHAKE128 and SHAKE256, so this is a hand-rolled P/Invoke, and PawPrint does not model OpenSSL's answer."

    /// `EVP_DigestUpdate`.
    let update
        (operation : string)
        (handle : EvpMdCtxHandle)
        (bytes : ImmutableArray<byte>)
        (context : EvpDigestContext)
        : EvpDigestContext
        =
        match context with
        | EvpDigestContext.Running state -> EvpDigestContext.Running (DigestState.update bytes state)
        | EvpDigestContext.Xof (EvpXofContext.Absorbing state) ->
            EvpDigestContext.Xof (EvpXofContext.Absorbing (Shake.update bytes state))
        | EvpDigestContext.Xof (EvpXofContext.Squeezing _) -> refuseSqueezing operation handle context
        | EvpDigestContext.Xof (EvpXofContext.Finalised _)
        | EvpDigestContext.Finalised _ -> refuseFinalised operation handle context

    /// `EVP_DigestFinal_ex`: the digest, and the context as it is afterwards.
    let finalise
        (operation : string)
        (handle : EvpMdCtxHandle)
        (context : EvpDigestContext)
        : ImmutableArray<byte> * EvpDigestContext
        =
        let state = running operation handle context
        DigestState.digest state, EvpDigestContext.Finalised (DigestState.algorithm state)

    /// `EVP_DigestFinal_ex` on a copy of the context: the digest so far, with the context left
    /// running.
    let current (operation : string) (handle : EvpMdCtxHandle) (context : EvpDigestContext) : ImmutableArray<byte> =
        DigestState.digest (running operation handle context)

    /// `EVP_DigestFinalXOF`: the first `length` bytes of output, and the context as it is afterwards.
    let finaliseXof
        (operation : string)
        (handle : EvpMdCtxHandle)
        (length : int)
        (context : EvpDigestContext)
        : ImmutableArray<byte> * EvpDigestContext
        =
        let state = absorbing operation handle context

        fst (Shake.read length (Shake.output state)),
        EvpDigestContext.Xof (EvpXofContext.Finalised (EvpXofAlgorithm.ofStrength (Shake.strength state)))

    /// `EVP_DigestSqueeze`: the next `length` bytes of output, and the context as it is afterwards.
    let squeeze
        (operation : string)
        (handle : EvpMdCtxHandle)
        (length : int)
        (context : EvpDigestContext)
        : ImmutableArray<byte> * EvpDigestContext
        =
        let output =
            match context with
            | EvpDigestContext.Xof (EvpXofContext.Squeezing output) -> output
            | _ -> Shake.output (absorbing operation handle context)

        let bytes, output = Shake.read length output
        bytes, EvpDigestContext.Xof (EvpXofContext.Squeezing output)

/// Every live `EVP_MD_CTX`, keyed by the handle the guest holds.
type EvpDigestRegistry = OpenSslObjectTable<EvpMdCtxHandle, EvpDigestContext>

[<RequireQualifiedAccess>]
module EvpDigestRegistry =
    let empty () : EvpDigestRegistry = OpenSslObjectTable.empty ()

    /// `EVP_MD_CTX_new` followed by `EVP_DigestInit_ex`: a fresh context running `algorithm`.
    let create (algorithm : EvpMdAlgorithm) (registry : EvpDigestRegistry) : EvpMdCtxHandle * EvpDigestRegistry =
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
