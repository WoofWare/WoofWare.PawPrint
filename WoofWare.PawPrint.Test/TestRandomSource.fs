namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.Numerics
open System.Security.Cryptography
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// How the operations that need randomness draw it, over sources that keep a record of what they were asked for.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestRandomSource =

    let private curves : EcCurve list = [ EcCurve.P256 ; EcCurve.P384 ; EcCurve.P521 ]

    /// Gives the bytes of `script` in turn, each of the length asked for, and keeps what is left.
    let private scripted : RandomSource<byte[] list> =
        fun length script ->
            match script with
            | next :: rest ->
                next.Length |> shouldEqual length
                ImmutableArray.CreateRange next, rest
            | [] -> failwith "Drew more often than expected."

    /// Unlimited bytes that are the same on every run: SHA-256 of a counter, which is the state. Each draw is a new
    /// number, and the lengths drawn are kept, the last first.
    let private counting : RandomSource<int * int list> =
        fun length (count, lengths) ->
            let bytes =
                Seq.initInfinite (fun block -> SHA256.HashData (Text.Encoding.ASCII.GetBytes $"%d{count} %d{block}"))
                |> Seq.concat
                |> Seq.truncate length
                |> ImmutableArray.CreateRange

            bytes, (count + 1, length :: lengths)

    let private start : int * int list = 0, []

    [<Test>]
    let ``each attempt gets the state that the last one left`` () : unit =
        for failures in [ 0 ; 1 ; 5 ] do
            let attempt (seen : int list) : string option * int list =
                let result = if seen.Length = failures then Some "done" else None
                result, seen.Length :: seen

            RandomSource.untilSome attempt []
            |> shouldEqual ("done", List.rev [ 0..failures ])

    [<Test>]
    let ``a source that gives another number of bytes is refused`` () : unit =
        for given in [ 0 ; 31 ; 33 ] do
            let source : RandomSource<unit> =
                fun _ () -> ImmutableArray.CreateRange (Array.create given 1uy), ()

            Assert.Throws<ArgumentException> (fun () ->
                EcPrivateKey.generate EcCurve.P256 source () |> ignore<EcPrivateKey * unit>
            )
            |> ignore<ArgumentException>

    /// 0, the order and the number of all ones are not private numbers. The greatest that there is, is.
    [<TestCaseSource(nameof curves)>]
    let ``a private number that will not do is drawn again`` (curve : EcCurve) : unit =
        let bits = EcCurve.bits curve
        let length = (bits + 7) / 8
        let bytes (i : BigInteger) : byte[] = RsaOctets.ofInteger length i
        let order = EcCurve.order curve
        let greatest = order - BigInteger.One
        let after = [| 1uy ; 2uy |]

        let key, rest =
            EcPrivateKey.generate
                curve
                scripted
                [
                    Array.zeroCreate length
                    bytes order
                    Array.create length 0xFFuy
                    bytes greatest
                    after
                ]

        EcPrivateKey.number key |> shouldEqual greatest
        EcPrivateKey.curve key |> shouldEqual curve
        rest |> shouldEqual [ after ]

        // Bits above those that the order has are not looked at.
        let high = BigInteger.One <<< bits

        if high < (BigInteger.One <<< (8 * length)) then
            let key, _ = EcPrivateKey.generate curve scripted [ bytes (high + BigInteger 7) ]

            EcPrivateKey.number key |> shouldEqual (BigInteger 7)

    [<TestCaseSource(nameof curves)>]
    let ``a signature draws once, and verifies`` (curve : EcCurve) : unit =
        let key, state = EcPrivateKey.generate curve counting start
        let hash = ImmutableArray.CreateRange (SHA256.HashData [| 1uy |])
        let first, state = EcdsaSignature.sign key hash counting state
        let second, state = EcdsaSignature.sign key hash counting state
        first |> shouldNotEqual second

        for signature in [ first ; second ] do
            EcdsaSignature.verify (EcPrivateKey.publicKey key) hash signature
            |> shouldEqual true

        let length = (EcCurve.bits curve + 7) / 8
        // Hardly any numbers of as many bits as the order are above it.
        state |> shouldEqual (3, [ 64 ; 64 ; length ])

    /// A key of 1024 bits.
    let private rsa : Lazy<RsaPrivateKey> =
        lazy fst (RsaKeyGeneration.generate RsaKeyGenerationMethod.Traditional 1024 counting start)

    [<Test>]
    let ``PKCS#1 draws again for each zero, and only for those`` () : unit =
        let key = rsa.Force ()
        let message = ImmutableArray.CreateRange (Array.create 113 9uy)
        // 128 bytes, less the message's and three.
        let script (draws : byte[] list) : ImmutableArray<byte> option * byte[] list =
            RsaEncryption.encryptPkcs1 message key.Public scripted draws

        let expected (random : byte[]) : ImmutableArray<byte> option =
            RsaEncryption.encryptWith RsaEncryptionScheme.Pkcs1 (ImmutableArray.CreateRange random) message key.Public

        let whole = Array.init 12 (fun i -> byte<int> (i + 1))
        let encrypted, rest = script [ whole ; [| 77uy |] ]

        encrypted.Value.AsSpan().SequenceEqual ((expected whole).Value.AsSpan ())
        |> shouldEqual true

        rest |> shouldEqual [ [| 77uy |] ]

        let encrypted, rest =
            script
                [
                    [| 0uy ; 1uy ; 2uy ; 0uy ; 3uy ; 4uy ; 5uy ; 6uy ; 7uy ; 8uy ; 9uy ; 0uy |]
                    [| 0uy ; 10uy ; 0uy |]
                    [| 0uy ; 0uy |]
                    [| 11uy ; 12uy |]
                ]

        encrypted.Value.AsSpan().SequenceEqual ((expected whole).Value.AsSpan ())
        |> shouldEqual true

        rest |> shouldEqual []

    /// Far more draws than a stack has room for, if each kept a frame.
    [<Test>]
    let ``PKCS#1 can draw any number of times`` () : unit =
        let key = rsa.Force ()
        let failures = 1_000_000

        let source : RandomSource<int> =
            fun length count ->
                let value = if count < failures then 0uy else 5uy
                ImmutableArray.CreateRange (Array.create length value), count + 1

        let encrypted, count =
            RsaEncryption.encryptPkcs1 (ImmutableArray.Create 1uy) key.Public source 0

        encrypted.IsSome |> shouldEqual true
        count |> shouldEqual (failures + 1)

    [<Test>]
    let ``a message that is too long draws nothing`` () : unit =
        let key = rsa.Force ()

        let tooLong =
            Array.zeroCreate<byte> (RsaEncryption.maxMessageLength RsaEncryptionScheme.Pkcs1 key.Public + 1)
            |> ImmutableArray.CreateRange

        RsaEncryption.encryptPkcs1 tooLong key.Public scripted []
        |> shouldEqual (None, [])

    /// The keys are those of the search that `TestRsaKeyGeneration` tests, over the same draws.
    [<Test>]
    let ``an RSA key is made of the first primes that go together`` () : unit =
        for method, bits in
            [
                RsaKeyGenerationMethod.Traditional, 512
                RsaKeyGenerationMethod.Traditional, 514
                RsaKeyGenerationMethod.Sp80056B true, 2048
            ] do
            let key, (count, lengths) = RsaKeyGeneration.generate method bits counting start
            RsaPrivateKey.check key |> shouldEqual (Ok ())
            RsaPublicKey.bits key.Public |> shouldEqual bits

            let length = RsaKeyGeneration.seedLength method bits
            lengths |> shouldEqual (List.replicate count length)

            let primes =
                [
                    for i in 0 .. count - 1 do
                        let seed, _ = counting length (i, [])
                        yield! Option.toList (RsaKeyGeneration.tryPrime method bits seed)
                ]

            // The last draw is what completed the key.
            RsaKeyGeneration.tryKey method bits (List.head primes) (List.last primes)
            |> shouldEqual (Some key)

            for prime in primes |> List.tail |> List.rev |> List.tail do
                RsaKeyGeneration.tryKey method bits (List.head primes) prime |> shouldEqual None

    [<Test>]
    let ``a size that there is no key of is refused before anything is drawn`` () : unit =
        for method, sizes in
            [
                RsaKeyGenerationMethod.Traditional, [ Int32.MinValue ; -2 ; 0 ; 510 ; 513 ; 1025 ]
                RsaKeyGenerationMethod.Sp80056B true, [ 0 ; 1024 ; 2046 ; 2049 ]
            ] do
            for bits in sizes do
                Assert.Throws<ArgumentException> (fun () ->
                    RsaKeyGeneration.generate method bits scripted []
                    |> ignore<RsaPrivateKey * byte[] list>
                )
                |> ignore<ArgumentException>
