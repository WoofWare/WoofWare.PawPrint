namespace WoofWare.PawPrint

open System.Collections.Immutable

/// HKDF (RFC 5869), over HMAC with a modelled digest.
[<RequireQualifiedAccess>]
module Hkdf =
    /// The pseudorandom key for `key`, as long as the digest. An empty `salt` is the same as an absent
    /// one.
    let extract
        (algorithm : EvpDigestAlgorithm)
        (salt : ImmutableArray<byte>)
        (key : ImmutableArray<byte>)
        : ImmutableArray<byte>
        =
        HmacState.create algorithm salt |> HmacState.update key |> HmacState.mac

    /// The longest output there is: a block's number is one byte.
    let longestOutput (algorithm : EvpDigestAlgorithm) : int =
        255 * EvpDigestAlgorithm.digestSize algorithm

    /// `length` bytes from the pseudorandom key `key`, which can be of any length. `length` must be from 0
    /// to `longestOutput`.
    let expand
        (algorithm : EvpDigestAlgorithm)
        (key : ImmutableArray<byte>)
        (info : ImmutableArray<byte>)
        (length : int)
        : ImmutableArray<byte>
        =
        if length < 0 || length > longestOutput algorithm then
            invalidArg
                (nameof length)
                $"HKDF over %O{algorithm} gives from 0 to %d{longestOutput algorithm} bytes, not %d{length}"

        let keyed = HmacState.create algorithm key
        let output = ImmutableArray.CreateBuilder<byte> length
        let mutable block = ImmutableArray<byte>.Empty
        let mutable number = 0uy

        // Each block is the MAC of the one before it, the info, and the block's number, counting from 1.
        while output.Count < length do
            number <- number + 1uy

            block <-
                keyed
                |> HmacState.update block
                |> HmacState.update info
                |> HmacState.update (ImmutableArray.Create<byte> number)
                |> HmacState.mac

            output.AddRange (block.AsSpan().Slice (0, min block.Length (length - output.Count)))

        output.ToImmutable ()
