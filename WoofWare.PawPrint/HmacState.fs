namespace WoofWare.PawPrint

open System.Collections.Immutable

/// A running HMAC (FIPS 198-1): the key it was given, and the message fed so far.
type HmacState =
    private
        {
            /// The inner hash, having absorbed the key's block alone: where every message starts.
            KeyedInner : DigestState
            /// The outer hash, having absorbed the key's block alone.
            KeyedOuter : DigestState
            /// The inner hash, having absorbed the key's block and the message so far.
            Inner : DigestState
        }

[<RequireQualifiedAccess>]
module HmacState =
    /// An HMAC over `algorithm` that has been fed nothing. Any length of key will do, an empty one
    /// included.
    let create (algorithm : DigestAlgorithm) (key : ImmutableArray<byte>) : HmacState =
        let blockSize = DigestAlgorithm.blockSize algorithm

        // A key longer than a block is replaced by its digest; a shorter one is padded with zeros.
        let key =
            if key.Length > blockSize then
                DigestState.fresh algorithm |> DigestState.update key |> DigestState.digest
            else
                key

        let keyed (pad : byte) : DigestState =
            let block =
                ImmutableArray.CreateRange (
                    Seq.init blockSize (fun i -> (if i < key.Length then key.[i] else 0uy) ^^^ pad)
                )

            DigestState.fresh algorithm |> DigestState.update block

        let inner = keyed 0x36uy

        {
            KeyedInner = inner
            KeyedOuter = keyed 0x5Cuy
            Inner = inner
        }

    /// The digest this HMAC is over.
    let algorithm (state : HmacState) : DigestAlgorithm = DigestState.algorithm state.Inner

    /// The same algorithm and key, fed nothing.
    let restart (state : HmacState) : HmacState =
        { state with
            Inner = state.KeyedInner
        }

    /// Feed `bytes`, in any chunking.
    let update (bytes : ImmutableArray<byte>) (state : HmacState) : HmacState =
        { state with
            Inner = DigestState.update bytes state.Inner
        }

    /// The MAC of everything fed so far, as long as the algorithm's digest. Pure: the state may
    /// continue afterwards.
    let mac (state : HmacState) : ImmutableArray<byte> =
        state.KeyedOuter
        |> DigestState.update (DigestState.digest state.Inner)
        |> DigestState.digest
