namespace WoofWare.PawPrint

open System.Collections.Immutable

/// A running HMAC (FIPS 198-1): the key it was given, and the message fed so far.
type HmacState =
    private
        {
            /// The inner hash, having absorbed the key's block alone: where every message starts.
            KeyedInner : EvpDigestState
            /// The outer hash, having absorbed the key's block alone.
            KeyedOuter : EvpDigestState
            /// The inner hash, having absorbed the key's block and the message so far.
            Inner : EvpDigestState
        }

[<RequireQualifiedAccess>]
module HmacState =
    /// An HMAC over `algorithm` that has been fed nothing. Any length of key will do, an empty one
    /// included.
    let create (algorithm : EvpDigestAlgorithm) (key : ImmutableArray<byte>) : HmacState =
        let blockSize = EvpDigestAlgorithm.blockSize algorithm

        // A key longer than a block is replaced by its digest; a shorter one is padded with zeros.
        let key =
            if key.Length > blockSize then
                EvpDigestState.fresh algorithm
                |> EvpDigestState.update key
                |> EvpDigestState.digest
            else
                key

        let keyed (pad : byte) : EvpDigestState =
            let block =
                ImmutableArray.CreateRange (
                    Seq.init blockSize (fun i -> (if i < key.Length then key.[i] else 0uy) ^^^ pad)
                )

            EvpDigestState.fresh algorithm |> EvpDigestState.update block

        let inner = keyed 0x36uy

        {
            KeyedInner = inner
            KeyedOuter = keyed 0x5Cuy
            Inner = inner
        }

    /// The digest this HMAC is over.
    let algorithm (state : HmacState) : EvpDigestAlgorithm = EvpDigestState.algorithm state.Inner

    /// The same algorithm and key, fed nothing.
    let restart (state : HmacState) : HmacState =
        { state with
            Inner = state.KeyedInner
        }

    /// Feed `bytes`, in any chunking.
    let update (bytes : ImmutableArray<byte>) (state : HmacState) : HmacState =
        { state with
            Inner = EvpDigestState.update bytes state.Inner
        }

    /// The MAC of everything fed so far, as long as the algorithm's digest. Pure: the state may
    /// continue afterwards.
    let mac (state : HmacState) : ImmutableArray<byte> =
        state.KeyedOuter
        |> EvpDigestState.update (EvpDigestState.digest state.Inner)
        |> EvpDigestState.digest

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
    let algorithm (context : HmacContext) : EvpDigestAlgorithm =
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
