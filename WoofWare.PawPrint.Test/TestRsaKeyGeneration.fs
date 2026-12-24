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
            seeds name (RsaKeyGeneration.seedLength method bits)
            |> Seq.choose (RsaKeyGeneration.tryPrime method bits)

        let first = Seq.head primes
        primes |> Seq.skip 1 |> Seq.pick (RsaKeyGeneration.tryKey method bits first)

    let private cases : TestCaseData list =
        [
            // 520 and 1032 have primes that are not a whole number of bytes.
            for bits, count in [ 512, 40 ; 520, 10 ; 1024, 5 ; 1032, 2 ] do
                TestCaseData (RsaKeyGenerationMethod.Traditional, bits, count)
            for ordersPrimes in [ true ; false ] do
                // Nor does 2056.
                for bits, count in [ 2048, 6 ; 2056, 1 ] do
                    TestCaseData (RsaKeyGenerationMethod.Sp80056B ordersPrimes, bits, count)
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
            | RsaKeyGenerationMethod.Sp80056B _ ->
                priv.Exponent |> shouldBeSmallerThan lambda
                priv.Exponent.GetBitLength () |> shouldBeGreaterThan (int64<int> half)

        let ordered =
            keys
            |> List.filter (fun key -> key.Private.Value.P > key.Private.Value.Q)
            |> List.length

        match method with
        | RsaKeyGenerationMethod.Traditional
        | RsaKeyGenerationMethod.Sp80056B true -> ordered |> shouldEqual count
        | RsaKeyGenerationMethod.Sp80056B false ->
            if count > 1 then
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

            RsaKeyGeneration.tryPrime RsaKeyGenerationMethod.Traditional 32 seed
            |> shouldEqual (expected (start ||| 0x4000))

        // Its top bit and its last are not taken from the seed.
        RsaKeyGeneration.tryPrime RsaKeyGenerationMethod.Traditional 32 (ImmutableArray.Create (0uy, 0uy))
        |> shouldEqual (expected 0xC001)

    [<Test>]
    let ``primes that are too close are refused`` () : unit =
        let traditional = RsaKeyGenerationMethod.Traditional
        let sp80056B = RsaKeyGenerationMethod.Sp80056B true

        let p =
            RsaKeyGeneration.tryPrime traditional 512 (seeds "close" 32 |> Seq.head)
            |> Option.get

        let isKey (method : RsaKeyGenerationMethod) (q : BigInteger) : bool =
            (RsaKeyGeneration.tryKey method 512 p q).IsSome

        isKey traditional p |> shouldEqual false
        isKey sp80056B p |> shouldEqual false
        // SP 800-56B has them differ in the top 100 bits. That these may not be prime makes no difference.
        let limit = BigInteger.Pow (BigInteger 2, 156)
        isKey sp80056B (p + limit) |> shouldEqual false
        isKey sp80056B (p + limit + BigInteger 2) |> shouldEqual true
        isKey traditional (p + BigInteger 2) |> shouldEqual true

    let private toInteger (bytes : ImmutableArray<byte>) : BigInteger =
        BigInteger (ReadOnlySpan<byte> (Seq.toArray bytes), isUnsigned = true, isBigEndian = true)

    /// The seed holds the least number the prime can be, and then those that the two factors are searched from.
    [<TestCase(2048, 141)>]
    [<TestCase(3072, 171)>]
    [<TestCase(4096, 201)>]
    let ``SP 800-56B's primes have the factors around them that it asks for`` (bits : int, factorBits : int) : unit =
        let method = RsaKeyGenerationMethod.Sp80056B true
        let primeLength = bits / 16
        let factorLength = (factorBits + 7) / 8
        let seedLength = primeLength + 2 * factorLength
        RsaKeyGeneration.seedLength method bits |> shouldEqual seedLength

        let seed, prime =
            seeds "factors" seedLength
            |> Seq.pick (fun seed ->
                RsaKeyGeneration.tryPrime method bits seed
                |> Option.map (fun prime -> seed, prime)
            )

        let factor (offset : int) : BigInteger =
            let top = BigInteger.Pow (BigInteger 2, factorBits - 1)
            let start = top + toInteger (seed.Slice (offset, factorLength)) % top

            Seq.initInfinite (fun i -> start + BigInteger i) |> Seq.find Primality.isPrime

        let first = factor primeLength
        let second = factor (primeLength + factorLength)
        first.GetBitLength () |> shouldEqual (int64<int> factorBits)
        (prime - BigInteger.One) % first |> shouldEqual BigInteger.Zero
        (prime + BigInteger.One) % second |> shouldEqual BigInteger.Zero

    /// `p - 1` and `q - 1` have a large factor in common here, so that their least common multiple is small, and
    /// some private exponents are too.
    [<Test>]
    let ``SP 800-56B refuses a short private exponent`` () : unit =
        let one = BigInteger.One
        let isPrime (n : int) : bool = Primality.isPrime (BigInteger n)

        let pairs =
            [
                for p in 40961..2..65535 do
                    if isPrime p then
                        for multiple in 2..6 do
                            for other in 1 .. multiple - 1 do
                                let q = (p - 1) / multiple * other + 1

                                if (p - 1) % multiple = 0 && q > 32768 && isPrime q then
                                    p, q
            ]

        let outcomes =
            [
                for p, q in pairs do
                    let p, q = BigInteger p, BigInteger q

                    let lambda =
                        (p - one) * (q - one) / BigInteger.GreatestCommonDivisor (p - one, q - one)

                    let exponent =
                        Seq.initInfinite (fun k -> BigInteger k * lambda + one)
                        |> Seq.find (fun n -> (n % BigInteger 65537).IsZero)
                        |> fun n -> n / BigInteger 65537

                    let isShort = exponent.GetBitLength () <= 16L

                    (RsaKeyGeneration.tryKey (RsaKeyGenerationMethod.Sp80056B true) 32 p q).IsNone
                    |> shouldEqual isShort

                    (RsaKeyGeneration.tryKey RsaKeyGenerationMethod.Traditional 32 p q).IsSome
                    |> shouldEqual true

                    isShort
            ]

        outcomes |> List.distinct |> List.length |> shouldEqual 2

    /// The host checks a key it is given more thoroughly than the shim does.
    [<Test>]
    let ``the host uses a key that was made here`` () : unit =
        for method, bits in
            [
                RsaKeyGenerationMethod.Traditional, 1024
                RsaKeyGenerationMethod.Sp80056B true, 2048
                RsaKeyGenerationMethod.Sp80056B false, 2048
            ] do
            let key = generate method bits "for the host"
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
