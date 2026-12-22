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
    /// The chaining value is the five working hash words H0..H4.
    | Sha1State of MerkleDamgardState<ImmutableArray<uint32>>

[<RequireQualifiedAccess>]
module Sha1 =
    /// The digest size in bytes.
    [<Literal>]
    let DigestSize = 20

    /// FIPS 180-4 section 5.3.1.
    let private initialHash : ImmutableArray<uint32> =
        ImmutableArray.Create<uint32> (0x67452301u, 0xefcdab89u, 0x98badcfeu, 0x10325476u, 0xc3d2e1f0u)

    /// The state before any byte has been fed.
    let empty : Sha1State = Sha1State (MerkleDamgard.init initialHash)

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
            let struct (f, k) =
                if t < 20 then
                    struct ((b &&& c) ^^^ (~~~b &&& d), 0x5a827999u)
                elif t < 40 then
                    struct (b ^^^ c ^^^ d, 0x6ed9eba1u)
                elif t < 60 then
                    struct ((b &&& c) ^^^ (b &&& d) ^^^ (c &&& d), 0x8f1bbcdcu)
                else
                    struct (b ^^^ c ^^^ d, 0xca62c1d6u)

            let next = rotl a 5 + f + e + k + w.[t]
            e <- d
            d <- c
            c <- rotl b 30
            b <- a
            a <- next

        ImmutableArray.Create<uint32> (hash.[0] + a, hash.[1] + b, hash.[2] + c, hash.[3] + d, hash.[4] + e)

    /// Feed `bytes`, in any chunking: a chunk may end in the middle of a block, and the partial
    /// block is carried to the next call.
    let update (bytes : ImmutableArray<byte>) (Sha1State state : Sha1State) : Sha1State =
        Sha1State (MerkleDamgard.update MerkleDamgardFormat.Block64BigEndian compress bytes state)

    /// The digest of everything fed so far. Pure: the state is untouched, so feeding more bytes
    /// afterwards continues the same computation.
    let finish (Sha1State state : Sha1State) : ImmutableArray<byte> =
        let hash = MerkleDamgard.finish MerkleDamgardFormat.Block64BigEndian compress state

        let digest = Array.zeroCreate<byte> DigestSize

        for i = 0 to 4 do
            BinaryPrimitives.WriteUInt32BigEndian (Span<byte> (digest, 4 * i, 4), hash.[i])

        ImmutableArray.Create<byte> digest
