namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.Numerics
open System.Security.Cryptography
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// RSA keys made without a guest. What they must be like was measured on real .NET 10 and 11 over every OpenSSL
/// that `OpenSslVersion` names, from the keys each made.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestRsaKeyGeneration =

    let private methods : RsaKeyGenerationMethod list =
        [
            RsaKeyGenerationMethod.Traditional
            RsaKeyGenerationMethod.Sp80056B true
            RsaKeyGenerationMethod.Sp80056B false
        ]

    [<Test>]
    let ``each version makes keys as it was measured to`` () : unit =
        let traditional = RsaKeyGenerationMethod.Traditional

        for version, from2048 in
            [
                OpenSslVersion.V1_1_1w, traditional
                OpenSslVersion.V3_0_2, RsaKeyGenerationMethod.Sp80056B false
                OpenSslVersion.V3_0_22, RsaKeyGenerationMethod.Sp80056B true
                OpenSslVersion.V3_5_10, RsaKeyGenerationMethod.Sp80056B true
                OpenSslVersion.V3_6_5, RsaKeyGenerationMethod.Sp80056B true
            ] do
            for bits, expected in
                [
                    512, traditional
                    1024, traditional
                    2040, traditional
                    2048, from2048
                    2056, from2048
                ] do
                OpenSslVersion.rsaKeyGeneration bits version |> shouldEqual expected

    /// Unlimited bytes that are the same on every run: SHA-256 of a counter.
    let private seeds (name : string) (length : int) : ImmutableArray<byte> seq =
        Seq.initInfinite (fun i ->
            Seq.initInfinite (fun block -> SHA256.HashData (Text.Encoding.ASCII.GetBytes $"%s{name} %d{i} %d{block}"))
            |> Seq.concat
            |> Seq.truncate length
            |> ImmutableArray.CreateRange
        )

    let private generate (method : RsaKeyGenerationMethod) (bits : int) (name : string) : RsaKey =
        let primes =
            seeds name (RsaKeyGeneration.seedLength bits)
            |> Seq.choose (RsaKeyGeneration.tryPrime method bits)

        let first = Seq.head primes
        primes |> Seq.skip 1 |> Seq.pick (RsaKeyGeneration.tryKey method bits first)

    let private cases : TestCaseData list =
        [
            for method in methods do
                // 520 and 1032 have primes that are not a whole number of bytes.
                for bits, count in [ 512, 40 ; 520, 10 ; 1024, 5 ; 1032, 2 ] do
                    TestCaseData (method, bits, count)
        ]

    [<TestCaseSource(nameof cases)>]
    let ``keys are as OpenSSL makes them`` (method : RsaKeyGenerationMethod, bits : int, count : int) : unit =
        let two = BigInteger 2
        let half = bits / 2

        let keys =
            [
                for i in 1..count do
                    generate method bits $"key %d{i}"
            ]

        for key in keys do
            RsaKey.check key |> shouldEqual (Ok ())
            RsaKey.bits key |> shouldEqual bits
            key.PublicExponent |> shouldEqual (BigInteger 65537)
            let priv = key.Private.Value
            let pLess1 = priv.P - BigInteger.One
            let qLess1 = priv.Q - BigInteger.One
            let phi = pLess1 * qLess1
            let lambda = phi / BigInteger.GreatestCommonDivisor (pLess1, qLess1)

            for prime in [ priv.P ; priv.Q ] do
                Primality.isPrime prime |> shouldEqual true
                prime.GetBitLength () |> shouldEqual (int64<int> half)

                match method with
                | RsaKeyGenerationMethod.Traditional -> prime >>> (half - 2) |> shouldEqual (BigInteger 3)
                | RsaKeyGenerationMethod.Sp80056B _ ->
                    prime * prime |> shouldBeGreaterThan (BigInteger.Pow (two, 2 * half - 1))

            // `RsaKey.check` has seen that it is an inverse modulo the smaller of these.
            match method with
            | RsaKeyGenerationMethod.Traditional ->
                priv.Exponent * key.PublicExponent % phi |> shouldEqual BigInteger.One
                priv.Exponent |> shouldBeSmallerThan phi
            | RsaKeyGenerationMethod.Sp80056B _ -> priv.Exponent |> shouldBeSmallerThan lambda

        let ordered =
            keys
            |> List.filter (fun key -> key.Private.Value.P > key.Private.Value.Q)
            |> List.length

        match method with
        | RsaKeyGenerationMethod.Traditional
        | RsaKeyGenerationMethod.Sp80056B true -> ordered |> shouldEqual count
        | RsaKeyGenerationMethod.Sp80056B false ->
            if count >= 40 then
                ordered |> shouldBeGreaterThan 0
                ordered |> shouldBeSmallerThan count

    /// The primes of a key of 32 bits have 16, few enough to know them all.
    [<Test>]
    let ``the search finds the first prime there is`` () : unit =
        let isPrime =
            let isComposite = Array.zeroCreate<bool> 65536

            for i in 2..65535 do
                if not isComposite.[i] then
                    for multiple in 2 * i .. i .. 65535 do
                        isComposite.[multiple] <- true

            fun (n : int) -> not isComposite.[n]

        let expected (start : int) : BigInteger option =
            seq { start..65535 }
            |> Seq.tryFind isPrime
            |> Option.map (fun n -> BigInteger n)

        for start in 32769..2..65535 do
            let seed = ImmutableArray.Create (byte<int> (start >>> 8), byte<int> start)

            let find (method : RsaKeyGenerationMethod) =
                RsaKeyGeneration.tryPrime method 32 seed

            find RsaKeyGenerationMethod.Traditional
            |> shouldEqual (expected (start ||| 0x4000))

            find (RsaKeyGenerationMethod.Sp80056B true)
            // The square root of 2 times 32768 is 46340.95.
            |> shouldEqual (if start < 46341 then None else expected start)

        // Its top bit and its last are not taken from the seed.
        RsaKeyGeneration.tryPrime RsaKeyGenerationMethod.Traditional 32 (ImmutableArray.Create (0uy, 0uy))
        |> shouldEqual (expected 0xC001)

    [<Test>]
    let ``primes that are too close are refused`` () : unit =
        let method = RsaKeyGenerationMethod.Traditional

        let p =
            RsaKeyGeneration.tryPrime method 512 (Seq.head (seeds "close" 32)) |> Option.get

        RsaKeyGeneration.tryKey method 512 p p |> shouldEqual None
        let limit = BigInteger.Pow (BigInteger 2, 156)
        RsaKeyGeneration.tryKey method 512 p (p + limit) |> shouldEqual None

    /// The host checks a key it is given more thoroughly than the shim does.
    [<Test>]
    let ``the host uses a key that was made here`` () : unit =
        for method in methods do
            let key = generate method 1024 "for the host"
            use rsa = RSA.Create ()
            let mutable read = 0
            rsa.ImportPkcs8PrivateKey (ReadOnlySpan<byte> (RsaKey.toPkcs8 key), &read)
            let message = [| 1uy ; 2uy ; 3uy |]

            rsa.VerifyData (
                message,
                rsa.SignData (message, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1),
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1
            )
            |> shouldEqual true
