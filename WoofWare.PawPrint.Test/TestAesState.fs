namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.Security.Cryptography
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// AES in every modelled mode, against the host's implementation.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestAesState =

    let private cipherFor (key : byte[]) : BlockCipher =
        match key.Length with
        | 16 -> BlockCipher.Aes AesKeySize.Aes128
        | 24 -> BlockCipher.Aes AesKeySize.Aes192
        | 32 -> BlockCipher.Aes AesKeySize.Aes256
        | other -> failwith $"no AES key is %d{other} bytes"

    let private hex (bytes : byte seq) : string =
        Convert.ToHexString(Seq.toArray bytes).ToLowerInvariant ()

    /// FIPS 197 appendix C: one block under each size of key.
    [<TestCase(16, "69c4e0d86a7b0430d8cdb78070b4c55a")>]
    [<TestCase(24, "dda97ca4864cdfe06eaf70a0ec0d7191")>]
    [<TestCase(32, "8ea2b7ca516745bfeafc49904b496089")>]
    let ``known answers`` (keyLength : int, ciphertext : string) : unit =
        let key =
            AesBlockCipher.expandKey (ImmutableArray.CreateRange (Array.init keyLength byte))

        let plaintext = Array.init 16 (fun i -> byte (i * 0x11))
        let encrypted = AesBlockCipher.encryptBlock key plaintext
        hex encrypted |> shouldEqual ciphertext
        AesBlockCipher.decryptBlock key encrypted |> shouldEqual plaintext

    /// The host's encryption of a whole number of blocks.
    let private hostEncrypt (mode : BlockCipherMode) (key : byte[]) (iv : byte[]) (plaintext : byte[]) : byte[] =
        use aes = Aes.Create ()
        aes.Key <- key

        match mode with
        | BlockCipherMode.Ecb -> aes.EncryptEcb (plaintext, PaddingMode.None)
        | BlockCipherMode.Cbc -> aes.EncryptCbc (plaintext, iv, PaddingMode.None)
        | BlockCipherMode.Cfb8 -> aes.EncryptCfb (plaintext, iv, PaddingMode.None, 8)
        | BlockCipherMode.CfbBlock -> aes.EncryptCfb (plaintext, iv, PaddingMode.None, 128)

    let private modes : BlockCipherMode list =
        [
            BlockCipherMode.Ecb
            BlockCipherMode.Cbc
            BlockCipherMode.Cfb8
            BlockCipherMode.CfbBlock
        ]

    let private genBytes (length : int) : Gen<byte[]> =
        Gen.arrayOfLength length (Gen.choose (0, 255) |> Gen.map byte)

    /// A chunking of `total` bytes, with an empty chunk now and then.
    let private genChunks (total : int) : Gen<int list> =
        gen {
            let! maxChunk = Gen.elements [ 1 ; 7 ; 16 ; 40 ; 200 ]

            let rec go (remaining : int) (acc : int list) : Gen<int list> =
                gen {
                    if remaining = 0 then
                        return List.rev acc
                    else
                        let! chunk = Gen.choose (0, min remaining maxChunk)
                        return! go (remaining - chunk) (chunk :: acc)
                }

            return! go total []
        }

    type private Case =
        {
            Key : byte[]
            Iv : byte[]
            Plaintext : byte[]
            /// How each direction's input is divided.
            EncryptChunks : int list
            DecryptChunks : int list
        }

    let private genCase (mode : BlockCipherMode) : Gen<Case> =
        gen {
            let! keyLength = Gen.elements [ 16 ; 24 ; 32 ]
            let! key = genBytes keyLength

            let! iv =
                genBytes (
                    match mode with
                    | BlockCipherMode.Ecb -> 0
                    | BlockCipherMode.Cbc
                    | BlockCipherMode.Cfb8
                    | BlockCipherMode.CfbBlock -> 16
                )

            let! blocks = Gen.choose (0, 12)
            let! plaintext = genBytes (16 * blocks)
            let! encryptChunks = genChunks plaintext.Length
            let! decryptChunks = genChunks plaintext.Length

            return
                {
                    Key = key
                    Iv = iv
                    Plaintext = plaintext
                    EncryptChunks = encryptChunks
                    DecryptChunks = decryptChunks
                }
        }

    /// Feeds `input` in `chunks`, requiring of each update the output its input so far allows.
    let private feed
        (mode : BlockCipherMode)
        (state : BlockCipherState)
        (input : byte[])
        (chunks : int list)
        : byte[] * BlockCipherState
        =
        let output, offset, state =
            (([||], 0, state), chunks)
            ||> List.fold (fun (output, offset, state) chunk ->
                let produced, state =
                    BlockCipherState.update (ImmutableArray.Create<byte> (input, offset, chunk)) state

                let output = Array.append output (Seq.toArray produced)
                let offset = offset + chunk

                match mode with
                | BlockCipherMode.Ecb
                | BlockCipherMode.Cbc ->
                    output.Length |> shouldEqual (offset - offset % 16)
                    BlockCipherState.isComplete state |> shouldEqual (offset % 16 = 0)
                | BlockCipherMode.Cfb8
                | BlockCipherMode.CfbBlock ->
                    output.Length |> shouldEqual offset
                    BlockCipherState.isComplete state |> shouldEqual true

                output, offset, state
            )

        offset |> shouldEqual input.Length
        output, state

    /// The parts of an implementation the comparison with the host must be seen to reach.
    [<RequireQualifiedAccess>]
    type private AesPath =
        /// An update that ends inside a block, so that the next must carry on from there.
        | Straddling
        | Key128
        | Key192
        | Key256

    [<TestCaseSource(nameof modes)>]
    let ``encryption in any chunking is the host's, and decryption undoes it`` (mode : BlockCipherMode) : unit =
        let property (cover : AesPath -> unit) (case : Case) : unit =
            let expected = hostEncrypt mode case.Key case.Iv case.Plaintext

            let create (direction : EvpCipherDirection) : BlockCipherState =
                BlockCipherState.create
                    (cipherFor case.Key)
                    mode
                    direction
                    (ImmutableArray.CreateRange case.Key)
                    (ImmutableArray.CreateRange case.Iv)

            let encrypted, encryptor =
                feed mode (create EvpCipherDirection.Encrypt) case.Plaintext case.EncryptChunks

            hex encrypted |> shouldEqual (hex expected)

            let decrypted, _ =
                feed mode (create EvpCipherDirection.Decrypt) expected case.DecryptChunks

            hex decrypted |> shouldEqual (hex case.Plaintext)

            let again, _ =
                feed
                    mode
                    (BlockCipherState.restart (ImmutableArray.CreateRange case.Iv) encryptor)
                    case.Plaintext
                    case.DecryptChunks

            hex again |> shouldEqual (hex expected)

            if case.EncryptChunks |> List.scan (+) 0 |> List.exists (fun at -> at % 16 <> 0) then
                cover AesPath.Straddling

            cover (
                match case.Key.Length with
                | 16 -> AesPath.Key128
                | 24 -> AesPath.Key192
                | _ -> AesPath.Key256
            )

        let coverage =
            CoverageSample.check (Config.QuickThrowOnFailure.WithMaxTest 400) (Arb.fromGen (genCase mode)) property

        for path in [ AesPath.Straddling ; AesPath.Key128 ; AesPath.Key192 ; AesPath.Key256 ] do
            coverage.Count path |> shouldBeGreaterThan 60

    /// The CFB modes need no whole block. The host pads the last one with zeros, and its first bytes do
    /// not depend on them.
    [<Test>]
    let ``CFB128 of a partial block is the start of the padded one's`` () : unit =
        let property (length : int, seed : byte) : unit =
            let key = Array.init 16 (fun i -> byte i ^^^ seed)
            let iv = Array.init 16 (fun i -> byte (3 * i) ^^^ seed)
            let plaintext = Array.init length (fun i -> byte (7 * i))
            use aes = Aes.Create ()
            aes.Key <- key
            let padded = aes.EncryptCfb (plaintext, iv, PaddingMode.Zeros, 128)

            let state =
                BlockCipherState.create
                    (cipherFor key)
                    BlockCipherMode.CfbBlock
                    EvpCipherDirection.Encrypt
                    (ImmutableArray.CreateRange key)
                    (ImmutableArray.CreateRange iv)

            BlockCipherState.update (ImmutableArray.CreateRange plaintext) state
            |> fst
            |> hex
            |> shouldEqual (hex padded.[0 .. length - 1])

        Check.One (
            Config.QuickThrowOnFailure,
            Prop.forAll (Arb.fromGen (Gen.zip (Gen.choose (1, 100)) (Gen.choose (0, 255) |> Gen.map byte))) property
        )
