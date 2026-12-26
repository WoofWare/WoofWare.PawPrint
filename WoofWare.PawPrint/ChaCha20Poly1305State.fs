namespace WoofWare.PawPrint

open System
open System.Buffers.Binary
open System.Collections.Immutable
open System.Numerics

/// A key for ChaCha20-Poly1305.
type internal ChaCha20Poly1305Key = private | ChaCha20Poly1305Key of ImmutableArray<byte>

/// A running ChaCha20-Poly1305 computation (RFC 8439) under one nonce: the associated data is fed first,
/// then the text.
type internal ChaCha20Poly1305State =
    private
        {
            Key : ChaCha20Poly1305Key
            Direction : CipherDirection
            Nonce : ImmutableArray<byte>
            /// The halves of Poly1305's one-time key, `r` (already clamped) and `s`.
            Multiplier : BigInteger
            Mask : BigInteger
            Accumulator : BigInteger
            /// What Poly1305 has been given since its last whole block: always fewer bytes than one.
            Pending : ImmutableArray<byte>
            AssociatedLength : uint64
            TextLength : uint64
            /// The keystream block that the last byte of the text used.
            Keystream : ImmutableArray<byte>
        }

[<RequireQualifiedAccess>]
module internal ChaCha20Poly1305State =
    [<Literal>]
    let KeySize = 32

    [<Literal>]
    let NonceSize = 12

    /// Bytes in a whole tag, which may be truncated.
    [<Literal>]
    let TagSize = 16

    /// Bytes in a block of keystream.
    [<Literal>]
    let private BlockSize = 64

    /// Bytes in a block of what Poly1305 authenticates.
    [<Literal>]
    let private MacBlockSize = 16

    let private prime : BigInteger = BigInteger.Pow (2I, 130) - 5I

    let private littleEndian (bytes : ReadOnlySpan<byte>) : BigInteger =
        BigInteger (bytes, isUnsigned = true, isBigEndian = false)

    /// `key` must be `KeySize` bytes.
    let expandKey (key : ImmutableArray<byte>) : ChaCha20Poly1305Key =
        if key.Length <> KeySize then
            invalidArg (nameof key) $"a ChaCha20-Poly1305 key is %d{KeySize} bytes, not %d{key.Length}"

        ChaCha20Poly1305Key key

    let private quarterRound (state : uint32[]) (a : int) (b : int) (c : int) (d : int) : unit =
        let step (x : int) (y : int) (z : int) (rotation : int) : unit =
            state.[x] <- state.[x] + state.[y]
            state.[z] <- BitOperations.RotateLeft (state.[z] ^^^ state.[x], rotation)

        step a b d 16
        step c d b 12
        step a b d 8
        step c d b 7

    /// The ChaCha20 block function, RFC 8439 section 2.3.
    let private keystream
        (ChaCha20Poly1305Key key : ChaCha20Poly1305Key)
        (nonce : ImmutableArray<byte>)
        (counter : uint32)
        : byte[]
        =
        let word (bytes : ImmutableArray<byte>) (index : int) : uint32 =
            BinaryPrimitives.ReadUInt32LittleEndian (bytes.AsSpan (4 * index, 4))

        let initial =
            [|
                // "expand 32-byte k"
                yield! [ 0x61707865u ; 0x3320646eu ; 0x79622d32u ; 0x6b206574u ]
                yield! Seq.init 8 (word key)
                yield counter
                yield! Seq.init 3 (word nonce)
            |]

        let state = Array.copy initial

        for _ in 1..10 do
            quarterRound state 0 4 8 12
            quarterRound state 1 5 9 13
            quarterRound state 2 6 10 14
            quarterRound state 3 7 11 15
            quarterRound state 0 5 10 15
            quarterRound state 1 6 11 12
            quarterRound state 2 7 8 13
            quarterRound state 3 4 9 14

        let output = Array.zeroCreate<byte> BlockSize

        for i = 0 to 15 do
            BinaryPrimitives.WriteUInt32LittleEndian (Span<byte> (output, 4 * i, 4), state.[i] + initial.[i])

        output

    /// A computation that has been fed nothing. `nonce` must be `NonceSize` bytes.
    let create
        (direction : CipherDirection)
        (key : ChaCha20Poly1305Key)
        (nonce : ImmutableArray<byte>)
        : ChaCha20Poly1305State
        =
        if nonce.Length <> NonceSize then
            invalidArg (nameof nonce) $"a ChaCha20-Poly1305 nonce is %d{NonceSize} bytes, not %d{nonce.Length}"

        // Counter 0 is for this, and the text starts from 1.
        let oneTimeKey = keystream key nonce 0u

        // The clamp that RFC 8439 section 2.5 requires of `r`.
        for i in [ 3 ; 7 ; 11 ; 15 ] do
            oneTimeKey.[i] <- oneTimeKey.[i] &&& 15uy

        for i in [ 4 ; 8 ; 12 ] do
            oneTimeKey.[i] <- oneTimeKey.[i] &&& 252uy

        {
            Key = key
            Direction = direction
            Nonce = nonce
            Multiplier = littleEndian (ReadOnlySpan<byte> (oneTimeKey, 0, 16))
            Mask = littleEndian (ReadOnlySpan<byte> (oneTimeKey, 16, 16))
            Accumulator = BigInteger.Zero
            Pending = ImmutableArray<byte>.Empty
            AssociatedLength = 0UL
            TextLength = 0UL
            Keystream = ImmutableArray<byte>.Empty
        }

    let key (state : ChaCha20Poly1305State) : ChaCha20Poly1305Key = state.Key

    let direction (state : ChaCha20Poly1305State) : CipherDirection = state.Direction

    /// Whether any text has been fed, after which there can be no more associated data.
    let hasText (state : ChaCha20Poly1305State) : bool = state.TextLength > 0UL

    let private absorb (bytes : ImmutableArray<byte>) (state : ChaCha20Poly1305State) : ChaCha20Poly1305State =
        let input = state.Pending.AddRange bytes
        let whole = input.Length - input.Length % MacBlockSize
        let mutable accumulator = state.Accumulator

        for at in 0..MacBlockSize .. whole - 1 do
            // Every block is a whole one, since the parts are padded, so each has its extra bit in the
            // same place.
            let block =
                littleEndian (input.AsSpan (at, MacBlockSize))
                + (BigInteger.One <<< (8 * MacBlockSize))

            accumulator <- (accumulator + block) * state.Multiplier % prime

        { state with
            Accumulator = accumulator
            Pending = input.Slice (whole, input.Length - whole)
        }

    /// Zeros up to a whole block, which end the associated data and end the text.
    let private pad (state : ChaCha20Poly1305State) : ChaCha20Poly1305State =
        if state.Pending.IsEmpty then
            state
        else
            absorb (ImmutableArray.CreateRange (Array.zeroCreate<byte> (MacBlockSize - state.Pending.Length))) state

    /// Feed associated data, in any chunking. Must precede the text.
    let associate (bytes : ImmutableArray<byte>) (state : ChaCha20Poly1305State) : ChaCha20Poly1305State =
        if hasText state then
            invalidArg (nameof state) "ChaCha20-Poly1305 takes no associated data after the text has begun"

        { absorb bytes state with
            AssociatedLength = state.AssociatedLength + uint64 bytes.Length
        }

    /// Feed text, in any chunking, and the output for it, which is as long. There can be no more of it
    /// under one nonce than 2^32 - 1 blocks of 64 bytes.
    let update
        (bytes : ImmutableArray<byte>)
        (state : ChaCha20Poly1305State)
        : ImmutableArray<byte> * ChaCha20Poly1305State
        =
        if bytes.IsEmpty then
            ImmutableArray<byte>.Empty, state
        else
            let length = state.TextLength + uint64 bytes.Length

            if length > uint64 UInt32.MaxValue * uint64 BlockSize then
                invalidArg (nameof bytes) $"ChaCha20 has no keystream for %d{length} bytes of text under one nonce"

            let output = Array.zeroCreate<byte> bytes.Length
            let mutable block = Seq.toArray state.Keystream

            for i = 0 to bytes.Length - 1 do
                let position = state.TextLength + uint64 i

                if position % uint64 BlockSize = 0UL then
                    block <- keystream state.Key state.Nonce (uint32 (position / uint64 BlockSize) + 1u)

                output.[i] <- bytes.[i] ^^^ block.[int (position % uint64 BlockSize)]

            let output = ImmutableArray.CreateRange output

            let ciphertext =
                match state.Direction with
                | CipherDirection.Encrypt -> output
                | CipherDirection.Decrypt -> bytes

            let state = if hasText state then state else pad state

            output,
            { absorb ciphertext state with
                TextLength = length
                Keystream = ImmutableArray.CreateRange block
            }

    /// The whole tag for everything fed so far, in either direction.
    let tag (state : ChaCha20Poly1305State) : ImmutableArray<byte> =
        let lengths = Array.zeroCreate<byte> MacBlockSize
        BinaryPrimitives.WriteUInt64LittleEndian (Span<byte> (lengths, 0, 8), state.AssociatedLength)
        BinaryPrimitives.WriteUInt64LittleEndian (Span<byte> (lengths, 8, 8), state.TextLength)
        let state = state |> pad |> absorb (ImmutableArray.CreateRange lengths)

        let sum = (state.Accumulator + state.Mask) % (BigInteger.One <<< (8 * TagSize))

        let bytes = Array.zeroCreate<byte> TagSize

        sum.ToByteArray (isUnsigned = true, isBigEndian = false)
        |> fun sum -> sum.CopyTo (bytes, 0)

        ImmutableArray.CreateRange bytes
