namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.Security.Cryptography
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// AES-GCM, against the host's implementation.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestAesGcmState =

    let private hex (bytes : byte seq) : string =
        Convert.ToHexString(Seq.toArray bytes).ToLowerInvariant ()

    let private unhex (text : string) : byte[] = Convert.FromHexString text

    /// SP 800-38D section 5.2.1.1's limits, which no test can feed its way up to.
    [<Test>]
    let ``GCM's limits on the lengths are kept to the byte`` () : unit =
        let shouldThrow (f : unit -> uint64) : unit =
            Assert.Throws<ArgumentException> (fun () -> f () |> ignore<uint64>)
            |> ignore<ArgumentException>

        let text = (1UL <<< 36) - 32UL
        AesGcmState.textLengthAfter (text - 5UL) 5 |> shouldEqual text
        shouldThrow (fun () -> AesGcmState.textLengthAfter (text - 5UL) 6)
        shouldThrow (fun () -> AesGcmState.textLengthAfter text 1)

        let associated = (1UL <<< 61) - 1UL

        AesGcmState.associatedLengthAfter (associated - 5UL) 5 |> shouldEqual associated

        shouldThrow (fun () -> AesGcmState.associatedLengthAfter (associated - 5UL) 6)
        shouldThrow (fun () -> AesGcmState.associatedLengthAfter associated 1)

    let private feed
        (state : AesGcmState)
        (input : byte[])
        (chunks : int list)
        (step : ImmutableArray<byte> -> AesGcmState -> byte[] * AesGcmState)
        : byte[] * AesGcmState
        =
        let output, offset, state =
            (([||], 0, state), chunks)
            ||> List.fold (fun (output, offset, state) chunk ->
                let produced, state =
                    step (ImmutableArray.Create<byte> (input, offset, chunk)) state

                Array.append output produced, offset + chunk, state
            )

        offset |> shouldEqual input.Length
        output, state

    let private run
        (direction : EvpCipherDirection)
        (key : byte[])
        (nonce : byte[])
        (associated : byte[], associatedChunks : int list)
        (text : byte[], textChunks : int list)
        : byte[] * byte[]
        =
        let state =
            AesGcmState.create
                direction
                (AesBlockCipher.expandKey (ImmutableArray.CreateRange key))
                (ImmutableArray.CreateRange nonce)

        let _, state =
            feed state associated associatedChunks (fun bytes state -> [||], AesGcmState.associate bytes state)

        let output, state =
            feed
                state
                text
                textChunks
                (fun bytes state ->
                    let output, state = AesGcmState.update bytes state
                    output.Length |> shouldEqual bytes.Length
                    Seq.toArray output, state
                )

        output, Seq.toArray (AesGcmState.tag state)

    /// Test cases 1, 2 and 4 of the GCM specification by McGrew and Viega.
    [<TestCase("00000000000000000000000000000000",
               "000000000000000000000000",
               "",
               "",
               "",
               "58e2fccefa7e3061367f1d57a4e7455a")>]
    [<TestCase("00000000000000000000000000000000",
               "000000000000000000000000",
               "",
               "00000000000000000000000000000000",
               "0388dace60b6a392f328c2b971b2fe78",
               "ab6e47d42cec13bdf53a67b21257bddf")>]
    [<TestCase("feffe9928665731c6d6a8f9467308308",
               "cafebabefacedbaddecaf888",
               "feedfacedeadbeeffeedfacedeadbeefabaddad2",
               "d9313225f88406e5a55909c5aff5269a86a7a9531534f7da2e4c303d8a318a721c3c0c95956809532fcf0e2449a6b525b16aedf5aa0de657ba637b39",
               "42831ec2217774244b7221b784d0d49ce3aa212f2c02a4e035c17e2329aca12e21d514b25466931c7d8f6a5aac84aa051ba30b396a0aac973d58e091",
               "5bc94fbc3221a5db94fae95ae7121a47")>]
    let ``known answers``
        (key : string, nonce : string, associated : string, plaintext : string, ciphertext : string, tag : string)
        : unit
        =
        let associated = unhex associated
        let plaintext = unhex plaintext

        let output, computedTag =
            run
                EvpCipherDirection.Encrypt
                (unhex key)
                (unhex nonce)
                (associated, [ associated.Length ])
                (plaintext, [ plaintext.Length ])

        hex output |> shouldEqual ciphertext
        hex computedTag |> shouldEqual tag

    type private Case =
        {
            Key : byte[]
            Nonce : byte[]
            Associated : byte[]
            AssociatedChunks : int list
            Text : byte[]
            EncryptChunks : int list
            DecryptChunks : int list
        }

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

    let private genCase : Gen<Case> =
        gen {
            let! key = Gen.elements [ 16 ; 24 ; 32 ] |> Gen.bind genBytes
            let! nonce = genBytes 12

            let genLength =
                Gen.frequency
                    [
                        1, Gen.constant 0
                        2, Gen.choose (1, 6) |> Gen.map ((*) 16)
                        4, Gen.choose (1, 100)
                    ]

            let! associated = genLength |> Gen.bind genBytes
            let! text = genLength |> Gen.bind genBytes
            let! associatedChunks = genChunks associated.Length
            let! encryptChunks = genChunks text.Length
            let! decryptChunks = genChunks text.Length

            return
                {
                    Key = key
                    Nonce = nonce
                    Associated = associated
                    AssociatedChunks = associatedChunks
                    Text = text
                    EncryptChunks = encryptChunks
                    DecryptChunks = decryptChunks
                }
        }

    /// The parts of an implementation the comparison with the host must be seen to reach.
    [<RequireQualifiedAccess>]
    type private GcmPath =
        | NoAssociatedData
        | NoText
        /// Associated data that must be padded before the text is hashed.
        | PaddedAssociatedData
        | PaddedText
        /// An update that ends inside a block, so that the next must use the rest of its keystream.
        | Straddling

    [<Test>]
    let ``encryption in any chunking is the host's, and decryption undoes it`` () : unit =
        let property (cover : GcmPath -> unit) (case : Case) : unit =
            use host = new AesGcm (case.Key, 16)
            let expected = Array.zeroCreate<byte> case.Text.Length
            let expectedTag = Array.zeroCreate<byte> 16
            host.Encrypt (case.Nonce, case.Text, expected, expectedTag, case.Associated)

            let associated = case.Associated, case.AssociatedChunks

            let encrypted, tag =
                run EvpCipherDirection.Encrypt case.Key case.Nonce associated (case.Text, case.EncryptChunks)

            hex encrypted |> shouldEqual (hex expected)
            hex tag |> shouldEqual (hex expectedTag)

            let decrypted, tag =
                run EvpCipherDirection.Decrypt case.Key case.Nonce associated (expected, case.DecryptChunks)

            hex decrypted |> shouldEqual (hex case.Text)
            hex tag |> shouldEqual (hex expectedTag)

            if case.Associated.Length = 0 then
                cover GcmPath.NoAssociatedData

            if case.Text.Length = 0 then
                cover GcmPath.NoText

            if case.Associated.Length % 16 <> 0 && case.Text.Length > 0 then
                cover GcmPath.PaddedAssociatedData

            if case.Text.Length % 16 <> 0 then
                cover GcmPath.PaddedText

            if
                case.EncryptChunks
                |> List.scan (+) 0
                |> List.exists (fun at -> at % 16 <> 0 && at < case.Text.Length)
            then
                cover GcmPath.Straddling

        let coverage =
            CoverageSample.check (Config.QuickThrowOnFailure.WithMaxTest 500) (Arb.fromGen genCase) property

        for path in
            [
                GcmPath.NoAssociatedData
                GcmPath.NoText
                GcmPath.PaddedAssociatedData
                GcmPath.PaddedText
                GcmPath.Straddling
            ] do
            coverage.Count path |> shouldBeGreaterThan 25

    [<Test>]
    let ``associated data after the text is refused`` () : unit =
        let state =
            AesGcmState.create
                EvpCipherDirection.Encrypt
                (AesBlockCipher.expandKey (ImmutableArray.CreateRange (Array.zeroCreate<byte> 16)))
                (ImmutableArray.CreateRange (Array.zeroCreate<byte> 12))

        let one = ImmutableArray.Create 1uy
        let _, state = AesGcmState.update one state

        Assert.Throws<ArgumentException> (fun () -> AesGcmState.associate one state |> ignore<AesGcmState>)
        |> ignore<ArgumentException>
