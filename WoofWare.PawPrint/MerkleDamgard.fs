namespace WoofWare.PawPrint

open System
open System.Buffers.Binary
open System.Collections.Immutable

/// The byte order in which a hash's padding writes the length of the message in bits, as a 64-bit
/// integer.
[<RequireQualifiedAccess>]
type internal MerkleDamgardLengthEncoding =
    | BigEndian
    | LittleEndian

/// The running state of a Merkle–Damgård hash between two `MerkleDamgard.update` calls. `'chain`
/// is the chaining value the compression function folds each block into.
///
/// An immutable value, provided `'chain` is one.
type internal MerkleDamgardState<'chain> =
    private
        {
            /// The chaining value after every complete block fed so far.
            Chain : 'chain
            /// Bytes fed since the last complete block: always fewer than a block.
            Pending : ImmutableArray<byte>
            /// Bytes fed in total, which the padding encodes as a bit count, modulo 2^64.
            Length : uint64
        }

/// What the Merkle–Damgård hashes have in common: carrying a part-filled block from one update to
/// the next, and padding the message to a whole number of blocks.
///
/// `compress chain buffer offset` is the hash's compression function: `chain` with the block at
/// `offset` of `buffer` folded in. It must not write to `buffer`. A caller must pass the same one
/// throughout a computation, so each hash wraps the state in an opaque type of its own.
[<RequireQualifiedAccess>]
module internal MerkleDamgard =
    /// The block size in bytes: the message is padded to a multiple of this.
    [<Literal>]
    let private BlockSize = 64

    /// The size in bytes of the message length at the end of the padding.
    [<Literal>]
    let private LengthSize = 8

    /// The state before any byte has been fed.
    let init (initialChain : 'chain) : MerkleDamgardState<'chain> =
        {
            Chain = initialChain
            Pending = ImmutableArray<byte>.Empty
            Length = 0UL
        }

    let private compressBlocks
        (compress : 'chain -> byte[] -> int -> 'chain)
        (chain : 'chain)
        (buffer : byte[])
        (count : int)
        : 'chain
        =
        let mutable chain = chain

        for block = 0 to count - 1 do
            chain <- compress chain buffer (block * BlockSize)

        chain

    /// Feed `bytes`, in any chunking: a chunk may end in the middle of a block, and the partial
    /// block is carried to the next call.
    let update
        (compress : 'chain -> byte[] -> int -> 'chain)
        (bytes : ImmutableArray<byte>)
        (state : MerkleDamgardState<'chain>)
        : MerkleDamgardState<'chain>
        =
        if bytes.IsEmpty then
            state
        else

        let buffered = Array.zeroCreate<byte> (state.Pending.Length + bytes.Length)
        state.Pending.CopyTo buffered
        bytes.CopyTo (buffered, state.Pending.Length)

        let completeBlocks = buffered.Length / BlockSize
        let remainder = completeBlocks * BlockSize

        {
            Chain = compressBlocks compress state.Chain buffered completeBlocks
            Pending = ImmutableArray.Create<byte> (buffered, remainder, buffered.Length - remainder)
            Length = state.Length + uint64 bytes.Length
        }

    /// The chaining value after everything fed so far and its padding. Pure: the state is
    /// untouched, so feeding more bytes afterwards continues the same computation.
    let finish
        (lengthEncoding : MerkleDamgardLengthEncoding)
        (compress : 'chain -> byte[] -> int -> 'chain)
        (state : MerkleDamgardState<'chain>)
        : 'chain
        =
        // A 0x80 byte, zeros up to the length's size short of a block boundary, then the length in
        // bits.
        let pendingLength = state.Pending.Length

        let blocks = if pendingLength + 1 + LengthSize <= BlockSize then 1 else 2

        let padded = Array.zeroCreate<byte> (blocks * BlockSize)
        state.Pending.CopyTo padded
        padded.[pendingLength] <- 0x80uy

        let lengthField = Span<byte> (padded, padded.Length - LengthSize, LengthSize)
        let bitLength = state.Length * 8UL

        match lengthEncoding with
        | MerkleDamgardLengthEncoding.BigEndian -> BinaryPrimitives.WriteUInt64BigEndian (lengthField, bitLength)
        | MerkleDamgardLengthEncoding.LittleEndian -> BinaryPrimitives.WriteUInt64LittleEndian (lengthField, bitLength)

        compressBlocks compress state.Chain padded blocks
