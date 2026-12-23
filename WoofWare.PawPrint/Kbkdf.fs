namespace WoofWare.PawPrint

open System
open System.Buffers.Binary
open System.Collections.Immutable

/// KBKDF in counter mode (NIST SP 800-108), over HMAC with a modelled digest, and with the counter and the
/// output's length each encoded in 32 bits.
[<RequireQualifiedAccess>]
module Kbkdf =
    /// The longest output there is: its length in bits must fit in 32 of them.
    [<Literal>]
    let LongestOutput = 0x1FFFFFFF

    /// `length` bytes from `key`, any of whose length and those of `label` and `context` may be 0.
    /// `length` must be from 0 to `LongestOutput`.
    let derive
        (algorithm : EvpDigestAlgorithm)
        (key : ImmutableArray<byte>)
        (label : ImmutableArray<byte>)
        (context : ImmutableArray<byte>)
        (length : int)
        : ImmutableArray<byte>
        =
        if length < 0 || length > LongestOutput then
            invalidArg (nameof length) $"KBKDF gives from 0 to %d{LongestOutput} bytes, not %d{length}"

        let bigEndian (value : uint32) : ImmutableArray<byte> =
            let bytes = Array.zeroCreate<byte> 4
            BinaryPrimitives.WriteUInt32BigEndian (Span<byte> bytes, value)
            ImmutableArray.CreateRange bytes

        let keyed = HmacState.create algorithm key

        let separator = ImmutableArray.Create<byte> 0uy
        let lengthInBits = bigEndian (8u * uint32 length)

        let output = ImmutableArray.CreateBuilder<byte> length
        let mutable counter = 0u

        while output.Count < length do
            counter <- counter + 1u

            let block =
                keyed
                |> HmacState.update (bigEndian counter)
                |> HmacState.update label
                |> HmacState.update separator
                |> HmacState.update context
                |> HmacState.update lengthInBits
                |> HmacState.mac

            output.AddRange (block.AsSpan().Slice (0, min block.Length (length - output.Count)))

        output.ToImmutable ()
