namespace WoofWare.PawPrint

open System
open System.Buffers.Binary
open System.Collections.Immutable

/// The running state of an MD5 computation (RFC 1321), between two `Md5.update` calls.
///
/// An immutable value: copying it is free, `Md5.finish` does not consume it, and feeding the
/// same bytes in different chunkings reaches the same state.
type Md5State =
    private
    /// The chaining value is the four words A, B, C and D.
    | Md5State of MerkleDamgardState<ImmutableArray<uint32>>

[<RequireQualifiedAccess>]
module Md5 =
    /// The digest size in bytes.
    [<Literal>]
    let DigestSize = 16

    /// RFC 1321 section 3.4: element i, counting from 1, is the integer part of
    /// 4294967296 * abs(sin(i)), i in radians.
    let private sineTable : uint32[] =
        [|
            0xd76aa478u
            0xe8c7b756u
            0x242070dbu
            0xc1bdceeeu
            0xf57c0fafu
            0x4787c62au
            0xa8304613u
            0xfd469501u
            0x698098d8u
            0x8b44f7afu
            0xffff5bb1u
            0x895cd7beu
            0x6b901122u
            0xfd987193u
            0xa679438eu
            0x49b40821u
            0xf61e2562u
            0xc040b340u
            0x265e5a51u
            0xe9b6c7aau
            0xd62f105du
            0x02441453u
            0xd8a1e681u
            0xe7d3fbc8u
            0x21e1cde6u
            0xc33707d6u
            0xf4d50d87u
            0x455a14edu
            0xa9e3e905u
            0xfcefa3f8u
            0x676f02d9u
            0x8d2a4c8au
            0xfffa3942u
            0x8771f681u
            0x6d9d6122u
            0xfde5380cu
            0xa4beea44u
            0x4bdecfa9u
            0xf6bb4b60u
            0xbebfbc70u
            0x289b7ec6u
            0xeaa127fau
            0xd4ef3085u
            0x04881d05u
            0xd9d4d039u
            0xe6db99e5u
            0x1fa27cf8u
            0xc4ac5665u
            0xf4292244u
            0x432aff97u
            0xab9423a7u
            0xfc93a039u
            0x655b59c3u
            0x8f0ccc92u
            0xffeff47du
            0x85845dd1u
            0x6fa87e4fu
            0xfe2ce6e0u
            0xa3014314u
            0x4e0811a1u
            0xf7537e82u
            0xbd3af235u
            0x2ad7d2bbu
            0xeb86d391u
        |]

    /// RFC 1321 section 3.4: how far each step rotates. Each round of 16 steps cycles through
    /// four amounts of its own.
    let private shifts : int[][] =
        [|
            [| 7 ; 12 ; 17 ; 22 |]
            [| 5 ; 9 ; 14 ; 20 |]
            [| 4 ; 11 ; 16 ; 23 |]
            [| 6 ; 10 ; 15 ; 21 |]
        |]

    /// RFC 1321 section 3.3. The RFC writes these words low-order byte first.
    let private initialHash : ImmutableArray<uint32> =
        ImmutableArray.Create<uint32> (0x67452301u, 0xefcdab89u, 0x98badcfeu, 0x10325476u)

    /// The state before any byte has been fed.
    let empty : Md5State = Md5State (MerkleDamgard.init initialHash)

    let inline private rotl (x : uint32) (n : int) : uint32 = (x <<< n) ||| (x >>> (32 - n))

    /// RFC 1321 section 3.4: fold one 64-byte block, starting at `offset` of `block`, into the
    /// four words.
    let private compress (hash : ImmutableArray<uint32>) (block : byte[]) (offset : int) : ImmutableArray<uint32> =
        let x = Array.zeroCreate<uint32> 16

        for i = 0 to 15 do
            x.[i] <- BinaryPrimitives.ReadUInt32LittleEndian (ReadOnlySpan<byte> (block, offset + 4 * i, 4))

        let mutable a = hash.[0]
        let mutable b = hash.[1]
        let mutable c = hash.[2]
        let mutable d = hash.[3]

        for step = 0 to 63 do
            let round = step / 16

            // The round's auxiliary function, and which word of the block the step takes.
            let struct (f, word) =
                match round with
                | 0 -> struct ((b &&& c) ||| (~~~b &&& d), step)
                | 1 -> struct ((b &&& d) ||| (c &&& ~~~d), (5 * step + 1) % 16)
                | 2 -> struct (b ^^^ c ^^^ d, (3 * step + 5) % 16)
                | _ -> struct (c ^^^ (b ||| ~~~d), (7 * step) % 16)

            let next = b + rotl (a + f + x.[word] + sineTable.[step]) shifts.[round].[step % 4]

            a <- d
            d <- c
            c <- b
            b <- next

        ImmutableArray.Create<uint32> (hash.[0] + a, hash.[1] + b, hash.[2] + c, hash.[3] + d)

    /// Feed `bytes`, in any chunking: a chunk may end in the middle of a block, and the partial
    /// block is carried to the next call.
    let update (bytes : ImmutableArray<byte>) (Md5State state : Md5State) : Md5State =
        Md5State (MerkleDamgard.update MerkleDamgardFormat.Block64LittleEndian compress bytes state)

    /// The digest of everything fed so far. Pure: the state is untouched, so feeding more bytes
    /// afterwards continues the same computation.
    let finish (Md5State state : Md5State) : ImmutableArray<byte> =
        let hash =
            MerkleDamgard.finish MerkleDamgardFormat.Block64LittleEndian compress state

        let digest = Array.zeroCreate<byte> DigestSize

        for i = 0 to 3 do
            BinaryPrimitives.WriteUInt32LittleEndian (Span<byte> (digest, 4 * i, 4), hash.[i])

        ImmutableArray.Create<byte> digest
