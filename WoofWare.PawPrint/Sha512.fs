namespace WoofWare.PawPrint

open System
open System.Buffers.Binary
open System.Collections.Immutable

/// What SHA-384 and SHA-512 have in common, which is everything but the initial hash value and how
/// much of the final one is the digest.
[<RequireQualifiedAccess>]
module internal Sha512Block =
    /// FIPS 180-4 section 4.2.3: the first 64 bits of the fractional parts of the cube roots of
    /// the first 80 primes.
    let private roundConstants : uint64[] =
        [|
            0x428a2f98d728ae22UL
            0x7137449123ef65cdUL
            0xb5c0fbcfec4d3b2fUL
            0xe9b5dba58189dbbcUL
            0x3956c25bf348b538UL
            0x59f111f1b605d019UL
            0x923f82a4af194f9bUL
            0xab1c5ed5da6d8118UL
            0xd807aa98a3030242UL
            0x12835b0145706fbeUL
            0x243185be4ee4b28cUL
            0x550c7dc3d5ffb4e2UL
            0x72be5d74f27b896fUL
            0x80deb1fe3b1696b1UL
            0x9bdc06a725c71235UL
            0xc19bf174cf692694UL
            0xe49b69c19ef14ad2UL
            0xefbe4786384f25e3UL
            0x0fc19dc68b8cd5b5UL
            0x240ca1cc77ac9c65UL
            0x2de92c6f592b0275UL
            0x4a7484aa6ea6e483UL
            0x5cb0a9dcbd41fbd4UL
            0x76f988da831153b5UL
            0x983e5152ee66dfabUL
            0xa831c66d2db43210UL
            0xb00327c898fb213fUL
            0xbf597fc7beef0ee4UL
            0xc6e00bf33da88fc2UL
            0xd5a79147930aa725UL
            0x06ca6351e003826fUL
            0x142929670a0e6e70UL
            0x27b70a8546d22ffcUL
            0x2e1b21385c26c926UL
            0x4d2c6dfc5ac42aedUL
            0x53380d139d95b3dfUL
            0x650a73548baf63deUL
            0x766a0abb3c77b2a8UL
            0x81c2c92e47edaee6UL
            0x92722c851482353bUL
            0xa2bfe8a14cf10364UL
            0xa81a664bbc423001UL
            0xc24b8b70d0f89791UL
            0xc76c51a30654be30UL
            0xd192e819d6ef5218UL
            0xd69906245565a910UL
            0xf40e35855771202aUL
            0x106aa07032bbd1b8UL
            0x19a4c116b8d2d0c8UL
            0x1e376c085141ab53UL
            0x2748774cdf8eeb99UL
            0x34b0bcb5e19b48a8UL
            0x391c0cb3c5c95a63UL
            0x4ed8aa4ae3418acbUL
            0x5b9cca4f7763e373UL
            0x682e6ff3d6b2b8a3UL
            0x748f82ee5defb2fcUL
            0x78a5636f43172f60UL
            0x84c87814a1f0ab72UL
            0x8cc702081a6439ecUL
            0x90befffa23631e28UL
            0xa4506cebde82bde9UL
            0xbef9a3f7b2c67915UL
            0xc67178f2e372532bUL
            0xca273eceea26619cUL
            0xd186b8c721c0c207UL
            0xeada7dd6cde0eb1eUL
            0xf57d4f7fee6ed178UL
            0x06f067aa72176fbaUL
            0x0a637dc5a2c898a6UL
            0x113f9804bef90daeUL
            0x1b710b35131c471bUL
            0x28db77f523047d84UL
            0x32caab7b40c72493UL
            0x3c9ebe0a15c9bebcUL
            0x431d67c49c100d4cUL
            0x4cc5d4becb3e42b6UL
            0x597f299cfc657e2aUL
            0x5fcb6fab3ad6faecUL
            0x6c44198c4a475817UL
        |]

    let inline private rotr (x : uint64) (n : int) : uint64 = (x >>> n) ||| (x <<< (64 - n))

    /// FIPS 180-4 section 6.4.2: fold one 128-byte block, starting at `offset` of `block`, into
    /// the hash words.
    let compress (hash : ImmutableArray<uint64>) (block : byte[]) (offset : int) : ImmutableArray<uint64> =
        let w = Array.zeroCreate<uint64> 80

        for t = 0 to 15 do
            w.[t] <- BinaryPrimitives.ReadUInt64BigEndian (ReadOnlySpan<byte> (block, offset + 8 * t, 8))

        for t = 16 to 79 do
            let s0 = rotr w.[t - 15] 1 ^^^ rotr w.[t - 15] 8 ^^^ (w.[t - 15] >>> 7)
            let s1 = rotr w.[t - 2] 19 ^^^ rotr w.[t - 2] 61 ^^^ (w.[t - 2] >>> 6)
            w.[t] <- w.[t - 16] + s0 + w.[t - 7] + s1

        let mutable a = hash.[0]
        let mutable b = hash.[1]
        let mutable c = hash.[2]
        let mutable d = hash.[3]
        let mutable e = hash.[4]
        let mutable f = hash.[5]
        let mutable g = hash.[6]
        let mutable h = hash.[7]

        for t = 0 to 79 do
            let bigS1 = rotr e 14 ^^^ rotr e 18 ^^^ rotr e 41
            let ch = (e &&& f) ^^^ (~~~e &&& g)
            let t1 = h + bigS1 + ch + roundConstants.[t] + w.[t]
            let bigS0 = rotr a 28 ^^^ rotr a 34 ^^^ rotr a 39
            let maj = (a &&& b) ^^^ (a &&& c) ^^^ (b &&& c)
            let t2 = bigS0 + maj
            h <- g
            g <- f
            f <- e
            e <- d + t1
            d <- c
            c <- b
            b <- a
            a <- t1 + t2

        ImmutableArray.Create<uint64> (
            hash.[0] + a,
            hash.[1] + b,
            hash.[2] + c,
            hash.[3] + d,
            hash.[4] + e,
            hash.[5] + f,
            hash.[6] + g,
            hash.[7] + h
        )

    /// The first `size` bytes of the final hash words, where `size` is a multiple of 8.
    let digest (size : int) (hash : ImmutableArray<uint64>) : ImmutableArray<byte> =
        let digest = Array.zeroCreate<byte> size

        for i = 0 to size / 8 - 1 do
            BinaryPrimitives.WriteUInt64BigEndian (Span<byte> (digest, 8 * i, 8), hash.[i])

        ImmutableArray.Create<byte> digest

