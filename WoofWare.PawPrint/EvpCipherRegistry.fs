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
module AesMode =
    /// The length in bytes of the initialisation vector, which is 0 for a mode that takes none.
    let ivLength (mode : AesMode) : int =
        match mode with
        | AesMode.Ecb -> 0
        | AesMode.Cbc
        | AesMode.Cfb8
        | AesMode.Cfb128 -> AesBlockCipher.BlockSize

/// What a mode of operation (NIST SP 800-38A) carries from one byte or block to the next.
[<RequireQualifiedAccess>]
type private AesChain =
    | Ecb
    /// The previous block of ciphertext.
    | Cbc of ImmutableArray<byte>
    /// The previous 16 bytes of ciphertext.
    | Cfb8 of ImmutableArray<byte>
    /// The first `used` bytes are ciphertext, and the rest is keystream still to be used.
    | Cfb128 of register : ImmutableArray<byte> * used : int

/// A running AES computation without padding: the key, the direction, and how far it has got.
type AesState =
    private
        {
            Key : AesKey
            Direction : EvpCipherDirection
            Chain : AesChain
            /// Input since the last whole block, for the modes that work by the block: always fewer
            /// bytes than one.
            Pending : ImmutableArray<byte>
        }

[<RequireQualifiedAccess>]
module AesState =
    let private initialChain (mode : AesMode) (iv : ImmutableArray<byte>) : AesChain =
        let requireIvLength (expected : int) : unit =
            if iv.Length <> expected then
                invalidArg
                    (nameof iv)
                    $"the initialisation vector for %O{mode} is %d{expected} bytes, not %d{iv.Length}"

        requireIvLength (AesMode.ivLength mode)

        match mode with
        | AesMode.Ecb -> AesChain.Ecb
        | AesMode.Cbc -> AesChain.Cbc iv
        | AesMode.Cfb8 -> AesChain.Cfb8 iv
        | AesMode.Cfb128 -> AesChain.Cfb128 (iv, AesBlockCipher.BlockSize)

    /// A computation that has been fed nothing. `key` must be a legal length, and `iv` as long as the
    /// mode's `AesMode.ivLength`.
    let create
        (mode : AesMode)
        (direction : EvpCipherDirection)
        (key : ImmutableArray<byte>)
        (iv : ImmutableArray<byte>)
        : AesState
        =
        {
            Key = AesBlockCipher.expandKey key
            Direction = direction
            Chain = initialChain mode iv
            Pending = ImmutableArray<byte>.Empty
        }

    let mode (state : AesState) : AesMode =
        match state.Chain with
        | AesChain.Ecb -> AesMode.Ecb
        | AesChain.Cbc _ -> AesMode.Cbc
        | AesChain.Cfb8 _ -> AesMode.Cfb8
        | AesChain.Cfb128 _ -> AesMode.Cfb128

    /// The same key, mode and direction, fed nothing, from a new initialisation vector.
    let restart (iv : ImmutableArray<byte>) (state : AesState) : AesState =
        { state with
            Chain = initialChain (mode state) iv
            Pending = ImmutableArray<byte>.Empty
        }

    let private xor (left : byte[]) (right : byte[]) : byte[] = Array.map2 (^^^) left right

    /// Runs `step` over each whole block of the pending bytes and `bytes`, threading the previous
    /// block of ciphertext through it.
    let private byBlock
        (step : byte[] -> byte[] -> struct (byte[] * byte[]))
        (initial : byte[])
        (bytes : ImmutableArray<byte>)
        (pending : ImmutableArray<byte>)
        : ImmutableArray<byte> * byte[] * ImmutableArray<byte>
        =
        let input = pending.AddRange bytes
        let whole = input.Length - input.Length % AesBlockCipher.BlockSize
        let output = Array.zeroCreate<byte> whole
        let mutable previous = initial

        for at in 0 .. AesBlockCipher.BlockSize .. whole - 1 do
            let block = Array.zeroCreate<byte> AesBlockCipher.BlockSize
            input.CopyTo (at, block, 0, AesBlockCipher.BlockSize)
            let struct (result, next) = step previous block
            Array.blit result 0 output at AesBlockCipher.BlockSize
            previous <- next

        ImmutableArray.CreateRange output, previous, input.Slice (whole, input.Length - whole)

    /// Feed `bytes`, in any chunking, and the output they allow. The modes that work by the block give
    /// output only for whole blocks, holding back what is left; the CFB modes give a byte for a byte.
    let update (bytes : ImmutableArray<byte>) (state : AesState) : ImmutableArray<byte> * AesState =
        match state.Chain with
        | AesChain.Ecb ->
            let run =
                match state.Direction with
                | EvpCipherDirection.Encrypt -> AesBlockCipher.encryptBlock state.Key
                | EvpCipherDirection.Decrypt -> AesBlockCipher.decryptBlock state.Key

            let output, _, pending =
                byBlock (fun previous block -> struct (run block, previous)) Array.empty bytes state.Pending

            output,
            { state with
                Pending = pending
            }
        | AesChain.Cbc previous ->
            let step (previous : byte[]) (block : byte[]) : struct (byte[] * byte[]) =
                match state.Direction with
                | EvpCipherDirection.Encrypt ->
                    let ciphertext = AesBlockCipher.encryptBlock state.Key (xor block previous)
                    struct (ciphertext, ciphertext)
                | EvpCipherDirection.Decrypt ->
                    struct (xor (AesBlockCipher.decryptBlock state.Key block) previous, block)

            let output, previous, pending =
                byBlock step (Seq.toArray previous) bytes state.Pending

            output,
            { state with
                Chain = AesChain.Cbc (ImmutableArray.CreateRange previous)
                Pending = pending
            }
        | AesChain.Cfb8 register ->
            let register = Seq.toArray register
            let output = Array.zeroCreate<byte> bytes.Length

            for i = 0 to bytes.Length - 1 do
                output.[i] <- bytes.[i] ^^^ (AesBlockCipher.encryptBlock state.Key register).[0]
                Array.blit register 1 register 0 (register.Length - 1)

                register.[register.Length - 1] <-
                    match state.Direction with
                    | EvpCipherDirection.Encrypt -> output.[i]
                    | EvpCipherDirection.Decrypt -> bytes.[i]

            ImmutableArray.CreateRange output,
            { state with
                Chain = AesChain.Cfb8 (ImmutableArray.CreateRange register)
            }
        | AesChain.Cfb128 (register, used) ->
            let mutable register = Seq.toArray register
            let mutable used = used
            let output = Array.zeroCreate<byte> bytes.Length

            for i = 0 to bytes.Length - 1 do
                if used = AesBlockCipher.BlockSize then
                    register <- AesBlockCipher.encryptBlock state.Key register
                    used <- 0

                output.[i] <- bytes.[i] ^^^ register.[used]

                register.[used] <-
                    match state.Direction with
                    | EvpCipherDirection.Encrypt -> output.[i]
                    | EvpCipherDirection.Decrypt -> bytes.[i]

                used <- used + 1

            ImmutableArray.CreateRange output,
            { state with
                Chain = AesChain.Cfb128 (ImmutableArray.CreateRange register, used)
            }

    /// How many bytes of input have been held back because they do not make up a block.
    let heldBack (state : AesState) : int = state.Pending.Length

    /// Whether the input so far ends on a boundary at which the mode can stop without padding.
    let isComplete (state : AesState) : bool = heldBack state = 0

