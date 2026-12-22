namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.Security.Cryptography
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// AES and triple DES in every modelled mode, against the host's implementations.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestBlockCipherState =

    [<RequireQualifiedAccess>]
    type Family =
        | Aes
        | TripleDes

    let private cipherFor (family : Family) (key : byte[]) : BlockCipher =
        match family, key.Length with
        | Family.Aes, 16 -> BlockCipher.Aes AesKeySize.Aes128
        | Family.Aes, 24 -> BlockCipher.Aes AesKeySize.Aes192
        | Family.Aes, 32 -> BlockCipher.Aes AesKeySize.Aes256
        | Family.TripleDes, 24 -> BlockCipher.TripleDes
        | _, other -> failwith $"no %O{family} key is %d{other} bytes"

    let private blockSize (family : Family) : int =
        match family with
        | Family.Aes -> 16
        | Family.TripleDes -> 8

    let private hex (bytes : byte seq) : string =
        Convert.ToHexString(Seq.toArray bytes).ToLowerInvariant ()

    /// FIPS 197 appendix C: one block under each size of key.
    [<TestCase(16, "69c4e0d86a7b0430d8cdb78070b4c55a")>]
    [<TestCase(24, "dda97ca4864cdfe06eaf70a0ec0d7191")>]
    [<TestCase(32, "8ea2b7ca516745bfeafc49904b496089")>]
    let ``AES known answers`` (keyLength : int, ciphertext : string) : unit =
        let key =
            AesBlockCipher.expandKey (ImmutableArray.CreateRange (Array.init keyLength byte))

        let plaintext = Array.init 16 (fun i -> byte (i * 0x11))
        let encrypted = AesBlockCipher.encryptBlock key plaintext
        hex encrypted |> shouldEqual ciphertext
        AesBlockCipher.decryptBlock key encrypted |> shouldEqual plaintext

    /// Triple DES of `Now is t`. When the three keys are equal it is DES, and the first case is FIPS 81's
    /// DES example. The rest are real .NET's on Linux, which OpenSSL 1.1.1w and 3.5 agree on. The last
    /// two keys differ only in their parity bits.
    [<TestCase("0123456789abcdef0123456789abcdef0123456789abcdef", "3fa40e8a984d4815")>]
    [<TestCase("0123456789abcdef0123456789abcdef000306090c0f1215", "2a39c57d68e952e2")>]
    [<TestCase("000000000000000000000000000000000000000000000000", "7d65484be578dd0d")>]
    [<TestCase("010101010101010101010101010101010101010101010101", "7d65484be578dd0d")>]
    let ``triple DES known answers`` (key : string, ciphertext : string) : unit =
        let key =
            TripleDesBlockCipher.expandKey (ImmutableArray.CreateRange (Convert.FromHexString key))

        let plaintext = "Now is t"B
        let encrypted = TripleDesBlockCipher.encryptBlock key plaintext
        hex encrypted |> shouldEqual ciphertext
        TripleDesBlockCipher.decryptBlock key encrypted |> shouldEqual plaintext

    /// The host's encryption of a whole number of blocks.
    let private hostEncrypt
        (family : Family)
        (mode : BlockCipherMode)
        (key : byte[])
        (iv : byte[])
        (plaintext : byte[])
        : byte[]
        =
        use algorithm : SymmetricAlgorithm =
            match family with
            | Family.Aes -> Aes.Create ()
            | Family.TripleDes -> TripleDES.Create ()

        algorithm.Key <- key

        match mode with
        | BlockCipherMode.Ecb -> algorithm.EncryptEcb (plaintext, PaddingMode.None)
        | BlockCipherMode.Cbc -> algorithm.EncryptCbc (plaintext, iv, PaddingMode.None)
        | BlockCipherMode.Cfb8 -> algorithm.EncryptCfb (plaintext, iv, PaddingMode.None, 8)
        | BlockCipherMode.CfbBlock -> algorithm.EncryptCfb (plaintext, iv, PaddingMode.None, 8 * blockSize family)

    let private cases : TestCaseData list =
        [
            for family in [ Family.Aes ; Family.TripleDes ] do
                for mode in
                    [
                        BlockCipherMode.Ecb
                        BlockCipherMode.Cbc
                        BlockCipherMode.Cfb8
                        BlockCipherMode.CfbBlock
                    ] do
                    TestCaseData(family, mode).SetArgDisplayNames (string<Family> family, string<BlockCipherMode> mode)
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

    let private genCase (family : Family) (mode : BlockCipherMode) : Gen<Case> =
        gen {
            let! keyLength =
                Gen.elements (
                    match family with
                    | Family.Aes -> [ 16 ; 24 ; 32 ]
                    | Family.TripleDes -> [ 24 ]
                )

            let! key = genBytes keyLength

            let! iv =
                genBytes (
                    match mode with
                    | BlockCipherMode.Ecb -> 0
                    | BlockCipherMode.Cbc
                    | BlockCipherMode.Cfb8
                    | BlockCipherMode.CfbBlock -> blockSize family
                )

            let! blocks = Gen.choose (0, 12)
            let! plaintext = genBytes (blockSize family * blocks)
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
        (family : Family)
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
                    output.Length |> shouldEqual (offset - offset % blockSize family)
                    BlockCipherState.isComplete state |> shouldEqual (offset % blockSize family = 0)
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
    type private Path =
        /// An update that ends inside a block, so that the next must carry on from there.
        | Straddling
        | Cipher of BlockCipher

    [<TestCaseSource(nameof cases)>]
    let ``encryption in any chunking is the host's, and decryption undoes it``
        (family : Family)
        (mode : BlockCipherMode)
        : unit
        =
        let property (cover : Path -> unit) (case : Case) : unit =
            let expected = hostEncrypt family mode case.Key case.Iv case.Plaintext

            let create (direction : EvpCipherDirection) : BlockCipherState =
                BlockCipherState.create
                    (cipherFor family case.Key)
                    mode
                    direction
                    (ImmutableArray.CreateRange case.Key)
                    (ImmutableArray.CreateRange case.Iv)

            let encrypted, encryptor =
                feed family mode (create EvpCipherDirection.Encrypt) case.Plaintext case.EncryptChunks

            hex encrypted |> shouldEqual (hex expected)

            let decrypted, _ =
                feed family mode (create EvpCipherDirection.Decrypt) expected case.DecryptChunks

            hex decrypted |> shouldEqual (hex case.Plaintext)

            let again, _ =
                feed
                    family
                    mode
                    (BlockCipherState.restart (ImmutableArray.CreateRange case.Iv) encryptor)
                    case.Plaintext
                    case.DecryptChunks

            hex again |> shouldEqual (hex expected)

            if
                case.EncryptChunks
                |> List.scan (+) 0
                |> List.exists (fun at -> at % blockSize family <> 0)
            then
                cover Path.Straddling

            cover (Path.Cipher (cipherFor family case.Key))

        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 400)
                (Arb.fromGen (genCase family mode))
                property

        let ciphers =
            match family with
            | Family.Aes ->
                [ AesKeySize.Aes128 ; AesKeySize.Aes192 ; AesKeySize.Aes256 ]
                |> List.map BlockCipher.Aes
            | Family.TripleDes -> [ BlockCipher.TripleDes ]

        for path in Path.Straddling :: List.map Path.Cipher ciphers do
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
                    (cipherFor Family.Aes key)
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
