namespace WoofWare.PawPrint

open System.Collections.Immutable

[<RequireQualifiedAccess>]
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module AesKeySize =
    let bytes (size : AesKeySize) : int =
        match size with
        | AesKeySize.Aes128 -> 16
        | AesKeySize.Aes192 -> 24
        | AesKeySize.Aes256 -> 32

[<RequireQualifiedAccess>]
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module BlockCipher =
    /// Bytes in a key.
    let keySize (cipher : BlockCipher) : int =
        match cipher with
        | BlockCipher.Aes size -> AesKeySize.bytes size
        | BlockCipher.TripleDes -> TripleDesBlockCipher.KeySize

    /// Bytes in a block.
    let blockSize (cipher : BlockCipher) : int =
        match cipher with
        | BlockCipher.Aes _ -> AesBlockCipher.BlockSize
        | BlockCipher.TripleDes -> TripleDesBlockCipher.BlockSize

    /// The length in bytes of the initialisation vector that `mode` takes over this cipher, which is 0
    /// for a mode that takes none.
    let ivLength (mode : BlockCipherMode) (cipher : BlockCipher) : int =
        match mode with
        | BlockCipherMode.Ecb -> 0
        | BlockCipherMode.Cbc
        | BlockCipherMode.Cfb8
        | BlockCipherMode.CfbBlock -> blockSize cipher

/// A block cipher's key, prepared for use.
[<RequireQualifiedAccess>]
type private BlockCipherKey =
    | Aes of AesKey
    | TripleDes of TripleDesKey

[<RequireQualifiedAccess>]
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module private BlockCipherKey =
    let expand (cipher : BlockCipher) (key : ImmutableArray<byte>) : BlockCipherKey =
        let expected = BlockCipher.keySize cipher

        if key.Length <> expected then
            invalidArg (nameof key) $"the key for %O{cipher} is %d{expected} bytes, not %d{key.Length}"

        match cipher with
        | BlockCipher.Aes _ -> BlockCipherKey.Aes (AesBlockCipher.expandKey key)
        | BlockCipher.TripleDes -> BlockCipherKey.TripleDes (TripleDesBlockCipher.expandKey key)

    let encryptBlock (key : BlockCipherKey) (block : byte[]) : byte[] =
        match key with
        | BlockCipherKey.Aes key -> AesBlockCipher.encryptBlock key block
        | BlockCipherKey.TripleDes key -> TripleDesBlockCipher.encryptBlock key block

    let decryptBlock (key : BlockCipherKey) (block : byte[]) : byte[] =
        match key with
        | BlockCipherKey.Aes key -> AesBlockCipher.decryptBlock key block
        | BlockCipherKey.TripleDes key -> TripleDesBlockCipher.decryptBlock key block

/// What a mode of operation (NIST SP 800-38A) carries from one byte or block to the next.
[<RequireQualifiedAccess>]
type private BlockCipherChain =
    | Ecb
    /// The previous block of ciphertext.
    | Cbc of ImmutableArray<byte>
    /// The previous block's length of ciphertext.
    | Cfb8 of ImmutableArray<byte>
    /// The first `used` bytes are ciphertext, and the rest is keystream still to be used.
    | CfbBlock of register : ImmutableArray<byte> * used : int

/// A running computation of a block cipher in some mode, without padding: the key, the direction, and
/// how far it has got.
type BlockCipherState =
    private
        {
            Cipher : BlockCipher
            Key : BlockCipherKey
            Direction : EvpCipherDirection
            Chain : BlockCipherChain
            /// Input since the last whole block, for the modes that work by the block: always fewer
            /// bytes than one.
            Pending : ImmutableArray<byte>
        }

