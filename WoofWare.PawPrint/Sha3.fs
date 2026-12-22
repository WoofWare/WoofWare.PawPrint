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

/// A Keccak sponge absorbing a message (FIPS 202 section 4).
type internal KeccakSponge =
    private
        {
            /// Bytes in a block.
            Rate : int
            /// The `Keccak.LaneCount` lanes after every complete block fed so far.
            Lanes : ImmutableArray<uint64>
            /// Bytes fed since the last complete block: always fewer than a block.
            Pending : ImmutableArray<byte>
        }

[<RequireQualifiedAccess>]
module internal KeccakSponge =
    /// The sponge before any byte has been fed. `rate` is a multiple of 8.
    let empty (rate : int) : KeccakSponge =
        {
            Rate = rate
            Lanes = ImmutableArray.CreateRange (Array.zeroCreate<uint64> Keccak.LaneCount)
            Pending = ImmutableArray<byte>.Empty
        }

    /// Folds the block at `offset` of `buffer` into `lanes`.
    let private absorbBlock (lanes : uint64[]) (buffer : ReadOnlySpan<byte>) (offset : int) (rate : int) : unit =
        for i = 0 to rate / 8 - 1 do
            lanes.[i] <-
                lanes.[i]
                ^^^ BinaryPrimitives.ReadUInt64LittleEndian (buffer.Slice (offset + 8 * i, 8))

        Keccak.permute lanes

    /// Feed `bytes`, in any chunking.
    let absorb (bytes : ImmutableArray<byte>) (sponge : KeccakSponge) : KeccakSponge =
        let input = sponge.Pending.AddRange bytes
        let whole = input.Length - input.Length % sponge.Rate

        if whole = 0 then
            { sponge with
                Pending = input
            }
        else
            let lanes = Seq.toArray sponge.Lanes

            for offset in 0 .. sponge.Rate .. whole - 1 do
                absorbBlock lanes (input.AsSpan ()) offset sponge.Rate

            { sponge with
                Lanes = ImmutableArray.CreateRange lanes
                Pending = input.Slice (whole, input.Length - whole)
            }

    /// The lanes once the message is over: the first block of output, followed by the lanes that are
    /// not output. `suffix` is the bits that separate one use of the sponge from another, then the first
    /// 1 of the padding, the earliest bit lowest.
    let finish (suffix : byte) (sponge : KeccakSponge) : uint64[] =
        let block = Array.zeroCreate<byte> sponge.Rate
        sponge.Pending.CopyTo block
        // The padding is 10*1, both of whose ones can fall in the block's last byte.
        block.[sponge.Pending.Length] <- suffix
        block.[sponge.Rate - 1] <- block.[sponge.Rate - 1] ||| 0x80uy

        let lanes = Seq.toArray sponge.Lanes
        absorbBlock lanes (ReadOnlySpan<byte> block) 0 sponge.Rate
        lanes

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
            Sponge : KeccakSponge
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
            Sponge = KeccakSponge.empty (blockSize size)
        }

    let size (state : Sha3State) : Sha3Size = state.Size

    /// Feed `bytes`, in any chunking.
    let update (bytes : ImmutableArray<byte>) (state : Sha3State) : Sha3State =
        { state with
            Sponge = KeccakSponge.absorb bytes state.Sponge
        }

    /// The digest of everything fed so far.
    let finish (state : Sha3State) : ImmutableArray<byte> =
        let lanes = KeccakSponge.finish 0x06uy state.Sponge
        let digest = Array.zeroCreate<byte> (digestSize state.Size)

        for i = 0 to digest.Length / 8 - 1 do
            BinaryPrimitives.WriteUInt64LittleEndian (Span<byte> (digest, 8 * i, 8), lanes.[i])

        ImmutableArray.CreateRange digest

/// Which SHAKE, by its security strength.
[<RequireQualifiedAccess>]
type ShakeStrength =
    | Bits128
    | Bits256

/// A SHAKE computation that is still being fed. An immutable value, as `Sha3State` is.
type ShakeState =
    private
        {
            Strength : ShakeStrength
            Sponge : KeccakSponge
        }

/// A SHAKE computation whose message is over, part of the way through its endless output. An immutable
/// value: reading from it gives a new one, and the old one still stands where it did.
type ShakeOutput =
    private
        {
            Strength : ShakeStrength
            /// The current block of output, and the lanes after it.
            Lanes : ImmutableArray<uint64>
            /// Bytes of the current block already read.
            Used : int
        }

/// SHAKE128 and SHAKE256 (FIPS 202), whose output is as long as the caller asks for.
[<RequireQualifiedAccess>]
module Shake =
    /// Bytes in a block, which is the sponge's rate.
    let blockSize (strength : ShakeStrength) : int =
        match strength with
        | ShakeStrength.Bits128 -> 168
        | ShakeStrength.Bits256 -> 136

    /// The state before any byte has been fed.
    let empty (strength : ShakeStrength) : ShakeState =
        {
            Strength = strength
            Sponge = KeccakSponge.empty (blockSize strength)
        }

    /// Feed `bytes`, in any chunking.
    let update (bytes : ImmutableArray<byte>) (state : ShakeState) : ShakeState =
        { state with
            Sponge = KeccakSponge.absorb bytes state.Sponge
        }

    let strength (state : ShakeState) : ShakeStrength = state.Strength

    /// The output for everything fed so far, from its beginning.
    let output (state : ShakeState) : ShakeOutput =
        {
            Strength = state.Strength
            Lanes = ImmutableArray.CreateRange (KeccakSponge.finish 0x1Fuy state.Sponge)
            Used = 0
        }

    /// The strength of the computation `output` came from.
    let outputStrength (output : ShakeOutput) : ShakeStrength = output.Strength

    /// The next `length` bytes, and the output after them.
    let read (length : int) (output : ShakeOutput) : ImmutableArray<byte> * ShakeOutput =
        let bytes = Array.zeroCreate<byte> length
        let lanes = Seq.toArray output.Lanes
        let rate = blockSize output.Strength
        let mutable used = output.Used

        for i = 0 to length - 1 do
            if used = rate then
                Keccak.permute lanes
                used <- 0

            bytes.[i] <- byte (lanes.[used / 8] >>> (8 * (used % 8)))
            used <- used + 1

        ImmutableArray.CreateRange bytes,
        { output with
            Lanes = ImmutableArray.CreateRange lanes
            Used = used
        }
