namespace WoofWare.PawPrint

open System.Collections.Immutable
open WoofWare.DeterministicCrypto

/// What one HMAC context is doing.
[<RequireQualifiedAccess>]
type HmacContext =
    /// Accepts updates.
    | Running of HmacState
    /// After `HMAC_Final`: the state as it was then. OpenSSL permits no further use of such a
    /// context except a reset, which keeps the key.
    | Finalised of HmacState

[<RequireQualifiedAccess>]
module HmacContext =
    /// The digest this context's HMAC is over.
    let algorithm (context : HmacContext) : DigestAlgorithm =
        match context with
        | HmacContext.Running state
        | HmacContext.Finalised state -> HmacState.algorithm state

    /// `HMAC_Init_ex` with neither a key nor a digest: whatever the context was doing, it now starts
    /// again with the key it has.
    let reset (context : HmacContext) : HmacContext =
        match context with
        | HmacContext.Running state
        | HmacContext.Finalised state -> HmacContext.Running (HmacState.restart state)

    /// The running computation, for an operation OpenSSL defines only on a context that has not been
    /// finalised. `operation` and `handle` name the offender when it has.
    let private running (operation : string) (handle : HmacCtxHandle) (context : HmacContext) : HmacState =
        match context with
        | HmacContext.Running state -> state
        | HmacContext.Finalised _ ->
            failwith
                $"%s{operation}: %O{handle} has already been finalised. OpenSSL defines no further operation on such a context except a reset; CoreLib always resets before reusing one, so this is a hand-rolled P/Invoke."

    /// `HMAC_Update`.
    let update
        (operation : string)
        (handle : HmacCtxHandle)
        (bytes : ImmutableArray<byte>)
        (context : HmacContext)
        : HmacContext
        =
        HmacContext.Running (HmacState.update bytes (running operation handle context))

    /// `HMAC_Final`: the MAC, and the context as it is afterwards.
    let finalise
        (operation : string)
        (handle : HmacCtxHandle)
        (context : HmacContext)
        : ImmutableArray<byte> * HmacContext
        =
        let state = running operation handle context
        HmacState.mac state, HmacContext.Finalised state

/// Every live HMAC context, keyed by the handle the guest holds.
type HmacRegistry = OpenSslObjectTable<HmacCtxHandle, HmacContext>