[<RequireQualifiedAccess>]
module BlockCipherState =
    let private initialChain
        (cipher : BlockCipher)
        (mode : BlockCipherMode)
        (iv : ImmutableArray<byte>)
        : BlockCipherChain
        =
        let expected = BlockCipher.ivLength mode cipher

        if iv.Length <> expected then
            invalidArg
                (nameof iv)
                $"the initialisation vector for %O{cipher}-%O{mode} is %d{expected} bytes, not %d{iv.Length}"

        match mode with
        | BlockCipherMode.Ecb -> BlockCipherChain.Ecb
        | BlockCipherMode.Cbc -> BlockCipherChain.Cbc iv
        | BlockCipherMode.Cfb8 -> BlockCipherChain.Cfb8 iv
        | BlockCipherMode.CfbBlock -> BlockCipherChain.CfbBlock (iv, iv.Length)

    /// A computation that has been fed nothing. `key` must be as long as `BlockCipher.keySize`, and `iv`
    /// as long as `BlockCipher.ivLength`.
    let create
        (cipher : BlockCipher)
        (mode : BlockCipherMode)
        (direction : EvpCipherDirection)
        (key : ImmutableArray<byte>)
        (iv : ImmutableArray<byte>)
        : BlockCipherState
        =
        {
            Cipher = cipher
            Key = BlockCipherKey.expand cipher key
            Direction = direction
            Chain = initialChain cipher mode iv
            Pending = ImmutableArray<byte>.Empty
        }

    let cipher (state : BlockCipherState) : BlockCipher = state.Cipher

    let mode (state : BlockCipherState) : BlockCipherMode =
        match state.Chain with
        | BlockCipherChain.Ecb -> BlockCipherMode.Ecb
        | BlockCipherChain.Cbc _ -> BlockCipherMode.Cbc
        | BlockCipherChain.Cfb8 _ -> BlockCipherMode.Cfb8
        | BlockCipherChain.CfbBlock _ -> BlockCipherMode.CfbBlock

    /// The same cipher, key, mode and direction, fed nothing, from a new initialisation vector.
    let restart (iv : ImmutableArray<byte>) (state : BlockCipherState) : BlockCipherState =
        { state with
            Chain = initialChain state.Cipher (mode state) iv
            Pending = ImmutableArray<byte>.Empty
        }

    let private xor (left : byte[]) (right : byte[]) : byte[] = Array.map2 (^^^) left right

    /// Runs `step` over each whole block of the pending bytes and `bytes`, threading the previous
    /// block of ciphertext through it.
    let private byBlock
        (blockSize : int)
        (step : byte[] -> byte[] -> struct (byte[] * byte[]))
        (initial : byte[])
        (bytes : ImmutableArray<byte>)
        (pending : ImmutableArray<byte>)
        : ImmutableArray<byte> * byte[] * ImmutableArray<byte>
        =
        let input = pending.AddRange bytes
        let whole = input.Length - input.Length % blockSize
        let output = Array.zeroCreate<byte> whole
        let mutable previous = initial

        for at in 0..blockSize .. whole - 1 do
            let block = Array.zeroCreate<byte> blockSize
            input.CopyTo (at, block, 0, blockSize)
            let struct (result, next) = step previous block
            Array.blit result 0 output at blockSize
            previous <- next

        ImmutableArray.CreateRange output, previous, input.Slice (whole, input.Length - whole)

    /// Feed `bytes`, in any chunking, and the output they allow. The modes that work by the block give
    /// output only for whole blocks, holding back what is left; the CFB modes give a byte for a byte.
    let update (bytes : ImmutableArray<byte>) (state : BlockCipherState) : ImmutableArray<byte> * BlockCipherState =
        let blockSize = BlockCipher.blockSize state.Cipher

        match state.Chain with
        | BlockCipherChain.Ecb ->
            let run =
                match state.Direction with
                | EvpCipherDirection.Encrypt -> BlockCipherKey.encryptBlock state.Key
                | EvpCipherDirection.Decrypt -> BlockCipherKey.decryptBlock state.Key

            let output, _, pending =
                byBlock blockSize (fun previous block -> struct (run block, previous)) Array.empty bytes state.Pending

            output,
            { state with
                Pending = pending
            }
        | BlockCipherChain.Cbc previous ->
            let step (previous : byte[]) (block : byte[]) : struct (byte[] * byte[]) =
                match state.Direction with
                | EvpCipherDirection.Encrypt ->
                    let ciphertext = BlockCipherKey.encryptBlock state.Key (xor block previous)
                    struct (ciphertext, ciphertext)
                | EvpCipherDirection.Decrypt ->
                    struct (xor (BlockCipherKey.decryptBlock state.Key block) previous, block)

            let output, previous, pending =
                byBlock blockSize step (Seq.toArray previous) bytes state.Pending

            output,
            { state with
                Chain = BlockCipherChain.Cbc (ImmutableArray.CreateRange previous)
                Pending = pending
            }
        | BlockCipherChain.Cfb8 register ->
            let register = Seq.toArray register
            let output = Array.zeroCreate<byte> bytes.Length

            for i = 0 to bytes.Length - 1 do
                output.[i] <- bytes.[i] ^^^ (BlockCipherKey.encryptBlock state.Key register).[0]
                Array.blit register 1 register 0 (register.Length - 1)

                register.[register.Length - 1] <-
                    match state.Direction with
                    | EvpCipherDirection.Encrypt -> output.[i]
                    | EvpCipherDirection.Decrypt -> bytes.[i]

            ImmutableArray.CreateRange output,
            { state with
                Chain = BlockCipherChain.Cfb8 (ImmutableArray.CreateRange register)
            }
        | BlockCipherChain.CfbBlock (register, used) ->
            let mutable register = Seq.toArray register
            let mutable used = used
            let output = Array.zeroCreate<byte> bytes.Length

            for i = 0 to bytes.Length - 1 do
                if used = blockSize then
                    register <- BlockCipherKey.encryptBlock state.Key register
                    used <- 0

                output.[i] <- bytes.[i] ^^^ register.[used]

                register.[used] <-
                    match state.Direction with
                    | EvpCipherDirection.Encrypt -> output.[i]
                    | EvpCipherDirection.Decrypt -> bytes.[i]

                used <- used + 1

            ImmutableArray.CreateRange output,
            { state with
                Chain = BlockCipherChain.CfbBlock (ImmutableArray.CreateRange register, used)
            }

    /// How many bytes of input have been held back because they do not make up a block.
    let heldBack (state : BlockCipherState) : int = state.Pending.Length

    /// Whether the input so far ends on a boundary at which the mode can stop without padding.
    let isComplete (state : BlockCipherState) : bool = heldBack state = 0

