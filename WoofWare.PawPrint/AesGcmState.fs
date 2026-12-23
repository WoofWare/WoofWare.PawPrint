namespace WoofWare.PawPrint

open System
open System.Buffers.Binary
open System.Collections.Immutable

/// Which way an `EVP_CIPHER_CTX` runs.
[<RequireQualifiedAccess>]
type EvpCipherDirection =
    | Encrypt
    | Decrypt

/// 16 bytes, as the big-endian halves of an element of GCM's GF(2^128).
[<Struct>]
type private GcmBlock =
    {
        High : uint64
        Low : uint64
    }

/// A running `GHASH`.
type private GHash =
    {
        Accumulator : GcmBlock
        /// Input since the last whole block: always fewer bytes than one.
        Pending : ImmutableArray<byte>
    }

/// A running AES-GCM computation (NIST SP 800-38D) under one nonce: the associated data is fed first,
/// then the text.
type AesGcmState =
    private
        {
            Key : AesKey
            /// The hash subkey, `H`.
            HashKey : GcmBlock
            Direction : EvpCipherDirection
            Nonce : ImmutableArray<byte>
            Hash : GHash
            AssociatedLength : uint64
            TextLength : uint64
            /// The keystream block that the last byte of the text used.
            Keystream : ImmutableArray<byte>
        }

