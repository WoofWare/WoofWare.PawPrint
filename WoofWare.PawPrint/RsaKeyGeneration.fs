namespace WoofWare.PawPrint

open System.Collections.Immutable
open System.Numerics

/// How an RSA key is made. The public exponent is always 65537.
[<RequireQualifiedAccess>]
type RsaKeyGenerationMethod =
    /// Both primes have their top two bits set, P is the greater, and the private exponent is the public one's
    /// inverse modulo `(p - 1)(q - 1)`.
    | Traditional
    /// NIST SP 800-56B, for keys of 2048 bits or more. Neither prime is below the least number of its length
    /// times the square root of 2. Each `p` has a prime factor of a certain length in `p - 1`, and another in
    /// `p + 1`. The private exponent is the public one's inverse modulo the least common multiple of `p - 1`
    /// and `q - 1`, and has more bits than the primes. P is the greater if `ordersPrimes`, and otherwise the
    /// one that was found first.
    | Sp80056B of ordersPrimes : bool

[<RequireQualifiedAccess>]
module RsaKeyGeneration =
    let private publicExponent : BigInteger = BigInteger 65537

    /// The odd primes below 2000.
    let private smallPrimes : int[] =
        [| 3..2..1999 |]
        |> Array.filter (fun n -> Seq.forall (fun d -> d * d > n || n % d <> 0) (seq { 3..2..45 }))

    /// The inverse of `a` modulo `n`, to which it must be coprime.
    let private inverse (n : BigInteger) (a : BigInteger) : BigInteger =
        // `x * a = r` and `y * a = s` modulo `n` throughout.
        let rec go (r : BigInteger, x : BigInteger) (s : BigInteger, y : BigInteger) : BigInteger =
            if s.IsZero then x else go (s, y) (r % s, x - r / s * y)

        let x = go (a % n, BigInteger.One) (n, BigInteger.Zero)
        if x.Sign < 0 then x + n else x

    /// The first prime among `start`, `start + step`, `start + 2 * step` and so on, if there is one with no more
    /// bits than `start` has, that satisfies `isWanted`. `start` must be above 2000, and `step` be even.
    let private primeFrom (step : BigInteger) (isWanted : BigInteger -> bool) (start : BigInteger) : BigInteger option =
        let limit = BigInteger.One <<< int<int64> (start.GetBitLength ())

        // Dividing by the small primes once, and not again for each number, is what makes the search fast.
        let remainders (n : BigInteger) : int[] =
            smallPrimes |> Array.map (fun p -> int<BigInteger> (n % BigInteger p))

        let steps = remainders step

        let rec go (candidate : BigInteger) (remainders : int[]) : BigInteger option =
            if candidate >= limit then
                None
            elif
                Array.forall (fun remainder -> remainder <> 0) remainders
                && isWanted candidate
                && Primality.isPrime candidate
            then
                Some candidate
            else
                Array.map3 (fun p remainder step -> (remainder + step) % p) smallPrimes remainders steps
                |> go (candidate + step)

        go start (remainders start)

    /// Whether the public exponent, which is prime, has an inverse modulo `p - 1`.
    let private canHaveExponent (p : BigInteger) : bool = not (p % publicExponent).IsOne

    /// How many bits each prime of a key of `bits` bits has. `bits` must be even.
    let private primeBits (bits : int) : int = bits / 2

    /// How many bits the prime factors have that SP 800-56B wants in `p - 1` and `p + 1`: the fewest that FIPS 186-5
    /// allows.
    let private auxiliaryBits (bits : int) : int =
        if bits >= 4096 then
            201
        elif bits >= 3072 then
            171
        elif bits >= 2048 then
            141
        else
            invalidArg (nameof bits) $"SP 800-56B makes no key of %d{bits} bits, but only of 2048 or more"

    let private bytesFor (bits : int) : int = (bits + 7) / 8

    /// How many random bytes `tryPrime` takes.
    let internal seedLength (method : RsaKeyGenerationMethod) (bits : int) : int =
        match method with
        | RsaKeyGenerationMethod.Traditional -> bytesFor (primeBits bits)
        | RsaKeyGenerationMethod.Sp80056B _ -> bytesFor (primeBits bits) + 2 * bytesFor (auxiliaryBits bits)

    /// A number of exactly `bits` bits whose others are the lowest of those in `seed`.
    let private ofSeed (bits : int) (seed : ImmutableArray<byte>) : BigInteger =
        let top = BigInteger.One <<< (bits - 1)
        (RsaOctets.toInteger (Seq.toArray seed) &&& (top - BigInteger.One)) ||| top

    /// A prime `p`, no less than `x` and with no more bits, for which `r1` divides `p - 1` and `r2` divides
    /// `p + 1`. This is FIPS 186-4's C.9, and those two must be different odd primes.
    let private constructPrime (x : BigInteger) (r1 : BigInteger) (r2 : BigInteger) : BigInteger option =
        let twiceR1 = BigInteger 2 * r1
        let step = twiceR1 * r2
        // 1 modulo `twiceR1`, and -1 modulo `r2`.
        let residue = inverse twiceR1 r2 * r2 - inverse r2 twiceR1 * twiceR1
        let offset = (residue - x) % step
        let start = x + (if offset.Sign < 0 then offset + step else offset)

        if start.GetBitLength () > x.GetBitLength () then
            None
        else
            primeFrom step canHaveExponent start

    /// A prime for a key of `bits` bits, which must be even and at least 32, found by a search from the random
    /// bytes in `seed`, of which there must be `seedLength`. `None` if there is none to be had from them, and
    /// it takes another seed.
    let internal tryPrime
        (method : RsaKeyGenerationMethod)
        (bits : int)
        (seed : ImmutableArray<byte>)
        : BigInteger option
        =
        let half = primeBits bits
        let x = ofSeed half (seed.Slice (0, bytesFor half))
        let two = BigInteger 2

        match method with
        | RsaKeyGenerationMethod.Traditional ->
            x ||| (BigInteger.One <<< (half - 2)) ||| BigInteger.One
            |> primeFrom two canHaveExponent
        | RsaKeyGenerationMethod.Sp80056B _ ->

        // Below the least number of that length times the square root of 2.
        if x * x < (BigInteger.One <<< (2 * half - 1)) then
            None
        else

        let auxiliary (index : int) : BigInteger option =
            let bits = auxiliaryBits bits
            let length = bytesFor bits

            ofSeed bits (seed.Slice (bytesFor half + index * length, length))
            ||| BigInteger.One
            |> primeFrom two (fun _ -> true)

        match auxiliary 0, auxiliary 1 with
        | Some r1, Some r2 when r1 <> r2 -> constructPrime x r1 r2
        | _ -> None

    /// The key of `bits` bits with the primes `first` and `second`, each from `tryPrime` with the same `method`
    /// and `bits`. `None` if they do not go together, and `second` has to be found again.
    let internal tryKey
        (method : RsaKeyGenerationMethod)
        (bits : int)
        (first : BigInteger)
        (second : BigInteger)
        : RsaPrivateKey option
        =
        let areFarApart =
            match method with
            | RsaKeyGenerationMethod.Traditional -> first <> second
            | RsaKeyGenerationMethod.Sp80056B _ ->
                BigInteger.Abs (first - second) > (BigInteger.One <<< max 0 (primeBits bits - 100))

        if not areFarApart then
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

        let isLongEnough =
            match method with
            | RsaKeyGenerationMethod.Traditional -> true
            | RsaKeyGenerationMethod.Sp80056B _ -> exponent.GetBitLength () > int64<int> (primeBits bits)

        if not isLongEnough then
            None
        else

        {
            Public =
                {
                    Modulus = p * q
                    PublicExponent = publicExponent
                }
            Exponent = exponent
            P = p
            Q = q
            DP = exponent % pLess1
            DQ = exponent % qLess1
            InverseQ = inverse p q
        }
        |> Some

    /// A new key of `bits` bits, which must be even, and at least 512, or 2048 for `Sp80056B`. The seconds that this takes
    /// grow quickly with `bits`.
    let generate
        (method : RsaKeyGenerationMethod)
        (bits : int)
        (source : RandomSource<'state>)
        (state : 'state)
        : RsaPrivateKey * 'state
        =
        let least =
            match method with
            | RsaKeyGenerationMethod.Traditional -> 512
            | RsaKeyGenerationMethod.Sp80056B _ -> 2048

        if bits < least || bits % 2 <> 0 then
            invalidArg (nameof bits) $"%O{method} makes keys of an even number of bits from %d{least} up, not %d{bits}"

        let prime (state : 'state) : BigInteger * 'state =
            state
            |> RandomSource.untilSome (fun state ->
                let seed, state = RandomSource.draw source (seedLength method bits) state
                tryPrime method bits seed, state
            )

        let first, state = prime state

        state
        |> RandomSource.untilSome (fun state ->
            let second, state = prime state
            tryKey method bits first second, state
        )