/// How far one `EVP_CIPHER_CTX` for a block cipher without authentication has got.
[<RequireQualifiedAccess>]
type EvpCipherProgress =
    /// Accepts updates.
    | Running
    /// After `EVP_CipherFinal_ex`. OpenSSL permits no further `EVP_CipherUpdate` on such a context,
    /// only a re-initialisation.
    | Finalised

/// An `EVP_CIPHER_CTX` for a block cipher in one of the `BlockCipherMode`s.
type EvpBlockCipherContext =
    {
        State : BlockCipherState
        /// Whether OpenSSL applies PKCS#7 padding itself, as it does until told not to.
        Padding : bool
        Progress : EvpCipherProgress
    }

[<RequireQualifiedAccess>]
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module AeadCipher =
    /// Bytes in a key.
    let keySize (cipher : AeadCipher) : int =
        match cipher with
        | AeadCipher.AesGcm size -> AesKeySize.bytes size
        | AeadCipher.ChaCha20Poly1305 -> ChaCha20Poly1305State.KeySize

    /// Bytes in a nonce: for every cipher here, the only length CoreLib uses.
    [<Literal>]
    let NonceSize = 12

    /// Bytes in a whole tag, for every cipher here. It may be truncated.
    [<Literal>]
    let TagSize = 16

/// A key for an `AeadCipher`, prepared for use.
[<RequireQualifiedAccess>]
type AeadKey =
    | AesGcm of AesKey
    | ChaCha20Poly1305 of ChaCha20Poly1305Key

[<RequireQualifiedAccess>]
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module AeadKey =
    /// `key` must be as long as `AeadCipher.keySize`.
    let expand (cipher : AeadCipher) (key : ImmutableArray<byte>) : AeadKey =
        let expected = AeadCipher.keySize cipher

        if key.Length <> expected then
            invalidArg (nameof key) $"the key for %O{cipher} is %d{expected} bytes, not %d{key.Length}"

        match cipher with
        | AeadCipher.AesGcm _ -> AeadKey.AesGcm (AesBlockCipher.expandKey key)
        | AeadCipher.ChaCha20Poly1305 -> AeadKey.ChaCha20Poly1305 (ChaCha20Poly1305State.expandKey key)

/// A running computation of an `AeadCipher` under one nonce: the associated data is fed first, then the
/// text.
[<RequireQualifiedAccess>]
type AeadMessage =
    | AesGcm of AesGcmState
    | ChaCha20Poly1305 of ChaCha20Poly1305State

