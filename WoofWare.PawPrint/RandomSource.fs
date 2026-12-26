namespace WoofWare.PawPrint

open System.Collections.Immutable

/// Where random bytes come from: given how many are wanted, and the state of whatever makes them, it gives that many and
/// the state afterwards.
///
/// What is made with the bytes is only as secret as they are. If it always gave the same ones, an operation that rejects
/// them and draws again would not end.
type RandomSource<'state> = int -> 'state -> ImmutableArray<byte> * 'state

[<RequireQualifiedAccess>]
module internal RandomSource =
    /// `length` bytes from `source`, which must give that many.
    let draw (source : RandomSource<'state>) (length : int) (state : 'state) : ImmutableArray<byte> * 'state =
        let bytes, state = source length state

        if bytes.Length <> length then
            invalidArg (nameof source) $"the source of randomness gave %d{bytes.Length} bytes when asked for %d{length}"

        bytes, state

    /// Attempts something again and again, each time from the state that the last attempt left, until it succeeds.
    let rec untilSome (attempt : 'state -> 'result option * 'state) (state : 'state) : 'result * 'state =
        match attempt state with
        | Some result, state -> result, state
        | None, state -> untilSome attempt state
