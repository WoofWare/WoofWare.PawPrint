namespace WoofWare.PawPrint.Test

open System.Globalization
open System.Numerics
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestPrimality =

    /// Among these are numbers that each half of the test alone gets wrong, and that have no factor small enough to
    /// be tried first: 8321 passes the strong test to the base 2, and 5459 the strong Lucas test.
    [<Test>]
    let ``small numbers are prime when a sieve says so`` () : unit =
        let limit = 200_000
        let isComposite = Array.zeroCreate<bool> (limit + 1)

        for i in 2..limit do
            if not isComposite.[i] then
                for multiple in 2 * i .. i .. limit do
                    isComposite.[multiple] <- true

        for i in 0..limit do
            let expected = i >= 2 && not isComposite.[i]

            if Primality.isPrime (BigInteger i) <> expected then
                failwith $"%d{i}: expected %b{expected}"

    /// One less than 2 to these powers, by the exponents that make it prime and some prime ones that do not.
    [<Test>]
    let ``Mersenne numbers are prime for the exponents that are known`` () : unit =
        for exponent, expected in
            [
                61, true
                67, false
                127, true
                257, false
                509, false
                521, true
                607, true
                1019, false
                1279, true
            ] do
            Primality.isPrime (BigInteger.Pow (BigInteger 2, exponent) - BigInteger.One)
            |> shouldEqual expected

    /// The base point orders of P-256 and P-384 are prime, and the first times itself is a square.
    [<Test>]
    let ``large primes are prime, and their products are not`` () : unit =
        let parse (hex : string) : BigInteger =
            BigInteger.Parse ("0" + hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture)

        let p256 = parse "FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551"

        let p384 =
            parse "FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFC7634D81F4372DDF581A0DB248B0A77AECEC196ACCC52973"

        Primality.isPrime p256 |> shouldEqual true
        Primality.isPrime p384 |> shouldEqual true
        Primality.isPrime (p256 * p256) |> shouldEqual false
        Primality.isPrime (p256 * p384) |> shouldEqual false
        Primality.isPrime -p256 |> shouldEqual false