[<RequireQualifiedAccess>]
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module AeadMessage =
    /// A computation that has been fed nothing. `nonce` must be `AeadCipher.NonceSize` bytes.
    let create (direction : EvpCipherDirection) (key : AeadKey) (nonce : ImmutableArray<byte>) : AeadMessage =
        match key with
        | AeadKey.AesGcm key -> AeadMessage.AesGcm (AesGcmState.create direction key nonce)
        | AeadKey.ChaCha20Poly1305 key ->
            AeadMessage.ChaCha20Poly1305 (ChaCha20Poly1305State.create direction key nonce)

    let key (message : AeadMessage) : AeadKey =
        match message with
        | AeadMessage.AesGcm state -> AeadKey.AesGcm (AesGcmState.key state)
        | AeadMessage.ChaCha20Poly1305 state -> AeadKey.ChaCha20Poly1305 (ChaCha20Poly1305State.key state)

    let direction (message : AeadMessage) : EvpCipherDirection =
        match message with
        | AeadMessage.AesGcm state -> AesGcmState.direction state
        | AeadMessage.ChaCha20Poly1305 state -> ChaCha20Poly1305State.direction state

    /// Whether any text has been fed, after which there can be no more associated data.
    let hasText (message : AeadMessage) : bool =
        match message with
        | AeadMessage.AesGcm state -> AesGcmState.hasText state
        | AeadMessage.ChaCha20Poly1305 state -> ChaCha20Poly1305State.hasText state

    /// Feed associated data, in any chunking. Must precede the text.
    let associate (bytes : ImmutableArray<byte>) (message : AeadMessage) : AeadMessage =
        match message with
        | AeadMessage.AesGcm state -> AeadMessage.AesGcm (AesGcmState.associate bytes state)
        | AeadMessage.ChaCha20Poly1305 state ->
            AeadMessage.ChaCha20Poly1305 (ChaCha20Poly1305State.associate bytes state)

    /// Feed text, in any chunking, and the output for it, which is as long.
    let update (bytes : ImmutableArray<byte>) (message : AeadMessage) : ImmutableArray<byte> * AeadMessage =
        match message with
        | AeadMessage.AesGcm state ->
            let output, state = AesGcmState.update bytes state
            output, AeadMessage.AesGcm state
        | AeadMessage.ChaCha20Poly1305 state ->
            let output, state = ChaCha20Poly1305State.update bytes state
            output, AeadMessage.ChaCha20Poly1305 state

    /// The whole tag for everything fed so far, in either direction.
    let tag (message : AeadMessage) : ImmutableArray<byte> =
        match message with
        | AeadMessage.AesGcm state -> AesGcmState.tag state
        | AeadMessage.ChaCha20Poly1305 state -> ChaCha20Poly1305State.tag state

/// How far one `EVP_CIPHER_CTX` for an `AeadCipher` has got.
[<RequireQualifiedAccess>]
type EvpAeadPhase =
    | AwaitingKey
    /// Has a key, but no nonce to use it with.
    | AwaitingNonce of AeadKey
    /// Part of the way through a message. A decryption may have been given the tag to check.
    | Running of AeadMessage * expectedTag : ImmutableArray<byte> option
    /// After `EVP_CipherFinal_ex`, with the whole tag if it was encrypting. A nonce is good for one
    /// message, so nothing more can be fed until there is another.
    | Finalised of AeadKey * tag : ImmutableArray<byte> option

[<RequireQualifiedAccess>]
module EvpAeadPhase =
    let key (phase : EvpAeadPhase) : AeadKey option =
        match phase with
        | EvpAeadPhase.AwaitingKey -> None
        | EvpAeadPhase.AwaitingNonce key
        | EvpAeadPhase.Finalised (key, _) -> Some key
        | EvpAeadPhase.Running (message, _) -> Some (AeadMessage.key message)

/// What one `EVP_CIPHER_CTX` holds.
[<RequireQualifiedAccess>]
type EvpCipherContext =
    | Block of EvpBlockCipherContext
    | Aead of AeadCipher * EvpAeadPhase

/// Every live `EVP_CIPHER_CTX`, keyed by the handle the guest holds.
type EvpCipherRegistry = OpenSslObjectTable<EvpCipherCtxHandle, EvpCipherContext>
