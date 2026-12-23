namespace WoofWare.PawPrint

open System
open System.Buffers.Binary
open System.Collections.Immutable

/// The permutation under SHA-3 (FIPS 202 section 3).
[<RequireQualifiedAccess>]
module internal Keccak =
    /// 64-bit lanes in a state. Lane `x + 5 * y` is the standard's Lane (x, y).
    [<Literal>]
    let LaneCount = 25

    /// `RC`, from the standard's Algorithm 5.
    let private roundConstants : uint64[] =
        let mutable register = 1

        Array.init
            24
            (fun _ ->
                let mutable constant = 0UL

                for j = 0 to 6 do
                    if register &&& 1 = 1 then
                        constant <- constant ||| (1UL <<< ((1 <<< j) - 1))

                    register <- register <<< 1

                    if register &&& 0x100 <> 0 then
                        register <- register ^^^ 0x171

                constant
            )

    /// The order in which the `rho` and `pi` steps visit the lanes, from (1, 0): each lane moves to
    /// the next one's place, rotated by a triangular number.
    let private path : struct (int * int)[] =
        let mutable x = 1
        let mutable y = 0

        Array.init
            24
            (fun t ->
                let next = (2 * x + 3 * y) % 5
                x <- y
                y <- next
                struct (x + 5 * y, (t + 1) * (t + 2) / 2 % 64)
            )

    /// `KECCAK-f[1600]`, in place.
    let permute (state : uint64[]) : unit =
        let columns = Array.zeroCreate<uint64> 5

        for round = 0 to 23 do
            // theta
            for x = 0 to 4 do
                columns.[x] <-
                    state.[x]
                    ^^^ state.[x + 5]
                    ^^^ state.[x + 10]
                    ^^^ state.[x + 15]
                    ^^^ state.[x + 20]

            for x = 0 to 4 do
                let mix = columns.[(x + 4) % 5] ^^^ UInt64.RotateLeft (columns.[(x + 1) % 5], 1)

                for y in 0..5..20 do
                    state.[x + y] <- state.[x + y] ^^^ mix

            // rho and pi
            let mutable moving = state.[1]

            for struct (target, rotation) in path do
                let displaced = state.[target]
                state.[target] <- UInt64.RotateLeft (moving, rotation)
                moving <- displaced

            // chi
            for y in 0..5..20 do
                for x = 0 to 4 do
                    columns.[x] <- state.[x + y]

                for x = 0 to 4 do
                    state.[x + y] <- columns.[x] ^^^ (~~~columns.[(x + 1) % 5] &&& columns.[(x + 2) % 5])

            // iota
            state.[0] <- state.[0] ^^^ roundConstants.[round]

/// How long a SHA-3 digest is.
[<RequireQualifiedAccess>]
type Sha3Size =
    | Bits256
    | Bits384
    | Bits512

/// A running SHA-3 computation.
///
/// An immutable value: copying it is free, `Sha3.finish` does not consume it, and feeding it does not
/// disturb a state already taken from it.
type Sha3State =
    private
        {
            Size : Sha3Size
            /// The `Keccak.LaneCount` lanes after every complete block fed so far.
            Lanes : ImmutableArray<uint64>
            /// Bytes fed since the last complete block: always fewer than a block.
            Pending : ImmutableArray<byte>
        }

/// SHA3-256, SHA3-384 and SHA3-512 (FIPS 202).
[<RequireQualifiedAccess>]
module Sha3 =
    /// Bytes in a digest.
    let digestSize (size : Sha3Size) : int =
        match size with
        | Sha3Size.Bits256 -> 32
        | Sha3Size.Bits384 -> 48
        | Sha3Size.Bits512 -> 64

    /// Bytes in a block, which is the sponge's rate.
    let blockSize (size : Sha3Size) : int = 200 - 2 * digestSize size

    /// The state before any byte has been fed.
    let empty (size : Sha3Size) : Sha3State =
        {
            Size = size
            Lanes = ImmutableArray.CreateRange (Array.zeroCreate<uint64> Keccak.LaneCount)
            Pending = ImmutableArray<byte>.Empty
        }

    let size (state : Sha3State) : Sha3Size = state.Size

    /// Folds the block at `offset` of `buffer` into `lanes`.
    let private absorb (lanes : uint64[]) (buffer : ReadOnlySpan<byte>) (offset : int) (blockSize : int) : unit =
        for i = 0 to blockSize / 8 - 1 do
            lanes.[i] <-
                lanes.[i]
                ^^^ BinaryPrimitives.ReadUInt64LittleEndian (buffer.Slice (offset + 8 * i, 8))

        Keccak.permute lanes

    /// Feed `bytes`, in any chunking.
    let update (bytes : ImmutableArray<byte>) (state : Sha3State) : Sha3State =
        let blockSize = blockSize state.Size
        let input = state.Pending.AddRange bytes
        let whole = input.Length - input.Length % blockSize

        if whole = 0 then
            { state with
                Pending = input
            }
        else
            let lanes = Seq.toArray state.Lanes

            for offset in 0..blockSize .. whole - 1 do
                absorb lanes (input.AsSpan ()) offset blockSize

            { state with
                Lanes = ImmutableArray.CreateRange lanes
                Pending = input.Slice (whole, input.Length - whole)
            }

    /// The digest of everything fed so far.
    let finish (state : Sha3State) : ImmutableArray<byte> =
        let blockSize = blockSize state.Size
        let block = Array.zeroCreate<byte> blockSize
        state.Pending.CopyTo block
        // The suffix 01, then the padding 10*1. Both can fall in the block's last byte.
        block.[state.Pending.Length] <- 0x06uy
        block.[blockSize - 1] <- block.[blockSize - 1] ||| 0x80uy

        let lanes = Seq.toArray state.Lanes
        absorb lanes (ReadOnlySpan<byte> block) 0 blockSize

        let digest = Array.zeroCreate<byte> (digestSize state.Size)

        for i = 0 to digest.Length / 8 - 1 do
            BinaryPrimitives.WriteUInt64LittleEndian (Span<byte> (digest, 8 * i, 8), lanes.[i])

        ImmutableArray.CreateRange digest