[<RequireQualifiedAccess>]
module AesGcmState =
    /// Bytes in a nonce. GCM defines others, but this is the only length CoreLib uses.
    [<Literal>]
    let NonceSize = 12

    /// Bytes in a whole tag, which may be truncated.
    [<Literal>]
    let TagSize = 16

    let private zero : GcmBlock =
        {
            High = 0UL
            Low = 0UL
        }

    let private xor (left : GcmBlock) (right : GcmBlock) : GcmBlock =
        {
            High = left.High ^^^ right.High
            Low = left.Low ^^^ right.Low
        }

    let private readBlock (bytes : ReadOnlySpan<byte>) : GcmBlock =
        {
            High = BinaryPrimitives.ReadUInt64BigEndian bytes
            Low = BinaryPrimitives.ReadUInt64BigEndian (bytes.Slice 8)
        }

    /// The standard's Algorithm 1. The leftmost bit is the coefficient of x^0.
    let private multiply (left : GcmBlock) (right : GcmBlock) : GcmBlock =
        let mutable productHigh = 0UL
        let mutable productLow = 0UL
        let mutable high = right.High
        let mutable low = right.Low

        for i = 0 to 127 do
            let bit =
                if i < 64 then
                    left.High >>> (63 - i)
                else
                    left.Low >>> (127 - i)

            if bit &&& 1UL = 1UL then
                productHigh <- productHigh ^^^ high
                productLow <- productLow ^^^ low

            let carry = low &&& 1UL
            low <- (low >>> 1) ||| (high <<< 63)
            high <- high >>> 1

            if carry = 1UL then
                high <- high ^^^ 0xE100000000000000UL

        {
            High = productHigh
            Low = productLow
        }

    let private absorb (hashKey : GcmBlock) (bytes : ImmutableArray<byte>) (hash : GHash) : GHash =
        let input = hash.Pending.AddRange bytes
        let whole = input.Length - input.Length % 16
        let mutable accumulator = hash.Accumulator

        for at in 0..16 .. whole - 1 do
            accumulator <- multiply (xor accumulator (readBlock (input.AsSpan (at, 16)))) hashKey

        {
            Accumulator = accumulator
            Pending = input.Slice (whole, input.Length - whole)
        }

    /// Zeros up to a whole block, which end the associated data and end the text.
    let private pad (hashKey : GcmBlock) (hash : GHash) : GHash =
        if hash.Pending.IsEmpty then
            hash
        else
            absorb hashKey (ImmutableArray.CreateRange (Array.zeroCreate<byte> (16 - hash.Pending.Length))) hash

    /// The keystream block for the counter block `nonce || counter`.
    let private keystream (key : AesKey) (nonce : ImmutableArray<byte>) (counter : uint32) : byte[] =
        let block = Array.zeroCreate<byte> AesBlockCipher.BlockSize
        nonce.CopyTo block
        BinaryPrimitives.WriteUInt32BigEndian (Span<byte> (block, NonceSize, 4), counter)
        AesBlockCipher.encryptBlock key block

    /// A computation that has been fed nothing. `nonce` must be `NonceSize` bytes.
    let create (direction : EvpCipherDirection) (key : AesKey) (nonce : ImmutableArray<byte>) : AesGcmState =
        if nonce.Length <> NonceSize then
            invalidArg (nameof nonce) $"a GCM nonce is %d{NonceSize} bytes here, not %d{nonce.Length}"

        let hashKey =
            AesBlockCipher.encryptBlock key (Array.zeroCreate<byte> AesBlockCipher.BlockSize)

        {
            Key = key
            HashKey = readBlock (ReadOnlySpan<byte> hashKey)
            Direction = direction
            Nonce = nonce
            Hash =
                {
                    Accumulator = zero
                    Pending = ImmutableArray<byte>.Empty
                }
            AssociatedLength = 0UL
            TextLength = 0UL
            Keystream = ImmutableArray<byte>.Empty
        }

    let key (state : AesGcmState) : AesKey = state.Key

    let direction (state : AesGcmState) : EvpCipherDirection = state.Direction

    /// Whether any text has been fed, after which there can be no more associated data.
    let hasText (state : AesGcmState) : bool = state.TextLength > 0UL

    let private lengthAfter (what : string) (limit : uint64) (soFar : uint64) (count : int) : uint64 =
        let length = soFar + uint64 count

        if length > limit then
            invalidArg (nameof count) $"GCM takes at most %d{limit} bytes of %s{what} under one nonce, not %d{length}"

        length

    /// The length of the associated data once `count` more bytes of it follow `soFar`. Throws if that is
    /// more than GCM allows.
    let internal associatedLengthAfter (soFar : uint64) (count : int) : uint64 =
        // As many bytes as have a length in bits that fits in 64 of them.
        lengthAfter "associated data" ((1UL <<< 61) - 1UL) soFar count

    /// The length of the text once `count` more bytes of it follow `soFar`. Throws if that is more than
    /// GCM allows.
    let internal textLengthAfter (soFar : uint64) (count : int) : uint64 =
        // Past this the 32-bit block counter would come back to the tag's keystream.
        lengthAfter "text" ((1UL <<< 36) - 32UL) soFar count

    /// Feed associated data, in any chunking. Must precede the text.
    let associate (bytes : ImmutableArray<byte>) (state : AesGcmState) : AesGcmState =
        if hasText state then
            invalidArg (nameof state) "GCM takes no associated data after the text has begun"

        { state with
            Hash = absorb state.HashKey bytes state.Hash
            AssociatedLength = associatedLengthAfter state.AssociatedLength bytes.Length
        }

    /// Feed text, in any chunking, and the output for it, which is as long.
    let update (bytes : ImmutableArray<byte>) (state : AesGcmState) : ImmutableArray<byte> * AesGcmState =
        if bytes.IsEmpty then
            ImmutableArray<byte>.Empty, state
        else
            let length = textLengthAfter state.TextLength bytes.Length
            let output = Array.zeroCreate<byte> bytes.Length
            let mutable block = Seq.toArray state.Keystream

            for i = 0 to bytes.Length - 1 do
                let position = state.TextLength + uint64 i

                if position % 16UL = 0UL then
                    // Counter 1 is the tag's, so the text starts from 2.
                    block <- keystream state.Key state.Nonce (uint32 (position / 16UL) + 2u)

                output.[i] <- bytes.[i] ^^^ block.[int (position % 16UL)]

            let output = ImmutableArray.CreateRange output

            let ciphertext =
                match state.Direction with
                | EvpCipherDirection.Encrypt -> output
                | EvpCipherDirection.Decrypt -> bytes

            let hash =
                if hasText state then
                    state.Hash
                else
                    pad state.HashKey state.Hash

            output,
            { state with
                Hash = absorb state.HashKey ciphertext hash
                TextLength = length
                Keystream = ImmutableArray.CreateRange block
            }

    /// The whole tag for everything fed so far, in either direction.
    let tag (state : AesGcmState) : ImmutableArray<byte> =
        let lengths : GcmBlock =
            {
                High = 8UL * state.AssociatedLength
                Low = 8UL * state.TextLength
            }

        let hash =
            multiply (xor (pad state.HashKey state.Hash).Accumulator lengths) state.HashKey

        let mask = keystream state.Key state.Nonce 1u
        let tag = xor hash (readBlock (ReadOnlySpan<byte> mask))
        let bytes = Array.zeroCreate<byte> TagSize
        BinaryPrimitives.WriteUInt64BigEndian (Span<byte> (bytes, 0, 8), tag.High)
        BinaryPrimitives.WriteUInt64BigEndian (Span<byte> (bytes, 8, 8), tag.Low)
        ImmutableArray.CreateRange bytes
