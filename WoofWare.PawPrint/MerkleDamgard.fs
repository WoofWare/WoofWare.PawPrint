namespace WoofWare.PawPrint

open System
open System.Buffers.Binary
open System.Collections.Immutable

/// How a hash divides its message into blocks, and how its padding writes the length of the message
/// in bits.
[<RequireQualifiedAccess>]
type internal MerkleDamgardFormat =
    /// 64-byte blocks, and a 64-bit little-endian length: MD5.
    | Block64LittleEndian
    /// 64-byte blocks, and a 64-bit big-endian length: SHA-1 and SHA-256.
    | Block64BigEndian
    /// 128-byte blocks, and a 128-bit big-endian length: SHA-384 and SHA-512.
    | Block128BigEndian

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
            /// Bytes fed in total, which the padding encodes as a bit count.
            Length : uint64
        }

/// What the Merkle–Damgård hashes have in common: carrying a part-filled block from one update to
/// the next, and padding the message to a whole number of blocks.
///
/// `compress chain buffer offset` is the hash's compression function: `chain` with the block at
/// `offset` of `buffer` folded in. It must not write to `buffer`. A caller must pass the same
/// format and the same `compress` throughout a computation, so each hash wraps the state in an
/// opaque type of its own.
[<RequireQualifiedAccess>]
module internal MerkleDamgard =
    /// The block size in bytes: the message is padded to a multiple of this.
    let private blockSize (format : MerkleDamgardFormat) : int =
        match format with
        | MerkleDamgardFormat.Block64LittleEndian
        | MerkleDamgardFormat.Block64BigEndian -> 64
        | MerkleDamgardFormat.Block128BigEndian -> 128

    /// The size in bytes of the message length at the end of the padding.
    let private lengthSize (format : MerkleDamgardFormat) : int =
        match format with
        | MerkleDamgardFormat.Block64LittleEndian
        | MerkleDamgardFormat.Block64BigEndian -> 8
        | MerkleDamgardFormat.Block128BigEndian -> 16

    /// The state before any byte has been fed.
    let init (initialChain : 'chain) : MerkleDamgardState<'chain> =
        {
            Chain = initialChain
            Pending = ImmutableArray<byte>.Empty
            Length = 0UL
        }

    let private compressBlocks
        (blockSize : int)
        (compress : 'chain -> byte[] -> int -> 'chain)
        (chain : 'chain)
        (buffer : byte[])
        (count : int)
        : 'chain
        =
        let mutable chain = chain

        for block = 0 to count - 1 do
            chain <- compress chain buffer (block * blockSize)

        chain

    /// Feed `bytes`, in any chunking: a chunk may end in the middle of a block, and the partial
    /// block is carried to the next call.
    let update
        (format : MerkleDamgardFormat)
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

        let blockSize = blockSize format
        let completeBlocks = buffered.Length / blockSize
        let remainder = completeBlocks * blockSize

        {
            Chain = compressBlocks blockSize compress state.Chain buffered completeBlocks
            Pending = ImmutableArray.Create<byte> (buffered, remainder, buffered.Length - remainder)
            Length = Checked.(+) state.Length (uint64 bytes.Length)
        }

    /// The chaining value after everything fed so far and its padding. Pure: the state is
    /// untouched, so feeding more bytes afterwards continues the same computation.
    let finish
        (format : MerkleDamgardFormat)
        (compress : 'chain -> byte[] -> int -> 'chain)
        (state : MerkleDamgardState<'chain>)
        : 'chain
        =
        // A 0x80 byte, zeros up to the length's size short of a block boundary, then the length in
        // bits.
        let blockSize = blockSize format
        let lengthSize = lengthSize format
        let pendingLength = state.Pending.Length

        let blocks = if pendingLength + 1 + lengthSize <= blockSize then 1 else 2

        let padded = Array.zeroCreate<byte> (blocks * blockSize)
        state.Pending.CopyTo padded
        padded.[pendingLength] <- 0x80uy

        let lengthField = Span<byte> (padded, padded.Length - lengthSize, lengthSize)

        // A 64-bit field takes the bit count modulo 2^64, which is what the shift leaves.
        match format with
        | MerkleDamgardFormat.Block64LittleEndian ->
            BinaryPrimitives.WriteUInt64LittleEndian (lengthField, state.Length <<< 3)
        | MerkleDamgardFormat.Block64BigEndian ->
            BinaryPrimitives.WriteUInt64BigEndian (lengthField, state.Length <<< 3)
        | MerkleDamgardFormat.Block128BigEndian ->
            BinaryPrimitives.WriteUInt64BigEndian (lengthField.Slice (0, 8), state.Length >>> 61)
            BinaryPrimitives.WriteUInt64BigEndian (lengthField.Slice (8, 8), state.Length <<< 3)

        compressBlocks blockSize compress state.Chain padded blocks
