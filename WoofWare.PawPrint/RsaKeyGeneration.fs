namespace WoofWare.PawPrint

open System.Collections.Immutable
open System.Numerics

/// How OpenSSL makes an RSA key, in what a caller can tell from the key. The public exponent is always 65537.
[<RequireQualifiedAccess>]
type RsaKeyGenerationMethod =
    /// Both primes have their top two bits set, P is the greater, and the private exponent is the public one's
    /// inverse modulo `(p - 1)(q - 1)`.
    | Traditional
    /// NIST SP 800-56B: neither prime is below the least number of its length times the square root of 2, and
    /// the private exponent is the public one's inverse modulo the least common multiple of `p - 1` and
    /// `q - 1`. P is the greater if `ordersPrimes`, and otherwise the one that was found first.
    | Sp80056B of ordersPrimes : bool

[<RequireQualifiedAccess>]
module RsaKeyGeneration =
    let private publicExponent : BigInteger = BigInteger 65537

    /// The odd primes below 2000.
    let private smallPrimes : int[] =
        [| 3..2..1999 |]
        |> Array.filter (fun n -> Seq.forall (fun d -> d * d > n || n % d <> 0) (seq { 3..2..45 }))

    /// The first number from `start` on that can be a prime of a key, if there is one with no more bits than
    /// `start` has. `start` must be odd and above 2000.
    let private primeFrom (start : BigInteger) : BigInteger option =
        let limit = BigInteger.One <<< int<int64> (start.GetBitLength ())

        // Dividing by the small primes once, and not again for each number, is what makes the search fast.
        let remainders =
            smallPrimes |> Array.map (fun p -> int<BigInteger> (start % BigInteger p))

        let rec go (offset : int) : BigInteger option =
            let candidate = start + BigInteger offset

            if candidate >= limit then
                None
            elif
                Array.forall2 (fun p remainder -> (remainder + offset) % p <> 0) smallPrimes remainders
                // Otherwise the public exponent, which is prime, has no inverse.
                && not (candidate % publicExponent).IsOne
                && Primality.isPrime candidate
            then
                Some candidate
            else
                go (offset + 2)

        go 0

    /// How many bits each prime of a key of `bits` bits has. `bits` must be even.
    let private primeBits (bits : int) : int = bits / 2

    /// How many random bytes `tryPrime` takes.
    let seedLength (bits : int) : int = (primeBits bits + 7) / 8

    /// A prime for a key of `bits` bits, which must be even and at least 32, found by a search from the random
    /// bytes in `seed`. `None` if there is none to be had from them, and it takes another seed.
    let tryPrime (method : RsaKeyGenerationMethod) (bits : int) (seed : ImmutableArray<byte>) : BigInteger option =
        let bits = primeBits bits
        let top = BigInteger.One <<< (bits - 1)

        let start =
            // The seed's lowest bits, made odd and as long as the prime.
            (RsaOctets.toInteger (Seq.toArray seed) &&& (top - BigInteger.One))
            ||| top
            ||| BigInteger.One

        match method with
        | RsaKeyGenerationMethod.Traditional -> primeFrom (start ||| (top >>> 1))
        | RsaKeyGenerationMethod.Sp80056B _ ->
            // Below the least number of that length times the square root of 2.
            if start * start < (BigInteger.One <<< (2 * bits - 1)) then
                None
            else
                primeFrom start

    /// The inverse of `a` modulo `n`, to which it must be coprime.
    let private inverse (n : BigInteger) (a : BigInteger) : BigInteger =
        // `x * a = r` and `y * a = s` modulo `n` throughout.
        let rec go (r : BigInteger, x : BigInteger) (s : BigInteger, y : BigInteger) : BigInteger =
            if s.IsZero then x else go (s, y) (r % s, x - r / s * y)

        let x = go (a % n, BigInteger.One) (n, BigInteger.Zero)
        if x.Sign < 0 then x + n else x

    /// The key of `bits` bits with the primes `first` and `second`, each from `tryPrime` with the same `method`
    /// and `bits`. `None` if they are so close that the key would be weak, and `second` has to be found again.
    let tryKey
        (method : RsaKeyGenerationMethod)
        (bits : int)
        (first : BigInteger)
        (second : BigInteger)
        : RsaKey option
        =
        let difference = BigInteger.Abs (first - second)

        // SP 800-56B has them differ in the top 100 bits. A key too short for that has them differ at all.
        if difference <= (BigInteger.One <<< max 0 (primeBits bits - 100)) then
            None
        else

        let ordersPrimes =
            match method with
            | RsaKeyGenerationMethod.Traditional -> true
            | RsaKeyGenerationMethod.Sp80056B ordersPrimes -> ordersPrimes

        let p, q =
            if ordersPrimes && first < second then
                second, first
            else
                first, second

        let pLess1 = p - BigInteger.One
        let qLess1 = q - BigInteger.One

        let modulus =
            match method with
            | RsaKeyGenerationMethod.Traditional -> pLess1 * qLess1
            | RsaKeyGenerationMethod.Sp80056B _ -> pLess1 / BigInteger.GreatestCommonDivisor (pLess1, qLess1) * qLess1

        let exponent = inverse modulus publicExponent

        {
            Modulus = p * q
            PublicExponent = publicExponent
            Private =
                Some
                    {
                        Exponent = exponent
                        P = p
                        Q = q
                        DP = exponent % pLess1
                        DQ = exponent % qLess1
                        InverseQ = inverse p q
                    }
        }
        |> Some
