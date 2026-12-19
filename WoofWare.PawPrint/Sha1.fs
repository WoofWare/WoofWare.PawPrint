namespace WoofWare.PawPrint

open System
open System.Buffers.Binary
open System.Collections.Immutable

/// The running state of a SHA-1 computation (FIPS 180-4 section 6.1), between two `Sha1.update`
/// calls.
///
/// An immutable value: copying it is free, `Sha1.finish` does not consume it, and feeding the
/// same bytes in different chunkings reaches the same state.
type Sha1State =
    private
        {
            /// The five working hash words H0..H4 after every complete 64-byte block fed so far.
            Hash : ImmutableArray<uint32>
            /// Bytes fed since the last complete block: always fewer than 64.
            Pending : ImmutableArray<byte>
            /// Bytes fed in total, which the padding encodes as a bit count.
            Length : uint64
        }

[<RequireQualifiedAccess>]
module Sha1 =
    /// The block size in bytes: the message is padded to a multiple of this.
    [<Literal>]
    let BlockSize = 64

    /// The digest size in bytes.
    [<Literal>]
    let DigestSize = 20

    /// FIPS 180-4 section 5.3.1.
    let private initialHash : ImmutableArray<uint32> =
        ImmutableArray.Create<uint32> (0x67452301u, 0xefcdab89u, 0x98badcfeu, 0x10325476u, 0xc3d2e1f0u)

    /// The state before any byte has been fed.
    let empty : Sha1State =
        {
            Hash = initialHash
            Pending = ImmutableArray<byte>.Empty
            Length = 0UL
        }

    /// How many bytes have been fed so far.
    let length (state : Sha1State) : uint64 = state.Length

    let inline private rotl (x : uint32) (n : int) : uint32 = (x <<< n) ||| (x >>> (32 - n))

    /// FIPS 180-4 section 6.1.2: fold one 64-byte block, starting at `offset` of `block`, into
    /// the hash words.
    let private compress (hash : ImmutableArray<uint32>) (block : byte[]) (offset : int) : ImmutableArray<uint32> =
        let w = Array.zeroCreate<uint32> 80

        for t = 0 to 15 do
            w.[t] <- BinaryPrimitives.ReadUInt32BigEndian (ReadOnlySpan<byte> (block, offset + 4 * t, 4))

        for t = 16 to 79 do
            w.[t] <- rotl (w.[t - 3] ^^^ w.[t - 8] ^^^ w.[t - 14] ^^^ w.[t - 16]) 1

        let mutable a = hash.[0]
        let mutable b = hash.[1]
        let mutable c = hash.[2]
        let mutable d = hash.[3]
        let mutable e = hash.[4]

        for t = 0 to 79 do
            // FIPS 180-4 sections 4.1.1 and 4.2.1: the round function and constant change every
            // 20 rounds.
            let f, k =
                if t < 20 then
                    (b &&& c) ^^^ (~~~b &&& d), 0x5a827999u
                elif t < 40 then
                    b ^^^ c ^^^ d, 0x6ed9eba1u
                elif t < 60 then
                    (b &&& c) ^^^ (b &&& d) ^^^ (c &&& d), 0x8f1bbcdcu
                else
                    b ^^^ c ^^^ d, 0xca62c1d6u

            let temp = rotl a 5 + f + e + k + w.[t]
            e <- d
            d <- c
            c <- rotl b 30
            b <- a
            a <- temp

        ImmutableArray.Create<uint32> (hash.[0] + a, hash.[1] + b, hash.[2] + c, hash.[3] + d, hash.[4] + e)

    /// Feed `bytes`, in any chunking: a chunk may end in the middle of a block, and the partial
    /// block is carried to the next call.
    let update (bytes : ImmutableArray<byte>) (state : Sha1State) : Sha1State =
        if bytes.IsEmpty then
            state
        else

        let buffered = Array.zeroCreate<byte> (state.Pending.Length + bytes.Length)
        state.Pending.CopyTo buffered
        bytes.CopyTo (buffered, state.Pending.Length)

        let completeBlocks = buffered.Length / BlockSize
        let mutable hash = state.Hash

        for block = 0 to completeBlocks - 1 do
            hash <- compress hash buffered (block * BlockSize)

        let remainder = completeBlocks * BlockSize

        {
            Hash = hash
            Pending = ImmutableArray.Create<byte> (buffered, remainder, buffered.Length - remainder)
            Length = state.Length + uint64 bytes.Length
        }

    /// The digest of everything fed so far. Pure: the state is untouched, so feeding more bytes
    /// afterwards continues the same computation.
    let finish (state : Sha1State) : ImmutableArray<byte> =
        // FIPS 180-4 section 5.1.1: a 0x80 byte, zeros up to 8 bytes short of a block boundary,
        // then the bit length as a big-endian 64-bit integer.
        let pendingLength = state.Pending.Length

        let paddedLength =
            if pendingLength + 1 + 8 <= BlockSize then
                BlockSize
            else
                2 * BlockSize

        let padded = Array.zeroCreate<byte> paddedLength
        state.Pending.CopyTo padded
        padded.[pendingLength] <- 0x80uy

        BinaryPrimitives.WriteUInt64BigEndian (Span<byte> (padded, paddedLength - 8, 8), state.Length * 8UL)

        let mutable hash = state.Hash

        for block = 0 to paddedLength / BlockSize - 1 do
            hash <- compress hash padded (block * BlockSize)

        let digest = Array.zeroCreate<byte> DigestSize

        for i = 0 to 4 do
            BinaryPrimitives.WriteUInt32BigEndian (Span<byte> (digest, 4 * i, 4), hash.[i])

        ImmutableArray.Create<byte> digest

    /// The digest of `bytes` in one step.
    let hash (bytes : ImmutableArray<byte>) : ImmutableArray<byte> = empty |> update bytes |> finish