/// How far one `EVP_CIPHER_CTX` for AES without authentication has got.
[<RequireQualifiedAccess>]
type EvpCipherProgress =
    /// Accepts updates.
    | Running
    /// After `EVP_CipherFinal_ex`. OpenSSL permits no further `EVP_CipherUpdate` on such a context,
    /// only a re-initialisation.
    | Finalised

/// An `EVP_CIPHER_CTX` for AES in one of the `AesMode`s.
type EvpAesContext =
    {
        State : AesState
        /// Whether OpenSSL applies PKCS#7 padding itself, as it does until told not to.
        Padding : bool
        Progress : EvpCipherProgress
    }

/// How far one `EVP_CIPHER_CTX` for AES-GCM has got.
[<RequireQualifiedAccess>]
type EvpGcmPhase =
    | AwaitingKey
    /// Has a key, but no nonce to use it with.
    | AwaitingNonce of AesKey
    /// Part of the way through a message. A decryption may have been given the tag to check.
    | Running of AesGcmState * expectedTag : ImmutableArray<byte> option
    /// After `EVP_CipherFinal_ex`, with the whole tag if it was encrypting. A nonce is good for one
    /// message, so nothing more can be fed until there is another.
    | Finalised of AesKey * tag : ImmutableArray<byte> option

[<RequireQualifiedAccess>]
module EvpGcmPhase =
    let key (phase : EvpGcmPhase) : AesKey option =
        match phase with
        | EvpGcmPhase.AwaitingKey -> None
        | EvpGcmPhase.AwaitingNonce key
        | EvpGcmPhase.Finalised (key, _) -> Some key
        | EvpGcmPhase.Running (message, _) -> Some (AesGcmState.key message)

/// What one `EVP_CIPHER_CTX` holds.
[<RequireQualifiedAccess>]
type EvpCipherContext =
    | Aes of EvpAesContext
    | AesGcm of AesKeySize * EvpGcmPhase

/// Every live `EVP_CIPHER_CTX`, keyed by the handle the guest holds.
type EvpCipherRegistry = OpenSslObjectTable<EvpCipherCtxHandle, EvpCipherContext>