/// The running state of a SHA-384 computation (FIPS 180-4 section 6.5), between two
/// `Sha384.update` calls.
///
/// An immutable value: copying it is free, `Sha384.finish` does not consume it, and feeding
/// the same bytes in different chunkings reaches the same state.
type Sha384State =
    private
    /// The chaining value is the eight working hash words H0..H7.
    | Sha384State of MerkleDamgardState<ImmutableArray<uint64>>

[<RequireQualifiedAccess>]
module Sha384 =
    /// The digest size in bytes.
    [<Literal>]
    let DigestSize = 48

    /// FIPS 180-4 section 5.3.4: the first 64 bits of the fractional parts of the square roots of
    /// the ninth to sixteenth primes.
    let private initialHash : ImmutableArray<uint64> =
        ImmutableArray.Create<uint64> (
            0xcbbb9d5dc1059ed8UL,
            0x629a292a367cd507UL,
            0x9159015a3070dd17UL,
            0x152fecd8f70e5939UL,
            0x67332667ffc00b31UL,
            0x8eb44a8768581511UL,
            0xdb0c2e0d64f98fa7UL,
            0x47b5481dbefa4fa4UL
        )

    /// The state before any byte has been fed.
    let empty : Sha384State = Sha384State (MerkleDamgard.init initialHash)

    /// Feed `bytes`, in any chunking: a chunk may end in the middle of a block, and the partial
    /// block is carried to the next call.
    let update (bytes : ImmutableArray<byte>) (Sha384State state : Sha384State) : Sha384State =
        Sha384State (MerkleDamgard.update MerkleDamgardFormat.Block128BigEndian Sha512Block.compress bytes state)

    /// The digest of everything fed so far. Pure: the state is untouched, so feeding more bytes
    /// afterwards continues the same computation.
    let finish (Sha384State state : Sha384State) : ImmutableArray<byte> =
        MerkleDamgard.finish MerkleDamgardFormat.Block128BigEndian Sha512Block.compress state
        |> Sha512Block.digest DigestSize

/// The running state of a SHA-512 computation (FIPS 180-4 section 6.4), between two
/// `Sha512.update` calls.
///
/// An immutable value: copying it is free, `Sha512.finish` does not consume it, and feeding
/// the same bytes in different chunkings reaches the same state.
type Sha512State =
    private
    /// The chaining value is the eight working hash words H0..H7.
    | Sha512State of MerkleDamgardState<ImmutableArray<uint64>>

[<RequireQualifiedAccess>]
module Sha512 =
    /// The digest size in bytes.
    [<Literal>]
    let DigestSize = 64

    /// FIPS 180-4 section 5.3.5: the first 64 bits of the fractional parts of the square roots of
    /// the first 8 primes.
    let private initialHash : ImmutableArray<uint64> =
        ImmutableArray.Create<uint64> (
            0x6a09e667f3bcc908UL,
            0xbb67ae8584caa73bUL,
            0x3c6ef372fe94f82bUL,
            0xa54ff53a5f1d36f1UL,
            0x510e527fade682d1UL,
            0x9b05688c2b3e6c1fUL,
            0x1f83d9abfb41bd6bUL,
            0x5be0cd19137e2179UL
        )

    /// The state before any byte has been fed.
    let empty : Sha512State = Sha512State (MerkleDamgard.init initialHash)

    /// Feed `bytes`, in any chunking: a chunk may end in the middle of a block, and the partial
    /// block is carried to the next call.
    let update (bytes : ImmutableArray<byte>) (Sha512State state : Sha512State) : Sha512State =
        Sha512State (MerkleDamgard.update MerkleDamgardFormat.Block128BigEndian Sha512Block.compress bytes state)

    /// The digest of everything fed so far. Pure: the state is untouched, so feeding more bytes
    /// afterwards continues the same computation.
    let finish (Sha512State state : Sha512State) : ImmutableArray<byte> =
        MerkleDamgard.finish MerkleDamgardFormat.Block128BigEndian Sha512Block.compress state
        |> Sha512Block.digest DigestSize
