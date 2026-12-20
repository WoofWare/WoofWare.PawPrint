namespace WoofWare.PawPrint.Test

open System
open System.Numerics
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestDeterministicMath =

    let private propertyConfig : Config = Config.QuickThrowOnFailure.WithMaxTest 500

    /// A finite double drawn uniformly over the whole biased-exponent range, so that
    /// subnormals, tiny normals and near-overflow values all appear. FsCheck's own float
    /// generator concentrates on small "nice" values, which would leave the extreme ends
    /// of `roundToDouble`'s range — exactly where its subnormal and overflow branches live
    /// — untested.
    let private genFiniteDouble : Gen<float> =
        gen {
            let! sign = Gen.elements [ 0UL ; 1UL ]
            // 0 is the subnormal/zero exponent; 2047 is infinity/NaN. Include 0, exclude 2047.
            let! biasedExponent = Gen.choose (0, 2046)
            let! fraction = Gen.choose64 (0L, 0xF_FFFF_FFFF_FFFFL)

            return
                BitConverter.UInt64BitsToDouble ((sign <<< 63) ||| (uint64 biasedExponent <<< 52) ||| uint64 fraction)
        }

    let private genPositiveFiniteDouble : Gen<float> =
        genFiniteDouble
        |> Gen.map (fun d ->
            let magnitude = abs d
            if magnitude = 0.0 then Double.Epsilon else magnitude
        )

    /// Bases whose magnitude is close enough to 1 that raising them to an exponent in
    /// [0, 64] does not always overflow or underflow — otherwise the integer-power
    /// properties below would spend most of their draws comparing infinity to infinity.
    let private genModerateDouble : Gen<float> =
        gen {
            let! sign = Gen.elements [ 0UL ; 1UL ]
            let! biasedExponent = Gen.choose (1023 - 16, 1023 + 16)
            let! fraction = Gen.choose64 (0L, 0xF_FFFF_FFFF_FFFFL)

            return
                BitConverter.UInt64BitsToDouble ((sign <<< 63) ||| (uint64 biasedExponent <<< 52) ||| uint64 fraction)
        }

    /// The number of representable doubles strictly between `a` and `b`, plus one; 0 when
    /// they are the same double. Infinity when either is NaN or infinite and they differ.
    let private ulpDistance (a : float) (b : float) : float =
        if a = b then
            0.0
        elif Double.IsNaN a || Double.IsNaN b || Double.IsInfinity a || Double.IsInfinity b then
            infinity
        else

        // Map the IEEE bit patterns onto a monotone integer line, so that adjacent doubles
        // are adjacent integers even across the sign boundary.
        let toOrdered (v : float) : BigInteger =
            let bits = BitConverter.DoubleToInt64Bits v
            BigInteger (if bits < 0L then Int64.MinValue - bits else bits)

        // Subtract before converting: bit patterns above 2^53 do not survive a round trip
        // through `float`, so differencing them as doubles would quantise a one-ulp gap to
        // zero or four and make this metric useless exactly where doubles are largest.
        float (BigInteger.Abs (toOrdered a - toOrdered b))

    /// The exact value of `x` raised to a non-negative integer power, correctly rounded.
    /// `x` is a dyadic rational, so `x^n` is one too and `BigInteger` can hold it exactly;
    /// this is the reference implementation the logarithm-based path is checked against.
    let private exactIntegerPower (x : float) (n : int) : float =
        let mantissa, exponent = DeterministicMath.decompose x
        DeterministicMath.roundToDouble (BigInteger.Pow (mantissa, n)) (exponent * n)

    [<Test>]
    let ``decompose reconstructs the input exactly`` () : unit =
        let property (x : float) : bool =
            let mantissa, exponent = DeterministicMath.decompose x
            // Reconstructing through roundToDouble is exact by construction here: the
            // value being rounded is the input double itself, so no rounding happens.
            DeterministicMath.roundToDouble mantissa exponent = x

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    [<Test>]
    let ``roundToDouble is the identity on exactly representable values`` () : unit =
        // Scaling the mantissa up by k bits and dropping k from the exponent names the same
        // real number, so the answer must not depend on which of those names it is given.
        let property (x : float, shift : int) : bool =
            let mantissa, exponent = DeterministicMath.decompose x
            let shift = abs shift % 64
            DeterministicMath.roundToDouble (mantissa <<< shift) (exponent - shift) = x

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (Gen.zip genFiniteDouble (Gen.choose (0, 63)))) property)

    [<Test>]
    let ``roundToDouble breaks ties to even`` () : unit =
        // In [2^53, 2^54) the representable doubles are the even integers, so an odd
        // integer there is exactly halfway between two of them.
        let twoToThe53 = BigInteger.Pow (BigInteger 2, 53)

        // 2^53 + 1 sits between 2^53 (even mantissa) and 2^53 + 2 (odd mantissa).
        DeterministicMath.roundToDouble (twoToThe53 + BigInteger.One) 0
        |> shouldEqual 9007199254740992.0

        // 2^53 + 3 sits between 2^53 + 2 (odd) and 2^53 + 4 (even).
        DeterministicMath.roundToDouble (twoToThe53 + BigInteger 3) 0
        |> shouldEqual 9007199254740996.0

        // The same rule at the bottom of the subnormal range: 2^-1075 is exactly half of
        // the smallest subnormal, so it rounds down to (even) zero rather than up.
        DeterministicMath.roundToDouble BigInteger.One -1075 |> shouldEqual 0.0

        // Three halves of the smallest subnormal is nearer to two of them than to one.
        DeterministicMath.roundToDouble (BigInteger 3) -1075
        |> shouldEqual (2.0 * Double.Epsilon)

        // Negative values must break ties the same way (to even, not away from zero).
        DeterministicMath.roundToDouble (-(twoToThe53 + BigInteger.One)) 0
        |> shouldEqual -9007199254740992.0

    [<Test>]
    let ``roundToDouble saturates at the ends of the range`` () : unit =
        DeterministicMath.roundToDouble BigInteger.One 1024 |> shouldEqual infinity

        DeterministicMath.roundToDouble BigInteger.MinusOne 1024
        |> shouldEqual -infinity

        DeterministicMath.roundToDouble BigInteger.One 1023
        |> shouldEqual 8.98846567431158E+307

        // Just above the largest double: the true value rounds up past Double.MaxValue.
        let allOnes = BigInteger.Pow (BigInteger 2, 54) - BigInteger.One

        DeterministicMath.roundToDouble allOnes (1023 - 53) |> shouldEqual infinity

        DeterministicMath.roundToDouble BigInteger.One -1074
        |> shouldEqual Double.Epsilon

        DeterministicMath.roundToDouble BigInteger.One -1076 |> shouldEqual 0.0
        DeterministicMath.roundToDouble BigInteger.Zero 0 |> shouldEqual 0.0

    /// An IEEE 754 binary interchange format, described only by its field widths, so that the
    /// rounding oracle below derives every boundary of the format from the encoding rather than
    /// sharing a constant with the implementation.
    type private BinaryLayout =
        {
            FractionBits : int
            ExponentBits : int
        }

    let private binary32Layout : BinaryLayout =
        {
            FractionBits = 23
            ExponentBits = 8
        }

    let private binary64Layout : BinaryLayout =
        {
            FractionBits = 52
            ExponentBits = 11
        }

    /// The bit pattern of positive infinity.
    let private infinityBits (layout : BinaryLayout) : BigInteger =
        ((BigInteger.One <<< layout.ExponentBits) - BigInteger.One)
        <<< layout.FractionBits

    /// The exact value of a non-negative bit pattern of `layout`, as `(n, e)` with value `n * 2^e`, where
    /// `2^e` is one ulp at that pattern. `infinityBits` reads as 2^(emax + 1), where the finite values
    /// would go on if the exponent range did: IEEE 754 §4.3.1 rounds to infinity exactly the values
    /// that would round to that point, which, like infinity's bit pattern, is even.
    let private gridValue (layout : BinaryLayout) (bits : BigInteger) : BigInteger * int =
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let biased = int (bits >>> layout.FractionBits)
        let fraction = bits &&& ((BigInteger.One <<< layout.FractionBits) - BigInteger.One)

        if biased = 0 then
            fraction, 1 - bias - layout.FractionBits
        else
            fraction ||| (BigInteger.One <<< layout.FractionBits), biased - bias - layout.FractionBits

    /// Compares `a * 2^aExponent` with `b * 2^bExponent` exactly.
    let private compareDyadic (a : BigInteger, aExponent : int) (b : BigInteger, bExponent : int) : int =
        let common = min aExponent bExponent
        BigInteger.Compare (a <<< (aExponent - common), b <<< (bExponent - common))

    /// `a * 2^aExponent - b * 2^bExponent`, exactly.
    let private subtractDyadic (a : BigInteger, aExponent : int) (b : BigInteger, bExponent : int) : BigInteger * int =
        let common = min aExponent bExponent
        (a <<< (aExponent - common)) - (b <<< (bExponent - common)), common

    /// The exact point halfway between two dyadic values.
    let private midpointDyadic (a : BigInteger, aExponent : int) (b : BigInteger, bExponent : int) : BigInteger * int =
        let common = min aExponent bExponent
        (a <<< (aExponent - common)) + (b <<< (bExponent - common)), common - 1

    /// Whether the value of `layout` with sign `isNegative` and magnitude bit pattern `magnitudeBits` is
    /// `mantissa * 2^exponent` rounded to nearest, ties to even: the exact magnitude lies between the
    /// midpoints with the pattern's neighbours, and on one of them only if the pattern is even. A zero
    /// mantissa must give a positive zero, and any other the mantissa's sign. This shares nothing with
    /// `DeterministicMath`'s rounding: it never computes a rounded value, only compares the exact one
    /// with points of the format's grid.
    let private isCorrectlyRoundedIn
        (layout : BinaryLayout)
        (mantissa : BigInteger, exponent : int)
        (isNegative : bool, magnitudeBits : BigInteger)
        : bool
        =
        let top = infinityBits layout

        if magnitudeBits.Sign < 0 || magnitudeBits > top then
            false
        elif mantissa.IsZero then
            not isNegative && magnitudeBits.IsZero
        elif isNegative <> (mantissa.Sign < 0) then
            false
        else

        let exact = BigInteger.Abs mantissa, exponent
        let here = gridValue layout magnitudeBits

        let aboveLowerMidpoint =
            magnitudeBits.IsZero
            || (let c =
                    compareDyadic (midpointDyadic (gridValue layout (magnitudeBits - BigInteger.One)) here) exact

                c < 0 || (c = 0 && magnitudeBits.IsEven))

        let belowUpperMidpoint =
            magnitudeBits = top
            || (let c =
                    compareDyadic exact (midpointDyadic here (gridValue layout (magnitudeBits + BigInteger.One)))

                c < 0 || (c = 0 && magnitudeBits.IsEven))

        aboveLowerMidpoint && belowUpperMidpoint

    let private singleSignAndMagnitude (x : float32) : bool * BigInteger =
        let bits = BitConverter.SingleToUInt32Bits x
        (bits >>> 31) = 1u, BigInteger (bits &&& 0x7FFF_FFFFu)

    let private doubleSignAndMagnitude (x : float) : bool * BigInteger =
        let bits = BitConverter.DoubleToUInt64Bits x
        (bits >>> 63) = 1UL, BigInteger (bits &&& 0x7FFF_FFFF_FFFF_FFFFUL)

    /// A uniform draw from [0, 2^bits).
    let private genBelowPowerOfTwo (bits : int) : Gen<BigInteger> =
        gen {
            let! bytes = Gen.arrayOfLength ((bits + 7) / 8) (Gen.choose (0, 255) |> Gen.map byte)
            // The trailing zero byte keeps the little-endian two's-complement reading non-negative.
            let magnitude = BigInteger (Array.append bytes [| 0uy |])
            return magnitude &&& ((BigInteger.One <<< bits) - BigInteger.One)
        }

    /// A finite non-negative bit pattern of `layout`, weighted towards the places where rounding into
    /// the format changes character: zero and the smallest subnormals, the subnormal range, either side
    /// of the smallest normal, the all-ones significand at the top of each binade, and the largest
    /// finite values.
    let private genFiniteMagnitudeBits (layout : BinaryLayout) : Gen<BigInteger> =
        let smallestNormal = BigInteger.One <<< layout.FractionBits
        let largestFinite = infinityBits layout - BigInteger.One
        let largestFiniteBiased = (1 <<< layout.ExponentBits) - 2
        let upTo (n : int) : Gen<BigInteger> = Gen.choose (0, n) |> Gen.map BigInteger

        Gen.frequency
            [
                1, upTo 4
                2, genBelowPowerOfTwo layout.FractionBits
                3, upTo 3 |> Gen.map (fun k -> smallestNormal - BigInteger 2 + k)
                2,
                Gen.choose (1, largestFiniteBiased)
                |> Gen.map (fun biased ->
                    ((BigInteger biased + BigInteger.One) <<< layout.FractionBits) - BigInteger.One
                )
                3, upTo 2 |> Gen.map (fun k -> largestFinite - k)
                3,
                genBelowPowerOfTwo (layout.FractionBits + layout.ExponentBits)
                |> Gen.map (fun bits -> bits % (largestFinite + BigInteger.One))
            ]

    /// An exact `(mantissa, exponent)` of either sign, mostly between two neighbouring values of `layout`
    /// at a fraction of the way across that is zero, one half, a few units of 2^-q either side of a half,
    /// or q random bits (for q up to 200, so that mantissas run far wider than a double's); otherwise far
    /// beyond the largest finite value or below half the smallest subnormal. Up to eight trailing zero bits
    /// are added, so that the mantissa is not always the shortest name for its value.
    let private genExactValue (layout : BinaryLayout) : Gen<BigInteger * int> =
        let betweenNeighbours =
            gen {
                let! bits = genFiniteMagnitudeBits layout
                // The next pattern up is `(n + 1) * 2^ulpExponent`, across a binade boundary too.
                let n, ulpExponent = gridValue layout bits
                let! q = Gen.choose (1, 200)
                let half = BigInteger.One <<< (q - 1)
                let! nudge = Gen.choose (1, 4) |> Gen.map BigInteger

                let! fraction =
                    Gen.frequency
                        [
                            1, Gen.constant BigInteger.Zero
                            2, Gen.constant half
                            2, Gen.constant (half - BigInteger.Min (nudge, half))
                            2, Gen.constant (half + BigInteger.Min (nudge, half - BigInteger.One))
                            3, genBelowPowerOfTwo q
                        ]

                return (n <<< q) + fraction, ulpExponent - q
            }

        let outOfRange =
            gen {
                let! width = Gen.choose (1, 300)
                let! low = genBelowPowerOfTwo (width - 1)
                let overflowExponent = 1 <<< (layout.ExponentBits - 1)
                let smallestSubnormalExponent = 2 - overflowExponent - layout.FractionBits

                let! topBitExponent =
                    Gen.oneof
                        [
                            Gen.choose (overflowExponent, overflowExponent + 64)
                            Gen.choose (smallestSubnormalExponent - 64, smallestSubnormalExponent - 2)
                        ]

                return low ||| (BigInteger.One <<< (width - 1)), topBitExponent - (width - 1)
            }

        gen {
            let! magnitude, exponent = Gen.frequency [ 5, betweenNeighbours ; 1, outOfRange ]
            let! trailingZeros = Gen.choose (0, 8)
            let! negative = Gen.elements [ false ; true ]
            let mantissa = magnitude <<< trailingZeros
            return (if negative then -mantissa else mantissa), exponent - trailingZeros
        }

    /// What kind of rounding an exact value and the pattern it rounded to exercise. A case has at most one
    /// of the regions `Underflow` to `Overflow`, and any of the others.
    [<RequireQualifiedAccess>]
    type private RoundingCase =
        /// A nonzero value that rounds to zero.
        | Underflow
        | Subnormal
        /// A value below the smallest normal that rounds up to it.
        | CarryIntoNormal
        /// A value below a normal power of two that rounds up to it: the carry out of an all-ones
        /// significand into the next binade.
        | CarryIntoBinade
        | Normal
        | LargestFinite
        /// A value below 2^(emax + 1) that rounds to infinity.
        | CarryIntoInfinity
        /// A value at or above 2^(emax + 1).
        | Overflow
        /// Exactly halfway between the result and a neighbour.
        | Tie
        /// Within 2^-20 ulp of a midpoint with a neighbour, but not on it.
        | NearTie
        | Negative
        /// A mantissa wider than a double's significand.
        | WideMantissa

    let private classifyRounding
        (layout : BinaryLayout)
        (mantissa : BigInteger, exponent : int)
        (magnitudeBits : BigInteger)
        : RoundingCase list
        =
        let top = infinityBits layout
        let smallestNormal = BigInteger.One <<< layout.FractionBits
        let exact = BigInteger.Abs mantissa, exponent
        let here = gridValue layout magnitudeBits
        let isBelowResult = compareDyadic exact here < 0

        let region =
            if mantissa.IsZero then
                []
            elif magnitudeBits.IsZero then
                [ RoundingCase.Underflow ]
            elif magnitudeBits < smallestNormal then
                [ RoundingCase.Subnormal ]
            elif magnitudeBits = smallestNormal && isBelowResult then
                [ RoundingCase.CarryIntoNormal ]
            elif magnitudeBits = top then
                [
                    (if isBelowResult then
                         RoundingCase.CarryIntoInfinity
                     else
                         RoundingCase.Overflow)
                ]
            elif magnitudeBits = top - BigInteger.One then
                [ RoundingCase.LargestFinite ]
            elif (magnitudeBits &&& (smallestNormal - BigInteger.One)).IsZero && isBelowResult then
                [ RoundingCase.CarryIntoBinade ]
            else
                [ RoundingCase.Normal ]

        let midpoints =
            [
                if magnitudeBits.Sign > 0 then
                    yield midpointDyadic (gridValue layout (magnitudeBits - BigInteger.One)) here
                if magnitudeBits < top then
                    yield midpointDyadic here (gridValue layout (magnitudeBits + BigInteger.One))
            ]

        let distances =
            midpoints
            |> List.map (fun midpoint ->
                let difference, differenceExponent = subtractDyadic exact midpoint
                BigInteger.Abs difference, differenceExponent
            )

        let nearness =
            if mantissa.IsZero then
                []
            elif distances |> List.exists (fun (d, _) -> d.IsZero) then
                [ RoundingCase.Tie ]
            elif
                distances
                |> List.exists (fun d -> compareDyadic d (BigInteger.One, snd here - 20) <= 0)
            then
                [ RoundingCase.NearTie ]
            else
                []

        [
            yield! region
            yield! nearness
            if mantissa.Sign < 0 then
                yield RoundingCase.Negative
            if mantissa.GetBitLength () > 53L then
                yield RoundingCase.WideMantissa
        ]

    /// Fails, naming every case under its floor, unless `coverage` reached each `(case, floor)` at least
    /// `floor` times.
    let private requireCoverage<'label when 'label : equality>
        (coverage : Coverage<'label>)
        (floors : ('label * int) list)
        : unit
        =
        let shortfalls =
            floors
            |> List.choose (fun (case, floor) ->
                let count = coverage.Count case

                if count >= floor then
                    None
                else
                    Some $"the fixed sample reached %A{case} only %d{count} times, under the floor of %d{floor}"
            )

        if not shortfalls.IsEmpty then
            failwith (String.concat "\n" shortfalls)

    let private roundingConfig : Config = Config.QuickThrowOnFailure.WithMaxTest 2000

    [<Test>]
    let ``roundToSingle is correctly rounded`` () : unit =
        let property (cover : RoundingCase -> unit) (mantissa : BigInteger, exponent : int) : bool =
            let result = DeterministicMath.roundToSingle mantissa exponent
            let signAndMagnitude = singleSignAndMagnitude result

            classifyRounding binary32Layout (mantissa, exponent) (snd signAndMagnitude)
            |> List.iter cover

            isCorrectlyRoundedIn binary32Layout (mantissa, exponent) signAndMagnitude

        let coverage =
            CoverageSample.check roundingConfig (Arb.fromGen (genExactValue binary32Layout)) property

        requireCoverage
            coverage
            [
                RoundingCase.Underflow, 40
                RoundingCase.Subnormal, 40
                RoundingCase.CarryIntoNormal, 20
                RoundingCase.CarryIntoBinade, 40
                RoundingCase.Normal, 40
                RoundingCase.LargestFinite, 20
                RoundingCase.CarryIntoInfinity, 20
                RoundingCase.Overflow, 40
                RoundingCase.Tie, 40
                RoundingCase.NearTie, 40
                RoundingCase.Negative, 40
                RoundingCase.WideMantissa, 40
            ]

    [<Test>]
    let ``roundToDouble agrees with the same oracle`` () : unit =
        let property (cover : RoundingCase -> unit) (mantissa : BigInteger, exponent : int) : bool =
            let result = DeterministicMath.roundToDouble mantissa exponent
            let signAndMagnitude = doubleSignAndMagnitude result

            classifyRounding binary64Layout (mantissa, exponent) (snd signAndMagnitude)
            |> List.iter cover

            isCorrectlyRoundedIn binary64Layout (mantissa, exponent) signAndMagnitude

        let coverage =
            CoverageSample.check roundingConfig (Arb.fromGen (genExactValue binary64Layout)) property

        requireCoverage
            coverage
            [
                RoundingCase.Underflow, 40
                RoundingCase.Subnormal, 40
                RoundingCase.CarryIntoNormal, 20
                RoundingCase.CarryIntoBinade, 40
                RoundingCase.Normal, 40
                RoundingCase.LargestFinite, 20
                RoundingCase.CarryIntoInfinity, 20
                RoundingCase.Overflow, 40
                RoundingCase.Tie, 40
                RoundingCase.NearTie, 40
                RoundingCase.Negative, 40
                RoundingCase.WideMantissa, 40
            ]

    [<Test>]
    let ``the binary32 rounding oracle accepts exactly one of the result and its neighbours`` () : unit =
        // Were the oracle vacuous, it would accept a neighbour too; were it too strict, it would reject
        // every candidate and the test above could not pass. The other sign is rejected outright.
        let property (mantissa : BigInteger, exponent : int) : bool =
            let isNegative, magnitudeBits =
                singleSignAndMagnitude (DeterministicMath.roundToSingle mantissa exponent)

            let candidates =
                [
                    magnitudeBits - BigInteger.One
                    magnitudeBits
                    magnitudeBits + BigInteger.One
                ]
                |> List.filter (fun bits -> bits.Sign >= 0 && bits <= infinityBits binary32Layout)

            let accepted =
                candidates
                |> List.filter (fun bits -> isCorrectlyRoundedIn binary32Layout (mantissa, exponent) (isNegative, bits))

            accepted = [ magnitudeBits ]
            && not (isCorrectlyRoundedIn binary32Layout (mantissa, exponent) (not isNegative, magnitudeBits))

        Check.One (roundingConfig, Prop.forAll (Arb.fromGen (genExactValue binary32Layout)) property)

    [<Test>]
    let ``rounding saturates for every exponent out of range, however extreme`` () : unit =
        // An exponent near either end of `int` must not wrap when the mantissa's width is added to it.
        let genCase : Gen<BigInteger * int> =
            gen {
                let! width = Gen.choose (1, 64)
                let! low = genBelowPowerOfTwo (width - 1)
                let! negative = Gen.elements [ false ; true ]

                let! exponent =
                    Gen.oneof
                        [
                            Gen.choose (Int32.MinValue, -1200)
                            Gen.choose (1200, Int32.MaxValue)
                            Gen.elements [ Int32.MinValue ; Int32.MinValue + 1 ; Int32.MaxValue - 1 ; Int32.MaxValue ]
                        ]

                let magnitude = low ||| (BigInteger.One <<< (width - 1))
                return (if negative then -magnitude else magnitude), exponent
            }

        let property (mantissa : BigInteger, exponent : int) : bool =
            let negative = mantissa.Sign < 0
            let single = DeterministicMath.roundToSingle mantissa exponent
            let double = DeterministicMath.roundToDouble mantissa exponent

            let expectedSingle, expectedDouble =
                match exponent > 0, negative with
                | true, false -> infinityf, infinity
                | true, true -> -infinityf, -infinity
                | false, false -> 0.0f, 0.0
                | false, true ->
                    BitConverter.UInt32BitsToSingle 0x8000_0000u,
                    BitConverter.UInt64BitsToDouble 0x8000_0000_0000_0000UL

            BitConverter.SingleToUInt32Bits single = BitConverter.SingleToUInt32Bits expectedSingle
            && BitConverter.DoubleToUInt64Bits double = BitConverter.DoubleToUInt64Bits expectedDouble

        Check.One (Config.QuickThrowOnFailure.WithMaxTest 500, Prop.forAll (Arb.fromGen genCase) property)

    [<Test>]
    let ``roundToSingle at the edges of binary32`` () : unit =
        let bitsOf (mantissa : BigInteger) (exponent : int) : uint32 =
            BitConverter.SingleToUInt32Bits (DeterministicMath.roundToSingle mantissa exponent)

        let twoTo (k : int) : BigInteger = BigInteger.One <<< k

        // The largest float32 is (2^24 - 1) * 2^104. Half an ulp above it, (2^25 - 1) * 2^103, is a tie
        // that IEEE 754 sends to infinity; anything less goes to the largest float32.
        bitsOf (twoTo 25 - BigInteger.One) 103 |> shouldEqual 0x7F80_0000u
        bitsOf (-(twoTo 25 - BigInteger.One)) 103 |> shouldEqual 0xFF80_0000u
        bitsOf (twoTo 26 - BigInteger 3) 102 |> shouldEqual 0x7F7F_FFFFu

        bitsOf (((twoTo 25 - BigInteger.One) <<< 103) - BigInteger.One) 0
        |> shouldEqual 0x7F7F_FFFFu
        // 2^128 - 16 is below 2^128 but far above the tie.
        bitsOf (twoTo 124 - BigInteger.One) 4 |> shouldEqual 0x7F80_0000u
        bitsOf BigInteger.One 128 |> shouldEqual 0x7F80_0000u

        // 2^-150 is half the smallest subnormal: a tie, to the even zero, keeping the sign.
        bitsOf BigInteger.One -150 |> shouldEqual 0x0000_0000u
        bitsOf BigInteger.MinusOne -150 |> shouldEqual 0x8000_0000u
        bitsOf BigInteger.MinusOne -2000 |> shouldEqual 0x8000_0000u
        bitsOf (twoTo 100 + BigInteger.One) -250 |> shouldEqual 0x0000_0001u
        bitsOf (BigInteger 3) -150 |> shouldEqual 0x0000_0002u

        // Half an ulp above the largest subnormal is a tie with the smallest normal, whose significand
        // is the even one; just below it stays subnormal.
        bitsOf (twoTo 24 - BigInteger.One) -150 |> shouldEqual 0x0080_0000u
        bitsOf (twoTo 25 - BigInteger 3) -151 |> shouldEqual 0x007F_FFFFu

        // The carry out of an all-ones significand: 2^24 - 1/2 rounds up to 2^24, whose ulp is 2.
        bitsOf (twoTo 25 - BigInteger.One) -1 |> shouldEqual 0x4B80_0000u
        bitsOf (twoTo 24 + BigInteger.One) 0 |> shouldEqual 0x4B80_0000u
        bitsOf (twoTo 24 + BigInteger 3) 0 |> shouldEqual 0x4B80_0002u

        bitsOf BigInteger.Zero 0 |> shouldEqual 0x0000_0000u

    /// A double within three ulps of the exact midpoint between two neighbouring float32s, of either
    /// sign: where a conversion that rounded through some intermediate width would go wrong.
    let private genNearSingleMidpoint : Gen<float> =
        gen {
            let! bits = genFiniteMagnitudeBits binary32Layout

            let asDouble (pattern : BigInteger) : float =
                if pattern = infinityBits binary32Layout then
                    // 2^128, from its bits.
                    BitConverter.UInt64BitsToDouble ((1023UL + 128UL) <<< 52)
                else
                    float (BitConverter.UInt32BitsToSingle (uint32 pattern))

            // Two neighbouring float32s sum to at most 25 significant bits, well inside a double's
            // exponent range, so the sum and the halving are both exact.
            let midpoint = (asDouble bits + asDouble (bits + BigInteger.One)) / 2.0
            let! steps = Gen.choose (-3, 3)
            let! negative = Gen.elements [ false ; true ]

            let d =
                BitConverter.Int64BitsToDouble (BitConverter.DoubleToInt64Bits midpoint + int64 steps)

            return if negative then -d else d
        }

    [<Test>]
    let ``roundToSingle agrees with the host's conversion of every double`` () : unit =
        // The host's double-to-float32 conversion is IEEE 754's round-to-nearest-even on x64 and arm64
        // alike, so on a double's exact value it is a second oracle. Zero is left out: `decompose`
        // gives -0.0 the mantissa 0, which carries no sign.
        let property (cover : RoundingCase -> unit) (d : float) : bool =
            let mantissa, exponent = DeterministicMath.decompose d
            let result = DeterministicMath.roundToSingle mantissa exponent

            classifyRounding binary32Layout (mantissa, exponent) (snd (singleSignAndMagnitude result))
            |> List.iter cover

            BitConverter.SingleToUInt32Bits result = BitConverter.SingleToUInt32Bits (float32 d)

        let doubles =
            Gen.frequency [ 1, genFiniteDouble ; 2, genNearSingleMidpoint ]
            |> Gen.filter (fun d -> d <> 0.0)

        let coverage = CoverageSample.check roundingConfig (Arb.fromGen doubles) property

        requireCoverage
            coverage
            [
                RoundingCase.Underflow, 40
                RoundingCase.Subnormal, 40
                RoundingCase.Normal, 40
                RoundingCase.CarryIntoInfinity, 10
                RoundingCase.Overflow, 40
                RoundingCase.Tie, 40
                RoundingCase.NearTie, 40
                RoundingCase.Negative, 40
            ]

    [<Test>]
    let ``roundToSingle is monotone in the exact value`` () : unit =
        let genPair : Gen<(BigInteger * int) * (BigInteger * int)> =
            Gen.frequency
                [
                    1, Gen.zip (genExactValue binary32Layout) (genExactValue binary32Layout)
                    // Values a few units of the input's last place apart, so that pairs straddle midpoints.
                    2,
                    gen {
                        let! mantissa, exponent = genExactValue binary32Layout
                        let! delta = Gen.choose (-3, 3)
                        return (mantissa, exponent), (mantissa + BigInteger delta, exponent)
                    }
                ]

        let property ((m1 : BigInteger, e1 : int), (m2 : BigInteger, e2 : int)) : bool =
            let signedCompare =
                let common = min e1 e2
                BigInteger.Compare (m1 <<< (e1 - common), m2 <<< (e2 - common))

            let r1 = DeterministicMath.roundToSingle m1 e1
            let r2 = DeterministicMath.roundToSingle m2 e2

            if signedCompare <= 0 then r1 <= r2 else r1 >= r2

        Check.One (roundingConfig, Prop.forAll (Arb.fromGen genPair) property)

    [<Test>]
    let ``roundToSingle is odd`` () : unit =
        let property (mantissa : BigInteger, exponent : int) : bool =
            let positive =
                BitConverter.SingleToUInt32Bits (DeterministicMath.roundToSingle mantissa exponent)

            let negated =
                BitConverter.SingleToUInt32Bits (DeterministicMath.roundToSingle (-mantissa) exponent)

            mantissa.IsZero || negated = (positive ^^^ 0x8000_0000u)

        Check.One (roundingConfig, Prop.forAll (Arb.fromGen (genExactValue binary32Layout)) property)

    [<Test>]
    let ``roundToSingle is the identity on float32 values`` () : unit =
        let genFloat32AndShift : Gen<uint32 * int> =
            Gen.zip
                (gen {
                    let! bits = genFiniteMagnitudeBits binary32Layout
                    let! negative = Gen.elements [ 0u ; 0x8000_0000u ]
                    return uint32 bits ||| negative
                })
                (Gen.choose (0, 64))

        let property (bits : uint32, shift : int) : bool =
            let isNegative, magnitudeBits =
                singleSignAndMagnitude (BitConverter.UInt32BitsToSingle bits)

            let n, exponent = gridValue binary32Layout magnitudeBits
            let mantissa = (if isNegative then -n else n) <<< shift
            let expected = if n.IsZero then 0u else bits

            BitConverter.SingleToUInt32Bits (DeterministicMath.roundToSingle mantissa (exponent - shift)) = expected

        Check.One (roundingConfig, Prop.forAll (Arb.fromGen genFloat32AndShift) property)

    [<Test>]
    let ``exp2 inverts log2Fixed`` () : unit =
        // log2Fixed carries far more precision than a double, so composing the two must land
        // back on exactly the input. This pins the whole fixed-point pipeline (the atanh
        // series, the ln 2 constant, the exponential series and the final rounding)
        // without needing any oracle beyond the input itself.
        let property (x : float) : bool =
            DeterministicMath.exp2 (DeterministicMath.log2Fixed x) = x

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genPositiveFiniteDouble) property)

    [<Test>]
    let ``log2Fixed is exact on powers of two`` () : unit =
        // Powers of two are the inputs on which the range reduction must produce an atanh
        // argument of exactly zero; if it does not, `Math.Pow(2.0, n)` stops being exact.
        let property (exponent : int) : bool =
            let x = DeterministicMath.roundToDouble BigInteger.One exponent
            DeterministicMath.log2Fixed x = (BigInteger exponent <<< DeterministicMath.fractionBits)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (Gen.choose (-1074, 1023))) property)

    [<Test>]
    let ``pow is exact on powers of two`` () : unit =
        let property (baseExponent : int, power : int) : bool =
            let x = DeterministicMath.roundToDouble BigInteger.One baseExponent
            let expected = DeterministicMath.roundToDouble BigInteger.One (baseExponent * power)
            DeterministicMath.pow x (float power) = expected

        // Keep the product in a range where the answer is neither infinite nor zero for
        // most draws, so the property is actually comparing finite values.
        Check.One (
            propertyConfig,
            Prop.forAll (Arb.fromGen (Gen.zip (Gen.choose (-40, 40)) (Gen.choose (-25, 25)))) property
        )

    [<Test>]
    let ``pow of one half equals the correctly rounded square root`` () : unit =
        // IEEE 754 mandates that `sqrt` be correctly rounded, and every platform's `sqrt`
        // is a hardware instruction that obeys that — so `Math.Sqrt` is an oracle that
        // does not vary between machines, unlike the platform `pow`. x^(1/2) can never be
        // an exact tie (a 54-bit odd result would need x to have ~107 significant bits),
        // so correct rounding here means exact agreement, not agreement to within an ulp.
        let property (x : float) : bool =
            DeterministicMath.pow x 0.5 = Math.Sqrt x

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genPositiveFiniteDouble) property)

    [<Test>]
    let ``the logarithm path matches the exact rational value for integer exponents`` () : unit =
        // The logarithm path is what every non-integer exponent uses, unless `exactPowerOfRoot`
        // finds its exact value, and it has no independent oracle there. For integer exponents the exact answer *is* computable
        // (in BigInteger), so checking the logarithm path against it measures the accuracy
        // of exactly the machinery the non-integer cases depend on.
        //
        // One ulp of slack: the logarithm path is accurate to far better than half an ulp,
        // so it agrees with the correctly rounded value except when the true result lies
        // within ~2^-200 of a tie, which the exact reference then breaks the other way.
        let property (x : float, power : int) : bool =
            let actual = DeterministicMath.powOfPositiveViaLogarithm x (float power)
            ulpDistance actual (exactIntegerPower x power) <= 1.0

        Check.One (
            propertyConfig,
            Prop.forAll (Arb.fromGen (Gen.zip (Gen.map abs genModerateDouble) (Gen.choose (0, 64)))) property
        )

    [<Test>]
    let ``pow matches the exact rational value for integer exponents`` () : unit =
        // `pow` computes small integer exponents by this same exact route, so for those
        // this is a check of the dispatch and of the odd/even sign rule (hence the negative
        // bases) rather than of the arithmetic. The accuracy of the arithmetic is what the
        // preceding property measures, against the same reference but on the path that
        // non-integer exponents actually take.
        let property (x : float, power : int) : bool =
            DeterministicMath.pow x (float power) = exactIntegerPower x power

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (Gen.zip genModerateDouble (Gen.choose (0, 64)))) property)

    [<Test>]
    let ``pow is monotone in the exponent`` () : unit =
        // For a base above 1, x^y is increasing in y; below 1 it is decreasing. This holds
        // of the true function, and correct rounding is monotone, so it must hold of ours.
        let property (x : float, y1 : float, y2 : float) : bool =
            let low, high = min y1 y2, max y1 y2
            let atLow = DeterministicMath.pow x low
            let atHigh = DeterministicMath.pow x high

            if x > 1.0 then atLow <= atHigh
            elif x < 1.0 then atLow >= atHigh
            else atLow = atHigh

        let genExponent = Gen.choose (-2000, 2000) |> Gen.map (fun i -> float i / 8.0)

        Check.One (
            propertyConfig,
            Prop.forAll (Arb.fromGen (Gen.zip3 genPositiveFiniteDouble genExponent genExponent)) property
        )

    [<Test>]
    let ``pow agrees with the host libm to within two ulps`` () : unit =
        // A coarse sanity check, deliberately *not* a specification: the whole point of
        // this module is that PawPrint must not depend on the host's `pow`, which is not
        // correctly rounded and is not required to agree bit-for-bit between platforms.
        // Two ulps comfortably covers the ~0.5 ulp error budget of a typical libm plus our
        // own rounding, while still catching any gross error (wrong constant, wrong series
        // term, misplaced range reduction).
        let property (x : float, y : float) : bool =
            ulpDistance (DeterministicMath.pow x y) (Math.Pow (x, y)) <= 2.0

        let genExponent = Gen.choose (-4096, 4096) |> Gen.map (fun i -> float i / 64.0)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (Gen.zip genPositiveFiniteDouble genExponent)) property)

    /// The IEEE 754 / C99 `pow` special cases, as a table of (x, y, expected bits). Bits
    /// rather than values so that the signs of zero, and the distinction between the two
    /// NaN payloads, are actually asserted.
    let private specialCases : (float * float * uint64) list =
        let ofBits (bits : uint64) : float = BitConverter.UInt64BitsToDouble bits
        let positiveNaN = 0x7FF8000000000000UL
        // `Double.NaN` in .NET is the *negative* quiet NaN.
        let negativeNaN = 0xFFF8000000000000UL
        let one = 0x3FF0000000000000UL
        let positiveZero = 0x0000000000000000UL
        let negativeZero = 0x8000000000000000UL
        let positiveInfinity = 0x7FF0000000000000UL
        let negativeInfinity = 0xFFF0000000000000UL

        [
            // Anything to the zeroth power is 1, including NaN.
            nan, 0.0, one
            nan, -0.0, one
            0.0, 0.0, one
            -0.0, -0.0, one
            infinity, 0.0, one
            -infinity, 0.0, one
            // 1 to any power is 1, including NaN.
            1.0, nan, one
            1.0, infinity, one
            1.0, -infinity, one
            // Otherwise NaN propagates, payload and all.
            nan, 2.0, negativeNaN
            2.0, nan, negativeNaN
            -1.0, nan, negativeNaN
            // A quiet NaN's payload survives unchanged.
            ofBits 0x7FF8000000000123UL, 2.0, 0x7FF8000000000123UL
            2.0, ofBits 0x7FF8000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF8000000000123UL, 2.0, 0xFFF8000000000123UL
            // A *signaling* NaN must come back quieted -- IEEE 754 requires an operation
            // handed one to raise invalid-operation and deliver a quiet NaN -- but with its
            // sign and payload otherwise intact. Returning the operand unchanged is
            // observably wrong.
            ofBits 0x7FF0000000000123UL, 2.0, 0x7FF8000000000123UL
            2.0, ofBits 0x7FF0000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF0000000000123UL, 2.0, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000001UL, 2.0, 0x7FF8000000000001UL
            // ...and it beats the two overrides, which clause 9.2.1 grants only against a
            // *quiet* NaN. This is where the two hosts part company; see `hostAlternatives`.
            ofBits 0x7FF0000000000123UL, 0.0, 0x7FF8000000000123UL
            ofBits 0x7FF0000000000123UL, -0.0, 0x7FF8000000000123UL
            1.0, ofBits 0x7FF0000000000123UL, 0x7FF8000000000123UL
            // A negative base with a non-integer exponent is a domain error.
            -2.0, 0.5, positiveNaN
            -2.0, 1.5, positiveNaN
            -0.5, -0.5, positiveNaN
            // |x| = 1 with an infinite exponent is 1, not NaN.
            -1.0, infinity, one
            -1.0, -infinity, one
            // Infinite exponents.
            0.5, infinity, positiveZero
            0.5, -infinity, positiveInfinity
            2.0, infinity, positiveInfinity
            2.0, -infinity, positiveZero
            0.0, infinity, positiveZero
            0.0, -infinity, positiveInfinity
            -0.0, infinity, positiveZero
            -0.0, -infinity, positiveInfinity
            // Zero bases: the sign survives only for odd integer exponents.
            0.0, 1.0, positiveZero
            -0.0, 1.0, negativeZero
            -0.0, 2.0, positiveZero
            -0.0, 3.0, negativeZero
            0.0, -1.0, positiveInfinity
            -0.0, -1.0, negativeInfinity
            -0.0, -2.0, positiveInfinity
            -0.0, -3.0, negativeInfinity
            // Infinite bases, same rule.
            infinity, 1.0, positiveInfinity
            infinity, -1.0, positiveZero
            -infinity, 1.0, negativeInfinity
            -infinity, 2.0, positiveInfinity
            -infinity, 3.0, negativeInfinity
            -infinity, -1.0, negativeZero
            -infinity, -2.0, positiveZero
            -infinity, 0.5, positiveInfinity
            // Ordinary negative bases with integer exponents.
            -2.0, 3.0, 0xC020000000000000UL
            -2.0, 2.0, 0x4010000000000000UL
            // A base of -1 with a huge (necessarily even) exponent.
            -1.0, 1e300, one
            // Overflow and underflow of the ordinary path.
            1e300, 3.0, positiveInfinity
            1e-300, 3.0, positiveZero
            2.0, 1024.0, positiveInfinity
            2.0, -1074.0, 0x0000000000000001UL
            2.0, -1075.0, positiveZero
        ]

    /// Report every row that failed rather than only the first: a divergence found on a
    /// remote runner we cannot reproduce locally is much cheaper to diagnose whole.
    let private reportFailures (failures : string list) : unit =
        match failures with
        | [] -> ()
        | failures -> failwith (String.concat "\n" failures)

    [<Test>]
    let ``pow matches the IEEE 754 special cases`` () : unit =
        specialCases
        |> List.choose (fun (x, y, expected) ->
            let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.pow x y)

            if actual = expected then
                None
            else
                Some $"pow(%.17g{x}, %.17g{y}): expected bits %016x{expected}, got %016x{actual}"
        )
        |> reportFailures

    /// The rows of `specialCases` on which the host libm is allowed to disagree with the
    /// specification, together with the one *other* answer it may give. Keyed on the exact
    /// bits of both arguments rather than on the expected result, so that a later row which
    /// happens to produce those bits does not silently stop being checked; and stated as a
    /// specific alternative rather than a blanket exemption, so that a host doing something
    /// else entirely is still a failure.
    let private hostAlternatives : Map<uint64 * uint64, uint64> =
        let bitsOf (x : float) (y : float) : uint64 * uint64 =
            BitConverter.DoubleToUInt64Bits x, BitConverter.DoubleToUInt64Bits y

        let signallingNaN = BitConverter.UInt64BitsToDouble 0x7FF0000000000123UL
        let negativeNaN = 0xFFF8000000000000UL
        let one = 0x3FF0000000000000UL

        [
            // The payload of a *freshly generated* NaN is left to the implementation, and
            // hardware differs: x86 produces the negative quiet NaN (which is what
            // `Double.NaN` is) and Arm the positive one. glibc reaches these cases through
            // `__math_invalid`, i.e. (x - x) / (x - x), so the payload is the hardware's.
            bitsOf -2.0 0.5, negativeNaN
            bitsOf -2.0 1.5, negativeNaN
            bitsOf -0.5 -0.5, negativeNaN
            // Apple's libm applies pow(x, ±0) = 1 and pow(+1, y) = 1 even to a *signalling*
            // NaN operand, where glibc and clause 9.2.1 hand back a quiet NaN. See the
            // comment on `DeterministicMath.pow`: we specify glibc's answer, so it is macOS
            // that needs the exemption here.
            bitsOf signallingNaN 0.0, one
            bitsOf signallingNaN -0.0, one
            bitsOf 1.0 signallingNaN, one
        ]
        |> Map.ofList

    [<Test>]
    let ``the host agrees about the IEEE 754 special cases`` () : unit =
        // The special-case table above is a *specification*, asserted independently of the
        // host. This test additionally records that the host we are differentially tested
        // against agrees with it, except in the handful of places where IEEE 754 leaves the
        // answer open and real platforms genuinely differ. Those are enumerated in
        // `hostAlternatives`, which still pins the host to one of exactly two answers.
        specialCases
        |> List.choose (fun (x, y, expected) ->
            let host = BitConverter.DoubleToUInt64Bits (Math.Pow (x, y))

            let key = BitConverter.DoubleToUInt64Bits x, BitConverter.DoubleToUInt64Bits y

            let permitted =
                match Map.tryFind key hostAlternatives with
                | None -> [ expected ]
                | Some alternative -> [ expected ; alternative ]

            if List.contains host permitted then
                None
            else

            let permitted = permitted |> List.map (sprintf "%016x") |> String.concat " or "

            Some $"host pow(%.17g{x}, %.17g{y}): expected bits {permitted}, got %016x{host}"
        )
        |> reportFailures

    [<Test>]
    let ``pow is a pure function of its arguments`` () : unit =
        // The reason this module exists: a replay must produce the same bits, so the result
        // may not depend on anything but the two arguments.
        let property (x : float, y : float) : bool =
            let first = DeterministicMath.pow x y
            let second = DeterministicMath.pow x y
            BitConverter.DoubleToUInt64Bits first = BitConverter.DoubleToUInt64Bits second

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (Gen.zip genFiniteDouble genFiniteDouble)) property)

    /// `x = r^(2^k) * 2^(2^k e)` with `r` odd and positive, and `y = p / 2^k` with `p` odd and positive, so that `x^y` is
    /// exactly the dyadic rational `r^p * 2^(p e)`: a double, exactly a midpoint between two, or neither.
    type private ExactPowerCase =
        {
            K : int
            Root : BigInteger
            P : int
            E : int
        }

    /// Whether `r^(2^k) * 2^(2^k e)` is a double: its odd part fits a significand, its lowest bit is no finer than the
    /// smallest subnormal, and it is below 2^1024.
    let private isDoubleBase (k : int) (root : BigInteger) (e : int) : bool =
        let bits = int (BigInteger.Pow(root, 1 <<< k).GetBitLength ())
        bits <= 53 && (1 <<< k) * e >= -1074 && bits + (1 <<< k) * e <= 1024

    /// The `e` at which `r^(2^k) * 2^(2^k e)` is a double, as an inclusive range.
    let private doubleBaseExponents (k : int) (root : BigInteger) : int * int =
        let bits = int (BigInteger.Pow(root, 1 <<< k).GetBitLength ())
        // Ceiling and floor divisions by the positive 2^k, both of which F#'s `/` truncates towards zero.
        let low = -(1074 / (1 <<< k))
        let high = int (floor (float (1024 - bits) / float (1 <<< k)))
        low, high

    let private exactPowerBase (case : ExactPowerCase) : float =
        // At most 53 bits, scaled by a power of two that keeps every bit inside the range: exact.
        Math.ScaleB (float (BigInteger.Pow (case.Root, 1 <<< case.K)), (1 <<< case.K) * case.E)

    let private exactPowerExponent (case : ExactPowerCase) : float = float case.P / float (1 <<< case.K)

    let private exactPowerValue (case : ExactPowerCase) : BigInteger * int =
        BigInteger.Pow (case.Root, case.P), case.P * case.E

    /// The greatest `r` with `r^d <= n`, for a non-negative `n` and positive `d`: a floating-point estimate, corrected in
    /// integers. Independent of `DeterministicMath.integerSqrt`.
    let private integerRootFloor (n : BigInteger) (d : int) : BigInteger =
        let mutable r = BigInteger (Math.Floor (Math.Pow (float n, 1.0 / float d)))

        while BigInteger.Pow (r, d) > n do
            r <- r - BigInteger.One

        while BigInteger.Pow (r + BigInteger.One, d) <= n do
            r <- r + BigInteger.One

        r

    /// Every `(k, r, p, e)` with `r` odd and at least 3, `r^(2^k)` under 2^53, `p` odd and at most 33, and `x` a double,
    /// whose `x^y` is exactly a binary64 midpoint: at `e = 0` when `r^p` is an odd 54-bit integer, which is a midpoint
    /// at the scale of the normals; and otherwise at the one `e` with `p e = -1075`, a midpoint at the scale of the
    /// subnormals. Whatever `p` is, `r^p` has at least 55 bits once `p` is past 33 (`3^35 > 2^55`), and is then neither.
    let private binary64ExactMidpoints : Lazy<ExactPowerCase list> =
        lazy
            [
                for k in 1..7 do
                    for p in 1..2..33 do
                        let oddFrom (r : BigInteger) : BigInteger =
                            let r = BigInteger.Max (r, BigInteger 3)
                            if r.IsEven then r + BigInteger.One else r

                        // r^p an odd 54-bit integer, the midpoint between two doubles in [2^53, 2^54).
                        let low =
                            integerRootFloor ((BigInteger.One <<< 53) - BigInteger.One) p + BigInteger.One

                        let high = integerRootFloor ((BigInteger.One <<< 54) - BigInteger.One) p
                        let mutable r = oddFrom low

                        while r <= high && isDoubleBase k r 0 do
                            yield
                                {
                                    K = k
                                    Root = r
                                    P = p
                                    E = 0
                                }

                            r <- r + BigInteger 2

                        // r^p 2^-1075 with r^p odd and under 2^53: half an odd number of the smallest subnormal.
                        if 1075 % p = 0 then
                            let e = -1075 / p
                            let mutable r = BigInteger 3

                            while BigInteger.Pow(r, p).GetBitLength () <= 53L && isDoubleBase k r e do
                                yield
                                    {
                                        K = k
                                        Root = r
                                        P = p
                                        E = e
                                    }

                                r <- r + BigInteger 2
            ]

    /// A description of `pow`'s answer on `case` if it is not the exact value rounded to nearest, ties to even, as
    /// `isCorrectlyRoundedIn` decides it.
    let private powMisroundingOn (case : ExactPowerCase) : string option =
        let x = exactPowerBase case
        let y = exactPowerExponent case
        let result = DeterministicMath.pow x y

        if isCorrectlyRoundedIn binary64Layout (exactPowerValue case) (doubleSignAndMagnitude result) then
            None
        else
            let bits = BitConverter.DoubleToUInt64Bits result

            Some
                $"pow(%.17g{x}, %.17g{y}) = %.17g{result} (bits %016x{bits}), but the exact value is %O{case.Root}^%d{case.P} * 2^%d{case.P * case.E}"

    /// Fails with a count and the first few, where `reportFailures` would list thousands.
    let private reportSomeFailures (outOf : int) (failures : string list) : unit =
        match failures with
        | [] -> ()
        | failures ->
            let shown = List.truncate 20 failures |> String.concat "\n"
            failwith $"%d{failures.Length} of %d{outOf} failed; the first %d{min 20 failures.Length}:\n%s{shown}"

    [<Test>]
    let ``pow rounds every exact midpoint at a non-integer exponent to even`` () : unit =
        let cases = binary64ExactMidpoints.Force ()

        // An independent C enumeration of the same set found 28 868 pairs, 27 040 of them `x = u^2` and `y = 1.5`
        // (`u` odd, from 208 065 to 262 143), and none with `k = 5`: the only odd `r >= 3` whose 32nd power is under 2^53
        // is 3, and no odd power of 3 has exactly 54 bits. Pinning the counts keeps the enumeration from shrinking unseen.
        cases.Length |> shouldEqual 28868

        cases
        |> List.filter (fun case -> case.K = 1 && case.P = 3)
        |> List.length
        |> shouldEqual 27040

        cases
        |> List.countBy (fun case -> case.K)
        |> List.sort
        |> shouldEqual [ 1, 27948 ; 2, 908 ; 3, 8 ; 4, 4 ]

        cases |> List.choose powMisroundingOn |> reportSomeFailures cases.Length

    /// Whether `n * 2^e`, for a positive `n`, is exactly the midpoint between two adjacent values of `layout`, the
    /// largest finite value and the overflow threshold `infinityBits` stands for included: found by bisecting the bit
    /// patterns for the greatest one at or below it, which is the lower of the two if any pair has it as midpoint.
    let private isMidpointIn (layout : BinaryLayout) (n : BigInteger, e : int) : bool =
        let top = infinityBits layout
        let mutable low = BigInteger.Zero
        let mutable high = top

        if compareDyadic (gridValue layout top) (n, e) <= 0 then
            false
        else
            // gridValue low <= n 2^e < gridValue high.
            while high - low > BigInteger.One do
                let middle = (low + high) >>> 1

                if compareDyadic (gridValue layout middle) (n, e) <= 0 then
                    low <- middle
                else
                    high <- middle

            compareDyadic (midpointDyadic (gridValue layout low) (gridValue layout high)) (n, e) = 0

    [<Test>]
    let ``the only power of two that is a midpoint is half the smallest subnormal`` () : unit =
        // A midpoint between two values is an odd multiple of half the ulp of the lower, a power of two only when that
        // multiple is 1. Among the normals the multiple has one bit more than a significand, 54 at binary64 and 25 at
        // binary32, the binade's top midpoint and the overflow threshold included; among the subnormals the multiple is
        // 1 only at half the smallest subnormal. So `pow` at a power-of-two base, whose `x^y` is a power of two wherever
        // it is rational, ties only at 2^-1075 at binary64 and 2^-150 at binary32. Checked over every power of two
        // near the formats' ranges.
        let midpointPowers (layout : BinaryLayout) : int list =
            [ -1200 .. 1200 ]
            |> List.filter (fun n -> isMidpointIn layout (BigInteger.One, n))

        midpointPowers binary64Layout |> shouldEqual [ -1075 ]
        midpointPowers binary32Layout |> shouldEqual [ -150 ]

    /// Every binary64 pair whose `x^y` is exactly 2^-1075, the only power of two that is a binary64 midpoint, at a
    /// power-of-two base: `x = 2^a` and `y = -1075 / a`, a double exactly when the odd part of `a` divides 1075, as
    /// `(x, y, the exact x^y)`. Each `y` that is an integer is odd, since 1075 is, and so with `-x` too, giving -2^-1075.
    let private binary64PowerOfTwoMidpoints : (float * float * (BigInteger * int)) list =
        [
            for a in -1074 .. 1023 do
                let mutable oddPart = abs a

                while oddPart > 0 && oddPart % 2 = 0 do
                    oddPart <- oddPart / 2

                if a <> 0 && 1075 % oddPart = 0 then
                    // Both exact: 2^a is a double, subnormal from a = -1023 down, and so is the quotient.
                    let x = Math.ScaleB (1.0, a)
                    let y = -1075.0 / float a

                    if y * float a <> -1075.0 then
                        failwith $"binary64PowerOfTwoMidpoints: -1075 / %d{a} is not exactly %.17g{y}"

                    yield x, y, (BigInteger.One, -1075)

                    if Math.Round y = y then
                        yield -x, y, (BigInteger.MinusOne, -1075)
        ]

    [<Test>]
    let ``pow rounds every exact midpoint at a power-of-two base to even`` () : unit =
        let cases = binary64PowerOfTwoMidpoints

        // 65 bases: a = o 2^s for o in {1, 5, 25, 43, 215}, the odd divisors of 1075 short of itself, at each s that
        // keeps a in range, at either sign. 10 of them make y an odd integer, giving the negative bases.
        cases
        |> List.countBy (fun (x, _, _) -> x > 0.0)
        |> List.sort
        |> shouldEqual [ false, 10 ; true, 65 ]

        cases
        |> List.choose (fun (x, y, exact) ->
            let result = DeterministicMath.pow x y

            if isCorrectlyRoundedIn binary64Layout exact (doubleSignAndMagnitude result) then
                None
            else
                Some
                    $"pow(%.17g{x}, %.17g{y}) = %.17g{result} (bits %016x{BitConverter.DoubleToUInt64Bits result}), but the exact value is %O{fst exact} * 2^%d{snd exact}"
        )
        |> reportSomeFailures cases.Length

    /// An odd `r` of a uniformly drawn bit length whose `2^k`-th power is under 2^53: `r = 1` alone from `k = 6` on,
    /// since `3^64 > 2^53`.
    let private genRoot (k : int) : Gen<BigInteger> =
        let isRoot (r : BigInteger) : bool =
            BigInteger.Pow(r, 1 <<< k).GetBitLength () <= 53L

        let maxBits = 53 / (1 <<< k) + 1

        gen {
            let! bits = Gen.choose (1, maxBits)
            let! low = genBelowPowerOfTwo (max 0 (bits - 1))
            // The leading bit fixes the length, and the trailing one makes it odd.
            return (BigInteger.One <<< (bits - 1)) ||| low ||| BigInteger.One
        }
        |> Gen.filter isRoot

    /// `case` with `e` drawn so that `x^y` lands near a uniformly drawn binary exponent from well below the subnormals
    /// to well above the overflow threshold, clamped to the `e` at which `x` is a double.
    let private genScaledExactPower (k : int) (root : BigInteger) (p : int) : Gen<ExactPowerCase> =
        gen {
            let low, high = doubleBaseExponents k root
            let bits = int (BigInteger.Pow(root, p).GetBitLength ())
            let! target = Gen.choose (-1400, 1350)
            let! jitter = Gen.choose (-1, 1)
            let e = int (floor (float (target - bits) / float p)) + jitter

            return
                {
                    K = k
                    Root = root
                    P = p
                    E = max low (min high e)
                }
        }

    /// Exact powers of roots across `k` from 1 to 7 and odd `p` up to 41, so past both of `exactPowerOfRoot`'s bounds,
    /// with a third drawn from `binary64ExactMidpoints` at a uniformly drawn scale at which each is still a midpoint.
    let private genExactPowerCase : Gen<ExactPowerCase> =
        let general =
            gen {
                let! k = Gen.choose (1, 7)
                let! root = genRoot k
                let! p = Gen.choose (0, 20) |> Gen.map (fun i -> 2 * i + 1)
                return! genScaledExactPower k root p
            }

        let midpoint =
            gen {
                let! case = Gen.elements (binary64ExactMidpoints.Force ())

                if case.E <> 0 then
                    // A subnormal midpoint, at the one scale that makes it one.
                    return case
                else

                let low, high = doubleBaseExponents case.K case.Root
                // `r^p` has 54 bits; keep `r^p 2^(p e)` between 2^-1022 and 2^1024, where it is a normal midpoint.
                let low = max low (int (ceil (float (-1022 - 53) / float case.P)))
                let high = min high (int (floor (float (1024 - 54) / float case.P)))
                let! e = Gen.frequency [ 3, Gen.choose (low, high) ; 1, Gen.elements [ low ; high ] ]

                return
                    { case with
                        E = e
                    }
            }

        Gen.frequency [ 2, general ; 1, midpoint ]

    [<RequireQualifiedAccess>]
    type private ExactPowerRegion =
        | Representable
        | Midpoint
        | Inexact
        | Overflow
        | Underflow
        | PastBound
        | RootLevel of int

    let private classifyExactPower (case : ExactPowerCase) : ExactPowerRegion list =
        let c, ce = exactPowerValue case
        let bits = int (c.GetBitLength ())
        let top = bits - 1 + ce

        let region =
            if top >= 1024 then
                ExactPowerRegion.Overflow
            elif top < -1075 then
                ExactPowerRegion.Underflow
            elif bits = 54 && top >= -1022 then
                ExactPowerRegion.Midpoint
            elif ce = -1075 && bits <= 53 then
                ExactPowerRegion.Midpoint
            elif bits <= 53 && ce >= -1074 then
                ExactPowerRegion.Representable
            else
                ExactPowerRegion.Inexact

        [
            region
            ExactPowerRegion.RootLevel case.K
            if case.K > 5 || case.P > 33 then
                ExactPowerRegion.PastBound
        ]

    [<Test>]
    let ``pow is correctly rounded on exact powers of roots`` () : unit =
        let property (cover : ExactPowerRegion -> unit) (case : ExactPowerCase) : bool =
            classifyExactPower case |> List.iter cover
            (powMisroundingOn case).IsNone

        let coverage =
            CoverageSample.check roundingConfig (Arb.fromGen genExactPowerCase) property

        requireCoverage
            coverage
            [
                ExactPowerRegion.Representable, 100
                ExactPowerRegion.Midpoint, 200
                ExactPowerRegion.Inexact, 100
                ExactPowerRegion.Overflow, 40
                ExactPowerRegion.Underflow, 40
                ExactPowerRegion.PastBound, 100
                ExactPowerRegion.RootLevel 1, 100
                ExactPowerRegion.RootLevel 2, 100
                ExactPowerRegion.RootLevel 3, 100
                ExactPowerRegion.RootLevel 4, 100
                ExactPowerRegion.RootLevel 5, 100
                ExactPowerRegion.RootLevel 6, 40
                ExactPowerRegion.RootLevel 7, 40
            ]

    [<Test>]
    let ``pow of a negative base at a non-integer exponent is NaN, even where the magnitude is exact`` () : unit =
        // C17 F.10.4.4: pow(x, y) for finite x < 0 and finite non-integer y is a domain error.
        let property (case : ExactPowerCase) : bool =
            let result =
                DeterministicMath.pow (-(exactPowerBase case)) (exactPowerExponent case)

            BitConverter.DoubleToUInt64Bits result = 0x7FF8000000000000UL

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genExactPowerCase) property)

    /// A positive finite `v` as `(n, e)` with `v = n * 2^e` and `n` odd.
    let private oddPart (v : float) : BigInteger * int =
        let mantissa, exponent = DeterministicMath.decompose v
        let zeros = int (BigInteger.TrailingZeroCount mantissa)
        mantissa >>> zeros, exponent + zeros

    /// What `exactPowerOfRoot` must answer, decided without `DeterministicMath.integerSqrt`: the exact `x^y` when `x` and
    /// `y` are positive and finite, `y = p / 2^k` with `p` odd, at most 33, and `1 <= k <= 5`, and `x`'s odd part is a
    /// perfect `2^k`-th power and its binary exponent a multiple of `2^k`.
    let private expectedExactPowerOfRoot (x : float) (y : float) : (BigInteger * int) option =
        if not (Double.IsFinite x && Double.IsFinite y && x > 0.0 && y > 0.0) then
            None
        else

        let p, yExponent = oddPart y
        let k = -yExponent

        if k < 1 || k > 5 || p > BigInteger 33 then
            None
        else

        let m, a = oddPart x
        let twoK = 1 <<< k
        let root = integerRootFloor m twoK

        if BigInteger.Pow (root, twoK) <> m || ((a % twoK) + twoK) % twoK <> 0 then
            None
        else
            Some (BigInteger.Pow (root, int p), int p * (a / twoK))

    /// Inputs to `exactPowerOfRoot`: exact powers of roots, each kept or perturbed so that it is not one, by a ulp of
    /// `x` or of `y`, by a factor of 2 in `x`, or by a different `k`; and random positive doubles.
    let private genExactPowerOfRootInput : Gen<float * float> =
        let fromCase =
            gen {
                let! case = genExactPowerCase
                let x = exactPowerBase case
                let y = exactPowerExponent case

                return!
                    Gen.frequency
                        [
                            4, Gen.constant (x, y)
                            1, Gen.constant (Math.BitIncrement x, y)
                            1, Gen.constant (Math.BitDecrement x, y)
                            1, Gen.constant (x * 2.0, y)
                            1, Gen.constant (x, Math.BitIncrement y)
                            1, Gen.constant (x, y / 2.0)
                            1, Gen.constant (x, y * 2.0)
                        ]
            }

        Gen.frequency [ 6, fromCase ; 1, Gen.zip genPositiveFiniteDouble genPositiveFiniteDouble ]

    [<RequireQualifiedAccess>]
    type private ExactPowerOfRootAnswer =
        | Found of k : int
        | NotFound

    [<Test>]
    let ``exactPowerOfRoot finds exactly the exact powers of roots within its bounds`` () : unit =
        let property (cover : ExactPowerOfRootAnswer -> unit) (x : float, y : float) : bool =
            let expected = expectedExactPowerOfRoot x y

            match expected with
            | Some _ -> cover (ExactPowerOfRootAnswer.Found (-(snd (oddPart y))))
            | None -> cover ExactPowerOfRootAnswer.NotFound

            match expected, DeterministicMath.exactPowerOfRoot x y with
            | None, None -> true
            | Some expected, Some actual -> compareDyadic expected actual = 0
            | _ -> false

        let coverage =
            CoverageSample.check roundingConfig (Arb.fromGen genExactPowerOfRootInput) property

        requireCoverage
            coverage
            [
                ExactPowerOfRootAnswer.Found 1, 100
                ExactPowerOfRootAnswer.Found 2, 40
                ExactPowerOfRootAnswer.Found 3, 25
                ExactPowerOfRootAnswer.Found 4, 25
                ExactPowerOfRootAnswer.Found 5, 25
                ExactPowerOfRootAnswer.NotFound, 400
            ]

    [<Test>]
    let ``exactPowerOfRoot finds every exact midpoint`` () : unit =
        let cases = binary64ExactMidpoints.Force ()

        cases
        |> List.choose (fun case ->
            let x = exactPowerBase case
            let y = exactPowerExponent case

            match DeterministicMath.exactPowerOfRoot x y with
            | Some actual when compareDyadic (exactPowerValue case) actual = 0 -> None
            | answer -> Some $"exactPowerOfRoot(%.17g{x}, %.17g{y}) = %A{answer}"
        )
        |> reportSomeFailures cases.Length

    [<Test>]
    let ``pi agrees with its published decimal expansion`` () : unit =
        // `DeterministicMath` computes pi from Machin's formula rather than transcribing it,
        // so this is the one place the result is checked against an outside source. Sixty
        // digits is far more than the double-precision answers need and is enough to catch
        // any wrong arctangent coefficient, which would show up within the first few.
        let digits =
            (DeterministicMath.pi * BigInteger.Pow (BigInteger 10, 60))
            >>> DeterministicMath.piBits

        digits
        |> shouldEqual (BigInteger.Parse "3141592653589793238462643383279502884197169399375105820974944")

    /// Number of fractional bits the reference implementation below carries. Enough that
    /// even the most cancellation-prone double leaves it several hundred significant bits:
    /// an argument as large as 2^1024 consumes 1024 of these in the range reduction.
    let private referenceBits : int = 1400

    let private referenceScale : BigInteger = BigInteger.One <<< referenceBits

    let private referenceMultiply (a : BigInteger) (b : BigInteger) : BigInteger = a * b / referenceScale

    /// `atan(1/n)` at `referenceBits`, by its alternating series.
    let private referenceAtanReciprocal (n : int) : BigInteger =
        let nSquared = BigInteger (n * n)
        let mutable term = referenceScale / BigInteger n
        let mutable acc = BigInteger.Zero
        let mutable k = 0

        while not term.IsZero do
            let contribution = term / BigInteger ((2 * k) + 1)
            acc <- (if k % 2 = 0 then acc + contribution else acc - contribution)
            term <- term / nSquared
            k <- k + 1

        acc

    /// pi by *Euler's* formula, `pi/4 = atan(1/2) + atan(1/3)` — deliberately not the Machin
    /// formula the implementation uses, so that the two are independent evidence rather than
    /// the same arithmetic run twice.
    let private referencePi : BigInteger =
        BigInteger 4 * (referenceAtanReciprocal 2 + referenceAtanReciprocal 3)

    let private referenceTwoPi : BigInteger = referencePi <<< 1

    let private referenceOneOverTwoPi : BigInteger =
        (BigInteger.One <<< (2 * referenceBits)) / referenceTwoPi

    /// An independent cosine: reduce modulo 2 pi and evaluate the cosine series directly on
    /// the result. The implementation instead reduces modulo pi/2 and picks one of four
    /// quadrant formulae, so this reference shares neither the constant, nor the modulus,
    /// nor the quadrant table with what it is checking — a sign error in any of those shows
    /// up here as a gross disagreement rather than a last-bit one.
    let private referenceCos (x : float) : float =
        let mantissa, exponent = DeterministicMath.decompose (abs x)

        let scaled = mantissa * referenceOneOverTwoPi

        let turns =
            if exponent >= 0 then
                scaled <<< exponent
            else
                scaled >>> -exponent

        let k = (turns + (BigInteger.One <<< (referenceBits - 1))) >>> referenceBits
        let reduced = (mantissa <<< (exponent + referenceBits)) - (k * referenceTwoPi)

        // The cosine series converges on the whole of [-pi, pi], which is what reducing
        // modulo a full turn leaves; its intermediate terms peak around e^pi, so it loses
        // about five bits to cancellation and keeps the rest.
        let reducedSquared = referenceMultiply reduced reduced
        let mutable term = referenceScale
        let mutable acc = BigInteger.Zero
        let mutable j = 0

        while not term.IsZero do
            acc <- acc + term
            term <- -(referenceMultiply term reducedSquared) / BigInteger ((j + 1) * (j + 2))
            j <- j + 2

        DeterministicMath.roundToDouble acc -referenceBits

    [<Test>]
    let ``the two independently computed pis agree`` () : unit =
        // Machin's formula against Euler's. They are computed to different precisions, so
        // compare the top 1300 bits, which is well inside both.
        let machin = DeterministicMath.pi <<< (referenceBits - DeterministicMath.piBits)

        BigInteger.Abs (machin - referencePi) >>> (referenceBits - 1300)
        |> shouldEqual BigInteger.Zero

    [<Test>]
    let ``cos matches an independently computed reference`` () : unit =
        // The real specification of `cos`: bit-for-bit equality with a reference accurate to
        // several hundred bits. Both are correctly rounded far beyond a double's 53 bits, so
        // they can only differ if the true value lies within ~2^-190 of a midpoint, which no
        // draw is expected to hit.
        let property (x : float) : bool =
            let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.cos x)
            actual = BitConverter.DoubleToUInt64Bits (referenceCos x)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    [<Test>]
    let ``cos agrees with the host libm to within one ulp`` () : unit =
        // As with `pow`: a coarse sanity check rather than a specification, since the host's
        // `cos` is not correctly rounded and PawPrint deliberately does not inherit it. On a
        // sample of 1500 random doubles the two differed on 29, always by exactly one ulp,
        // and on every one of those the exact value (computed to 1400 bits) was nearer to
        // PawPrint's answer — 0.4996 ulp at worst, against 0.5004 to 0.6206 for the host.
        let property (x : float) : bool =
            ulpDistance (DeterministicMath.cos x) (Math.Cos x) <= 1.0

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    [<Test>]
    let ``cos is even`` () : unit =
        // Not merely a property of the real cosine that a good approximation inherits: IEEE
        // 754-2019 clause 9.2 requires it of the operation, for every rounding attribute and
        // over the whole domain. So this must hold exactly rather than to within a rounding —
        // which it does, because the reduction takes |x|.
        let property (x : float) : bool =
            let atX = BitConverter.DoubleToUInt64Bits (DeterministicMath.cos x)
            atX = BitConverter.DoubleToUInt64Bits (DeterministicMath.cos -x)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    [<Test>]
    let ``cos stays within the unit interval`` () : unit =
        let property (x : float) : bool =
            let result = DeterministicMath.cos x
            result >= -1.0 && result <= 1.0

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    [<Test>]
    let ``cos is a pure function of its argument`` () : unit =
        let property (x : float) : bool =
            let first = BitConverter.DoubleToUInt64Bits (DeterministicMath.cos x)
            first = BitConverter.DoubleToUInt64Bits (DeterministicMath.cos x)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    /// The number of significant bits a reduced argument retains: `r` is below 1, so its bit
    /// length as a fixed-point value at `fractionBits` places is exactly that count.
    let private reducedArgumentBits (x : float) : int =
        let _, r = DeterministicMath.reduceModuloQuarterTurn x
        int ((BigInteger.Abs r).GetBitLength ())

    [<Test>]
    let ``the reduction clears its precision floor by a wide margin`` () : unit =
        // `cos` answers ±sin(r) in the odd quadrants, where the result is proportional to `r`
        // itself, so the accuracy of the answer there is the accuracy of `r` — and `r` is a
        // difference of two nearly equal quantities. `cos` asserts that at least 128
        // significant bits survive; this measures how much room that assertion actually has.
        //
        // Kahan's witness for binary64 range reduction is the double nearest an odd multiple
        // of pi/2 over the whole range. It survives with about 195 bits, so the assertion is
        // roughly 67 bits away from firing on the worst input anyone has found.
        let kahansWitness =
            DeterministicMath.roundToDouble (BigInteger 6381956970095103L) 797

        // Confirm it really is a hard case before drawing any conclusion from it passing.
        let witnessBits = reducedArgumentBits kahansWitness
        witnessBits |> shouldBeSmallerThan 200
        witnessBits |> shouldBeGreaterThan 128

        // And sweep the near-multiples of pi/2 that a program is actually likely to produce.
        let sweptWorst =
            seq { 1..20000 }
            |> Seq.map (fun k -> float k * 1.5707963267948966)
            |> Seq.filter (fun x ->
                let quadrant, _ = DeterministicMath.reduceModuloQuarterTurn x
                quadrant % 2 = 1
            )
            |> Seq.map reducedArgumentBits
            |> Seq.min

        sweptWorst |> shouldBeGreaterThan 128

    /// The IEEE 754 / C99 `cos` special cases, as a table of (x, expected bits).
    let private cosSpecialCases : (float * uint64) list =
        let ofBits (bits : uint64) : float = BitConverter.UInt64BitsToDouble bits
        let positiveNaN = 0x7FF8000000000000UL
        let negativeNaN = 0xFFF8000000000000UL
        let one = 0x3FF0000000000000UL

        [
            // cos(±0) is exactly 1, with no rounding involved.
            0.0, one
            -0.0, one
            // So is cos(x) for any x small enough that 1 - x^2/2 rounds back to 1.
            ofBits 0x3E10000000000000UL, one // 2^-30
            // An infinite argument names no point on the circle: a domain error.
            infinity, positiveNaN
            -infinity, positiveNaN
            // A NaN propagates with its payload intact, which IEEE 754-2019 clause 6.2.3
            // recommends; the sign clause 6.3 leaves unspecified, and PawPrint keeps it for
            // consistency with its own `pow`. `Double.NaN` is the *negative* quiet NaN.
            nan, negativeNaN
            ofBits 0x7FF8000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF8000000000123UL, 0xFFF8000000000123UL
            // A *signalling* NaN comes back quieted, again keeping sign and payload.
            ofBits 0x7FF0000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF0000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000001UL, 0x7FF8000000000001UL
        ]

    [<Test>]
    let ``cos matches the IEEE 754 special cases`` () : unit =
        cosSpecialCases
        |> List.choose (fun (x, expected) ->
            let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.cos x)

            if actual = expected then
                None
            else
                Some $"cos(%.17g{x}): expected bits %016x{expected}, got %016x{actual}"
        )
        |> reportFailures

    /// The rows of `cosSpecialCases` on which the host is allowed to disagree, with the one
    /// other answer it may give. Every row here is a NaN payload or sign, which IEEE 754
    /// leaves to the implementation; the finite rows admit no alternative.
    let private cosHostAlternatives : Map<uint64, uint64> =
        let positiveNaN = 0x7FF8000000000000UL
        let negativeNaN = 0xFFF8000000000000UL

        [
            // The payload of a *freshly generated* NaN is the hardware's: x86 produces the
            // negative quiet NaN and Arm the positive one, and glibc reaches this case
            // through an arithmetic operation on the infinity rather than by naming a bit
            // pattern. macOS/Arm gives the positive one this table specifies.
            BitConverter.DoubleToUInt64Bits infinity, negativeNaN
            BitConverter.DoubleToUInt64Bits -infinity, negativeNaN
            // macOS/Arm's `cos` clears the sign of a NaN argument rather than propagating it.
            // Clause 6.3 does not specify the sign of a NaN result, so both conform; the
            // payload survives either way, so the alternative differs from the specified
            // answer only in the sign bit.
            0xFFF8000000000000UL, positiveNaN
            0xFFF8000000000123UL, 0x7FF8000000000123UL
            0xFFF0000000000123UL, 0x7FF8000000000123UL
        ]
        |> Map.ofList

    [<Test>]
    let ``the host agrees about the cos special cases`` () : unit =
        cosSpecialCases
        |> List.choose (fun (x, expected) ->
            let host = BitConverter.DoubleToUInt64Bits (Math.Cos x)
            let key = BitConverter.DoubleToUInt64Bits x

            let permitted =
                match Map.tryFind key cosHostAlternatives with
                | None -> [ expected ]
                | Some alternative -> [ expected ; alternative ]

            if List.contains host permitted then
                None
            else

            let permitted = permitted |> List.map (sprintf "%016x") |> String.concat " or "

            Some $"host cos(%.17g{x}): expected bits {permitted}, got %016x{host}"
        )
        |> reportFailures

    /// An independent sine, built the same way `referenceCos` is: reduce modulo 2 pi against
    /// Euler's pi and evaluate the sine series directly on the result, sharing neither the
    /// constant, nor the modulus, nor the quadrant table with the implementation.
    ///
    /// This stays valid all the way down to `Double.Epsilon`, because it carries the reduced
    /// argument at `referenceBits` fractional bits without ever narrowing it — which is what
    /// lets it act as the oracle for the implementation's small-argument shortcut as well as
    /// for the series.
    let private referenceSin (x : float) : float =
        let mantissa, exponent = DeterministicMath.decompose (abs x)

        let scaled = mantissa * referenceOneOverTwoPi

        let turns =
            if exponent >= 0 then
                scaled <<< exponent
            else
                scaled >>> -exponent

        let k = (turns + (BigInteger.One <<< (referenceBits - 1))) >>> referenceBits
        let reduced = (mantissa <<< (exponent + referenceBits)) - (k * referenceTwoPi)

        // As in `referenceCos`, the series converges on the whole of [-pi, pi]. Its worst
        // cancellation is at an argument near ±pi, where the terms peak around pi^3/6 and the
        // sum comes back near 2^-53: about 55 bits lost out of `referenceBits`.
        let reducedSquared = referenceMultiply reduced reduced
        let mutable term = reduced
        let mutable acc = BigInteger.Zero
        let mutable j = 1

        while not term.IsZero do
            acc <- acc + term
            term <- -(referenceMultiply term reducedSquared) / BigInteger ((j + 1) * (j + 2))
            j <- j + 2

        let magnitude = DeterministicMath.roundToDouble acc -referenceBits

        // The reduction above took |x|; sine is odd, and `Double.IsNegative` rather than
        // `< 0.0` so that the sign of a zero survives.
        if Double.IsNegative x then -magnitude else magnitude

    [<Test>]
    let ``sin matches an independently computed reference`` () : unit =
        // The real specification of `sin`, as `cos` has above: bit-for-bit equality with a
        // reference accurate to several hundred bits.
        let property (x : float) : bool =
            let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.sin x)
            actual = BitConverter.DoubleToUInt64Bits (referenceSin x)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    [<Test>]
    let ``sin agrees with the host libm to within one ulp`` () : unit =
        // A sanity check rather than a specification: the host's `sin` is not correctly
        // rounded either, so where the two disagree it is PawPrint that is expected to be
        // right, and `sin matches an independently computed reference` is what says so.
        // Measured on a sample of 1500 random doubles, the two differed on 25, always by
        // exactly one ulp, and on every one of those the exact value (computed to 1400 bits)
        // was nearer to PawPrint's answer — 0.4996 ulp at worst, against 0.5004 to 0.6554
        // for the host.
        let property (x : float) : bool =
            ulpDistance (DeterministicMath.sin x) (Math.Sin x) <= 1.0

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    [<Test>]
    let ``sin is odd`` () : unit =
        // IEEE 754-2019 clause 9.2 requires this of the operation, not merely of the real
        // sine: "For operations f defined by odd mathematical functions, f(-x) is -f(x) for
        // roundTiesToEven, roundTiesToAway, and roundTowardZero for their entire domain and
        // range." Note the narrower scope than the evenness rule `cos is even` asserts, which
        // holds for every rounding attribute; under the directed roundings an odd function
        // need not be exactly odd. We round ties to even throughout, so it binds here.
        //
        // It holds exactly rather than to within a rounding because the reduction takes |x|
        // and the sign is reapplied to the result.
        let property (x : float) : bool =
            let atMinusX = BitConverter.DoubleToUInt64Bits (DeterministicMath.sin -x)
            atMinusX = BitConverter.DoubleToUInt64Bits (-(DeterministicMath.sin x))

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    [<Test>]
    let ``sin stays within the unit interval`` () : unit =
        let property (x : float) : bool =
            let result = DeterministicMath.sin x
            result >= -1.0 && result <= 1.0

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    [<Test>]
    let ``sin is a pure function of its argument`` () : unit =
        let property (x : float) : bool =
            let first = BitConverter.DoubleToUInt64Bits (DeterministicMath.sin x)
            first = BitConverter.DoubleToUInt64Bits (DeterministicMath.sin x)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    [<Test>]
    let ``sin and cos satisfy the Pythagorean identity`` () : unit =
        // The one check that ties the two quadrant tables to each other. `sin` and `cos` read
        // the same reduction and the same series, differing only in which residues call for
        // the sine and which of them negate; rotating one table relative to the other leaves
        // both functions individually plausible — still bounded, still the right parity — but
        // breaks this immediately.
        //
        // Both operands are correctly rounded, so the two squarings and the addition are the
        // only error: a few ulps of 1, far inside this bound.
        let property (x : float) : bool =
            let s = DeterministicMath.sin x
            let c = DeterministicMath.cos x
            abs ((s * s) + (c * c) - 1.0) < 1e-15

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    /// A double whose magnitude is below 2^-27, spanning the subnormals up to the largest
    /// octave on which `sin x` is exactly `x`. Biased exponent 995 is the octave
    /// [2^-28, 2^-27), so every draw is strictly below the bound.
    let private genTinyDouble : Gen<float> =
        gen {
            let! sign = Gen.elements [ 0UL ; 1UL ]
            let! biasedExponent = Gen.choose (0, 995)
            let! fraction = Gen.choose64 (0L, 0xF_FFFF_FFFF_FFFFL)

            return
                BitConverter.UInt64BitsToDouble ((sign <<< 63) ||| (uint64 biasedExponent <<< 52) ||| uint64 fraction)
        }

    [<Test>]
    let ``sin returns its argument unchanged on the octaves where that is correct`` () : unit =
        // `sin x` differs from `x` in binary64 only once `x^3/6` reaches half an ulp of `x`,
        // i.e. once |x| exceeds about 2^-25.2; below that the correctly rounded answer is the
        // argument itself.
        //
        // This range straddles `smallArgumentThreshold`, which is 2^-128: draws above it go
        // through the reduction and the series, draws below it take the shortcut. So this is
        // simultaneously the specification of the shortcut and the evidence that the
        // threshold sits a hundred octaves inside the region where the shortcut is valid,
        // rather than at the edge of it.
        let property (x : float) : bool =
            BitConverter.DoubleToUInt64Bits (DeterministicMath.sin x) = BitConverter.DoubleToUInt64Bits x

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genTinyDouble) property)

    [<Test>]
    let ``the small-argument shortcut agrees with the series across the boundary`` () : unit =
        // The two doubles either side of `smallArgumentThreshold` take different code paths
        // and must not disagree. The one at the threshold is the hardest input the series is
        // ever asked for: its reduced argument has exactly `reducedArgumentFloor` significant
        // bits, so it is the point at which the floor assertion is closest to firing.
        let threshold =
            DeterministicMath.roundToDouble
                BigInteger.One
                (DeterministicMath.reducedArgumentFloor - DeterministicMath.fractionBits)

        let below = Math.BitDecrement threshold

        [ below, "below" ; threshold, "at" ; Math.BitIncrement threshold, "above" ]
        |> List.collect (fun (x, where) ->
            let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.sin x)

            [
                if actual <> BitConverter.DoubleToUInt64Bits x then
                    yield
                        $"sin(%.17g{x}), %s{where} the threshold: expected the argument back, got %.17g{DeterministicMath.sin x}"
                if actual <> BitConverter.DoubleToUInt64Bits (referenceSin x) then
                    yield
                        $"sin(%.17g{x}), %s{where} the threshold: got bits %016x{actual}, reference says %016x{BitConverter.DoubleToUInt64Bits (referenceSin x)}"
            ]
        )
        |> reportFailures

    /// The IEEE 754 / C99 `sin` special cases, as a table of (x, expected bits).
    let private sinSpecialCases : (float * uint64) list =
        let ofBits (bits : uint64) : float = BitConverter.UInt64BitsToDouble bits
        let positiveNaN = 0x7FF8000000000000UL
        let negativeNaN = 0xFFF8000000000000UL
        let positiveZero = 0x0000000000000000UL
        let negativeZero = 0x8000000000000000UL

        [
            // IEEE 754-2019 clause 9.2.1: "For the operations sin, tan, ... f(+0) is +0 and
            // f(-0) is -0 with no exception." So the sign of a zero is specified, unlike the
            // sign of a NaN below.
            0.0, positiveZero
            -0.0, negativeZero
            // sin(x) is exactly x for any x small enough that x - x^3/6 rounds back to x.
            ofBits 0x3E10000000000000UL, 0x3E10000000000000UL // 2^-30
            ofBits 0xBE10000000000000UL, 0xBE10000000000000UL // -2^-30
            // An infinite argument names no point on the circle: a domain error.
            infinity, positiveNaN
            -infinity, positiveNaN
            // A NaN propagates with its payload intact, which IEEE 754-2019 clause 6.2.3
            // recommends; the sign clause 6.3 leaves unspecified, and PawPrint keeps it for
            // consistency with its own `pow` and `cos`. `Double.NaN` is the *negative* quiet
            // NaN.
            nan, negativeNaN
            ofBits 0x7FF8000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF8000000000123UL, 0xFFF8000000000123UL
            // A *signalling* NaN comes back quieted, again keeping sign and payload.
            ofBits 0x7FF0000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF0000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000001UL, 0x7FF8000000000001UL
        ]

    [<Test>]
    let ``sin matches the IEEE 754 special cases`` () : unit =
        sinSpecialCases
        |> List.choose (fun (x, expected) ->
            let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.sin x)

            if actual = expected then
                None
            else
                Some $"sin(%.17g{x}): expected bits %016x{expected}, got %016x{actual}"
        )
        |> reportFailures

    /// The rows of `sinSpecialCases` on which the host is allowed to disagree, with the one
    /// other answer it may give. As with `cos`, every row here is a NaN payload or sign; the
    /// zeros and the finite rows admit no alternative, because clause 9.2.1 fixes them.
    let private sinHostAlternatives : Map<uint64, uint64> =
        let positiveNaN = 0x7FF8000000000000UL
        let negativeNaN = 0xFFF8000000000000UL

        [
            // The payload of a *freshly generated* NaN is the hardware's: x86 produces the
            // negative quiet NaN and Arm the positive one.
            BitConverter.DoubleToUInt64Bits infinity, negativeNaN
            BitConverter.DoubleToUInt64Bits -infinity, negativeNaN
            // macOS/Arm's libm clears the sign of a NaN argument rather than propagating it.
            0xFFF8000000000000UL, positiveNaN
            0xFFF8000000000123UL, 0x7FF8000000000123UL
            0xFFF0000000000123UL, 0x7FF8000000000123UL
        ]
        |> Map.ofList

    [<Test>]
    let ``the host agrees about the sin special cases`` () : unit =
        sinSpecialCases
        |> List.choose (fun (x, expected) ->
            let host = BitConverter.DoubleToUInt64Bits (Math.Sin x)
            let key = BitConverter.DoubleToUInt64Bits x

            let permitted =
                match Map.tryFind key sinHostAlternatives with
                | None -> [ expected ]
                | Some alternative -> [ expected ; alternative ]

            if List.contains host permitted then
                None
            else

            let permitted = permitted |> List.map (sprintf "%016x") |> String.concat " or "

            Some $"host sin(%.17g{x}): expected bits {permitted}, got %016x{host}"
        )
        |> reportFailures

    /// `x` written exactly as an integer count of `2^exponent`. Every double is a dyadic
    /// rational, so this is lossless as long as `exponent` is at or below the exponent of the
    /// smallest subnormal.
    let private atExponent (exponent : int) (x : float) : BigInteger =
        let mantissa, ownExponent = DeterministicMath.decompose x
        mantissa <<< (ownExponent - exponent)

    /// Whether `r` really is the double nearest to the exact square root of `x`, decided
    /// without reference to any other square-root implementation: `r` is nearest exactly when
    /// `x` lies between the squares of the two midpoints bracketing `r`. Everything in sight
    /// is a dyadic rational, so `BigInteger` settles it exactly.
    ///
    /// The comparisons are non-strict at both ends, which would admit either neighbour at a
    /// tie — but no tie exists to admit. One would need the exact square root of a double to
    /// be an odd 54-bit value, whose square has 107 significant bits and so is not a double.
    let private isCorrectlyRoundedSqrt (x : float) (r : float) : bool =
        // One octave below the smallest subnormal, so that doubling a midpoint (see below)
        // cannot run out of room at the bottom either.
        let fixedPoint = -1080
        let asFixed = atExponent fixedPoint

        // Twice each midpoint, which keeps the arithmetic in integers with no division.
        let twiceLower = asFixed r + asFixed (Math.BitDecrement r)
        let twiceUpper = asFixed r + asFixed (Math.BitIncrement r)

        // `twiceLower^2 <= 4x <= twiceUpper^2`, with `4x` carried at the squared scale.
        let fourX = asFixed x <<< (2 - fixedPoint)

        twiceLower * twiceLower <= fourX && fourX <= twiceUpper * twiceUpper

    /// Wide `BigInteger`s spanning many bit lengths: the Newton iteration below derives its
    /// starting point from the bit length, so that is the axis worth varying.
    let private genWideInteger : Gen<BigInteger> =
        gen {
            let! shift = Gen.choose (0, 400)
            let! seed = Gen.choose64 (0L, Int64.MaxValue)
            let! low = Gen.choose64 (0L, Int64.MaxValue)
            return ((BigInteger seed) <<< shift) + BigInteger low
        }

    [<Test>]
    let ``integerSqrt brackets its argument`` () : unit =
        // The defining property, and the only thing `sqrt` assumes of it.
        let property (n : BigInteger) : bool =
            let r = DeterministicMath.integerSqrt n
            r * r <= n && n < (r + BigInteger.One) * (r + BigInteger.One)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genWideInteger) property)

    [<Test>]
    let ``integerSqrt is exact on squares`` () : unit =
        // Perfect squares are where the bracket above is tightest, and they are the inputs on
        // which `sqrt`'s sticky bit has to come out zero. A random draw almost never hits one.
        let property (r : BigInteger) : bool =
            DeterministicMath.integerSqrt (r * r) = r

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genWideInteger) property)

    /// Doubles whose exponent leaves room to square them without overflowing or reaching the
    /// subnormals, where the squaring below would lose bits of its own.
    let private genSquarableDouble : Gen<float> =
        gen {
            let! biasedExponent = Gen.choose (1023 - 500, 1023 + 500)
            let! fraction = Gen.choose64 (0L, 0xF_FFFF_FFFF_FFFFL)
            return BitConverter.UInt64BitsToDouble ((uint64 biasedExponent <<< 52) ||| uint64 fraction)
        }

    /// Arguments whose exact square root sits within about a quarter of an ulp of a midpoint
    /// between two representable results — near enough that which way the answer goes is
    /// decided by bits a uniform draw leaves nowhere near the boundary.
    ///
    /// These are constructed rather than searched for. The midpoint `m` between a double and
    /// its successor is exactly representable in 54 bits, so `m^2` is exact in `BigInteger`,
    /// and the double nearest `m^2` has a square root within a relative 2^-54 of `m`.
    ///
    /// A quarter of an ulp is as close as this construction gets, which is *not* close enough
    /// to make the discarded remainder decide the answer — that needs 2^-91, and is what the
    /// constructive test below is for. This generator covers the surrounding regime instead:
    /// every draw exercises the rounding boundary itself, where a uniform draw lands within a
    /// quarter-ulp of it about one time in two million.
    let private genNearMidpointSquare : Gen<float> =
        genSquarableDouble
        |> Gen.map (fun r ->
            let fixedPoint = -1080

            let twiceMidpoint =
                atExponent fixedPoint r + atExponent fixedPoint (Math.BitIncrement r)

            // Squaring twice the midpoint gives 4 m^2, hence the compensating -2 below.
            DeterministicMath.roundToDouble (twiceMidpoint * twiceMidpoint) ((2 * fixedPoint) - 2)
        )

    /// Whether the exact integer `v` is a double: at most 53 significant bits, however many
    /// trailing zeros it takes to get there.
    let private isExactlyRepresentable (v : BigInteger) : bool =
        let bitLength = int (v.GetBitLength ())
        bitLength <= 53 || ((v >>> (bitLength - 53)) <<< (bitLength - 53)) = v

    /// An `m` with `m * m = target` modulo 2^`bits`, found by lifting one bit at a time. Every
    /// odd square is 1 modulo 8, and conversely any `target` that is 1 modulo 8 has such an
    /// `m`; each new bit of the answer is then forced, so the lift never has to backtrack.
    let private squareRootModuloPowerOfTwo (bits : int) (target : BigInteger) : BigInteger =
        let mutable m = BigInteger.One

        for k in 3..bits do
            let modulus = BigInteger.One <<< k

            if (((m * m) - target) % modulus + modulus) % modulus <> BigInteger.Zero then
                m <- m + (BigInteger.One <<< (k - 2))

        m

    [<Test>]
    let ``sqrt rounds correctly where the remainder alone decides the answer`` () : unit =
        // The one input class that random draws cannot reach, and the reason `sqrt` carries a
        // sticky bit rather than just rounding its truncated integer root.
        //
        // The integer root is taken to 128 guard bits, so for a normal argument it agrees with
        // the true root to 38 bits below the last one the answer keeps. Only when *all* 38 of
        // those bits read 1000...0 -- the true root sitting just above the midpoint between two
        // doubles, by less than 2^-91 relative -- does the discarded remainder change the
        // answer: with it the value is above the midpoint and rounds up, without it the value
        // is exactly on the midpoint and ties to even. That is about one double in 2^37, so a
        // uniform search finds none: 400 000 random arguments produced no disagreement at all,
        // and neither did the quarter-ulp generator above.
        //
        // These are constructed instead. Take an odd 54-bit `m`, which is exactly a midpoint
        // between two representable results, and ask for `m * m` to sit just *below* a double:
        // that is `m^2 = -c (mod 2^54)` for a small `c`, which the bitwise lift above solves
        // whenever `-c` is 1 modulo 8. Then `x = m^2 + c` is exactly a double, and its root
        // exceeds the midpoint `m` by about `c / 2m`, which for the `c` below is between 2^-104
        // and 2^-100 in relative terms -- nine octaves or more inside the 2^-91 window where
        // the remainder decides.
        //
        // Every such `x` lands on an even exponent by construction, so this says nothing about
        // the parity adjustment; the general properties above cover that.
        let constructed =
            [ 7..8..199 ]
            |> List.collect (fun c ->
                let modulus = BigInteger.One <<< 54
                let root = squareRootModuloPowerOfTwo 54 (modulus - BigInteger c)

                // `m` and `m + 2^53` are both solutions modulo 2^54; a midpoint needs the one
                // that is odd and has 54 bits.
                [ root ; root + (BigInteger.One <<< 53) ]
                |> List.filter (fun m -> not m.IsEven && m > (BigInteger.One <<< 53) && m < modulus)
                |> List.map (fun m -> c, m, (m * m) + BigInteger c)
            )
            // Not every `m` the lift produces yields a *double*: `m^2 + c` is a multiple of
            // 2^54 by construction, but it also has to fit a 53-bit significand, which needs
            // `m` below 2^53.5 and the quotient even above it. Rows that miss are dropped
            // rather than silently weakening the check, and the count assertion at the end is
            // what stops that from emptying the test.
            |> List.filter (fun (_, _, exact) -> isExactlyRepresentable exact)
            |> List.map (fun (c, m, exact) -> c, m, exact, DeterministicMath.roundToDouble exact 0)

        // The construction is only meaningful if `x` really is `m^2 + c` exactly; a value that
        // had to be rounded would not sit where the argument above says it does.
        constructed
        |> List.choose (fun (c, m, exact, x) ->
            let mantissa, exponent = DeterministicMath.decompose x

            if (mantissa <<< exponent) = exact then
                None
            else
                Some $"the constructed argument for c = %i{c}, m = %O{m} is not exactly representable"
        )
        |> reportFailures

        constructed
        |> List.choose (fun (c, m, _, x) ->
            let actual = DeterministicMath.sqrt x
            let host = Math.Sqrt x

            if
                isCorrectlyRoundedSqrt x actual
                && BitConverter.DoubleToUInt64Bits actual = BitConverter.DoubleToUInt64Bits host
            then
                None
            else
                Some
                    $"sqrt of the constructed argument for c = %i{c}, m = %O{m} (%.17g{x}): got %016x{BitConverter.DoubleToUInt64Bits actual}, host %016x{BitConverter.DoubleToUInt64Bits host}"
        )
        |> reportFailures

        // Guards against the construction quietly producing nothing to check. Nineteen of the
        // twenty-five rows above survive the filter as this is written.
        if List.length constructed < 8 then
            failwith $"the near-tie construction produced only %i{List.length constructed} arguments to check"

    [<Test>]
    let ``sqrt is correctly rounded where the answer is nearly a tie`` () : unit =
        // Checked twice over: against the exact predicate, and against the host, which must
        // resolve these the same way for the same reason.
        let property (x : float) : bool =
            let root = DeterministicMath.sqrt x

            isCorrectlyRoundedSqrt x root
            && BitConverter.DoubleToUInt64Bits root = BitConverter.DoubleToUInt64Bits (Math.Sqrt x)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genNearMidpointSquare) property)

    [<Test>]
    let ``sqrt is correctly rounded`` () : unit =
        // Not "to within an ulp", as the corresponding pow, sin and cos properties have to
        // say. IEEE 754 clause 5.4.1 makes squareRoot a *required* operation and requires it
        // to be correctly rounded, so this is exact — and it is checked against an exact
        // predicate rather than against another implementation.
        let property (x : float) : bool =
            isCorrectlyRoundedSqrt x (DeterministicMath.sqrt x)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genPositiveFiniteDouble) property)

    [<Test>]
    let ``sqrt agrees with the host bit-for-bit`` () : unit =
        // The one place in this module where the host is an exact oracle rather than a bound.
        // `pow`, `sin` and `cos` are clause 9.2 operations, which libms round to about
        // 0.5 + epsilon ulp, so their tests can only limit how far the two may drift apart;
        // squareRoot must be correctly rounded and every platform emits a hardware instruction
        // that is, so any disagreement here at all is a bug in one of the two.
        let property (x : float) : bool =
            BitConverter.DoubleToUInt64Bits (DeterministicMath.sqrt x) = BitConverter.DoubleToUInt64Bits (Math.Sqrt x)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genPositiveFiniteDouble) property)

    [<Test>]
    let ``sqrt is exact on squares of exactly representable values`` () : unit =
        // A double with at most 26 significant bits has a square that is still a double, so
        // the root is recoverable exactly and no rounding may intervene. This is the case in
        // which `sqrt`'s sticky bit is zero, which a random draw would essentially never hit.
        let property (significand : int, exponent : int) : bool =
            // Exponents kept well inside the range where the square neither overflows nor
            // reaches the subnormals, since squaring would there lose bits of its own.
            let y = DeterministicMath.roundToDouble (BigInteger significand) exponent
            DeterministicMath.sqrt (y * y) = y

        Check.One (
            propertyConfig,
            Prop.forAll (Arb.fromGen (Gen.zip (Gen.choose (1, (1 <<< 26) - 1)) (Gen.choose (-400, 400)))) property
        )

    [<Test>]
    let ``sqrt inverts squaring to within a rounding`` () : unit =
        // Squaring a general double loses bits, so `sqrt (x * x)` cannot always be `x` — but
        // the true root of the rounded square is within an ulp of `x`, and `sqrt` rounds
        // correctly, so the answer is `x` or one of its immediate neighbours.
        let property (x : float) : bool =
            let squared = x * x

            // A square that overflows, or that lands in the subnormals where squaring
            // discards far more than a rounding, says nothing about `sqrt`.
            if not (Double.IsNormal squared) then
                true
            else
                ulpDistance (DeterministicMath.sqrt squared) x <= 1.0

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genPositiveFiniteDouble) property)

    [<Test>]
    let ``sqrt is monotone`` () : unit =
        // The correct rounding of a monotone function is monotone, so this holds exactly
        // rather than up to an error term.
        let property (a : float, b : float) : bool =
            let smaller, larger = if a <= b then a, b else b, a
            DeterministicMath.sqrt smaller <= DeterministicMath.sqrt larger

        Check.One (
            propertyConfig,
            Prop.forAll (Arb.fromGen (Gen.zip genPositiveFiniteDouble genPositiveFiniteDouble)) property
        )

    [<Test>]
    let ``sqrt is a pure function of its argument`` () : unit =
        let property (x : float) : bool =
            let first = DeterministicMath.sqrt x
            let second = DeterministicMath.sqrt x
            BitConverter.DoubleToUInt64Bits first = BitConverter.DoubleToUInt64Bits second

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    /// `(argument, expected bits)` for the arguments on which IEEE 754 fixes an answer
    /// exactly. Stated in bits so that the sign of a zero and the payload of a NaN are pinned
    /// rather than compared by an equality that ignores them.
    ///
    /// The irrational rows are not transcribed on trust: the test below re-derives that each
    /// one is the correctly rounded root, so a mistyped constant fails whatever `sqrt` does.
    let private sqrtSpecialCases : (float * uint64) list =
        let ofBits (b : uint64) : float = BitConverter.UInt64BitsToDouble b
        let positiveNaN = 0x7FF8000000000000UL

        [
            // Clause 5.4.1: squareRoot(+/-0) is that same zero, and squareRoot(+infinity) is
            // +infinity. Exact, not merely correctly rounded.
            0.0, 0x0000000000000000UL
            -0.0, 0x8000000000000000UL
            infinity, 0x7FF0000000000000UL

            // Every *other* negative argument is outside the domain: invalid operation, and a
            // quiet NaN. -0 above is not, which is why it has to be handled before them.
            -1.0, positiveNaN
            -0.5, positiveNaN
            -Double.Epsilon, positiveNaN
            -infinity, positiveNaN
            Double.MinValue, positiveNaN

            // Roots that are themselves representable: every correctly rounded implementation
            // returns these bit-for-bit, and so must an exact one.
            1.0, 0x3FF0000000000000UL
            4.0, 0x4000000000000000UL
            9.0, 0x4008000000000000UL
            2.25, 0x3FF8000000000000UL
            0.25, 0x3FE0000000000000UL

            // Irrational roots, correctly rounded, including both ends of the range: the
            // smallest subnormal and the largest finite double, where the argument's exponent
            // is furthest from even and the widening in `sqrt` does the most work.
            2.0, 0x3FF6A09E667F3BCDUL
            3.0, 0x3FFBB67AE8584CAAUL
            10.0, 0x40094C583ADA5B53UL
            0.5, 0x3FE6A09E667F3BCDUL
            1e-300, 0x20CA2FE76A3F9475UL
            1e300, 0x5F138D352E5096AFUL
            Double.Epsilon, 0x1E60000000000000UL
            Double.MaxValue, 0x5FEFFFFFFFFFFFFFUL

            // A NaN argument comes back with its payload and sign intact, and quietened if it
            // was signalling. Unlike the NaN *generated* above for a negative argument, this
            // is what both x86 and Arm hardware do, so no host exemption is needed for it.
            ofBits 0x7FF8000000000000UL, 0x7FF8000000000000UL
            ofBits 0xFFF8000000000000UL, 0xFFF8000000000000UL
            ofBits 0x7FF8000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF8000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF0000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000001UL, 0x7FF8000000000001UL
        ]

    [<Test>]
    let ``the sqrt special cases are correctly rounded`` () : unit =
        // Keeps the table above honest independently of `sqrt`: for every row whose argument
        // and expected result are both finite and positive, the expected bits really are the
        // nearest double to the true square root.
        sqrtSpecialCases
        |> List.choose (fun (x, expected) ->
            let result = BitConverter.UInt64BitsToDouble expected

            if
                Double.IsNaN x
                || x <= 0.0
                || Double.IsInfinity x
                || Double.IsNaN result
                || result = 0.0
                || Double.IsInfinity result
            then
                None
            elif isCorrectlyRoundedSqrt x result then
                None
            else
                Some $"the table's sqrt(%.17g{x}) = %016x{expected} is not the correctly rounded root"
        )
        |> reportFailures

    [<Test>]
    let ``sqrt matches the IEEE 754 special cases`` () : unit =
        sqrtSpecialCases
        |> List.choose (fun (x, expected) ->
            let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.sqrt x)

            if actual = expected then
                None
            else
                Some $"sqrt(%.17g{x}): expected bits %016x{expected}, got %016x{actual}"
        )
        |> reportFailures

    /// The rows of `sqrtSpecialCases` on which the host is allowed to disagree, with the one
    /// other answer it may give.
    ///
    /// This map is much shorter than its `pow` and `sin` counterparts, and that is the point:
    /// squareRoot is correctly rounded everywhere, so no *finite* row can appear here. Only
    /// the NaN generated for a negative argument is open, and only in its sign.
    let private sqrtHostAlternatives : Map<uint64, uint64> =
        let negativeNaN = 0xFFF8000000000000UL

        [
            // The payload of a freshly generated NaN is the hardware's: x86's `sqrtsd` yields
            // the negative quiet NaN (the "indefinite" value, which is what `Double.NaN` is)
            // and Arm's `fsqrt` the positive one.
            BitConverter.DoubleToUInt64Bits -1.0, negativeNaN
            BitConverter.DoubleToUInt64Bits -0.5, negativeNaN
            BitConverter.DoubleToUInt64Bits -Double.Epsilon, negativeNaN
            BitConverter.DoubleToUInt64Bits -infinity, negativeNaN
            BitConverter.DoubleToUInt64Bits Double.MinValue, negativeNaN
        ]
        |> Map.ofList

    [<Test>]
    let ``the host agrees about the sqrt special cases`` () : unit =
        sqrtSpecialCases
        |> List.choose (fun (x, expected) ->
            let host = BitConverter.DoubleToUInt64Bits (Math.Sqrt x)
            let key = BitConverter.DoubleToUInt64Bits x

            let permitted =
                match Map.tryFind key sqrtHostAlternatives with
                | None -> [ expected ]
                | Some alternative -> [ expected ; alternative ]

            if List.contains host permitted then
                None
            else

            let permitted = permitted |> List.map (sprintf "%016x") |> String.concat " or "

            Some $"host sqrt(%.17g{x}): expected bits {permitted}, got %016x{host}"
        )
        |> reportFailures

    /// Whether `r` really is the smallest integral value at or above `x`, decided without
    /// reference to any other ceiling implementation: `r` must be an integer, at or above
    /// `x`, and `r - 1` must be strictly below it, so that no smaller integer would have
    /// done. Every double is a dyadic rational, so `BigInteger` settles all three exactly.
    ///
    /// Note what this deliberately does not see: `atExponent` maps both zeros to 0, so the
    /// predicate cannot tell `ceiling(-0.5) = -0` from `+0`. That sign is pinned by the
    /// special-case table and by the bit-for-bit host property instead.
    let private isCeilingOf (x : float) (r : float) : bool =
        // One octave below the smallest subnormal, so that every double is an exact integer
        // count of `2^fixedPoint` and `one` below is representable in the same units.
        let fixedPoint = -1080
        let one = BigInteger.One <<< -fixedPoint

        let xFixed = atExponent fixedPoint x
        let rFixed = atExponent fixedPoint r

        (rFixed % one).IsZero && rFixed >= xFixed && rFixed - one < xFixed

    /// Doubles whose exponent puts them in the only range where `ceiling` has anything to
    /// do: `[1, 2^52)` in magnitude, where a value can have both an integer part and a
    /// fractional one. A uniform draw over the whole exponent range spends about half its
    /// budget on values that are integral already and almost all the rest on values below 1,
    /// leaving roughly one draw in forty for the interesting case.
    let private genFractionalDouble : Gen<float> =
        gen {
            let! sign = Gen.elements [ 0UL ; 1UL ]
            // Biased exponent 1023 is the binade [1, 2); 1074 is [2^51, 2^52), the last one
            // in which a double can be non-integral at all.
            let! biasedExponent = Gen.choose (1023, 1074)
            let! fraction = Gen.choose64 (0L, 0xF_FFFF_FFFF_FFFFL)

            return
                BitConverter.UInt64BitsToDouble ((sign <<< 63) ||| (uint64 biasedExponent <<< 52) ||| uint64 fraction)
        }

    /// Doubles within one ulp of an integer, where the answer turns on whether a single
    /// discarded bit was set — the tightest boundary this function has, and one a uniform
    /// draw over a binade essentially never lands on.
    let private genNearIntegerDouble : Gen<float> =
        gen {
            let! magnitude = Gen.choose64 (0L, (1L <<< 52) - 1L)
            let! sign = Gen.elements [ 1.0 ; -1.0 ]
            let! offset = Gen.elements [ -1 ; 0 ; 1 ]

            let integral = sign * float magnitude

            return
                match offset with
                | -1 -> Math.BitDecrement integral
                | 1 -> Math.BitIncrement integral
                | _ -> integral
        }

    [<Test>]
    let ``ceiling matches its exact definition`` () : unit =
        // Not "to within an ulp", as the pow, sin and cos properties have to say, nor even
        // "correctly rounded", as sqrt's does: `roundToIntegralTowardPositive` is exact, so
        // there is a single right answer and it is checked against the definition itself
        // rather than against another implementation.
        let property (x : float) : bool =
            isCeilingOf x (DeterministicMath.ceiling x)

        for generator in [ genFiniteDouble ; genFractionalDouble ; genNearIntegerDouble ] do
            Check.One (propertyConfig, Prop.forAll (Arb.fromGen generator) property)

    [<Test>]
    let ``ceiling agrees with the host bit-for-bit`` () : unit =
        // As with `sqrt`, the host is an exact oracle here rather than a bound — and more so:
        // `sqrt` must merely be correctly rounded, whereas this operation is exact, so any
        // disagreement at all, including about the sign of a zero, is a bug in one of the two.
        let property (x : float) : bool =
            let actual = DeterministicMath.ceiling x
            BitConverter.DoubleToUInt64Bits actual = BitConverter.DoubleToUInt64Bits (Math.Ceiling x)

        for generator in [ genFiniteDouble ; genFractionalDouble ; genNearIntegerDouble ] do
            Check.One (propertyConfig, Prop.forAll (Arb.fromGen generator) property)

    [<Test>]
    let ``ceiling is idempotent`` () : unit =
        // The result is integral, so a second application must change nothing at all — not
        // even the sign of the negative zero the first one may have produced.
        let property (x : float) : bool =
            let once = DeterministicMath.ceiling x
            let twice = DeterministicMath.ceiling once
            BitConverter.DoubleToUInt64Bits twice = BitConverter.DoubleToUInt64Bits once

        for generator in [ genFiniteDouble ; genFractionalDouble ; genNearIntegerDouble ] do
            Check.One (propertyConfig, Prop.forAll (Arb.fromGen generator) property)

    [<Test>]
    let ``ceiling is the identity on doubles that are already integral`` () : unit =
        // At or above 2^52 in magnitude a double's ulp is at least 1, so it is an integer and
        // must come back untouched. This is the `exponent >= 0` fast path, which about half
        // of `genFiniteDouble`'s draws reach; the rest pass vacuously, and are covered by the
        // properties above instead.
        let property (x : float) : bool =
            if abs x < 4503599627370496.0 then
                true
            else
                BitConverter.DoubleToUInt64Bits (DeterministicMath.ceiling x) = BitConverter.DoubleToUInt64Bits x

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    [<Test>]
    let ``ceiling moves its argument by less than one, and never downwards`` () : unit =
        // The bound a caller actually relies on, stated on its own rather than as a corollary
        // of the definition above: `0 <= ceiling(x) - x < 1`, in exact arithmetic so that the
        // subtraction cannot itself round.
        let property (x : float) : bool =
            let fixedPoint = -1080
            let one = BigInteger.One <<< -fixedPoint

            let difference =
                atExponent fixedPoint (DeterministicMath.ceiling x) - atExponent fixedPoint x

            difference.Sign >= 0 && difference < one

        for generator in [ genFiniteDouble ; genFractionalDouble ; genNearIntegerDouble ] do
            Check.One (propertyConfig, Prop.forAll (Arb.fromGen generator) property)

    [<Test>]
    let ``ceiling is monotone`` () : unit =
        // A non-decreasing function of a non-decreasing argument, exactly rather than up to
        // an error term.
        let property (a : float, b : float) : bool =
            let smaller, larger = if a <= b then a, b else b, a
            DeterministicMath.ceiling smaller <= DeterministicMath.ceiling larger

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (Gen.zip genFiniteDouble genFiniteDouble)) property)

    [<Test>]
    let ``ceiling is a pure function of its argument`` () : unit =
        let property (x : float) : bool =
            let first = DeterministicMath.ceiling x
            let second = DeterministicMath.ceiling x
            BitConverter.DoubleToUInt64Bits first = BitConverter.DoubleToUInt64Bits second

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    [<Test>]
    let ``ceiling agrees with the host on a dense sweep`` () : unit =
        // Quarter-integers either side of zero, which is where the sign rules bite and where
        // a random draw over a binade would spend nothing at all: every fractional part in
        // sight is one a generator of uniform mantissas essentially never produces.
        [ -2000 .. 2000 ]
        |> List.collect (fun n ->
            [ -0.75 ; -0.5 ; -0.25 ; 0.0 ; 0.25 ; 0.5 ; 0.75 ]
            |> List.map (fun offset -> float n + offset)
        )
        |> List.choose (fun x ->
            let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.ceiling x)
            let host = BitConverter.DoubleToUInt64Bits (Math.Ceiling x)

            if actual = host && isCeilingOf x (DeterministicMath.ceiling x) then
                None
            else
                Some $"ceiling(%.17g{x}): got %016x{actual}, host %016x{host}"
        )
        |> reportFailures

    /// `(argument, expected bits)` for the arguments on which IEEE 754 fixes an answer
    /// exactly — which for this operation is all of them, so this table is a spread of
    /// interesting shapes rather than an enumeration of exceptions. Stated in bits so that
    /// the sign of a zero and the payload of a NaN are pinned rather than compared by an
    /// equality that ignores them.
    let private ceilingSpecialCases : (float * uint64) list =
        let ofBits (b : uint64) : float = BitConverter.UInt64BitsToDouble b
        let bits (v : float) : uint64 = BitConverter.DoubleToUInt64Bits v

        // The last binade in which a double can be non-integral: its ulp is 1/2, so the
        // value below is exactly representable and its ceiling is 2^52 itself.
        let justBelowTwoToThe52 = 4503599627370495.5

        [
            // Zeros and infinities are integral already and come back with their signs.
            0.0, bits 0.0
            -0.0, bits (-0.0)
            infinity, bits infinity
            -infinity, bits (-infinity)

            // Anything strictly between 0 and 1 rounds up to 1...
            Double.Epsilon, bits 1.0
            1e-320, bits 1.0
            0.25, bits 1.0
            0.5, bits 1.0
            0.75, bits 1.0

            // ...and anything strictly between -1 and 0 rounds up to *negative* zero, which
            // is the one sign rule of this operation that an implementation is likely to get
            // wrong: the natural integer arithmetic produces a zero with no sign attached.
            -Double.Epsilon, bits (-0.0)
            -1e-320, bits (-0.0)
            -0.25, bits (-0.0)
            -0.5, bits (-0.0)
            -0.75, bits (-0.0)

            // Integers are their own ceiling, with no sign surprises.
            1.0, bits 1.0
            -1.0, bits (-1.0)
            2.0, bits 2.0
            -2.0, bits (-2.0)

            // Ordinary fractional arguments, both signs. Rounding *up* means the negative
            // rows truncate towards zero and the positive ones do not, which is the
            // asymmetry a floor-shaped implementation would get backwards.
            1.5, bits 2.0
            -1.5, bits (-1.0)
            2.5, bits 3.0
            -2.5, bits (-2.0)
            123.456, bits 124.0
            -123.456, bits (-123.0)

            // The boundary of the integral range: 2^52 is the smallest magnitude whose ulp
            // is 1, and the row below it is the largest non-integral double there is.
            justBelowTwoToThe52, bits 4503599627370496.0
            -justBelowTwoToThe52, bits (-4503599627370495.0)
            4503599627370496.0, bits 4503599627370496.0
            -4503599627370496.0, bits (-4503599627370496.0)

            // Beyond it nothing can be fractional, right out to the ends of the range.
            1e300, bits 1e300
            -1e300, bits (-1e300)
            Double.MaxValue, bits Double.MaxValue
            Double.MinValue, bits Double.MinValue

            // A NaN argument comes back with its payload and sign intact, quietened if it was
            // signalling. Both `roundsd` and `frintp` do this, and so does C's `ceil`, so
            // unlike the NaN `sqrt` *generates* for a negative argument no host exemption is
            // needed for any of these.
            ofBits 0x7FF8000000000000UL, 0x7FF8000000000000UL
            ofBits 0xFFF8000000000000UL, 0xFFF8000000000000UL
            ofBits 0x7FF8000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF8000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF0000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000001UL, 0x7FF8000000000001UL
        ]

    [<Test>]
    let ``the ceiling special cases satisfy the exact definition`` () : unit =
        // Keeps the table above honest independently of `ceiling`, so that a mistyped
        // constant fails whatever the implementation does. Covers every finite row; the
        // infinities and NaNs have no integer to compare against and are pinned by the table
        // alone.
        ceilingSpecialCases
        |> List.choose (fun (x, expected) ->
            let result = BitConverter.UInt64BitsToDouble expected

            if Double.IsNaN x || Double.IsInfinity x then
                None
            elif isCeilingOf x result then
                None
            else
                Some $"the table's ceiling(%.17g{x}) = %016x{expected} is not the smallest integer at or above it"
        )
        |> reportFailures

    [<Test>]
    let ``ceiling matches the IEEE 754 special cases`` () : unit =
        ceilingSpecialCases
        |> List.choose (fun (x, expected) ->
            let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.ceiling x)

            if actual = expected then
                None
            else
                Some $"ceiling(%.17g{x}): expected bits %016x{expected}, got %016x{actual}"
        )
        |> reportFailures

    [<Test>]
    let ``the host agrees about the ceiling special cases`` () : unit =
        // No table of permitted alternatives accompanies this one, unlike its `pow`, `sin`
        // and `sqrt` counterparts. `roundToIntegralTowardPositive` is exact and generates no
        // NaN of its own, so there is nothing left for a platform to choose: every row must
        // match on every host, and a failure here is a real disagreement rather than a known
        // latitude.
        ceilingSpecialCases
        |> List.choose (fun (x, expected) ->
            let host = BitConverter.DoubleToUInt64Bits (Math.Ceiling x)

            if host = expected then
                None
            else
                Some $"host ceiling(%.17g{x}): expected bits %016x{expected}, got %016x{host}"
        )
        |> reportFailures

    /// Whether `r` really is the largest integral value at or below `x`, decided without
    /// reference to any other floor implementation: `r` must be an integer, at or below `x`,
    /// and `r + 1` must be strictly above it, so that no larger integer would have done. Every
    /// double is a dyadic rational, so `BigInteger` settles all three exactly.
    ///
    /// Note what this deliberately does not see: `atExponent` maps both zeros to 0, so the
    /// predicate cannot tell `floor(0.5) = +0` from `-0`. That sign is pinned by the
    /// special-case table and by the bit-for-bit host property instead.
    let private isFloorOf (x : float) (r : float) : bool =
        // One octave below the smallest subnormal, so that every double is an exact integer
        // count of `2^fixedPoint` and `one` below is representable in the same units.
        let fixedPoint = -1080
        let one = BigInteger.One <<< -fixedPoint

        let xFixed = atExponent fixedPoint x
        let rFixed = atExponent fixedPoint r

        (rFixed % one).IsZero && rFixed <= xFixed && rFixed + one > xFixed

    [<Test>]
    let ``floor matches its exact definition`` () : unit =
        // As for `ceiling`: `roundToIntegralTowardNegative` is exact, so there is a single right
        // answer and it is checked against the definition itself rather than against another
        // implementation.
        let property (x : float) : bool = isFloorOf x (DeterministicMath.floor x)

        for generator in [ genFiniteDouble ; genFractionalDouble ; genNearIntegerDouble ] do
            Check.One (propertyConfig, Prop.forAll (Arb.fromGen generator) property)

    [<Test>]
    let ``floor agrees with the host bit-for-bit`` () : unit =
        // The host is an exact oracle here rather than a bound, as for `ceiling`: the operation
        // is exact, so any disagreement at all, including about the sign of a zero, is a bug in
        // one of the two.
        let property (x : float) : bool =
            let actual = DeterministicMath.floor x
            BitConverter.DoubleToUInt64Bits actual = BitConverter.DoubleToUInt64Bits (Math.Floor x)

        for generator in [ genFiniteDouble ; genFractionalDouble ; genNearIntegerDouble ] do
            Check.One (propertyConfig, Prop.forAll (Arb.fromGen generator) property)

    [<Test>]
    let ``floor is idempotent`` () : unit =
        // The result is integral, so a second application must change nothing at all — not even
        // the sign of the zero the first one may have produced.
        let property (x : float) : bool =
            let once = DeterministicMath.floor x
            let twice = DeterministicMath.floor once
            BitConverter.DoubleToUInt64Bits twice = BitConverter.DoubleToUInt64Bits once

        for generator in [ genFiniteDouble ; genFractionalDouble ; genNearIntegerDouble ] do
            Check.One (propertyConfig, Prop.forAll (Arb.fromGen generator) property)

    [<Test>]
    let ``floor is ceiling reflected through zero`` () : unit =
        // `floor(x) = -ceiling(-x)`, bit-for-bit and so including the signs of the zeros:
        // `floor(0.5)` is +0, and `-ceiling(-0.5)` is the negation of -0, which is the same +0;
        // `floor(-0)` is -0, and `-ceiling(+0)` is the same -0. An implementation that had
        // copied `ceiling`'s zero rule rather than reflecting it fails here.
        let property (x : float) : bool =
            let floored = DeterministicMath.floor x
            let reflected = -(DeterministicMath.ceiling -x)
            BitConverter.DoubleToUInt64Bits floored = BitConverter.DoubleToUInt64Bits reflected

        for generator in [ genFiniteDouble ; genFractionalDouble ; genNearIntegerDouble ] do
            Check.One (propertyConfig, Prop.forAll (Arb.fromGen generator) property)

    [<Test>]
    let ``floor agrees with truncate at or above zero`` () : unit =
        // Rounding towards negative infinity *is* rounding towards zero for a non-negative
        // argument, so the two in-tree implementations must agree there bit-for-bit — including
        // on the +0 that both produce from 0 < x < 1, and on the -0 that both return unchanged.
        // Below zero they may not agree, and the reflection property above pins that half.
        let property (x : float) : bool =
            if x < 0.0 then
                true
            else
                BitConverter.DoubleToUInt64Bits (DeterministicMath.floor x) = BitConverter.DoubleToUInt64Bits (
                    DeterministicMath.truncate x
                )

        for generator in [ genFiniteDouble ; genFractionalDouble ; genNearIntegerDouble ] do
            Check.One (propertyConfig, Prop.forAll (Arb.fromGen generator) property)

    [<Test>]
    let ``floor is the identity on doubles that are already integral`` () : unit =
        // At or above 2^52 in magnitude a double's ulp is at least 1, so it is an integer and
        // must come back untouched. This is the `exponent >= 0` fast path, which about half of
        // `genFiniteDouble`'s draws reach; the rest pass vacuously, and are covered by the
        // properties above instead.
        let property (x : float) : bool =
            if abs x < 4503599627370496.0 then
                true
            else
                BitConverter.DoubleToUInt64Bits (DeterministicMath.floor x) = BitConverter.DoubleToUInt64Bits x

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    [<Test>]
    let ``floor moves its argument by less than one, and never upwards`` () : unit =
        // The bound a caller actually relies on, stated on its own rather than as a corollary of
        // the definition above: `0 <= x - floor(x) < 1`, in exact arithmetic so that the
        // subtraction cannot itself round.
        let property (x : float) : bool =
            let fixedPoint = -1080
            let one = BigInteger.One <<< -fixedPoint

            let difference =
                atExponent fixedPoint x - atExponent fixedPoint (DeterministicMath.floor x)

            difference.Sign >= 0 && difference < one

        for generator in [ genFiniteDouble ; genFractionalDouble ; genNearIntegerDouble ] do
            Check.One (propertyConfig, Prop.forAll (Arb.fromGen generator) property)

    [<Test>]
    let ``floor is monotone`` () : unit =
        // A non-decreasing function of a non-decreasing argument, exactly rather than up to an
        // error term.
        let property (a : float, b : float) : bool =
            let smaller, larger = if a <= b then a, b else b, a
            DeterministicMath.floor smaller <= DeterministicMath.floor larger

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (Gen.zip genFiniteDouble genFiniteDouble)) property)

    [<Test>]
    let ``floor is a pure function of its argument`` () : unit =
        let property (x : float) : bool =
            let first = DeterministicMath.floor x
            let second = DeterministicMath.floor x
            BitConverter.DoubleToUInt64Bits first = BitConverter.DoubleToUInt64Bits second

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    [<Test>]
    let ``floor agrees with the host on a dense sweep`` () : unit =
        // Quarter-integers either side of zero, which is where the sign rules bite and where a
        // random draw over a binade would spend nothing at all: every fractional part in sight
        // is one a generator of uniform mantissas essentially never produces.
        [ -2000 .. 2000 ]
        |> List.collect (fun n ->
            [ -0.75 ; -0.5 ; -0.25 ; 0.0 ; 0.25 ; 0.5 ; 0.75 ]
            |> List.map (fun offset -> float n + offset)
        )
        |> List.choose (fun x ->
            let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.floor x)
            let host = BitConverter.DoubleToUInt64Bits (Math.Floor x)

            if actual = host && isFloorOf x (DeterministicMath.floor x) then
                None
            else
                Some $"floor(%.17g{x}): got %016x{actual}, host %016x{host}"
        )
        |> reportFailures

    /// `(argument, expected bits)` for a spread of interesting floor arguments. As for
    /// `ceilingSpecialCases`, IEEE 754 fixes an answer for every one of them, so these are
    /// shapes worth pinning rather than exceptions to a rule. Stated in bits so that the sign of
    /// a zero and the payload of a NaN are pinned rather than compared by an equality that
    /// ignores them.
    let private floorSpecialCases : (float * uint64) list =
        let ofBits (b : uint64) : float = BitConverter.UInt64BitsToDouble b
        let bits (v : float) : uint64 = BitConverter.DoubleToUInt64Bits v

        // The last binade in which a double can be non-integral: its ulp is 1/2, so the value
        // below is exactly representable and is the largest non-integral double there is.
        let justBelowTwoToThe52 = 4503599627370495.5

        [
            // Zeros and infinities are integral already and come back with their signs.
            0.0, bits 0.0
            -0.0, bits (-0.0)
            infinity, bits infinity
            -infinity, bits (-infinity)

            // Anything strictly between 0 and 1 rounds down to *positive* zero, the operand's
            // sign, which the integer arithmetic happens to give as well...
            Double.Epsilon, bits 0.0
            1e-320, bits 0.0
            0.25, bits 0.0
            0.5, bits 0.0
            0.75, bits 0.0
            0.9999999999999999, bits 0.0

            // ...and anything strictly between -1 and 0 rounds down to -1, never to a zero: the
            // row an implementation that truncated would get wrong.
            -Double.Epsilon, bits (-1.0)
            -1e-320, bits (-1.0)
            -0.25, bits (-1.0)
            -0.5, bits (-1.0)
            -0.75, bits (-1.0)
            -0.9999999999999999, bits (-1.0)

            // Integers are their own floor, with no sign surprises.
            1.0, bits 1.0
            -1.0, bits (-1.0)
            2.0, bits 2.0
            -2.0, bits (-2.0)

            // Ordinary fractional arguments, both signs. Rounding *down* means the positive rows
            // truncate towards zero and the negative ones do not, which is the asymmetry a
            // ceiling-shaped or truncation-shaped implementation gets backwards.
            1.5, bits 1.0
            -1.5, bits (-2.0)
            2.5, bits 2.0
            -2.5, bits (-3.0)
            123.456, bits 123.0
            -123.456, bits (-124.0)

            // The boundary of the integral range: 2^52 is the smallest magnitude whose ulp is 1,
            // and the row below it is the largest non-integral double there is.
            justBelowTwoToThe52, bits 4503599627370495.0
            -justBelowTwoToThe52, bits (-4503599627370496.0)
            4503599627370496.0, bits 4503599627370496.0
            -4503599627370496.0, bits (-4503599627370496.0)

            // Beyond it nothing can be fractional, right out to the ends of the range.
            1e300, bits 1e300
            -1e300, bits (-1e300)
            Double.MaxValue, bits Double.MaxValue
            Double.MinValue, bits Double.MinValue

            // A NaN argument comes back with its payload and sign intact, quietened if it was
            // signalling, as `roundsd` and `frintm` do and as for `ceiling`.
            ofBits 0x7FF8000000000000UL, 0x7FF8000000000000UL
            ofBits 0xFFF8000000000000UL, 0xFFF8000000000000UL
            ofBits 0x7FF8000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF8000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF0000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000001UL, 0x7FF8000000000001UL
        ]

    [<Test>]
    let ``the floor special cases satisfy the exact definition`` () : unit =
        // Keeps the table above honest independently of `floor`, so that a mistyped constant
        // fails whatever the implementation does. Covers every finite row; the infinities and
        // NaNs have no integer to compare against and are pinned by the table alone.
        floorSpecialCases
        |> List.choose (fun (x, expected) ->
            let result = BitConverter.UInt64BitsToDouble expected

            if Double.IsNaN x || Double.IsInfinity x then
                None
            elif isFloorOf x result then
                None
            else
                Some $"the table's floor(%.17g{x}) = %016x{expected} is not the largest integer at or below it"
        )
        |> reportFailures

    [<Test>]
    let ``floor matches the IEEE 754 special cases`` () : unit =
        floorSpecialCases
        |> List.choose (fun (x, expected) ->
            let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.floor x)

            if actual = expected then
                None
            else
                Some $"floor(%.17g{x}): expected bits %016x{expected}, got %016x{actual}"
        )
        |> reportFailures

    [<Test>]
    let ``the host agrees about the floor special cases`` () : unit =
        // No table of permitted alternatives, as for `ceiling`: `roundToIntegralTowardNegative`
        // is exact and generates no NaN of its own, so every row must match on every host.
        floorSpecialCases
        |> List.choose (fun (x, expected) ->
            let host = BitConverter.DoubleToUInt64Bits (Math.Floor x)

            if host = expected then
                None
            else
                Some $"host floor(%.17g{x}): expected bits %016x{expected}, got %016x{host}"
        )
        |> reportFailures

    /// Whether `r` really is `x` with its fractional part discarded, decided without reference
    /// to any other truncation implementation: `r` must be an integer, it must lie on the same
    /// side of zero as `x` (so it may not have crossed over), it must be no further from zero
    /// than `x`, and one step further from zero would overshoot — so that no integer nearer to
    /// `x` would have done. Every double is a dyadic rational, so `BigInteger` settles all four
    /// exactly.
    ///
    /// Note what this deliberately does not see: `atExponent` maps both zeros to 0, so the
    /// predicate cannot tell `truncate(-0.5) = -0` from `+0` — the sign test below passes
    /// vacuously for a zero result. That sign is pinned by the special-case table and by the
    /// bit-for-bit host property instead.
    let private isTruncationOf (x : float) (r : float) : bool =
        // One octave below the smallest subnormal, so that every double is an exact integer
        // count of `2^fixedPoint` and `one` below is representable in the same units.
        let fixedPoint = -1080
        let one = BigInteger.One <<< -fixedPoint

        let xFixed = atExponent fixedPoint x
        let rFixed = atExponent fixedPoint r

        (rFixed % one).IsZero
        && (rFixed.IsZero || rFixed.Sign = xFixed.Sign)
        && BigInteger.Abs rFixed <= BigInteger.Abs xFixed
        && BigInteger.Abs rFixed + one > BigInteger.Abs xFixed

    [<Test>]
    let ``truncate matches its exact definition`` () : unit =
        // As for `ceiling`: `roundToIntegralTowardZero` is exact, so there is a single right
        // answer and it is checked against the definition itself rather than against another
        // implementation.
        let property (x : float) : bool =
            isTruncationOf x (DeterministicMath.truncate x)

        for generator in [ genFiniteDouble ; genFractionalDouble ; genNearIntegerDouble ] do
            Check.One (propertyConfig, Prop.forAll (Arb.fromGen generator) property)

    [<Test>]
    let ``truncate agrees with the host bit-for-bit`` () : unit =
        // The host is an exact oracle here rather than a bound, as for `ceiling`: the operation
        // is exact, so any disagreement at all, including about the sign of a zero, is a bug in
        // one of the two. The one argument on which the host is *not* an oracle — a signalling
        // NaN, whose treatment depends on whether the JIT expanded the call — is out of reach of
        // all three generators, which draw only finite doubles.
        let property (x : float) : bool =
            let actual = DeterministicMath.truncate x
            BitConverter.DoubleToUInt64Bits actual = BitConverter.DoubleToUInt64Bits (Math.Truncate x)

        for generator in [ genFiniteDouble ; genFractionalDouble ; genNearIntegerDouble ] do
            Check.One (propertyConfig, Prop.forAll (Arb.fromGen generator) property)

    [<Test>]
    let ``truncate is idempotent`` () : unit =
        // The result is integral, so a second application must change nothing at all — not even
        // the sign of the zero the first one may have produced.
        let property (x : float) : bool =
            let once = DeterministicMath.truncate x
            let twice = DeterministicMath.truncate once
            BitConverter.DoubleToUInt64Bits twice = BitConverter.DoubleToUInt64Bits once

        for generator in [ genFiniteDouble ; genFractionalDouble ; genNearIntegerDouble ] do
            Check.One (propertyConfig, Prop.forAll (Arb.fromGen generator) property)

    [<Test>]
    let ``truncate is odd`` () : unit =
        // The symmetry that distinguishes rounding towards zero from rounding towards either
        // infinity: `truncate(-x) = -truncate(x)`, bit-for-bit and so including the signs of the
        // zeros — `truncate(-0.5)` is -0 and `-truncate(0.5)` is the negation of +0, which is the
        // same -0. `ceiling` satisfies nothing of the kind, so an implementation that had
        // borrowed its asymmetry would fail here rather than only on the tables below.
        let property (x : float) : bool =
            let negated = DeterministicMath.truncate -x
            let mirrored = -(DeterministicMath.truncate x)
            BitConverter.DoubleToUInt64Bits negated = BitConverter.DoubleToUInt64Bits mirrored

        for generator in [ genFiniteDouble ; genFractionalDouble ; genNearIntegerDouble ] do
            Check.One (propertyConfig, Prop.forAll (Arb.fromGen generator) property)

    [<Test>]
    let ``truncate agrees with ceiling at or below zero`` () : unit =
        // Rounding towards zero *is* rounding towards positive infinity for a non-positive
        // argument, so the two in-tree implementations must agree there bit-for-bit — including
        // on the -0 that both produce from -1 < x < 0. Above zero they may not agree, and the
        // oddness property above pins that half instead.
        let property (x : float) : bool =
            if x > 0.0 then
                true
            else
                BitConverter.DoubleToUInt64Bits (DeterministicMath.truncate x) = BitConverter.DoubleToUInt64Bits (
                    DeterministicMath.ceiling x
                )

        for generator in [ genFiniteDouble ; genFractionalDouble ; genNearIntegerDouble ] do
            Check.One (propertyConfig, Prop.forAll (Arb.fromGen generator) property)

    [<Test>]
    let ``truncate is the identity on doubles that are already integral`` () : unit =
        // At or above 2^52 in magnitude a double's ulp is at least 1, so it is an integer and
        // must come back untouched. This is the `exponent >= 0` fast path, which about half of
        // `genFiniteDouble`'s draws reach; the rest pass vacuously, and are covered by the
        // properties above instead.
        let property (x : float) : bool =
            if abs x < 4503599627370496.0 then
                true
            else
                BitConverter.DoubleToUInt64Bits (DeterministicMath.truncate x) = BitConverter.DoubleToUInt64Bits x

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    [<Test>]
    let ``truncate moves its argument by less than one, and never away from zero`` () : unit =
        // The bound a caller actually relies on, stated on its own rather than as a corollary of
        // the definition above: `0 <= |x| - |truncate x| < 1`, in exact arithmetic so that the
        // subtraction cannot itself round.
        let property (x : float) : bool =
            let fixedPoint = -1080
            let one = BigInteger.One <<< -fixedPoint

            let difference =
                BigInteger.Abs (atExponent fixedPoint x)
                - BigInteger.Abs (atExponent fixedPoint (DeterministicMath.truncate x))

            difference.Sign >= 0 && difference < one

        for generator in [ genFiniteDouble ; genFractionalDouble ; genNearIntegerDouble ] do
            Check.One (propertyConfig, Prop.forAll (Arb.fromGen generator) property)

    [<Test>]
    let ``truncate is monotone`` () : unit =
        // A non-decreasing function of a non-decreasing argument, exactly rather than up to an
        // error term.
        let property (a : float, b : float) : bool =
            let smaller, larger = if a <= b then a, b else b, a
            DeterministicMath.truncate smaller <= DeterministicMath.truncate larger

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (Gen.zip genFiniteDouble genFiniteDouble)) property)

    [<Test>]
    let ``truncate is a pure function of its argument`` () : unit =
        let property (x : float) : bool =
            let first = DeterministicMath.truncate x
            let second = DeterministicMath.truncate x
            BitConverter.DoubleToUInt64Bits first = BitConverter.DoubleToUInt64Bits second

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    [<Test>]
    let ``truncate agrees with the host on a dense sweep`` () : unit =
        // Quarter-integers either side of zero, which is where the sign rules bite and where a
        // random draw over a binade would spend nothing at all: every fractional part in sight
        // is one a generator of uniform mantissas essentially never produces.
        [ -2000 .. 2000 ]
        |> List.collect (fun n ->
            [ -0.75 ; -0.5 ; -0.25 ; 0.0 ; 0.25 ; 0.5 ; 0.75 ]
            |> List.map (fun offset -> float n + offset)
        )
        |> List.choose (fun x ->
            let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.truncate x)
            let host = BitConverter.DoubleToUInt64Bits (Math.Truncate x)

            if actual = host && isTruncationOf x (DeterministicMath.truncate x) then
                None
            else
                Some $"truncate(%.17g{x}): got %016x{actual}, host %016x{host}"
        )
        |> reportFailures

    /// `(argument, expected bits)` for a spread of interesting truncation arguments. As for
    /// `ceilingSpecialCases`, IEEE 754 fixes an answer for every one of them, so these are
    /// shapes worth pinning rather than exceptions to a rule. Stated in bits so that the sign of
    /// a zero and the payload of a NaN are pinned rather than compared by an equality that
    /// ignores them.
    let private truncateSpecialCases : (float * uint64) list =
        let ofBits (b : uint64) : float = BitConverter.UInt64BitsToDouble b
        let bits (v : float) : uint64 = BitConverter.DoubleToUInt64Bits v

        // The last binade in which a double can be non-integral: its ulp is 1/2, so the value
        // below is exactly representable and is the largest non-integral double there is.
        let justBelowTwoToThe52 = 4503599627370495.5

        [
            // Zeros and infinities are integral already and come back with their signs.
            0.0, bits 0.0
            -0.0, bits (-0.0)
            infinity, bits infinity
            -infinity, bits (-infinity)

            // Everything strictly inside (-1, 1) collapses to a zero, and that zero takes the
            // *operand's* sign — the one sign rule of this operation an implementation is likely
            // to get wrong, since the natural integer arithmetic produces a zero with no sign
            // attached. Both columns are here, because unlike `ceiling` this operation can reach
            // a zero of either sign from a non-zero argument.
            Double.Epsilon, bits 0.0
            1e-320, bits 0.0
            0.25, bits 0.0
            0.5, bits 0.0
            0.75, bits 0.0
            -Double.Epsilon, bits (-0.0)
            -1e-320, bits (-0.0)
            -0.25, bits (-0.0)
            -0.5, bits (-0.0)
            -0.75, bits (-0.0)

            // Integers are their own truncation, with no sign surprises.
            1.0, bits 1.0
            -1.0, bits (-1.0)
            2.0, bits 2.0
            -2.0, bits (-2.0)

            // Ordinary fractional arguments, both signs. The two columns are mirror images,
            // which is what an implementation built on a floor or on a ceiling gets wrong in
            // exactly one of them.
            1.5, bits 1.0
            -1.5, bits (-1.0)
            2.5, bits 2.0
            -2.5, bits (-2.0)
            123.456, bits 123.0
            -123.456, bits (-123.0)

            // The boundary of the integral range: 2^52 is the smallest magnitude whose ulp is 1,
            // and the row below it is the largest non-integral double there is.
            justBelowTwoToThe52, bits 4503599627370495.0
            -justBelowTwoToThe52, bits (-4503599627370495.0)
            4503599627370496.0, bits 4503599627370496.0
            -4503599627370496.0, bits (-4503599627370496.0)

            // Beyond it nothing can be fractional, right out to the ends of the range.
            1e300, bits 1e300
            -1e300, bits (-1e300)
            Double.MaxValue, bits Double.MaxValue
            Double.MinValue, bits Double.MinValue

            // A NaN argument comes back with its payload and sign intact, quietened if it was
            // signalling — which is what `roundsd` and `frintz` do. The quiet rows need no host
            // exemption; the signalling ones do, because real .NET reaches those instructions
            // only once the JIT has expanded the call. See the host test below.
            ofBits 0x7FF8000000000000UL, 0x7FF8000000000000UL
            ofBits 0xFFF8000000000000UL, 0xFFF8000000000000UL
            ofBits 0x7FF8000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF8000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF0000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000001UL, 0x7FF8000000000001UL
        ]

    [<Test>]
    let ``the truncate special cases satisfy the exact definition`` () : unit =
        // Keeps the table above honest independently of `truncate`, so that a mistyped constant
        // fails whatever the implementation does. Covers every finite row; the infinities and
        // NaNs have no integer to compare against and are pinned by the table alone.
        truncateSpecialCases
        |> List.choose (fun (x, expected) ->
            let result = BitConverter.UInt64BitsToDouble expected

            if Double.IsNaN x || Double.IsInfinity x then
                None
            elif isTruncationOf x result then
                None
            else
                Some
                    $"the table's truncate(%.17g{x}) = %016x{expected} is not the nearest integer to it on the zero side"
        )
        |> reportFailures

    [<Test>]
    let ``truncate matches the IEEE 754 special cases`` () : unit =
        truncateSpecialCases
        |> List.choose (fun (x, expected) ->
            let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.truncate x)

            if actual = expected then
                None
            else
                Some $"truncate(%.17g{x}): expected bits %016x{expected}, got %016x{actual}"
        )
        |> reportFailures

    [<Test>]
    let ``the host agrees about the truncate special cases`` () : unit =
        // Unlike `ceiling`, this one needs a latitude — and for a reason peculiar to
        // `Math.Truncate`, which is that real .NET has *two* implementations of it and they
        // disagree. The JIT expands the call to `frintz`/`roundsd`, which quietens a signalling
        // NaN as IEEE 754 requires; but under MinOpts, and at tier 0, the expansion does not
        // happen and the managed body runs instead, reaching the platform C library's `modf` —
        // which on Apple's libm hands a signalling NaN straight back. So the host's answer here
        // depends on how the *call site* was compiled, which is not a property of the argument
        // at all.
        //
        // Measured: over the twelve NaN shapes, the twenty-eight named special values, 28 007
        // quarter-integers and two million pseudorandom bit patterns, the JIT-expanded and
        // managed routes differ on the six signalling NaNs and on nothing else. That is what
        // this exemption admits, and no more.
        //
        // PawPrint follows the instruction the JIT emits, which is also what `ceiling`, `floor`
        // and `round` all do on every route, so the `expected` column stays the quietened one.
        let permittedFor (x : float) (expected : uint64) : uint64 list =
            if
                Double.IsNaN x
                && BitConverter.DoubleToUInt64Bits x &&& 0x0008000000000000UL = 0UL
            then
                // A signalling NaN: the un-expanded route returns the argument unchanged.
                [ expected ; BitConverter.DoubleToUInt64Bits x ]
            else
                [ expected ]

        truncateSpecialCases
        |> List.choose (fun (x, expected) ->
            let host = BitConverter.DoubleToUInt64Bits (Math.Truncate x)
            let permitted = permittedFor x expected

            if List.contains host permitted then
                None
            else

            let permitted = permitted |> List.map (sprintf "%016x") |> String.concat " or "

            Some $"host truncate(%.17g{x}): expected bits {permitted}, got %016x{host}"
        )
        |> reportFailures

    /// Whether `r` really is the integral value nearest to `x` with ties going to the even one,
    /// decided without reference to any other rounding implementation: `r` must be an integer,
    /// no other integer may be strictly nearer to `x`, and where `r` is exactly half a unit away
    /// — so that its other neighbour is equally near — `r` must be the even one. Every double is
    /// a dyadic rational, so `BigInteger` settles all of this exactly.
    ///
    /// Note what this deliberately does not see: `atExponent` maps both zeros to 0, so the
    /// predicate cannot tell `round(-0.25) = -0` from `+0`. That sign is pinned by the special
    /// case table and by the bit-for-bit host property instead.
    let private isRoundOf (x : float) (r : float) : bool =
        // One octave below the smallest subnormal, so that every double is an exact integer
        // count of `2^fixedPoint` and `one` below is representable in the same units.
        let fixedPoint = -1080
        let one = BigInteger.One <<< -fixedPoint
        let half = one >>> 1

        let xFixed = atExponent fixedPoint x
        let rFixed = atExponent fixedPoint r
        let distance = BigInteger.Abs (rFixed - xFixed)

        // `r` is an integer, and no integer is nearer: the nearest integer to anything is within
        // half a unit of it, with equality only at a midpoint.
        (rFixed % one).IsZero
        && distance <= half
        // At a midpoint the other neighbour is equally near, so the tie-break decides. `r / 1`
        // is the integer `r` names; it must be even.
        && (distance < half || ((rFixed / one) % BigInteger 2).IsZero)

    [<Test>]
    let ``round matches its exact definition`` () : unit =
        // As with `ceiling`: `roundToIntegralTiesToEven` is exact, so there is a single right
        // answer and it is checked against the definition itself rather than against another
        // implementation.
        let property (x : float) : bool = isRoundOf x (DeterministicMath.round x)

        for generator in [ genFiniteDouble ; genFractionalDouble ; genNearIntegerDouble ] do
            Check.One (propertyConfig, Prop.forAll (Arb.fromGen generator) property)

    [<Test>]
    let ``round agrees with the host bit-for-bit`` () : unit =
        // The host is an exact oracle here rather than a bound, as for `ceiling`: any
        // disagreement at all, including about the sign of a zero, is a bug in one of the two.
        let property (x : float) : bool =
            let actual = DeterministicMath.round x
            BitConverter.DoubleToUInt64Bits actual = BitConverter.DoubleToUInt64Bits (Math.Round x)

        for generator in [ genFiniteDouble ; genFractionalDouble ; genNearIntegerDouble ] do
            Check.One (propertyConfig, Prop.forAll (Arb.fromGen generator) property)

    [<Test>]
    let ``round is idempotent`` () : unit =
        // The result is integral, so a second application must change nothing at all — not even
        // the sign of the negative zero the first one may have produced.
        let property (x : float) : bool =
            let once = DeterministicMath.round x
            let twice = DeterministicMath.round once
            BitConverter.DoubleToUInt64Bits twice = BitConverter.DoubleToUInt64Bits once

        for generator in [ genFiniteDouble ; genFractionalDouble ; genNearIntegerDouble ] do
            Check.One (propertyConfig, Prop.forAll (Arb.fromGen generator) property)

    [<Test>]
    let ``round is the identity on doubles that are already integral`` () : unit =
        // At or above 2^52 in magnitude a double's ulp is at least 1, so it is an integer and
        // must come back untouched. This is the `exponent >= 0` fast path, which about half of
        // `genFiniteDouble`'s draws reach; the rest pass vacuously, and are covered by the
        // properties above instead.
        let property (x : float) : bool =
            if abs x < 4503599627370496.0 then
                true
            else
                BitConverter.DoubleToUInt64Bits (DeterministicMath.round x) = BitConverter.DoubleToUInt64Bits x

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    [<Test>]
    let ``round is odd`` () : unit =
        // `round(-x) = -round(x)` on the nose, including at the zeros. Ties-to-even is symmetric
        // about zero — unlike, say, round-half-up — so the negation may be taken before or after
        // the rounding. Compared on bits, so that the two zeros are distinguished.
        let property (x : float) : bool =
            let negatedAfter = -(DeterministicMath.round x)
            let negatedBefore = DeterministicMath.round -x

            BitConverter.DoubleToUInt64Bits negatedAfter = BitConverter.DoubleToUInt64Bits negatedBefore

        for generator in [ genFiniteDouble ; genFractionalDouble ; genNearIntegerDouble ] do
            Check.One (propertyConfig, Prop.forAll (Arb.fromGen generator) property)

    [<Test>]
    let ``round moves its argument by at most half a unit`` () : unit =
        // The bound a caller actually relies on, stated on its own rather than as a corollary of
        // the definition above, and in exact arithmetic so that the subtraction cannot itself
        // round.
        let property (x : float) : bool =
            let fixedPoint = -1080
            let half = BigInteger.One <<< (-fixedPoint - 1)

            let difference =
                atExponent fixedPoint (DeterministicMath.round x) - atExponent fixedPoint x

            BigInteger.Abs difference <= half

        for generator in [ genFiniteDouble ; genFractionalDouble ; genNearIntegerDouble ] do
            Check.One (propertyConfig, Prop.forAll (Arb.fromGen generator) property)

    [<Test>]
    let ``round is monotone`` () : unit =
        // A non-decreasing function of a non-decreasing argument, exactly rather than up to an
        // error term.
        let property (a : float, b : float) : bool =
            let smaller, larger = if a <= b then a, b else b, a
            DeterministicMath.round smaller <= DeterministicMath.round larger

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (Gen.zip genFiniteDouble genFiniteDouble)) property)

    [<Test>]
    let ``round is a pure function of its argument`` () : unit =
        let property (x : float) : bool =
            let first = DeterministicMath.round x
            let second = DeterministicMath.round x
            BitConverter.DoubleToUInt64Bits first = BitConverter.DoubleToUInt64Bits second

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    [<Test>]
    let ``round agrees with the host on a dense sweep`` () : unit =
        // Quarter-integers either side of zero, which is where the sign rules and the tie-break
        // bite and where a random draw over a binade would spend nothing at all: every
        // fractional part in sight is one a generator of uniform mantissas essentially never
        // produces, and every other whole number below carries the opposite parity.
        [ -2000 .. 2000 ]
        |> List.collect (fun n ->
            [ -0.75 ; -0.5 ; -0.25 ; 0.0 ; 0.25 ; 0.5 ; 0.75 ]
            |> List.map (fun offset -> float n + offset)
        )
        |> List.choose (fun x ->
            let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.round x)
            let host = BitConverter.DoubleToUInt64Bits (Math.Round x)

            if actual = host && isRoundOf x (DeterministicMath.round x) then
                None
            else
                Some $"round(%.17g{x}): got %016x{actual}, host %016x{host}"
        )
        |> reportFailures

    /// `(argument, expected bits)` for the arguments on which IEEE 754 fixes an answer exactly —
    /// which for this operation is all of them, so this table is a spread of interesting shapes
    /// rather than an enumeration of exceptions. Stated in bits so that the sign of a zero and
    /// the payload of a NaN are pinned rather than compared by an equality that ignores them.
    let private roundSpecialCases : (float * uint64) list =
        let ofBits (b : uint64) : float = BitConverter.UInt64BitsToDouble b
        let bits (v : float) : uint64 = BitConverter.DoubleToUInt64Bits v

        // The last binade in which a double can be non-integral: its ulp is 1/2, so the value
        // below is exactly representable, and it is a midpoint between the odd 2^52 - 1 and the
        // even 2^52.
        let justBelowTwoToThe52 = 4503599627370495.5

        [
            // Zeros and infinities are integral already and come back with their signs.
            0.0, bits 0.0
            -0.0, bits (-0.0)
            infinity, bits infinity
            -infinity, bits (-infinity)

            // Anything of magnitude at most 1/2 rounds to a zero carrying the operand's sign.
            // The negative rows are the sign rule an implementation is likely to get wrong: the
            // natural integer arithmetic produces a zero with no sign attached.
            Double.Epsilon, bits 0.0
            1e-320, bits 0.0
            0.25, bits 0.0
            0.5, bits 0.0
            -Double.Epsilon, bits (-0.0)
            -1e-320, bits (-0.0)
            -0.25, bits (-0.0)
            -0.5, bits (-0.0)

            // 0.49999999999999994 is the double immediately below 1/2: the classic trap for an
            // implementation written as floor(x + 1/2), where the addition itself rounds up to
            // exactly 1 and the answer comes out one too large.
            0.49999999999999994, bits 0.0
            -0.49999999999999994, bits (-0.0)
            Math.BitIncrement 0.5, bits 1.0
            -(Math.BitIncrement 0.5), bits (-1.0)

            // Ties go to the even neighbour, in both directions and on both sides of zero —
            // which is what separates this operation from every "half away from zero" rule.
            1.5, bits 2.0
            2.5, bits 2.0
            3.5, bits 4.0
            4.5, bits 4.0
            -1.5, bits (-2.0)
            -2.5, bits (-2.0)
            -3.5, bits (-4.0)
            -4.5, bits (-4.0)

            // Away from a midpoint the nearer integer wins, symmetrically in the sign — unlike
            // `ceiling`, whose two columns differ.
            0.75, bits 1.0
            -0.75, bits (-1.0)
            1.25, bits 1.0
            -1.25, bits (-1.0)
            123.456, bits 123.0
            -123.456, bits (-123.0)
            123.567, bits 124.0
            -123.567, bits (-124.0)

            // Integers are their own rounding, with no sign surprises.
            1.0, bits 1.0
            -1.0, bits (-1.0)
            2.0, bits 2.0
            -2.0, bits (-2.0)

            // The boundary of the integral range. 2^52 is the smallest magnitude whose ulp is 1;
            // the row below it is the largest non-integral double there is, and is a tie whose
            // even neighbour is the one *away* from zero...
            justBelowTwoToThe52, bits 4503599627370496.0
            -justBelowTwoToThe52, bits (-4503599627370496.0)
            // ...while one ulp lower is a tie whose even neighbour is the one *towards* zero, so
            // between them the pair pins the tie-break rather than a fixed direction.
            4503599627370494.5, bits 4503599627370494.0
            -4503599627370494.5, bits (-4503599627370494.0)
            4503599627370496.0, bits 4503599627370496.0
            -4503599627370496.0, bits (-4503599627370496.0)

            // Beyond it nothing can be fractional, right out to the ends of the range.
            1e300, bits 1e300
            -1e300, bits (-1e300)
            Double.MaxValue, bits Double.MaxValue
            Double.MinValue, bits Double.MinValue

            // A NaN argument comes back with its payload and sign intact, quietened if it was
            // signalling — the same rule as `ceiling`, and likewise not a place where platforms
            // differ, so no host exemption is needed for any of these.
            ofBits 0x7FF8000000000000UL, 0x7FF8000000000000UL
            ofBits 0xFFF8000000000000UL, 0xFFF8000000000000UL
            ofBits 0x7FF8000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF8000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF0000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000001UL, 0x7FF8000000000001UL
        ]

    [<Test>]
    let ``the round special cases satisfy the exact definition`` () : unit =
        // Keeps the table above honest independently of `round`, so that a mistyped constant
        // fails whatever the implementation does. Covers every finite row; the infinities and
        // NaNs have no integer to compare against and are pinned by the table alone.
        roundSpecialCases
        |> List.choose (fun (x, expected) ->
            let result = BitConverter.UInt64BitsToDouble expected

            if Double.IsNaN x || Double.IsInfinity x then
                None
            elif isRoundOf x result then
                None
            else
                Some $"the table's round(%.17g{x}) = %016x{expected} is not the nearest integer, ties to even"
        )
        |> reportFailures

    [<Test>]
    let ``round matches the IEEE 754 special cases`` () : unit =
        roundSpecialCases
        |> List.choose (fun (x, expected) ->
            let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.round x)

            if actual = expected then
                None
            else
                Some $"round(%.17g{x}): expected bits %016x{expected}, got %016x{actual}"
        )
        |> reportFailures

    [<Test>]
    let ``the host agrees about the round special cases`` () : unit =
        // As for `ceiling`, no table of permitted alternatives accompanies this one:
        // `roundToIntegralTiesToEven` is exact and generates no NaN of its own, so there is
        // nothing left for a platform to choose and a failure here is a real disagreement.
        roundSpecialCases
        |> List.choose (fun (x, expected) ->
            let host = BitConverter.DoubleToUInt64Bits (Math.Round x)

            if host = expected then
                None
            else
                Some $"host round(%.17g{x}): expected bits %016x{expected}, got %016x{host}"
        )
        |> reportFailures

    /// ln 2 to `referenceBits` places by the series `sum over k >= 1 of 1/(k 2^k)` —
    /// deliberately not the `2 atanh(1/3)` the implementation uses, so that a wrong constant
    /// in either shows up as a disagreement rather than being shared by both.
    let private referenceLnTwo : BigInteger =
        let mutable power = referenceScale >>> 1
        let mutable acc = BigInteger.Zero
        let mutable k = 1

        while not power.IsZero do
            acc <- acc + power / BigInteger k
            power <- power >>> 1
            k <- k + 1

        acc

    /// `floor (a / b)` for a positive `b`. `BigInteger.Divide` truncates towards zero, which is
    /// the floor only for a non-negative quotient.
    let private floorDivide (a : BigInteger) (b : BigInteger) : BigInteger =
        let quotient, remainder = BigInteger.DivRem (a, b)

        if remainder.Sign < 0 then
            quotient - BigInteger.One
        else
            quotient

    /// `e^t` for a real `t` given exactly as a fixed-point value with `referenceBits` fractional
    /// bits, as `(expR, k)` with `e^t ≈ expR * 2^(k - referenceBits)`: `e^r` in fixed point for
    /// `r = t - k ln 2` in [-ln 2 / 2, ln 2 / 2). Computed by the Taylor series of `exp` after
    /// reducing `t` modulo `referenceLnTwo`, which shares nothing with the implementation's
    /// logarithm or exponential; good to about 2^-1380 relative for `|t|` up to a few thousand.
    let private referenceExpOfFixed (t : BigInteger) : BigInteger * int =
        // t = k ln 2 + r with r in [-ln 2 / 2, ln 2 / 2), so that the series converges fast.
        let k = floorDivide (t + (referenceLnTwo >>> 1)) referenceLnTwo
        let r = t - k * referenceLnTwo

        let mutable term = referenceScale
        let mutable expR = BigInteger.Zero
        let mutable n = 1

        while not term.IsZero do
            expR <- expR + term
            term <- referenceMultiply term r / BigInteger n
            n <- n + 1

        expR, int k

    /// The sign of `x - e^t`, for a strictly positive finite double `x` and a real `t` given
    /// exactly as a fixed-point value with `referenceBits` fractional bits, with `e^t` from
    /// `referenceExpOfFixed`.
    ///
    /// Fails rather than guessing when the two are too close to tell apart at this precision:
    /// the reference is good to about 2^-1380 relative, so that bound is 2^-1300.
    let private compareWithExp (x : float) (t : BigInteger) : int =
        let expR, k = referenceExpOfFixed t

        // e^t = expR * 2^(k - referenceBits), and x = mantissa * 2^exponent; bring x to the
        // same scale as `expR` and compare the integers.
        let mantissa, exponent = DeterministicMath.decompose x
        let shift = exponent - k + referenceBits

        let lhs, rhs =
            if shift >= 0 then
                mantissa <<< shift, expR
            else
                mantissa, expR <<< -shift

        let difference = lhs - rhs

        if BigInteger.Abs difference <= (rhs >>> 1300) then
            failwith $"compareWithExp: %.17g{x} is within 2^-1300 of the exponential; the reference cannot decide"

        difference.Sign

    /// Whether `y` is the double nearest to the natural logarithm of the strictly positive finite
    /// `x`, decided without reference to any other logarithm: `y` is nearest exactly when `x` lies
    /// strictly between the exponentials of the two midpoints bracketing `y`, since `exp` is
    /// increasing. The midpoints are dyadic rationals and are formed exactly.
    ///
    /// No tie can occur. `ln x` is a midpoint only if it is rational, and by Lindemann–Weierstrass
    /// the logarithm of a rational other than 1 is not; `ln 1 = 0` is a double, not a midpoint.
    let private isCorrectlyRoundedLog (x : float) (y : float) : bool =
        // One octave below the smallest subnormal, so that both neighbours of `y` and their
        // midpoints are exact integer counts of 2^(fixedPoint - 1).
        let fixedPoint = -1080

        let midpoint (neighbour : float) : BigInteger =
            // (y + neighbour) / 2, counted in units of 2^(fixedPoint - 1), then rescaled to
            // `referenceBits` fractional bits. Both shifts are exact.
            (atExponent fixedPoint y + atExponent fixedPoint neighbour)
            <<< (referenceBits + fixedPoint - 1)

        Double.IsFinite y
        && compareWithExp x (midpoint (Math.BitDecrement y)) > 0
        && compareWithExp x (midpoint (Math.BitIncrement y)) < 0

    /// Doubles in [1/2, 2), uniformly within each of the two binades, and doubles within 2^40 ulps
    /// of 1. This is where `ln x` is smallest relative to `x`, so where cancellation between an
    /// exponent's contribution and a mantissa's would cost the most bits; a uniform draw over the
    /// whole exponent range lands here about one time in a thousand.
    let private genNearOneDouble : Gen<float> =
        let binade =
            gen {
                let! biasedExponent = Gen.choose (1022, 1023)
                let! fraction = Gen.choose64 (0L, 0xF_FFFF_FFFF_FFFFL)
                return BitConverter.UInt64BitsToDouble ((uint64 biasedExponent <<< 52) ||| uint64 fraction)
            }

        let offset =
            gen {
                // Stepping the bit pattern steps through adjacent doubles, so this is a count of
                // ulps whichever side of 1 it lands, and the ulps below 1 are half the size of
                // those above it.
                let! magnitudeBits = Gen.choose (0, 40)
                let! steps = Gen.choose64 (1L, 1L <<< magnitudeBits)
                let! sign = Gen.elements [ 1L ; -1L ]
                return BitConverter.Int64BitsToDouble (BitConverter.DoubleToInt64Bits 1.0 + sign * steps)
            }

        Gen.frequency [ 1, binade ; 1, offset ]

    [<Test>]
    let ``log is correctly rounded`` () : unit =
        // The real specification of `log`: the result is the double nearest the exact logarithm,
        // decided by bracketing `x` between exponentials rather than by comparing against a
        // second logarithm.
        let property (x : float) : bool =
            isCorrectlyRoundedLog x (DeterministicMath.log x)

        for generator in [ genPositiveFiniteDouble ; genNearOneDouble ] do
            Check.One (propertyConfig, Prop.forAll (Arb.fromGen generator) property)

    [<Test>]
    let ``log is correctly rounded at the ends of the range and next to one`` () : unit =
        // The arguments a random draw is least likely to produce: the extreme subnormal and
        // normal values, every power of two (where the implementation's mantissa logarithm is
        // exactly zero and the whole answer is the exponent's), and the doubles adjacent to 1
        // (where the answer is as small as it ever gets).
        let nextToOne =
            [ 1..64 ]
            |> List.collect (fun n ->
                let one = BitConverter.DoubleToInt64Bits 1.0

                [
                    BitConverter.Int64BitsToDouble (one + int64 n)
                    BitConverter.Int64BitsToDouble (one - int64 n)
                ]
            )

        let powersOfTwo = [ -1074 .. 1023 ] |> List.map (fun k -> Math.ScaleB (1.0, k))

        let ends =
            [
                Double.Epsilon
                Math.BitIncrement Double.Epsilon
                Math.BitDecrement 2.2250738585072014e-308
                2.2250738585072014e-308
                Double.MaxValue
                Math.BitDecrement Double.MaxValue
                // sqrt 2 rounded each way: the boundary at which the implementation halves its
                // mantissa.
                1.4142135623730950
                Math.BitIncrement 1.4142135623730950
                Math.BitDecrement 1.4142135623730950
                0.70710678118654757
                Math.BitIncrement 0.70710678118654757
                Math.BitDecrement 0.70710678118654757
            ]

        nextToOne @ powersOfTwo @ ends
        |> List.choose (fun x ->
            let actual = DeterministicMath.log x

            if isCorrectlyRoundedLog x actual then
                None
            else
                Some
                    $"log(%.17g{x}) = %.17g{actual} (bits %016x{BitConverter.DoubleToUInt64Bits actual}) is not correctly rounded"
        )
        |> reportFailures

    [<Test>]
    let ``the log oracle rejects the neighbours of the right answer`` () : unit =
        // `isCorrectlyRoundedLog` is what every other log test leans on, so check it is not
        // vacuous: of a correctly rounded answer and its two neighbours, it accepts exactly one.
        let property (x : float) : bool =
            let y = DeterministicMath.log x

            isCorrectlyRoundedLog x y
            && not (isCorrectlyRoundedLog x (Math.BitIncrement y))
            && not (isCorrectlyRoundedLog x (Math.BitDecrement y))

        for generator in [ genPositiveFiniteDouble ; genNearOneDouble ] do
            Check.One (propertyConfig, Prop.forAll (Arb.fromGen generator) property)

    [<Test>]
    let ``the two independently computed values of ln 2 agree`` () : unit =
        // The series for ln 2 against the implementation's `log` of 2, which takes the
        // `2 atanh(1/3)` route; correctly rounding the reference must give the same double.
        DeterministicMath.roundToDouble referenceLnTwo -referenceBits
        |> shouldEqual (DeterministicMath.log 2.0)

    [<Test>]
    let ``log agrees with the host libm to within one ulp`` () : unit =
        // A sanity check rather than a specification: the host's `log` is not guaranteed
        // correctly rounded, so where the two disagree it is PawPrint that is expected to be
        // right, and `log is correctly rounded` is what says so. Measured on macOS/Arm over
        // 20 000 draws from the two generators below, the two agreed on every one.
        let property (x : float) : bool =
            ulpDistance (DeterministicMath.log x) (Math.Log x) <= 1.0

        for generator in [ genPositiveFiniteDouble ; genNearOneDouble ] do
            Check.One (propertyConfig, Prop.forAll (Arb.fromGen generator) property)

    [<Test>]
    let ``log is monotone`` () : unit =
        // Correct rounding of an increasing function gives a non-decreasing one; stated on its
        // own because it is the property a caller comparing two logarithms relies on.
        let property (a : float, b : float) : bool =
            let smaller, larger = if a <= b then a, b else b, a
            DeterministicMath.log smaller <= DeterministicMath.log larger

        for generator in [ genPositiveFiniteDouble ; genNearOneDouble ] do
            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (Gen.zip generator generator)) property)

    [<Test>]
    let ``log of every negative argument is the positive quiet NaN`` () : unit =
        // A domain error for every x < 0, -infinity included; the payload of the NaN it
        // generates is PawPrint's choice, as for every other generated NaN in this module.
        let property (x : float) : bool =
            let negative = -(abs x)

            if negative = 0.0 then
                true
            else
                BitConverter.DoubleToUInt64Bits (DeterministicMath.log negative) = BitConverter.DoubleToUInt64Bits
                    DeterministicMath.quietNaN

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    [<Test>]
    let ``log is a pure function of its argument`` () : unit =
        let property (x : float) : bool =
            let first = BitConverter.DoubleToUInt64Bits (DeterministicMath.log x)
            first = BitConverter.DoubleToUInt64Bits (DeterministicMath.log x)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    /// The C17 Annex F (F.10.3.7) `log` special cases, as a table of (x, expected bits).
    let private logSpecialCases : (float * uint64) list =
        let ofBits (bits : uint64) : float = BitConverter.UInt64BitsToDouble bits
        let positiveNaN = 0x7FF8000000000000UL
        let negativeNaN = 0xFFF8000000000000UL

        [
            // log(1) is +0: the sign of this zero is specified.
            1.0, 0x0000000000000000UL
            // log(±0) is -infinity, a pole: both zeros alike.
            0.0, BitConverter.DoubleToUInt64Bits -infinity
            -0.0, BitConverter.DoubleToUInt64Bits -infinity
            infinity, BitConverter.DoubleToUInt64Bits infinity
            // Every negative argument, -infinity included, is a domain error.
            -1.0, positiveNaN
            -Double.Epsilon, positiveNaN
            Double.MinValue, positiveNaN
            -infinity, positiveNaN
            // A NaN propagates with its payload and sign intact, quieted if it was signalling,
            // as for `sin` and `cos`. `Double.NaN` is the *negative* quiet NaN.
            nan, negativeNaN
            ofBits 0x7FF8000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF8000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF0000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000001UL, 0x7FF8000000000001UL
        ]

    [<Test>]
    let ``log matches the C99 special cases`` () : unit =
        logSpecialCases
        |> List.choose (fun (x, expected) ->
            let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.log x)

            if actual = expected then
                None
            else
                Some $"log(%.17g{x}): expected bits %016x{expected}, got %016x{actual}"
        )
        |> reportFailures

    /// The rows of `logSpecialCases` on which the host is allowed to disagree, with the one other
    /// answer it may give. Every row here is a NaN's payload or sign; the zeros and infinities
    /// admit no alternative, because Annex F fixes them.
    let private logHostAlternatives : Map<uint64, uint64> =
        let negativeNaN = 0xFFF8000000000000UL

        [
            // The payload of a *freshly generated* NaN is the hardware's: glibc computes it as
            // `(x - x) / (x - x)`, for which x86 produces the negative quiet NaN, and macOS/Arm's
            // libm returns the positive one.
            BitConverter.DoubleToUInt64Bits -1.0, negativeNaN
            BitConverter.DoubleToUInt64Bits -Double.Epsilon, negativeNaN
            BitConverter.DoubleToUInt64Bits Double.MinValue, negativeNaN
            BitConverter.DoubleToUInt64Bits -infinity, negativeNaN
            // macOS/Arm's libm hands a *signalling* NaN back unquietened, as its `modf` does
            // (see `truncate`), where IEEE 754 clause 7.2 asks for the quiet one. Measured; its
            // quiet NaNs it returns unchanged, sign included, so they need no row here.
            0x7FF0000000000123UL, 0x7FF0000000000123UL
            0xFFF0000000000123UL, 0xFFF0000000000123UL
            0x7FF0000000000001UL, 0x7FF0000000000001UL
        ]
        |> Map.ofList

    [<Test>]
    let ``the host agrees about the log special cases`` () : unit =
        logSpecialCases
        |> List.choose (fun (x, expected) ->
            let host = BitConverter.DoubleToUInt64Bits (Math.Log x)
            let key = BitConverter.DoubleToUInt64Bits x

            let permitted =
                match Map.tryFind key logHostAlternatives with
                | None -> [ expected ]
                | Some alternative -> [ expected ; alternative ]

            if List.contains host permitted then
                None
            else

            let permitted = permitted |> List.map (sprintf "%016x") |> String.concat " or "

            Some $"host log(%.17g{x}): expected bits {permitted}, got %016x{host}"
        )
        |> reportFailures

    /// ln 10 to `referenceBits` places, as `3 ln 2 + ln(5/4)` with `ln(5/4) = -ln(1 - 1/5)` summed
    /// as `sum over k >= 1 of 1/(k 5^k)`, on top of `referenceLnTwo`. Deliberately not the
    /// `atanh` series the implementation uses, so that a wrong constant in either shows up as a
    /// disagreement rather than being shared by both.
    let private referenceLnTen : BigInteger =
        let mutable power = referenceScale / BigInteger 5
        let mutable acc = BigInteger.Zero
        let mutable k = 1

        while not power.IsZero do
            acc <- acc + power / BigInteger k
            power <- power / BigInteger 5
            k <- k + 1

        BigInteger 3 * referenceLnTwo + acc

    /// Whether `y` is the double nearest to the decimal logarithm of the strictly positive finite
    /// `x`, decided without reference to any other logarithm: `y` is nearest exactly when `x` lies
    /// strictly between 10 raised to the two midpoints bracketing `y`, since `10^t` is increasing.
    /// The midpoints are dyadic rationals and are formed exactly; `10^t` is `e^(t ln 10)`, with
    /// `t ln 10` off by under 2^-1380, far inside the 2^-1300 at which `compareWithExp` refuses.
    ///
    /// No tie can occur. `log10 x` is rational only when `x` is an integer power of ten (if
    /// `10^(p/q) = x` in lowest terms, then `2^p 5^p = x^q` forces `q = 1`), and then it is an
    /// integer, which is a double rather than a midpoint.
    let private isCorrectlyRoundedLog10 (x : float) (y : float) : bool =
        // As in `isCorrectlyRoundedLog`: one octave below the smallest subnormal, so that both
        // neighbours of `y` and their midpoints are exact integer counts of 2^(fixedPoint - 1).
        let fixedPoint = -1080

        let compareWithPowerOfTen (neighbour : float) : int =
            let midpoint =
                (atExponent fixedPoint y + atExponent fixedPoint neighbour)
                <<< (referenceBits + fixedPoint - 1)

            compareWithExp x (floorDivide (midpoint * referenceLnTen) referenceScale)

        Double.IsFinite y
        && compareWithPowerOfTen (Math.BitDecrement y) > 0
        && compareWithPowerOfTen (Math.BitIncrement y) < 0

    /// The double nearest to `10^k`, by the host's parser, which has rounded correctly since
    /// .NET Core 3.0. Used only to aim generators and edge lists at powers of ten, never as an
    /// oracle.
    let private nearestPowerOfTen (k : int) : float =
        Double.Parse ($"1e%d{k}", Globalization.CultureInfo.InvariantCulture)

    /// Where in the positive doubles a `log10` argument lies, among the places a uniform draw over
    /// the bit patterns rarely or never reaches.
    [<RequireQualifiedAccess>]
    type private Log10Region =
        /// Below the smallest normal, where `decompose` supplies no implicit leading bit.
        | Subnormal
        /// Within four ulps of the double nearest some `10^k`, where the answer is nearest an integer
        /// and, at `10^0` to `10^22`, is one.
        | NearPowerOfTen
        /// Within 2^40 ulps of 1, where the answer is smallest and only the mantissa contributes.
        | NearOne
        /// A normal whose binary exponent exceeds 900 in magnitude: the largest answers of either sign.
        | ExtremeExponent
        | Elsewhere

    let private classifyLog10Argument (x : float) : Log10Region =
        let bits = BitConverter.DoubleToInt64Bits x
        let biasedExponent = int ((bits >>> 52) &&& 0x7FFL)

        let withinUlpsOf (ulps : int64) (target : float) : bool =
            abs (bits - BitConverter.DoubleToInt64Bits target) <= ulps

        // The host's `log10` only picks which power of ten to compare against.
        let k = int (Math.Round (Math.Log10 x))

        if biasedExponent = 0 then
            Log10Region.Subnormal
        elif k >= -307 && k <= 308 && withinUlpsOf 4L (nearestPowerOfTen k) then
            Log10Region.NearPowerOfTen
        elif withinUlpsOf (1L <<< 40) 1.0 then
            Log10Region.NearOne
        elif abs (biasedExponent - 1023) > 900 then
            Log10Region.ExtremeExponent
        else
            Log10Region.Elsewhere

    /// Positive finite doubles, weighted towards the regions of `Log10Region` other than
    /// `Elsewhere`: uniform bit patterns, doubles near 1, doubles within four ulps of the double
    /// nearest a power of ten, subnormals, and normals at either end of the exponent range.
    let private genLog10Argument : Gen<float> =
        let nearPowerOfTen =
            gen {
                // Normal powers only, so that stepping four ulps down stays positive.
                let! k = Gen.choose (-307, 308)
                let! offset = Gen.choose (-4, 4)

                return
                    BitConverter.Int64BitsToDouble (BitConverter.DoubleToInt64Bits (nearestPowerOfTen k) + int64 offset)
            }

        let subnormal =
            gen {
                let! fraction = Gen.choose64 (1L, 0xF_FFFF_FFFF_FFFFL)
                return BitConverter.Int64BitsToDouble fraction
            }

        let extremeExponent =
            gen {
                let! biasedExponent = Gen.oneof [ Gen.choose (1, 122) ; Gen.choose (1924, 2046) ]
                let! fraction = Gen.choose64 (0L, 0xF_FFFF_FFFF_FFFFL)
                return BitConverter.Int64BitsToDouble ((int64 biasedExponent <<< 52) ||| fraction)
            }

        Gen.frequency
            [
                2, genPositiveFiniteDouble
                // Only half of `genNearOneDouble`'s draws are within 2^40 ulps of 1.
                2, genNearOneDouble
                1, nearPowerOfTen
                1, subnormal
                1, extremeExponent
            ]

    [<Test>]
    let ``log10 is correctly rounded`` () : unit =
        // The real specification of `log10`: the result is the double nearest the exact decimal
        // logarithm, decided by bracketing `x` between powers of ten rather than by comparing
        // against a second logarithm.
        let property (cover : Log10Region -> unit) (x : float) : bool =
            cover (classifyLog10Argument x)
            isCorrectlyRoundedLog10 x (DeterministicMath.log10 x)

        let coverage =
            CoverageSample.check propertyConfig (Arb.fromGen genLog10Argument) property

        [
            Log10Region.Subnormal
            Log10Region.NearPowerOfTen
            Log10Region.NearOne
            Log10Region.ExtremeExponent
            Log10Region.Elsewhere
        ]
        |> List.choose (fun region ->
            let count = coverage.Count region

            if count >= 25 then
                None
            else
                Some $"the fixed sample reached %A{region} only %d{count} times, under the floor of 25"
        )
        |> reportFailures

    [<Test>]
    let ``log10 is correctly rounded at the ends of the range, next to one and next to powers of ten`` () : unit =
        // The arguments a random draw is least likely to produce: the extreme subnormal and normal
        // values, every power of two (where the implementation's mantissa logarithm is exactly zero),
        // the doubles adjacent to 1 (where the answer is as small as it ever gets), and the double
        // nearest every power of ten with its two neighbours (where the answer is nearest an integer).
        let nextToOne =
            [ 1..64 ]
            |> List.collect (fun n ->
                let one = BitConverter.DoubleToInt64Bits 1.0

                [
                    BitConverter.Int64BitsToDouble (one + int64 n)
                    BitConverter.Int64BitsToDouble (one - int64 n)
                ]
            )

        let powersOfTwo = [ -1074 .. 1023 ] |> List.map (fun k -> Math.ScaleB (1.0, k))

        let nearPowersOfTen =
            [ -323 .. 308 ]
            |> List.collect (fun k ->
                let nearest = nearestPowerOfTen k
                [ Math.BitDecrement nearest ; nearest ; Math.BitIncrement nearest ]
            )
            |> List.filter (fun x -> x > 0.0)

        let ends =
            [
                Double.Epsilon
                Math.BitIncrement Double.Epsilon
                Math.BitDecrement 2.2250738585072014e-308
                2.2250738585072014e-308
                Double.MaxValue
                Math.BitDecrement Double.MaxValue
                // sqrt 2 rounded each way: the boundary at which the implementation halves its
                // mantissa.
                1.4142135623730950
                Math.BitIncrement 1.4142135623730950
                Math.BitDecrement 1.4142135623730950
                0.70710678118654757
                Math.BitIncrement 0.70710678118654757
                Math.BitDecrement 0.70710678118654757
            ]

        nextToOne @ powersOfTwo @ nearPowersOfTen @ ends
        |> List.choose (fun x ->
            let actual = DeterministicMath.log10 x

            if isCorrectlyRoundedLog10 x actual then
                None
            else
                Some
                    $"log10(%.17g{x}) = %.17g{actual} (bits %016x{BitConverter.DoubleToUInt64Bits actual}) is not correctly rounded"
        )
        |> reportFailures

    [<Test>]
    let ``the log10 oracle rejects the neighbours of the right answer`` () : unit =
        // `isCorrectlyRoundedLog10` is what every other log10 test leans on, so check it is not
        // vacuous: of a correctly rounded answer and its two neighbours, it accepts exactly one.
        let property (x : float) : bool =
            let y = DeterministicMath.log10 x

            isCorrectlyRoundedLog10 x y
            && not (isCorrectlyRoundedLog10 x (Math.BitIncrement y))
            && not (isCorrectlyRoundedLog10 x (Math.BitDecrement y))

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genLog10Argument) property)

    [<Test>]
    let ``log10 of each power of ten that is a double is exactly its exponent`` () : unit =
        // 10^n = 2^n 5^n is a double exactly when 5^n fits in 53 bits, which is n <= 22. There the
        // decimal logarithm is the integer n itself, so the answer is pinned bit for bit, +0 at
        // n = 0 included; this is what a caller counting digits with `(int)Math.Log10(n) + 1`
        // relies on. 10^23 is checked not to be a double, so that the range is exactly the one
        // `DeterministicMath.log10`'s docstring argues about.
        let isExactly (power : BigInteger) (x : float) : bool =
            let mantissa, exponent = DeterministicMath.decompose x

            if exponent >= 0 then
                (mantissa <<< exponent) = power
            else
                mantissa = (power <<< -exponent)

        let tenToThe23 = BigInteger.Pow (BigInteger 10, 23)

        let notADouble =
            if isExactly tenToThe23 (float tenToThe23) then
                [
                    "10^23 converted to a double exactly, so the powers of ten that are doubles go further than 10^22"
                ]
            else
                []

        let failures =
            [ 0..22 ]
            |> List.choose (fun n ->
                let power = BigInteger.Pow (BigInteger 10, n)
                let x = float power

                if not (isExactly power x) then
                    Some $"10^%d{n} did not convert to a double exactly"
                else

                let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.log10 x)
                let expected = BitConverter.DoubleToUInt64Bits (float n)

                if actual = expected then
                    None
                else
                    Some $"log10(1e%d{n}): expected bits %016x{expected}, got %016x{actual}"
            )

        notADouble @ failures |> reportFailures

    [<Test>]
    let ``ln 10 agrees with an independent series`` () : unit =
        // The implementation's `3 ln 2 + 2 atanh(1/9)` against the reference's
        // `3 ln 2 + sum 1/(k 5^k)`, at the implementation's precision, to within the error its
        // docstring budgets: 2^-244, which is 2^12 units of 2^-fractionBits.
        let reference = referenceLnTen >>> (referenceBits - DeterministicMath.fractionBits)

        let difference = BigInteger.Abs (DeterministicMath.lnTen - reference)

        if difference > (BigInteger.One <<< 12) then
            failwith
                $"lnTen differs from the reference by %O{difference} units of 2^-%d{DeterministicMath.fractionBits}"

        // And the reference itself against the implementation's `log`, which shares no series
        // with it.
        DeterministicMath.roundToDouble referenceLnTen -referenceBits
        |> shouldEqual (DeterministicMath.log 10.0)

    [<Test>]
    let ``log10 agrees with the host libm to within two ulps`` () : unit =
        // A sanity check rather than a specification: the host's `log10` is not guaranteed
        // correctly rounded, so where the two disagree it is PawPrint that is expected to be right,
        // and `log10 is correctly rounded` is what says so. The bound is two ulps because glibc's
        // `log10` is that far from the correctly rounded answer on some arguments: glibc 2.41 on
        // x86-64, against MPFR, was two ulps off on 844 of 2,000,000 doubles drawn from [1, 2), and
        // never further. macOS/Arm's has not been seen more than one ulp off.
        let property (x : float) : bool =
            ulpDistance (DeterministicMath.log10 x) (Math.Log10 x) <= 2.0

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genLog10Argument) property)

    [<Test>]
    let ``log10 is monotone`` () : unit =
        // Correct rounding of an increasing function gives a non-decreasing one; stated on its own
        // because it is the property a caller comparing two logarithms relies on. Adjacent doubles
        // are the pairs most likely to be reordered, so each draw checks one such pair too.
        let property (a : float, b : float) : bool =
            let smaller, larger = if a <= b then a, b else b, a

            DeterministicMath.log10 smaller <= DeterministicMath.log10 larger
            && DeterministicMath.log10 a <= DeterministicMath.log10 (Math.BitIncrement a)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (Gen.zip genLog10Argument genLog10Argument)) property)

    [<Test>]
    let ``log10 of every negative argument is the positive quiet NaN`` () : unit =
        // A domain error for every x < 0, -infinity included; the payload of the NaN it generates
        // is PawPrint's choice, as for every other generated NaN in this module.
        let property (x : float) : bool =
            let negative = -(abs x)

            if negative = 0.0 then
                true
            else
                BitConverter.DoubleToUInt64Bits (DeterministicMath.log10 negative) = BitConverter.DoubleToUInt64Bits
                    DeterministicMath.quietNaN

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    [<Test>]
    let ``log10 is a pure function of its argument`` () : unit =
        let property (x : float) : bool =
            let first = BitConverter.DoubleToUInt64Bits (DeterministicMath.log10 x)
            first = BitConverter.DoubleToUInt64Bits (DeterministicMath.log10 x)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    /// The C17 Annex F (F.10.3.8) `log10` special cases, as a table of (x, expected bits).
    let private log10SpecialCases : (float * uint64) list =
        let ofBits (bits : uint64) : float = BitConverter.UInt64BitsToDouble bits
        let positiveNaN = 0x7FF8000000000000UL
        let negativeNaN = 0xFFF8000000000000UL

        [
            // log10(1) is +0: the sign of this zero is specified.
            1.0, 0x0000000000000000UL
            // log10(±0) is -infinity, a pole: both zeros alike.
            0.0, BitConverter.DoubleToUInt64Bits -infinity
            -0.0, BitConverter.DoubleToUInt64Bits -infinity
            infinity, BitConverter.DoubleToUInt64Bits infinity
            // Every negative argument, -infinity included, is a domain error.
            -1.0, positiveNaN
            -10.0, positiveNaN
            -Double.Epsilon, positiveNaN
            Double.MinValue, positiveNaN
            -infinity, positiveNaN
            // A NaN propagates with its payload and sign intact, quieted if it was signalling,
            // as for `log`. `Double.NaN` is the *negative* quiet NaN.
            nan, negativeNaN
            ofBits 0x7FF8000000000000UL, positiveNaN
            ofBits 0x7FF8000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF8000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF0000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000001UL, 0x7FF8000000000001UL
        ]

    [<Test>]
    let ``log10 matches the C99 special cases`` () : unit =
        log10SpecialCases
        |> List.choose (fun (x, expected) ->
            let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.log10 x)

            if actual = expected then
                None
            else
                Some $"log10(%.17g{x}): expected bits %016x{expected}, got %016x{actual}"
        )
        |> reportFailures

    /// The rows of `log10SpecialCases` on which the host is allowed to disagree, with the one other
    /// answer it may give. Every row here is a NaN's payload or sign; the zeros and infinities
    /// admit no alternative, because Annex F fixes them.
    let private log10HostAlternatives : Map<uint64, uint64> =
        let negativeNaN = 0xFFF8000000000000UL

        [
            // The payload of a *freshly generated* NaN is the hardware's: glibc computes it as
            // `(x - x) / 0` or `(x - x) / (x - x)`, for which x86 produces the negative quiet NaN.
            BitConverter.DoubleToUInt64Bits -1.0, negativeNaN
            BitConverter.DoubleToUInt64Bits -10.0, negativeNaN
            BitConverter.DoubleToUInt64Bits -Double.Epsilon, negativeNaN
            BitConverter.DoubleToUInt64Bits Double.MinValue, negativeNaN
            BitConverter.DoubleToUInt64Bits -infinity, negativeNaN
            // macOS/Arm's libm hands a *signalling* NaN back unquietened, as its `log` does, where
            // IEEE 754 clause 7.2 asks for the quiet one. Measured; its quiet NaNs it returns
            // unchanged, sign included, so they need no row here.
            0x7FF0000000000123UL, 0x7FF0000000000123UL
            0xFFF0000000000123UL, 0xFFF0000000000123UL
            0x7FF0000000000001UL, 0x7FF0000000000001UL
        ]
        |> Map.ofList

    [<Test>]
    let ``the host agrees about the log10 special cases`` () : unit =
        log10SpecialCases
        |> List.choose (fun (x, expected) ->
            let host = BitConverter.DoubleToUInt64Bits (Math.Log10 x)
            let key = BitConverter.DoubleToUInt64Bits x

            let permitted =
                match Map.tryFind key log10HostAlternatives with
                | None -> [ expected ]
                | Some alternative -> [ expected ; alternative ]

            if List.contains host permitted then
                None
            else

            let permitted = permitted |> List.map (sprintf "%016x") |> String.concat " or "

            Some $"host log10(%.17g{x}): expected bits {permitted}, got %016x{host}"
        )
        |> reportFailures

    /// The sign of `a - atanh((y1 + y2) / 2)`, for a strictly positive finite `a` and adjacent
    /// doubles `0.0 <= y1 < y2 <= 1.0`. Computed as the sign of `2a - ln((1 + m) / (1 - m))` at
    /// `referenceBits` fractional bits using `referenceLnTwo` and an `atanh` series — deliberately
    /// sharing neither the exponential series nor `DeterministicMath.lnTwo` with
    /// `DeterministicMath.tanh`.
    ///
    /// Fails rather than guessing when the two are too close to tell apart at this precision.
    let private compareWithAtanh (a : float) (y1 : float) (y2 : float) : int =
        // For every midpoint `m <= 1 - 2^-54`, `atanh m <= (1/2) ln(2^55 - 1) < 19.1`, so any
        // `a >= 100.0` is strictly larger without having to shift a huge exponent by `referenceBits`.
        if a >= 100.0 then
            1
        else

        // One octave below the smallest subnormal so both endpoints and their midpoint are exact
        // integer counts of `2^(fixedPoint - 1)`.
        let fixedPoint = -1080
        let p = atExponent fixedPoint y1 + atExponent fixedPoint y2
        let d = BigInteger.One <<< (-fixedPoint + 1)

        // (1 + m) / (1 - m) = (d + p) / (d - p) = num / den > 1.
        let num = d + p
        let den = d - p

        // Factor out `2^e` so `num / (den * 2^e)` lies in `[1/sqrt(2), sqrt(2))`.
        let mutable e = int (num.GetBitLength ()) - int (den.GetBitLength ())

        if num < (den <<< e) then
            e <- e - 1

        let denPow = den <<< e

        if num * num >= ((denPow * denPow) <<< 1) then
            e <- e + 1

        let denScaled = den <<< e
        let q = ((num - denScaled) <<< referenceBits) / (num + denScaled)
        let qSquared = referenceMultiply q q

        // atanh(q) = q + q^3/3 + q^5/5 + ..., with |q| < (sqrt 2 - 1)/(sqrt 2 + 1) ≈ 0.172.
        let mutable term = q
        let mutable atanhQ = BigInteger.Zero
        let mutable k = 1

        while not term.IsZero do
            atanhQ <- atanhQ + term / BigInteger k
            term <- referenceMultiply term qSquared
            k <- k + 2

        let twoAtanhM = BigInteger e * referenceLnTwo + (atanhQ <<< 1)
        let mantissa, exponent = DeterministicMath.decompose a
        let twoAFixed = mantissa <<< (exponent + 1 + referenceBits)
        let difference = twoAFixed - twoAtanhM

        if BigInteger.Abs difference <= (BigInteger.One <<< (referenceBits - 1300)) then
            failwith
                $"compareWithAtanh: %.17g{a} is within 2^-1301 of atanh((%.17g{y1} + %.17g{y2}) / 2); the reference cannot decide"

        difference.Sign

    /// Whether `y` is the double nearest to `tanh x` for a finite non-zero `x`, decided by
    /// bracketing `|x|` between `atanh` of the two midpoints around `|y|` (or only the lower
    /// midpoint when `|y| = 1.0`, since `tanh |x| < 1` always).
    ///
    /// No tie can occur: `tanh x` is transcendental for every finite non-zero double `x` by
    /// Lindemann–Weierstrass.
    let private isCorrectlyRoundedTanh (x : float) (y : float) : bool =
        if not (Double.IsFinite y) || Double.IsNegative y <> Double.IsNegative x then
            false
        else

        let a = abs x
        let c = abs y

        c > 0.0
        && c <= 1.0
        && compareWithAtanh a (Math.BitDecrement c) c > 0
        && (c = 1.0 || compareWithAtanh a c (Math.BitIncrement c) < 0)

    /// Where in the finite non-zero doubles a `tanh` argument lies, covering each branch and
    /// boundary of `DeterministicMath.tanh`.
    [<RequireQualifiedAccess>]
    type private TanhRegion =
        /// Below the smallest normal: subnormals answered by the small-argument shortcut.
        | Subnormal
        /// `[2^-1022, 2^-32)`: small normals answered by the small-argument shortcut.
        | SmallNormal
        /// `[2^-32, 2^-24]`: straddles both `smallTanhThreshold = 2^-30` and the true
        /// `tanh(x) < x` rounding crossover near `cbrt(6) * 2^-27`.
        | NearSmallThreshold
        /// `(2^-24, ln 2 / 2)`: fixed-point path with `k = 0` (`r = 2|x|` exact).
        | ZeroReduction
        /// `(ln 2 / 2, 18.5]`: fixed-point path with `k >= 1`.
        | PositiveReduction
        /// `(18.5, 20.5]`: straddles both the true saturation crossover near `19.061547` and
        /// `largeTanhThreshold = 20.0`.
        | NearSaturation
        /// Above `20.5`: saturates to `±1.0`.
        | Saturated

    let private classifyTanhArgument (x : float) : TanhRegion =
        let a = abs x
        let bits = BitConverter.DoubleToInt64Bits a
        let biasedExponent = int ((bits >>> 52) &&& 0x7FFL)

        if biasedExponent = 0 then
            TanhRegion.Subnormal
        elif a < Math.ScaleB (1.0, -32) then
            TanhRegion.SmallNormal
        elif a <= Math.ScaleB (1.0, -24) then
            TanhRegion.NearSmallThreshold
        elif a <= 0.34657359027997264 then
            // 0.34657359027997264 < ln(2) / 2 < Math.BitIncrement 0.34657359027997264, so `<=`
            // is the exact `k = 0` boundary.
            TanhRegion.ZeroReduction
        elif a <= 18.5 then
            TanhRegion.PositiveReduction
        elif a <= 20.5 then
            TanhRegion.NearSaturation
        else
            TanhRegion.Saturated

    /// Non-zero finite doubles of both signs, weighted across every `TanhRegion`.
    let private genTanhArgument : Gen<float> =
        let withSign (magnitude : Gen<float>) : Gen<float> =
            gen {
                let! m = magnitude
                let! negative = Gen.elements [ false ; true ]
                return if negative then -m else m
            }

        let subnormal =
            gen {
                let! fraction = Gen.choose64 (1L, 0xF_FFFF_FFFF_FFFFL)
                return BitConverter.Int64BitsToDouble fraction
            }

        let smallNormal =
            gen {
                let! biasedExponent = Gen.choose (1, 1023 - 33)
                let! fraction = Gen.choose64 (0L, 0xF_FFFF_FFFF_FFFFL)
                return BitConverter.Int64BitsToDouble ((int64 biasedExponent <<< 52) ||| fraction)
            }

        let nearSmallThreshold =
            gen {
                let! biasedExponent = Gen.choose (1023 - 32, 1023 - 25)
                let! fraction = Gen.choose64 (0L, 0xF_FFFF_FFFF_FFFFL)
                return BitConverter.Int64BitsToDouble ((int64 biasedExponent <<< 52) ||| fraction)
            }

        let zeroReduction =
            gen {
                let! biasedExponent = Gen.choose (1023 - 24, 1023 - 2)
                let! fraction = Gen.choose64 (0L, 0xF_FFFF_FFFF_FFFFL)
                return BitConverter.Int64BitsToDouble ((int64 biasedExponent <<< 52) ||| fraction)
            }

        let positiveReduction =
            gen {
                // Uniformly over [0.35, 18.5] via 52-bit fractions.
                let! u = Gen.choose64 (0L, (1L <<< 52) - 1L)
                return 0.35 + (float u / float (1L <<< 52)) * 18.15
            }

        let nearSaturation =
            gen {
                let! u = Gen.choose64 (0L, (1L <<< 52) - 1L)
                return 18.5 + (float u / float (1L <<< 52)) * 2.0
            }

        let saturated =
            let justAboveNearSaturation =
                gen {
                    let! u = Gen.choose64 (0L, (1L <<< 52) - 1L)
                    return 20.5 + (float u / float (1L <<< 52)) * 11.5
                }

            let large =
                gen {
                    let! biasedExponent = Gen.choose (1023 + 5, 2046)
                    let! fraction = Gen.choose64 (0L, 0xF_FFFF_FFFF_FFFFL)
                    return BitConverter.Int64BitsToDouble ((int64 biasedExponent <<< 52) ||| fraction)
                }

            Gen.frequency [ 1, justAboveNearSaturation ; 3, large ]

        Gen.frequency
            [
                1, subnormal
                1, smallNormal
                1, nearSmallThreshold
                1, zeroReduction
                2, positiveReduction
                2, nearSaturation
                1, saturated
            ]
        |> withSign

    [<Test>]
    let ``tanh is correctly rounded`` () : unit =
        let property (cover : TanhRegion -> unit) (x : float) : bool =
            cover (classifyTanhArgument x)
            isCorrectlyRoundedTanh x (DeterministicMath.tanh x)

        let coverage =
            CoverageSample.check propertyConfig (Arb.fromGen genTanhArgument) property

        [
            TanhRegion.Subnormal
            TanhRegion.SmallNormal
            TanhRegion.NearSmallThreshold
            TanhRegion.ZeroReduction
            TanhRegion.PositiveReduction
            TanhRegion.NearSaturation
            TanhRegion.Saturated
        ]
        |> List.choose (fun region ->
            let count = coverage.Count region

            if count >= 25 then
                None
            else
                Some $"the fixed sample reached %A{region} only %d{count} times, under the floor of 25"
        )
        |> reportFailures

    [<Test>]
    let ``tanh is correctly rounded at the thresholds, powers of two and ends of the range`` () : unit =
        let withNeighbours (x : float) : float list =
            [ Math.BitDecrement x ; x ; Math.BitIncrement x ]

        let powersOfTwo = [ -1074 .. 1023 ] |> List.map (fun k -> Math.ScaleB (1.0, k))

        // Half-multiples of ln 2 where `k = floor(2|x| / ln 2)` steps from `k - 1` to `k`.
        let halfLnTwoMultiples =
            [ 1..57 ]
            |> List.collect (fun k -> withNeighbours (float k * 0.34657359027997264))

        let boundaries =
            [
                Double.Epsilon
                2.2250738585072014e-308
                // `smallTanhThreshold` = 2^-30.
                Math.ScaleB (1.0, -30)
                // Where `x - tanh x` crosses half an ulp below `x`: in `(2^-27, 2^-26)` half an
                // ulp is `2^-80`, so `x^3 / 3 = 2^-80` gives `cbrt(6) * 2^-27 ≈ 1.3538603431225864e-8`.
                Math.ScaleB (1.0, -27)
                1.3538603431225864e-8
                Math.ScaleB (1.0, -26)
                // Where `tanh x` crosses `1 - 2^-54`: (1/2) ln(2^55 - 1) ≈ 19.061547465398496.
                19.061547465398496
                // `largeTanhThreshold` = 20.0.
                20.0
                Double.MaxValue
            ]
            |> List.collect withNeighbours
            |> List.filter (fun x -> Double.IsFinite x && x > 0.0)

        let positives = powersOfTwo @ halfLnTwoMultiples @ boundaries
        let arguments = positives @ (positives |> List.map (fun x -> -x))

        arguments
        |> List.choose (fun x ->
            let actual = DeterministicMath.tanh x

            if isCorrectlyRoundedTanh x actual then
                None
            else
                Some
                    $"tanh(%.17g{x}) = %.17g{actual} (bits %016x{BitConverter.DoubleToUInt64Bits actual}) is not correctly rounded"
        )
        |> reportFailures

    [<Test>]
    let ``the tanh oracle rejects the neighbours of the right answer`` () : unit =
        let property (x : float) : bool =
            let y = DeterministicMath.tanh x

            isCorrectlyRoundedTanh x y
            && not (isCorrectlyRoundedTanh x (Math.BitIncrement y))
            && not (isCorrectlyRoundedTanh x (Math.BitDecrement y))

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genTanhArgument) property)

    [<Test>]
    let ``tanh is odd`` () : unit =
        // IEEE 754-2019 clause 9.2 requires an odd operation to be exactly odd under
        // roundTiesToEven, including ±0.
        let property (x : float) : bool =
            let atNeg = BitConverter.DoubleToUInt64Bits (DeterministicMath.tanh -x)
            atNeg = BitConverter.DoubleToUInt64Bits (-(DeterministicMath.tanh x))

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    [<Test>]
    let ``tanh stays within the unit interval`` () : unit =
        let property (x : float) : bool =
            let result = DeterministicMath.tanh x
            result >= -1.0 && result <= 1.0

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    [<Test>]
    let ``tanh is monotone`` () : unit =
        let property (a : float, b : float) : bool =
            let smaller, larger = if a <= b then a, b else b, a

            DeterministicMath.tanh smaller <= DeterministicMath.tanh larger
            && DeterministicMath.tanh a <= DeterministicMath.tanh (Math.BitIncrement a)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (Gen.zip genTanhArgument genTanhArgument)) property)

    [<Test>]
    let ``tanh agrees with the host libm to within two ulps`` () : unit =
        // A coarse sanity check rather than a specification: the host's `tanh` is not guaranteed
        // correctly rounded, so where the two disagree PawPrint is expected to be nearer to the
        // exact value, as `tanh is correctly rounded` asserts.
        let property (x : float) : bool =
            ulpDistance (DeterministicMath.tanh x) (Math.Tanh x) <= 2.0

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genTanhArgument) property)

    [<Test>]
    let ``tanh is a pure function of its argument`` () : unit =
        let property (x : float) : bool =
            let first = BitConverter.DoubleToUInt64Bits (DeterministicMath.tanh x)
            first = BitConverter.DoubleToUInt64Bits (DeterministicMath.tanh x)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    /// The IEEE 754-2019 / C17 F.10.2.6 `tanh` special cases, as a table of (x, expected bits).
    let private tanhSpecialCases : (float * uint64) list =
        let ofBits (bits : uint64) : float = BitConverter.UInt64BitsToDouble bits
        let positiveNaN = 0x7FF8000000000000UL
        let negativeNaN = 0xFFF8000000000000UL
        let positiveZero = 0x0000000000000000UL
        let negativeZero = 0x8000000000000000UL
        let one = 0x3FF0000000000000UL
        let minusOne = 0xBFF0000000000000UL

        [
            // tanh(±0) = ±0: sign of zero is specified.
            0.0, positiveZero
            -0.0, negativeZero
            // tanh(±infinity) = ±1.
            infinity, one
            -infinity, minusOne
            // Saturation at large magnitudes and identity at subnormals.
            20.0, one
            -20.0, minusOne
            Double.MaxValue, one
            Double.MinValue, minusOne
            Double.Epsilon, 0x0000000000000001UL
            -Double.Epsilon, 0x8000000000000001UL
            // A NaN propagates with its payload and sign intact, quieted if it was signalling.
            nan, negativeNaN
            ofBits 0x7FF8000000000000UL, positiveNaN
            ofBits 0x7FF8000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF8000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF0000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000001UL, 0x7FF8000000000001UL
        ]

    [<Test>]
    let ``tanh matches the C99 special cases`` () : unit =
        tanhSpecialCases
        |> List.choose (fun (x, expected) ->
            let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.tanh x)

            if actual = expected then
                None
            else
                Some $"tanh(%.17g{x}): expected bits %016x{expected}, got %016x{actual}"
        )
        |> reportFailures

    [<Test>]
    let ``the host agrees about the tanh special cases`` () : unit =
        // No table of permitted alternatives accompanies this one: darwin-arm64, linux-x64 and
        // linux-arm64 all match PawPrint bit-for-bit on every row, including all seven NaN shapes.
        tanhSpecialCases
        |> List.choose (fun (x, expected) ->
            let host = BitConverter.DoubleToUInt64Bits (Math.Tanh x)

            if host = expected then
                None
            else
                Some $"host tanh(%.17g{x}): expected bits %016x{expected}, got %016x{host}"
        )
        |> reportFailures

    /// The natural logarithm of the strictly positive dyadic `n * 2^e`, with `referenceBits` fractional
    /// bits, as `(e + j) ln 2 + 2 atanh((n - 2^j) / (n + 2^j))`, where `2^j` is the power of two that
    /// leaves `n / 2^j` in [sqrt(1/2), sqrt 2). Built from `referenceLnTwo` and a series of its own, so
    /// it shares neither the exponential series nor `DeterministicMath`'s value of ln 2 with
    /// `DeterministicMath.exp`. Each of `referenceLnTwo` and the series is good to a few hundred units of
    /// 2^-`referenceBits`, so for `|e + j|` up to a few thousand the result is good to under 2^-1370.
    let private referenceLnOfDyadic (n : BigInteger, e : int) : BigInteger =
        if n.Sign <= 0 then
            failwith $"referenceLnOfDyadic: %O{n} * 2^%d{e} is not strictly positive"

        // 2^j <= n < 2^(j + 1), and then one more if n / 2^j >= sqrt 2, which is n^2 >= 2^(2j + 1).
        let j =
            let floorLog = int (n.GetBitLength ()) - 1

            if n * n >= (BigInteger.One <<< (2 * floorLog + 1)) then
                floorLog + 1
            else
                floorLog

        let power = BigInteger.One <<< j

        // |q| < (sqrt 2 - 1) / (sqrt 2 + 1) ≈ 0.172, so each term is under a thirty-fourth of the last.
        let q = ((n - power) <<< referenceBits) / (n + power)
        let qSquared = referenceMultiply q q
        let mutable term = q
        let mutable atanhQ = BigInteger.Zero
        let mutable k = 1

        while not term.IsZero do
            atanhQ <- atanhQ + term / BigInteger k
            term <- referenceMultiply term qSquared
            k <- k + 2

        BigInteger (e + j) * referenceLnTwo + (atanhQ <<< 1)

    /// `referenceLnOfDyadic` of each midpoint the exp oracle has needed. Most arguments share their
    /// midpoints with many others (every tiny argument brackets 1, every overflowing one the overflow
    /// threshold), and a logarithm costs about a millisecond.
    let private referenceLnCache =
        System.Collections.Concurrent.ConcurrentDictionary<struct (BigInteger * int), BigInteger> ()

    /// The sign of `x - ln(n * 2^e)`, for a finite double `x` and a strictly positive dyadic `n * 2^e`.
    /// Fails rather than guessing when the two are within 2^-1300 of each other, which
    /// `referenceLnOfDyadic` is not accurate enough to resolve.
    let private compareWithLn (x : float) (n : BigInteger, e : int) : int =
        let lnValue =
            referenceLnCache.GetOrAdd (struct (n, e), (fun (struct (n, e)) -> referenceLnOfDyadic (n, e)))

        // Exact: the exponent of `x`'s last bit is at least -1074, above -referenceBits.
        let difference = atExponent -referenceBits x - lnValue

        if BigInteger.Abs difference <= (BigInteger.One <<< (referenceBits - 1300)) then
            failwith $"compareWithLn: %.17g{x} is within 2^-1300 of ln(%O{n} * 2^%d{e}); the reference cannot decide"

        difference.Sign

    /// Whether the value of `layout` with sign `isNegative` and magnitude bit pattern `magnitudeBits` is
    /// `exp x` rounded to nearest, for a finite double `x`. Decided without computing any exponential:
    /// since `exp` is increasing, the pattern is the nearest exactly when `x` lies between the natural
    /// logarithms of the midpoints it makes with its neighbours, which `gridValue` and `midpointDyadic`
    /// form exactly. The bottom of the grid has no lower midpoint, since `exp x` is positive; the top is
    /// infinity, whose lower midpoint is where IEEE 754 starts rounding to it.
    ///
    /// No tie can occur, so the bracketing is strict. A midpoint is rational, and `exp x` is rational
    /// only at `x = 0` (Lindemann–Weierstrass: `e^a` is transcendental for every non-zero algebraic `a`),
    /// where it is 1, a value of every format.
    let private isCorrectlyRoundedExpIn
        (layout : BinaryLayout)
        (x : float)
        (isNegative : bool, magnitudeBits : BigInteger)
        : bool
        =
        let top = infinityBits layout

        if isNegative || magnitudeBits.Sign < 0 || magnitudeBits > top then
            false
        else

        let here = gridValue layout magnitudeBits

        let aboveLowerMidpoint =
            magnitudeBits.IsZero
            || compareWithLn x (midpointDyadic (gridValue layout (magnitudeBits - BigInteger.One)) here) > 0

        let belowUpperMidpoint =
            magnitudeBits = top
            || compareWithLn x (midpointDyadic here (gridValue layout (magnitudeBits + BigInteger.One))) < 0

        aboveLowerMidpoint && belowUpperMidpoint

    /// The two widths a function is offered at: `System.Math`'s binary64 and `System.MathF`'s binary32.
    [<RequireQualifiedAccess>]
    type private Width =
        | Binary64
        | Binary32

    let private layoutOfWidth (width : Width) : BinaryLayout =
        match width with
        | Width.Binary64 -> binary64Layout
        | Width.Binary32 -> binary32Layout

    /// `x` as a float32, for an `x` that is one exactly.
    let private asSingle (x : float) : float32 =
        let narrowed = float32 x

        if Double.IsNaN x || float narrowed <> x then
            failwith $"asSingle: %.17g{x} is not exactly a float32"

        narrowed

    /// PawPrint's `exp x` at `width`, as a sign and a magnitude bit pattern. At `Binary32`, `x` must be a
    /// float32 value.
    let private pawPrintExp (width : Width) (x : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (DeterministicMath.exp x)
        | Width.Binary32 -> singleSignAndMagnitude (DeterministicMath.expSingle (asSingle x))

    /// The host's `Math.Exp` or `MathF.Exp`, as `pawPrintExp`.
    let private hostExp (width : Width) (x : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (Math.Exp x)
        | Width.Binary32 -> singleSignAndMagnitude (MathF.Exp (asSingle x))

    /// The arguments at which the results of `exp` in a format change character. Approximate, from the
    /// host's `Math.Log`: they only classify and generate arguments, and never judge an answer.
    type private ExpLandmarks =
        {
            /// Significand bits, counting the implicit one.
            Precision : int
            /// The largest exponent of a normal.
            MaxExponent : int
            /// The exponent of the smallest subnormal.
            MinUlpExponent : int
            /// `ln 2^(MaxExponent + 1)`: above about this, `exp x` overflows.
            Overflow : float
            /// `ln` of the smallest normal: below this, `exp x` is subnormal.
            MinNormal : float
            /// `ln` of half the smallest subnormal: below about this, `exp x` rounds to zero.
            RoundsToZero : float
        }

    let private expLandmarks (width : Width) : ExpLandmarks =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let lnTwo = Math.Log 2.0

        {
            Precision = layout.FractionBits + 1
            MaxExponent = bias
            MinUlpExponent = 1 - bias - layout.FractionBits
            Overflow = float (bias + 1) * lnTwo
            MinNormal = float (1 - bias) * lnTwo
            RoundsToZero = float (-bias - layout.FractionBits) * lnTwo
        }

    /// Where a finite `exp` argument lies, for a result of a given width.
    [<RequireQualifiedAccess>]
    type private ExpRegion =
        /// `|x| < 2^-(p+2)`, zeros and subnormals included: `exp x` rounds to 1.
        | Tiny
        /// `|x|` in `[2^-(p+2), 2^-(p-2)]`: straddles where `exp x` first rounds to something other
        /// than 1, near `2^-p` above zero and `-2^-(p+1)` below it.
        | LeavingOne
        /// `2^-(p-2) < |x| < 1`.
        | Small
        /// `1 <= x < Overflow - 2`: normal results above 1.
        | ModeratePositive
        /// Within 2 of `Overflow`: straddles the largest finite result.
        | NearOverflow
        /// Above `Overflow + 2`, to the largest finite argument: the result is infinite.
        | Overflow
        /// `MinNormal + 1 <= x <= -1`: normal results below 1.
        | ModerateNegative
        /// `RoundsToZero + 2 <= x < MinNormal + 1`: subnormal results, and the smallest normals.
        | SubnormalResult
        /// Within 2 of `RoundsToZero`: straddles the smallest subnormal result.
        | NearUnderflow
        /// Below `RoundsToZero - 2`, to the most negative finite argument: the result is zero.
        | Underflow

    let private classifyExpArgument (landmarks : ExpLandmarks) (x : float) : ExpRegion =
        let a = abs x
        let p = landmarks.Precision

        if a < Math.ScaleB (1.0, -(p + 2)) then
            ExpRegion.Tiny
        elif a <= Math.ScaleB (1.0, -(p - 2)) then
            ExpRegion.LeavingOne
        elif a < 1.0 then
            ExpRegion.Small
        elif x > landmarks.Overflow + 2.0 then
            ExpRegion.Overflow
        elif x >= landmarks.Overflow - 2.0 then
            ExpRegion.NearOverflow
        elif x > 0.0 then
            ExpRegion.ModeratePositive
        elif x >= landmarks.MinNormal + 1.0 then
            ExpRegion.ModerateNegative
        elif x >= landmarks.RoundsToZero + 2.0 then
            ExpRegion.SubnormalResult
        elif x >= landmarks.RoundsToZero - 2.0 then
            ExpRegion.NearUnderflow
        else
            ExpRegion.Underflow

    let private everyExpRegion : ExpRegion list =
        [
            ExpRegion.Tiny
            ExpRegion.LeavingOne
            ExpRegion.Small
            ExpRegion.ModeratePositive
            ExpRegion.NearOverflow
            ExpRegion.Overflow
            ExpRegion.ModerateNegative
            ExpRegion.SubnormalResult
            ExpRegion.NearUnderflow
            ExpRegion.Underflow
        ]

    /// Finite arguments of `exp` that are values of `width`, weighted evenly across every `ExpRegion`.
    let private genExpArgument (width : Width) : Gen<float> =
        let landmarks = expLandmarks width
        let p = landmarks.Precision

        let fraction : Gen<float> =
            Gen.choose64 (0L, (1L <<< 52) - 1L)
            |> Gen.map (fun u -> float u / float (1L <<< 52))

        // A magnitude with binary exponent uniform in [lo, hi] and a uniform significand.
        let logUniform (lo : int) (hi : int) : Gen<float> =
            gen {
                let! exponent = Gen.choose (lo, hi)
                let! f = fraction
                return Math.ScaleB (1.0 + f, exponent)
            }

        let uniform (lo : float) (hi : float) : Gen<float> =
            fraction |> Gen.map (fun f -> lo + (hi - lo) * f)

        let withEitherSign (magnitude : Gen<float>) : Gen<float> =
            gen {
                let! m = magnitude
                let! negative = Gen.elements [ false ; true ]
                return if negative then -m else m
            }

        // Below the largest binade, so that narrowing to float32 cannot round up to infinity.
        let hugeMagnitude = logUniform 10 (landmarks.MaxExponent - 1)

        let regions =
            [
                withEitherSign (logUniform landmarks.MinUlpExponent (-(p + 3)))
                withEitherSign (logUniform (-(p + 2)) (-(p - 1)))
                withEitherSign (logUniform (-(p - 2)) -1)
                uniform 1.0 (landmarks.Overflow - 2.0)
                uniform (landmarks.Overflow - 2.0) (landmarks.Overflow + 2.0)
                Gen.oneof
                    [
                        uniform (landmarks.Overflow + 2.0) (landmarks.Overflow + 64.0)
                        hugeMagnitude
                    ]
                uniform (landmarks.MinNormal + 1.0) -1.0
                uniform (landmarks.RoundsToZero + 2.0) (landmarks.MinNormal + 1.0)
                uniform (landmarks.RoundsToZero - 2.0) (landmarks.RoundsToZero + 2.0)
                Gen.oneof
                    [
                        uniform (landmarks.RoundsToZero - 64.0) (landmarks.RoundsToZero - 2.0)
                        hugeMagnitude |> Gen.map (fun m -> -m)
                    ]
            ]

        Gen.oneof regions
        |> Gen.map (fun x ->
            match width with
            | Width.Binary64 -> x
            | Width.Binary32 -> float (float32 x)
        )

    let private checkExpIsCorrectlyRounded (width : Width) : unit =
        let landmarks = expLandmarks width
        let layout = layoutOfWidth width

        let property (cover : ExpRegion -> unit) (x : float) : bool =
            cover (classifyExpArgument landmarks x)
            isCorrectlyRoundedExpIn layout x (pawPrintExp width x)

        let coverage =
            CoverageSample.check propertyConfig (Arb.fromGen (genExpArgument width)) property

        requireCoverage coverage (everyExpRegion |> List.map (fun region -> region, 25))

    [<Test>]
    let ``exp is correctly rounded`` () : unit =
        checkExpIsCorrectlyRounded Width.Binary64

    [<Test>]
    let ``expSingle is correctly rounded`` () : unit =
        checkExpIsCorrectlyRounded Width.Binary32

    /// Arguments of `width` that a random draw is unlikely to produce: each landmark and the doubles or
    /// float32s around it, every multiple of ln 2 across the range (where the exponent of the result
    /// steps), every power of two, the ends of the range, and the bounds of `DeterministicMath`'s
    /// fixed-point band for `exp2` at `±1024` and `-1080` in base 2.
    let private expBoundaryArguments (width : Width) : float list =
        let landmarks = expLandmarks width
        let lnTwo = Math.Log 2.0

        let step (direction : int) (x : float) : float =
            match width with
            | Width.Binary64 ->
                if direction > 0 then
                    Math.BitIncrement x
                else
                    Math.BitDecrement x
            | Width.Binary32 ->
                float (
                    if direction > 0 then
                        MathF.BitIncrement (float32 x)
                    else
                        MathF.BitDecrement (float32 x)
                )

        let neighbourhood (radius : int) (x : float) : float list =
            let x =
                match width with
                | Width.Binary64 -> x
                | Width.Binary32 -> float (float32 x)

            let up = List.scan (fun v _ -> step 1 v) x [ 1..radius ]
            let down = List.scan (fun v _ -> step -1 v) x [ 1..radius ] |> List.tail
            up @ down

        let maxValue, epsilon =
            match width with
            | Width.Binary64 -> Double.MaxValue, Double.Epsilon
            | Width.Binary32 -> float Single.MaxValue, float Single.Epsilon

        let p = landmarks.Precision

        let landmarkNeighbourhoods =
            [
                landmarks.Overflow
                landmarks.MinNormal
                landmarks.RoundsToZero
                float landmarks.MinUlpExponent * lnTwo
                1024.0 * lnTwo
                -1080.0 * lnTwo
                Math.ScaleB (1.0, -p)
                Math.ScaleB (1.0, -(p + 1))
                -Math.ScaleB(1.0, -p)
                -Math.ScaleB(1.0, -(p + 1))
            ]
            |> List.collect (neighbourhood 4)

        let multiplesOfLnTwo =
            [ landmarks.MinUlpExponent - 1 .. landmarks.MaxExponent + 1 ]
            |> List.filter (fun k -> abs k <= 4 || k % 23 = 0)
            |> List.collect (fun k -> neighbourhood 1 (float k * lnTwo))

        let powersOfTwo =
            [ landmarks.MinUlpExponent .. landmarks.MaxExponent ]
            |> List.collect (fun k -> [ Math.ScaleB (1.0, k) ; -Math.ScaleB(1.0, k) ])

        let ends = [ maxValue ; -maxValue ; epsilon ; -epsilon ]

        landmarkNeighbourhoods @ multiplesOfLnTwo @ powersOfTwo @ ends
        |> List.filter Double.IsFinite
        |> List.distinct

    [<Test>]
    let ``exp is correctly rounded at the landmarks, multiples of ln 2, powers of two and ends of the range``
        ()
        : unit
        =
        [ Width.Binary64 ; Width.Binary32 ]
        |> List.collect (fun width ->
            let layout = layoutOfWidth width

            expBoundaryArguments width
            |> List.choose (fun x ->
                let actual = pawPrintExp width x

                if isCorrectlyRoundedExpIn layout x actual then
                    None
                else
                    Some $"%A{width} exp(%.17g{x}) gave magnitude bits %O{snd actual}, which is not correctly rounded"
            )
        )
        |> reportFailures

    [<Test>]
    let ``the exp oracle rejects the neighbours of the right answer`` () : unit =
        // `isCorrectlyRoundedExpIn` is what every other exp test leans on, so check it is not vacuous: of a
        // correctly rounded answer and its neighbours in the grid, it accepts exactly the answer.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let layout = layoutOfWidth width
            let top = infinityBits layout

            let property (x : float) : bool =
                let isNegative, magnitudeBits = pawPrintExp width x

                let neighbours =
                    [ magnitudeBits - BigInteger.One ; magnitudeBits + BigInteger.One ]
                    |> List.filter (fun bits -> bits.Sign >= 0 && bits <= top)

                isCorrectlyRoundedExpIn layout x (isNegative, magnitudeBits)
                && neighbours
                   |> List.forall (fun bits -> not (isCorrectlyRoundedExpIn layout x (isNegative, bits)))

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genExpArgument width)) property)

    [<Test>]
    let ``exp is monotone`` () : unit =
        // Correct rounding of an increasing function gives a non-decreasing one.
        let property (a : float, b : float) : bool =
            let smaller, larger = if a <= b then a, b else b, a
            DeterministicMath.exp smaller <= DeterministicMath.exp larger

        let propertySingle (a : float, b : float) : bool =
            let smaller, larger = if a <= b then a, b else b, a

            DeterministicMath.expSingle (asSingle smaller)
            <= DeterministicMath.expSingle (asSingle larger)

        let pairs (width : Width) : Arbitrary<float * float> =
            Arb.fromGen (Gen.zip (genExpArgument width) (genExpArgument width))

        Check.One (propertyConfig, Prop.forAll (pairs Width.Binary64) property)
        Check.One (propertyConfig, Prop.forAll (pairs Width.Binary32) propertySingle)

    [<Test>]
    let ``exp agrees with the host libm to within one ulp`` () : unit =
        // A sanity check rather than a specification: where the two disagree it is PawPrint that is right,
        // as `exp is correctly rounded` asserts. Measured against MPFR over six million arguments spread
        // like `genExpArgument`'s, glibc 2.44's `exp` on x86-64 was never more than one ulp out.
        let property (x : float) : bool =
            ulpDistance (DeterministicMath.exp x) (Math.Exp x) <= 1.0

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genExpArgument Width.Binary64)) property)

    [<Test>]
    let ``expSingle agrees with the host libm to within one ulp`` () : unit =
        // A sanity check rather than a specification, as for `exp`. glibc 2.44's `expf` is not correctly
        // rounded: measured against MPFR over every finite float32, on x86-64 and on arm64 alike, it was
        // one ulp out on 170 648 arguments (as at 0x1.fefe02p-16, where it is 0.50000006 ulp from exact)
        // and never more.
        let property (x : float) : bool =
            let pawPrintNegative, pawPrintBits = pawPrintExp Width.Binary32 x
            let hostNegative, hostBits = hostExp Width.Binary32 x

            not pawPrintNegative
            && not hostNegative
            && BigInteger.Abs (pawPrintBits - hostBits) <= BigInteger.One

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genExpArgument Width.Binary32)) property)

    [<Test>]
    let ``exp is a pure function of its argument`` () : unit =
        let property (x : float) : bool =
            pawPrintExp Width.Binary64 x = pawPrintExp Width.Binary64 x
            && pawPrintExp Width.Binary32 (float (float32 x)) = pawPrintExp Width.Binary32 (float (float32 x))

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    /// The IEEE 754-2019 / C17 F.10.3.1 `exp` special cases at binary64, as (x, expected bits).
    let private expSpecialCases : (float * uint64) list =
        let ofBits (bits : uint64) : float = BitConverter.UInt64BitsToDouble bits
        let one = 0x3FF0000000000000UL

        [
            // exp(±0) = 1.
            0.0, one
            -0.0, one
            // exp(+infinity) = +infinity and exp(-infinity) = +0.
            infinity, 0x7FF0000000000000UL
            -infinity, 0x0000000000000000UL
            // Overflow and underflow at the ends of the range, and 1 at the smallest arguments.
            Double.MaxValue, 0x7FF0000000000000UL
            Double.MinValue, 0x0000000000000000UL
            Double.Epsilon, one
            -Double.Epsilon, one
            // e, correctly rounded.
            1.0, 0x4005BF0A8B145769UL
            // A NaN propagates with its payload and sign intact, quieted if it was signalling.
            nan, 0xFFF8000000000000UL
            ofBits 0x7FF8000000000000UL, 0x7FF8000000000000UL
            ofBits 0x7FF8000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF8000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF0000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000001UL, 0x7FF8000000000001UL
        ]

    /// The same cases at binary32, as (x, expected bits).
    let private expSingleSpecialCases : (float32 * uint32) list =
        let ofBits (bits : uint32) : float32 = BitConverter.UInt32BitsToSingle bits
        let one = 0x3F800000u

        [
            0.0f, one
            -0.0f, one
            infinityf, 0x7F800000u
            -infinityf, 0x00000000u
            Single.MaxValue, 0x7F800000u
            Single.MinValue, 0x00000000u
            Single.Epsilon, one
            -Single.Epsilon, one
            // e, correctly rounded to binary32.
            1.0f, 0x402DF854u
            nanf, 0xFFC00000u
            ofBits 0x7FC00000u, 0x7FC00000u
            ofBits 0x7FC00123u, 0x7FC00123u
            ofBits 0xFFC00123u, 0xFFC00123u
            ofBits 0x7F800123u, 0x7FC00123u
            ofBits 0xFF800123u, 0xFFC00123u
            ofBits 0x7F800001u, 0x7FC00001u
            ofBits 0x7FBFFFFFu, 0x7FFFFFFFu
        ]

    [<Test>]
    let ``exp matches the C99 special cases`` () : unit =
        let doubles =
            expSpecialCases
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.exp x)

                if actual = expected then
                    None
                else
                    Some $"exp(%.17g{x}): expected bits %016x{expected}, got %016x{actual}"
            )

        let singles =
            expSingleSpecialCases
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.expSingle x)

                if actual = expected then
                    None
                else
                    Some
                        $"expSingle(bits %08x{BitConverter.SingleToUInt32Bits x}): expected bits %08x{expected}, got %08x{actual}"
            )

        doubles @ singles |> reportFailures

    [<Test>]
    let ``the host agrees about the exp special cases`` () : unit =
        let doubles =
            expSpecialCases
            |> List.choose (fun (x, expected) ->
                let host = BitConverter.DoubleToUInt64Bits (Math.Exp x)

                if host = expected then
                    None
                else
                    Some $"host exp(%.17g{x}): expected bits %016x{expected}, got %016x{host}"
            )

        let singles =
            expSingleSpecialCases
            |> List.choose (fun (x, expected) ->
                let host = BitConverter.SingleToUInt32Bits (MathF.Exp x)

                if host = expected then
                    None
                else
                    Some
                        $"host MathF.Exp(bits %08x{BitConverter.SingleToUInt32Bits x}): expected bits %08x{expected}, got %08x{host}"
            )

        doubles @ singles |> reportFailures

    /// The bit pattern of a float32 NaN of either sign, signalling or quiet, with its 23-bit payload drawn
    /// uniformly from the non-zero ones, so that every payload bit is as likely set as clear. (FsCheck's own
    /// `int` is bounded by the test size, and would leave the middle bits of a payload constant.)
    let private genSingleNaNBits : Gen<uint32> =
        gen {
            let! sign = Gen.elements [ 0u ; 0x8000_0000u ]
            let! payload = Gen.choose (1, 0x7F_FFFF)
            return sign ||| 0x7F80_0000u ||| uint32 payload
        }

    [<Test>]
    let ``widenSingle is exact on numbers and quiets a NaN keeping its sign and payload`` () : unit =
        // Over every float32 bit pattern: a number widens to the double of the same value, and a NaN to the
        // quiet double NaN with the same sign whose payload is the float32's, shifted to the top.
        let property (bits : uint32) : bool =
            let x = BitConverter.UInt32BitsToSingle bits
            let widened = BitConverter.DoubleToUInt64Bits (DeterministicMath.widenSingle x)

            if Single.IsNaN x then
                let sign = uint64 (bits >>> 31) <<< 63
                let payload = uint64 (bits &&& 0x003F_FFFFu) <<< 29
                widened = (sign ||| 0x7FF8_0000_0000_0000UL ||| payload)
            else
                widened = BitConverter.DoubleToUInt64Bits (float x)

        let anyBits = Gen.choose64 (0L, int64 UInt32.MaxValue) |> Gen.map uint32

        // Half the draws are NaNs, of either sign and either kind.
        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (Gen.oneof [ anyBits ; genSingleNaNBits ])) property)

    [<Test>]
    let ``expSingle returns every NaN quieted, with its sign and payload`` () : unit =
        let property (bits : uint32) : bool =
            BitConverter.SingleToUInt32Bits (DeterministicMath.expSingle (BitConverter.UInt32BitsToSingle bits)) = (bits
                                                                                                                    ||| 0x0040_0000u)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSingleNaNBits) property)

    /// The signed dyadic value of a finite bit pattern of `layout`, with sign `isNegative`.
    let private signedGridValue
        (layout : BinaryLayout)
        (isNegative : bool, magnitudeBits : BigInteger)
        : BigInteger * int
        =
        let n, e = gridValue layout magnitudeBits
        (if isNegative then -n else n), e

    /// Whether the value of `layout` with sign `isNegative` and magnitude bit pattern `magnitudeBits` is
    /// `log2 x` rounded to nearest, for a strictly positive finite double `x`. Decided without computing
    /// any logarithm: since `2^t` is increasing, the pattern is the nearest exactly when `x` lies strictly
    /// between 2 raised to the midpoints the pattern makes with its neighbours below and above, which
    /// `gridValue` and `midpointDyadic` form exactly. `2^t` is `e^(t ln 2)`, by `compareWithExp`'s Taylor
    /// series of `exp` and `referenceLnTwo`'s `sum 1/(k 2^k)`, neither of which `DeterministicMath.log2`
    /// uses. `t ln 2` is off by under 2^-1370 for any midpoint here (|t| is under 1100), far inside the
    /// 2^-1300 at which `compareWithExp` refuses.
    ///
    /// No tie can occur, so the bracketing is strict. If `log2 x = p/q` in lowest terms, with `x = n 2^a`
    /// and `n` odd, then `n^q 2^(aq) = 2^p`, which forces `n = 1`: `log2 x` is rational only at a power of
    /// two, where it is an integer of at most eleven bits, a value of either format rather than a midpoint.
    /// The one zero result, `log2 1`, is +0 (C17 F.10.3.10), so a negative zero is never right.
    let private isCorrectlyRoundedLog2In
        (layout : BinaryLayout)
        (x : float)
        (isNegative : bool, magnitudeBits : BigInteger)
        : bool
        =
        if magnitudeBits.Sign < 0 || magnitudeBits >= infinityBits layout then
            false
        elif isNegative && magnitudeBits.IsZero then
            false
        else

        let here = signedGridValue layout (isNegative, magnitudeBits)

        // The patterns of the next values down and up, in the order of the reals, stepping through zero
        // from the smallest positive subnormal to the smallest negative one.
        let below =
            if isNegative then (true, magnitudeBits + BigInteger.One)
            elif magnitudeBits.IsZero then (true, BigInteger.One)
            else (false, magnitudeBits - BigInteger.One)

        let above =
            if not isNegative then
                (false, magnitudeBits + BigInteger.One)
            elif magnitudeBits.IsOne then
                (false, BigInteger.Zero)
            else
                (true, magnitudeBits - BigInteger.One)

        // The sign of `x - 2^m`, for `m` the midpoint of `here` and `neighbour`.
        let compareWithPowerOfTwo (neighbour : bool * BigInteger) : int =
            let n, e = midpointDyadic (signedGridValue layout neighbour) here
            // `e` is at least one below the smallest subnormal's exponent, far above -referenceBits, so the
            // shift is left and exact.
            let midpoint = n <<< (e + referenceBits)
            compareWithExp x (floorDivide (midpoint * referenceLnTwo) referenceScale)

        compareWithPowerOfTwo below > 0 && compareWithPowerOfTwo above < 0

    /// The non-negative bit pattern of `x`'s magnitude at `width`. At `Binary32`, `x` must be a float32
    /// value.
    let private magnitudePatternOf (width : Width) (x : float) : uint64 =
        match width with
        | Width.Binary64 -> BitConverter.DoubleToUInt64Bits (abs x)
        | Width.Binary32 -> uint64 (BitConverter.SingleToUInt32Bits (abs (asSingle x)))

    /// The positive value of `width` whose bit pattern is `bits`, as a double.
    let private ofMagnitudePattern (width : Width) (bits : uint64) : float =
        match width with
        | Width.Binary64 -> BitConverter.UInt64BitsToDouble bits
        | Width.Binary32 -> float (BitConverter.UInt32BitsToSingle (uint32 bits))

    /// PawPrint's `log2 x` at `width`, as a sign and a magnitude bit pattern. At `Binary32`, `x` must be a
    /// float32 value.
    let private pawPrintLog2 (width : Width) (x : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (DeterministicMath.log2 x)
        | Width.Binary32 -> singleSignAndMagnitude (DeterministicMath.log2Single (asSingle x))

    /// The host's `Math.Log2` or `MathF.Log2`, as `pawPrintLog2`.
    let private hostLog2 (width : Width) (x : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (Math.Log2 x)
        | Width.Binary32 -> singleSignAndMagnitude (MathF.Log2 (asSingle x))

    /// Whether the finite positive pattern `bits` of `layout` is a power of two: a normal with an all-zero
    /// fraction, or a subnormal with a single bit set.
    let private isPowerOfTwoPattern (layout : BinaryLayout) (bits : uint64) : bool =
        let fraction = bits &&& ((1UL <<< layout.FractionBits) - 1UL)

        if bits >>> layout.FractionBits = 0UL then
            fraction <> 0UL && (fraction &&& (fraction - 1UL)) = 0UL
        else
            fraction = 0UL

    /// Where a strictly positive finite `log2` argument of a given width lies, among the places a uniform
    /// draw over the bit patterns rarely or never reaches. The first case that applies is the one.
    [<RequireQualifiedAccess>]
    type private Log2Region =
        /// An exact power of two, subnormal ones included: the answer is an integer.
        | PowerOfTwo
        /// Within four ulps of a power of two: the answer is just off an integer.
        | NextToPowerOfTwo
        /// Below the smallest normal, where `decompose` supplies no implicit leading bit.
        | Subnormal
        /// Within 2^-12 of 1: the answer is tiny, and only the mantissa contributes to it.
        | NearOne
        /// A normal in the 32 binades at either end of the range: the largest answers of either sign.
        | ExtremeExponent
        | Elsewhere

    let private classifyLog2Argument (width : Width) (x : float) : Log2Region =
        let layout = layoutOfWidth width
        let bits = magnitudePatternOf width x
        let biased = int (bits >>> layout.FractionBits)
        let maxBiased = (1 <<< layout.ExponentBits) - 2

        if isPowerOfTwoPattern layout bits then
            Log2Region.PowerOfTwo
        elif
            [ -4L .. 4L ]
            |> List.exists (fun offset ->
                let neighbour = int64 bits + offset
                neighbour > 0L && isPowerOfTwoPattern layout (uint64 neighbour)
            )
        then
            Log2Region.NextToPowerOfTwo
        elif biased = 0 then
            Log2Region.Subnormal
        elif abs (x - 1.0) <= Math.ScaleB (1.0, -12) then
            Log2Region.NearOne
        elif biased <= 32 || biased > maxBiased - 32 then
            Log2Region.ExtremeExponent
        else
            Log2Region.Elsewhere

    let private everyLog2Region : Log2Region list =
        [
            Log2Region.PowerOfTwo
            Log2Region.NextToPowerOfTwo
            Log2Region.Subnormal
            Log2Region.NearOne
            Log2Region.ExtremeExponent
            Log2Region.Elsewhere
        ]

    /// Strictly positive finite arguments of `log2` that are values of `width`, weighted evenly across
    /// uniform bit patterns and each `Log2Region` other than `Elsewhere`.
    let private genLog2Argument (width : Width) : Gen<float> =
        let layout = layoutOfWidth width
        let f = layout.FractionBits
        let largestFinite = int64 (infinityBits layout) - 1L
        let maxBiased = (1 <<< layout.ExponentBits) - 2
        let fraction = Gen.choose64 (0L, (1L <<< f) - 1L)
        let ofBits (bits : int64) : float = ofMagnitudePattern width (uint64 bits)

        // Every power of two of the format, as an exponent of the smallest subnormal and up.
        let powerOfTwoBits =
            Gen.choose (0, f + maxBiased - 1)
            |> Gen.map (fun k -> if k < f then 1L <<< k else int64 (k - f + 1) <<< f)

        let uniform = Gen.choose64 (1L, largestFinite) |> Gen.map ofBits

        let powerOfTwo = powerOfTwoBits |> Gen.map ofBits

        let nextToPowerOfTwo =
            gen {
                let! bits = powerOfTwoBits
                let! offset = Gen.elements [ -4L ; -3L ; -2L ; -1L ; 1L ; 2L ; 3L ; 4L ]
                // Below the smallest subnormal the step goes upwards instead.
                let stepped = bits + offset
                return ofBits (if stepped > 0L then stepped else bits - offset)
            }

        let subnormal = Gen.choose64 (1L, (1L <<< f) - 1L) |> Gen.map ofBits

        let nearOne =
            gen {
                // Stepping the bit pattern steps through adjacent values, so this is a count of ulps
                // whichever side of 1 it lands; at most 2^(f - 12) of them is within 2^-12 of 1.
                let! magnitude = Gen.choose (0, f - 12)
                let! steps = Gen.choose64 (1L, 1L <<< magnitude)
                let! sign = Gen.elements [ 1L ; -1L ]
                return ofBits (int64 (magnitudePatternOf width 1.0) + sign * steps)
            }

        let extremeExponent =
            gen {
                let! biased = Gen.oneof [ Gen.choose (1, 32) ; Gen.choose (maxBiased - 31, maxBiased) ]
                let! fraction = fraction
                return ofBits ((int64 biased <<< f) ||| fraction)
            }

        Gen.oneof
            [
                uniform
                powerOfTwo
                nextToPowerOfTwo
                subnormal
                nearOne
                extremeExponent
            ]

    let private checkLog2IsCorrectlyRounded (width : Width) : unit =
        let layout = layoutOfWidth width

        let property (cover : Log2Region -> unit) (x : float) : bool =
            cover (classifyLog2Argument width x)
            isCorrectlyRoundedLog2In layout x (pawPrintLog2 width x)

        let coverage =
            CoverageSample.check propertyConfig (Arb.fromGen (genLog2Argument width)) property

        requireCoverage coverage (everyLog2Region |> List.map (fun region -> region, 25))

    [<Test>]
    let ``log2 is correctly rounded`` () : unit =
        checkLog2IsCorrectlyRounded Width.Binary64

    [<Test>]
    let ``log2Single is correctly rounded`` () : unit =
        checkLog2IsCorrectlyRounded Width.Binary32

    /// Arguments of `width` that a random draw is unlikely to produce: every power of two and its
    /// neighbours (four either side of every 23rd, one either side of the rest), the 64 values either
    /// side of 1, both roundings of sqrt 2 and sqrt(1/2) with their neighbours (where the implementation
    /// halves its mantissa), and the ends of the range.
    let private log2BoundaryArguments (width : Width) : float list =
        let layout = layoutOfWidth width
        let f = layout.FractionBits
        let maxBiased = (1 <<< layout.ExponentBits) - 2
        let largestFinite = int64 (infinityBits layout) - 1L

        let around (radius : int) (bits : int64) : int64 list =
            [ -radius .. radius ] |> List.map (fun offset -> bits + int64 offset)

        let powersOfTwo =
            [ 0 .. f + maxBiased - 1 ]
            |> List.collect (fun k ->
                let bits = if k < f then 1L <<< k else int64 (k - f + 1) <<< f
                around (if k % 23 = 0 then 4 else 1) bits
            )

        let one = int64 (magnitudePatternOf width 1.0)

        let nearestBits (x : float) : int64 =
            match width with
            | Width.Binary64 -> BitConverter.DoubleToInt64Bits x
            | Width.Binary32 -> int64 (BitConverter.SingleToInt32Bits (float32 x))

        let squareRoots =
            [ Math.Sqrt 2.0 ; Math.Sqrt 0.5 ] |> List.collect (nearestBits >> around 2)

        let ends = around 2 1L @ around 2 (1L <<< f) @ around 2 largestFinite

        powersOfTwo @ around 64 one @ squareRoots @ ends
        |> List.filter (fun bits -> bits > 0L && bits <= largestFinite)
        |> List.distinct
        |> List.map (uint64 >> ofMagnitudePattern width)

    [<Test>]
    let ``log2 is correctly rounded at powers of two, next to one, at the reduction's boundary and at the ends of the range``
        ()
        : unit
        =
        [ Width.Binary64 ; Width.Binary32 ]
        |> List.collect (fun width ->
            let layout = layoutOfWidth width

            log2BoundaryArguments width
            |> List.choose (fun x ->
                let actual = pawPrintLog2 width x

                if isCorrectlyRoundedLog2In layout x actual then
                    None
                else
                    Some
                        $"%A{width} log2(%.17g{x}) gave sign %b{fst actual} and magnitude bits %O{snd actual}, which is not correctly rounded"
            )
        )
        |> reportFailures

    [<Test>]
    let ``log2 of every power of two is exactly its exponent, at both widths`` () : unit =
        // The answer is an integer there, so it is pinned bit for bit; subnormal powers included, which reach
        // the implementation through a mantissa without its implicit leading bit.
        let doubles =
            [ -1074 .. 1023 ]
            |> List.choose (fun k ->
                let x = Math.ScaleB (1.0, k)
                let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.log2 x)
                let expected = BitConverter.DoubleToUInt64Bits (float k)

                if actual = expected then
                    None
                else
                    Some $"log2(2^%d{k}): expected bits %016x{expected}, got %016x{actual}"
            )

        let singles =
            [ -149 .. 127 ]
            |> List.choose (fun k ->
                let x = MathF.ScaleB (1.0f, k)
                let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.log2Single x)
                let expected = BitConverter.SingleToUInt32Bits (float32 k)

                if actual = expected then
                    None
                else
                    Some $"log2Single(2^%d{k}): expected bits %08x{expected}, got %08x{actual}"
            )

        doubles @ singles |> reportFailures

    [<Test>]
    let ``the log2 oracle rejects the neighbours of the right answer`` () : unit =
        // `isCorrectlyRoundedLog2In` is what every other log2 test leans on, so check it is not vacuous: of a
        // correctly rounded answer, the patterns either side of it with the same sign, and its negation, it
        // accepts exactly the answer.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let layout = layoutOfWidth width

            let property (x : float) : bool =
                let isNegative, magnitudeBits = pawPrintLog2 width x

                let wrong =
                    [
                        isNegative, magnitudeBits - BigInteger.One
                        isNegative, magnitudeBits + BigInteger.One
                        not isNegative, magnitudeBits
                    ]
                    |> List.filter (fun (_, bits) -> bits.Sign >= 0)

                isCorrectlyRoundedLog2In layout x (isNegative, magnitudeBits)
                && wrong
                   |> List.forall (fun answer -> not (isCorrectlyRoundedLog2In layout x answer))

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genLog2Argument width)) property)

    [<Test>]
    let ``log2Fixed is within its error budget, absolutely and relative to the answer`` () : unit =
        // `DeterministicMath.log2`'s docstring budgets the fixed-point value under 2^-245 from log2 x, and
        // under 2^-192 of it relative to log2 x for any x other than 1, which is what makes the tiny answers
        // next to 1 correctly rounded. Checked against `referenceLnOfDyadic` divided by `referenceLnTwo`, at
        // `referenceBits` places.
        let shift = referenceBits - DeterministicMath.fractionBits

        let property (x : float) : bool =
            let reference =
                (referenceLnOfDyadic (DeterministicMath.decompose x) <<< referenceBits)
                / referenceLnTwo

            let error = BigInteger.Abs ((DeterministicMath.log2Fixed x <<< shift) - reference)

            error < (BigInteger.One <<< (referenceBits - 245))
            && (x = 1.0 || (error <<< 192) < BigInteger.Abs reference)

        for width in [ Width.Binary64 ; Width.Binary32 ] do
            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genLog2Argument width)) property)

    [<Test>]
    let ``log2 is monotone`` () : unit =
        // Correct rounding of an increasing function gives a non-decreasing one. Adjacent arguments are the
        // pairs most likely to be reordered, so each draw checks one such pair too.
        let ordered (isNegative : bool, magnitudeBits : BigInteger) : BigInteger =
            if isNegative then -magnitudeBits else magnitudeBits

        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let largestFinite = infinityBits (layoutOfWidth width) - BigInteger.One

            let property (a : float, b : float) : bool =
                let smaller, larger = if a <= b then a, b else b, a
                let aBits = magnitudePatternOf width a

                let nextUp =
                    if BigInteger aBits < largestFinite then
                        ofMagnitudePattern width (aBits + 1UL)
                    else
                        a

                ordered (pawPrintLog2 width smaller) <= ordered (pawPrintLog2 width larger)
                && ordered (pawPrintLog2 width a) <= ordered (pawPrintLog2 width nextUp)

            Check.One (
                propertyConfig,
                Prop.forAll (Arb.fromGen (Gen.zip (genLog2Argument width) (genLog2Argument width))) property
            )

    [<Test>]
    let ``log2 agrees with the host libm to within one ulp, at both widths`` () : unit =
        // A sanity check rather than a specification: where the two disagree it is PawPrint that is right,
        // as `log2 is correctly rounded` asserts. Measured against MPFR, glibc 2.44 on x86-64 was never more
        // than one ulp out. Its `log2` was one ulp out on 4 492 of six million doubles, drawn uniformly over
        // the bit patterns, from [1, 2), from within 2^40 ulps of 1 and from the subnormals; its `log2f`, on
        // x86-64 and arm64 alike, on 313 550 of the 2.14 billion positive finite float32s. Both were exact
        // on every power of two.
        let ordered (isNegative : bool, magnitudeBits : BigInteger) : BigInteger =
            if isNegative then -magnitudeBits else magnitudeBits

        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (x : float) : bool =
                BigInteger.Abs (ordered (pawPrintLog2 width x) - ordered (hostLog2 width x))
                <= BigInteger.One

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genLog2Argument width)) property)

    [<Test>]
    let ``log2 of every negative argument is the positive quiet NaN`` () : unit =
        // A domain error for every x < 0, -infinity included; the payload of the NaN it generates is
        // PawPrint's choice, as for every other generated NaN in this module.
        let property (x : float) : bool =
            let negative = -(abs x)

            if negative = 0.0 then
                true
            else
                BitConverter.DoubleToUInt64Bits (DeterministicMath.log2 negative) = BitConverter.DoubleToUInt64Bits
                    DeterministicMath.quietNaN
                && (
                    // Narrowing can underflow to -0, whose logarithm is the pole rather than a domain error.
                    let single = float32 negative

                    single = 0.0f
                    || BitConverter.SingleToUInt32Bits (DeterministicMath.log2Single single) = 0x7FC0_0000u)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    [<Test>]
    let ``log2 is a pure function of its argument`` () : unit =
        let property (x : float) : bool =
            let single = float32 x

            BitConverter.DoubleToUInt64Bits (DeterministicMath.log2 x) = BitConverter.DoubleToUInt64Bits (
                DeterministicMath.log2 x
            )
            && BitConverter.SingleToUInt32Bits (DeterministicMath.log2Single single) = BitConverter.SingleToUInt32Bits (
                DeterministicMath.log2Single single
            )

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    /// The IEEE 754-2019 / C17 F.10.3.10 `log2` special cases at binary64, and a few exact answers, as
    /// (x, expected bits).
    let private log2SpecialCases : (float * uint64) list =
        let ofBits (bits : uint64) : float = BitConverter.UInt64BitsToDouble bits
        let positiveNaN = 0x7FF8000000000000UL
        let negativeNaN = 0xFFF8000000000000UL

        [
            // log2(1) is +0: the sign of this zero is specified.
            1.0, 0x0000000000000000UL
            // log2(±0) is -infinity, a pole: both zeros alike.
            0.0, 0xFFF0000000000000UL
            -0.0, 0xFFF0000000000000UL
            infinity, 0x7FF0000000000000UL
            // Every negative argument, -infinity included, is a domain error.
            -1.0, positiveNaN
            -Double.Epsilon, positiveNaN
            Double.MinValue, positiveNaN
            -infinity, positiveNaN
            // Exact answers: powers of two, the smallest subnormal among them, and the largest double, whose
            // logarithm is within 2^-52 of 1024 and so rounds to it.
            2.0, 0x3FF0000000000000UL
            0.5, 0xBFF0000000000000UL
            8.0, 0x4008000000000000UL
            Double.Epsilon, 0xC090C80000000000UL
            Double.MaxValue, 0x4090000000000000UL
            // A NaN propagates with its payload and sign intact, quieted if it was signalling. `Double.NaN` is
            // the *negative* quiet NaN.
            nan, negativeNaN
            ofBits 0x7FF8000000000000UL, positiveNaN
            ofBits 0x7FF8000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF8000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF0000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000001UL, 0x7FF8000000000001UL
        ]

    /// The same cases at binary32, as (x, expected bits).
    let private log2SingleSpecialCases : (float32 * uint32) list =
        let ofBits (bits : uint32) : float32 = BitConverter.UInt32BitsToSingle bits
        let positiveNaN = 0x7FC00000u

        [
            1.0f, 0x00000000u
            0.0f, 0xFF800000u
            -0.0f, 0xFF800000u
            infinityf, 0x7F800000u
            -1.0f, positiveNaN
            -Single.Epsilon, positiveNaN
            Single.MinValue, positiveNaN
            -infinityf, positiveNaN
            2.0f, 0x3F800000u
            0.5f, 0xBF800000u
            8.0f, 0x40400000u
            // -149, and 128, within 2^-23 of which log2 of the largest float32 lies.
            Single.Epsilon, 0xC3150000u
            Single.MaxValue, 0x43000000u
            nanf, 0xFFC00000u
            ofBits 0x7FC00000u, positiveNaN
            ofBits 0x7FC00123u, 0x7FC00123u
            ofBits 0xFFC00123u, 0xFFC00123u
            ofBits 0x7F800123u, 0x7FC00123u
            ofBits 0xFF800123u, 0xFFC00123u
            ofBits 0x7F800001u, 0x7FC00001u
            ofBits 0x7FBFFFFFu, 0x7FFFFFFFu
        ]

    [<Test>]
    let ``log2 matches the C99 special cases`` () : unit =
        let doubles =
            log2SpecialCases
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.log2 x)

                if actual = expected then
                    None
                else
                    Some $"log2(%.17g{x}): expected bits %016x{expected}, got %016x{actual}"
            )

        let singles =
            log2SingleSpecialCases
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.log2Single x)

                if actual = expected then
                    None
                else
                    Some
                        $"log2Single(bits %08x{BitConverter.SingleToUInt32Bits x}): expected bits %08x{expected}, got %08x{actual}"
            )

        doubles @ singles |> reportFailures

    /// The rows of `log2SpecialCases` on which the host is allowed to disagree, with the one other answer it
    /// may give. Every row here is a NaN's payload or sign; the zeros, infinities and exact answers admit no
    /// alternative.
    let private log2HostAlternatives : Map<uint64, uint64> =
        let negativeNaN = 0xFFF8000000000000UL

        [
            // The payload of a *freshly generated* NaN is the hardware's: glibc computes it as an invalid
            // arithmetic operation, for which x86 produces the negative quiet NaN. Measured with glibc 2.44:
            // x86-64 gives it at both widths, and arm64 answers every row of both tables as PawPrint does.
            BitConverter.DoubleToUInt64Bits -1.0, negativeNaN
            BitConverter.DoubleToUInt64Bits -Double.Epsilon, negativeNaN
            BitConverter.DoubleToUInt64Bits Double.MinValue, negativeNaN
            BitConverter.DoubleToUInt64Bits -infinity, negativeNaN
            // macOS/Arm's libm hands a *signalling* NaN back unquietened, as its `log` does, where IEEE 754
            // clause 7.2 asks for the quiet one. Measured; its quiet NaNs it returns unchanged, sign included.
            0x7FF0000000000123UL, 0x7FF0000000000123UL
            0xFFF0000000000123UL, 0xFFF0000000000123UL
            0x7FF0000000000001UL, 0x7FF0000000000001UL
        ]
        |> Map.ofList

    /// `log2HostAlternatives` for `log2SingleSpecialCases`, for the same reasons.
    let private log2SingleHostAlternatives : Map<uint32, uint32> =
        let negativeNaN = 0xFFC00000u

        [
            BitConverter.SingleToUInt32Bits -1.0f, negativeNaN
            BitConverter.SingleToUInt32Bits -Single.Epsilon, negativeNaN
            BitConverter.SingleToUInt32Bits Single.MinValue, negativeNaN
            BitConverter.SingleToUInt32Bits -infinityf, negativeNaN
            0x7F800123u, 0x7F800123u
            0xFF800123u, 0xFF800123u
            0x7F800001u, 0x7F800001u
            0x7FBFFFFFu, 0x7FBFFFFFu
        ]
        |> Map.ofList

    /// A message for each `(x, expected, host)` of `cases`, all bit patterns, where the host's answer is
    /// neither `expected` nor the alternative `alternatives` permits at `x`.
    let private hostSpecialCaseFailures<'bits when 'bits : comparison>
        (name : string)
        (alternatives : Map<'bits, 'bits>)
        (format : 'bits -> string)
        (cases : ('bits * 'bits * 'bits) list)
        : string list
        =
        cases
        |> List.choose (fun (x, expected, host) ->
            let permitted =
                match Map.tryFind x alternatives with
                | None -> [ expected ]
                | Some alternative -> [ expected ; alternative ]

            if List.contains host permitted then
                None
            else
                let permitted = permitted |> List.map format |> String.concat " or "
                Some $"host %s{name}(bits %s{format x}): expected bits %s{permitted}, got %s{format host}"
        )

    [<Test>]
    let ``the host agrees about the log2 special cases`` () : unit =
        let doubles =
            log2SpecialCases
            |> List.map (fun (x, expected) ->
                BitConverter.DoubleToUInt64Bits x, expected, BitConverter.DoubleToUInt64Bits (Math.Log2 x)
            )
            |> hostSpecialCaseFailures "Math.Log2" log2HostAlternatives (sprintf "%016x")

        let singles =
            log2SingleSpecialCases
            |> List.map (fun (x, expected) ->
                BitConverter.SingleToUInt32Bits x, expected, BitConverter.SingleToUInt32Bits (MathF.Log2 x)
            )
            |> hostSpecialCaseFailures "MathF.Log2" log2SingleHostAlternatives (sprintf "%08x")

        doubles @ singles |> reportFailures

    [<Test>]
    let ``log2Single returns every NaN quieted, with its sign and payload`` () : unit =
        let property (bits : uint32) : bool =
            BitConverter.SingleToUInt32Bits (DeterministicMath.log2Single (BitConverter.UInt32BitsToSingle bits)) = (bits
                                                                                                                     ||| 0x0040_0000u)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSingleNaNBits) property)

    /// How many fractional bits `referenceAsinhOfDyadic` and `referenceAcoshOfDyadic` carry `m + sqrt(m^2 ± 1)`
    /// to before taking its logarithm.
    let private inverseHyperbolicArgumentBits : int = 1500

    /// asinh of the strictly positive dyadic `n * 2^e`, with `referenceBits` fractional bits, as
    /// `ln(m + sqrt(m^2 + 1))`: an exact integer square root, and `referenceLnOfDyadic`'s `atanh` series and
    /// `referenceLnTwo`, none of which `DeterministicMath.sinh` uses. The logarithm's argument is floored to
    /// `inverseHyperbolicArgumentBits` places, a relative error under 2^-1500 since it is at least 1, and it
    /// is under 2^1026 for every midpoint either format has, so the result is good to under 2^-1370.
    let private referenceAsinhOfDyadic (n : BigInteger, e : int) : BigInteger =
        if n.Sign <= 0 then
            failwith $"referenceAsinhOfDyadic: %O{n} * 2^%d{e} is not strictly positive"

        if e + inverseHyperbolicArgumentBits < 0 then
            failwith $"referenceAsinhOfDyadic: %O{n} * 2^%d{e} has bits below 2^-%d{inverseHyperbolicArgumentBits}"

        let m = n <<< (e + inverseHyperbolicArgumentBits)

        let root =
            DeterministicMath.integerSqrt (m * m + (BigInteger.One <<< (2 * inverseHyperbolicArgumentBits)))

        referenceLnOfDyadic (m + root, -inverseHyperbolicArgumentBits)

    /// `referenceAsinhOfDyadic` of each midpoint the sinh oracle has needed, as `referenceLnCache` is for exp:
    /// every overflowing argument brackets the same threshold.
    let private referenceAsinhCache =
        System.Collections.Concurrent.ConcurrentDictionary<struct (BigInteger * int), BigInteger> ()

    /// The sign of `a - asinh(n * 2^e)`, for a finite double `a` and a strictly positive dyadic `n * 2^e`.
    /// Fails rather than guessing when the two are within 2^-1300 of each other, which
    /// `referenceAsinhOfDyadic` is not accurate enough to resolve.
    let private compareWithAsinh (a : float) (n : BigInteger, e : int) : int =
        let asinhValue =
            referenceAsinhCache.GetOrAdd (struct (n, e), (fun (struct (n, e)) -> referenceAsinhOfDyadic (n, e)))

        // Exact: the exponent of `a`'s last bit is at least -1074, above -referenceBits.
        let difference = atExponent -referenceBits a - asinhValue

        if BigInteger.Abs difference <= (BigInteger.One <<< (referenceBits - 1300)) then
            failwith
                $"compareWithAsinh: %.17g{a} is within 2^-1300 of asinh(%O{n} * 2^%d{e}); the reference cannot decide"

        difference.Sign

    /// Whether the value of `layout` with sign `isNegative` and magnitude bit pattern `magnitudeBits` is
    /// `sinh x` rounded to nearest, for a finite double `x`. Decided without computing any hyperbolic sine or
    /// exponential. `sinh` is odd, so the answer carries the sign of `x`, a zero's included, as C17 F.10.2.5
    /// asks of `sinh(±0)`; and it is increasing, so the magnitude is the nearest exactly when `|x|` lies
    /// between the inverse hyperbolic sines of the midpoints the pattern makes with its neighbours, which
    /// `gridValue` and `midpointDyadic` form exactly. The bottom of the grid has no lower midpoint; the top is
    /// infinity, whose lower midpoint is where IEEE 754 starts rounding to it.
    ///
    /// No tie can occur, so the bracketing is strict. For a non-zero rational `x`, `e^x` is transcendental
    /// (Lindemann–Weierstrass), and `sinh x = s` makes `e^x` a root of `t^2 - 2 s t - 1`, which it could not be
    /// for a rational `s`.
    let private isCorrectlyRoundedSinhIn
        (layout : BinaryLayout)
        (x : float)
        (isNegative : bool, magnitudeBits : BigInteger)
        : bool
        =
        let top = infinityBits layout

        if
            isNegative <> Double.IsNegative x
            || magnitudeBits.Sign < 0
            || magnitudeBits > top
        then
            false
        elif x = 0.0 then
            magnitudeBits.IsZero
        else

        let a = abs x
        let here = gridValue layout magnitudeBits

        let aboveLowerMidpoint =
            magnitudeBits.IsZero
            || compareWithAsinh a (midpointDyadic (gridValue layout (magnitudeBits - BigInteger.One)) here) > 0

        let belowUpperMidpoint =
            magnitudeBits = top
            || compareWithAsinh a (midpointDyadic here (gridValue layout (magnitudeBits + BigInteger.One))) < 0

        aboveLowerMidpoint && belowUpperMidpoint

    /// PawPrint's `sinh x` at `width`, as a sign and a magnitude bit pattern. At `Binary32`, `x` must be a
    /// float32 value.
    let private pawPrintSinh (width : Width) (x : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (DeterministicMath.sinh x)
        | Width.Binary32 -> singleSignAndMagnitude (DeterministicMath.sinhSingle (asSingle x))

    /// The host's `Math.Sinh` or `MathF.Sinh`, as `pawPrintSinh`.
    let private hostSinh (width : Width) (x : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (Math.Sinh x)
        | Width.Binary32 -> singleSignAndMagnitude (MathF.Sinh (asSingle x))

    /// A sign and magnitude pattern as a point on a line where adjacent values of the format are adjacent
    /// integers, so that the difference of two is a count of ulps and their order is the order of the values.
    let private orderedPattern (isNegative : bool, magnitudeBits : BigInteger) : BigInteger =
        if isNegative then -magnitudeBits else magnitudeBits

    /// Approximately where `sinh` and `cosh` overflow at `width`: `asinh 2^(emax + 1)` and `acosh 2^(emax + 1)`
    /// are both about `(emax + 2) ln 2`, from the host's `Math.Log`. It only classifies and generates
    /// arguments, and never judges an answer.
    let private hyperbolicOverflowLandmark (width : Width) : float =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        float (bias + 2) * Math.Log 2.0

    /// Where a finite `sinh` or `cosh` argument lies, for a result of a given width with `p` significand bits.
    /// Only `|x|` matters, since `sinh` is odd and `cosh` even. The two functions share their landmarks: each
    /// is the first term of its series, `x` or 1, until the second, `x^3 / 6` or `x^2 / 2`, reaches half an
    /// ulp of the first, which happens near `|x| = 2^-(p/2)` for both, and each overflows near
    /// `hyperbolicOverflowLandmark`.
    [<RequireQualifiedAccess>]
    type private HyperbolicRegion =
        /// A zero or a subnormal of the width.
        | Subnormal
        /// A normal below 2^-(p/2 + 2): `sinh x - x` is under a sixteenth of an ulp of `x`, and `cosh x - 1`
        /// under a sixteenth of an ulp of 1.
        | FirstTermOnly
        /// `|x|` in [2^-(p/2 + 2), 2^-(p/2 - 3)]: straddles where `sinh x` first rounds to something other than
        /// `x`, near `cbrt(3 ulp(x))`, and `cosh x` to something other than 1, near `sqrt(ulp(1))`.
        | LeavingFirstTerm
        /// Above that, below 1.
        | Small
        /// `1 <= |x| < Overflow - 2`.
        | Moderate
        /// Within 2 of `hyperbolicOverflowLandmark`: straddles the largest finite result.
        | NearOverflow
        /// Above `hyperbolicOverflowLandmark + 2`, to the largest finite argument: the result is infinite.
        | Overflow

    let private everyHyperbolicRegion : HyperbolicRegion list =
        [
            HyperbolicRegion.Subnormal
            HyperbolicRegion.FirstTermOnly
            HyperbolicRegion.LeavingFirstTerm
            HyperbolicRegion.Small
            HyperbolicRegion.Moderate
            HyperbolicRegion.NearOverflow
            HyperbolicRegion.Overflow
        ]

    let private classifyHyperbolicArgument (width : Width) (x : float) : HyperbolicRegion =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let half = (layout.FractionBits + 1) / 2
        let overflow = hyperbolicOverflowLandmark width
        let a = abs x

        if a < Math.ScaleB (1.0, 1 - bias) then
            HyperbolicRegion.Subnormal
        elif a < Math.ScaleB (1.0, -(half + 2)) then
            HyperbolicRegion.FirstTermOnly
        elif a <= Math.ScaleB (1.0, -(half - 3)) then
            HyperbolicRegion.LeavingFirstTerm
        elif a < 1.0 then
            HyperbolicRegion.Small
        elif a < overflow - 2.0 then
            HyperbolicRegion.Moderate
        elif a <= overflow + 2.0 then
            HyperbolicRegion.NearOverflow
        else
            HyperbolicRegion.Overflow

    /// Finite arguments of `sinh` or `cosh` that are values of `width`, of either sign, weighted evenly across
    /// every `HyperbolicRegion`.
    let private genHyperbolicArgument (width : Width) : Gen<float> =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let half = (layout.FractionBits + 1) / 2
        let overflow = hyperbolicOverflowLandmark width

        let fraction : Gen<float> =
            Gen.choose64 (0L, (1L <<< 52) - 1L)
            |> Gen.map (fun u -> float u / float (1L <<< 52))

        // A magnitude with binary exponent uniform in [lo, hi] and a uniform significand.
        let logUniform (lo : int) (hi : int) : Gen<float> =
            gen {
                let! exponent = Gen.choose (lo, hi)
                let! f = fraction
                return Math.ScaleB (1.0 + f, exponent)
            }

        let uniform (lo : float) (hi : float) : Gen<float> =
            fraction |> Gen.map (fun f -> lo + (hi - lo) * f)

        // Zeros included.
        let subnormal =
            Gen.choose64 (0L, (1L <<< layout.FractionBits) - 1L)
            |> Gen.map (uint64 >> ofMagnitudePattern width)

        let regions =
            [
                subnormal
                logUniform (1 - bias) (-(half + 3))
                logUniform (-(half + 2)) (-(half - 2))
                logUniform (-(half - 3)) -1
                uniform 1.0 (overflow - 2.0)
                uniform (overflow - 2.0) (overflow + 2.0)
                // Below the largest binade, so that narrowing to float32 cannot round up to infinity.
                Gen.oneof [ uniform (overflow + 2.0) (overflow + 64.0) ; logUniform 10 (bias - 1) ]
            ]

        gen {
            let! magnitude = Gen.oneof regions
            let! negative = Gen.elements [ false ; true ]
            let x = if negative then -magnitude else magnitude

            return
                match width with
                | Width.Binary64 -> x
                | Width.Binary32 -> float (float32 x)
        }

    let private checkSinhIsCorrectlyRounded (width : Width) : unit =
        let layout = layoutOfWidth width

        let property (cover : HyperbolicRegion -> unit) (x : float) : bool =
            cover (classifyHyperbolicArgument width x)
            isCorrectlyRoundedSinhIn layout x (pawPrintSinh width x)

        let coverage =
            CoverageSample.check propertyConfig (Arb.fromGen (genHyperbolicArgument width)) property

        requireCoverage coverage (everyHyperbolicRegion |> List.map (fun region -> region, 25))

    [<Test>]
    let ``sinh is correctly rounded`` () : unit =
        checkSinhIsCorrectlyRounded Width.Binary64

    [<Test>]
    let ``sinhSingle is correctly rounded`` () : unit =
        checkSinhIsCorrectlyRounded Width.Binary32

    /// Arguments of `width` that a random draw is unlikely to produce, each with its negation: four ulps either
    /// side of each of `centres`, where the function in hand has a boundary of its own; the values around
    /// where `sinh` and `cosh` overflow; one ulp either side of every multiple of ln 2 up to the overflow (four
    /// either side of the first few and of every 23rd), where the exponent of `e^x` steps; every power of two
    /// up to 2^10 with its neighbours, `1024` among them; the subnormals next to zero and to the smallest
    /// normal; and the ends of the range.
    let private hyperbolicBoundaryArguments (width : Width) (centres : float list) : float list =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let lnTwo = Math.Log 2.0

        let step (direction : int) (x : float) : float =
            match width with
            | Width.Binary64 ->
                if direction > 0 then
                    Math.BitIncrement x
                else
                    Math.BitDecrement x
            | Width.Binary32 ->
                float (
                    if direction > 0 then
                        MathF.BitIncrement (float32 x)
                    else
                        MathF.BitDecrement (float32 x)
                )

        let neighbourhood (radius : int) (x : float) : float list =
            let x =
                match width with
                | Width.Binary64 -> x
                | Width.Binary32 -> float (float32 x)

            let up = List.scan (fun v _ -> step 1 v) x [ 1..radius ]
            let down = List.scan (fun v _ -> step -1 v) x [ 1..radius ] |> List.tail
            up @ down

        let ownBoundaries = centres |> List.collect (neighbourhood 4)

        let multiplesOfLnTwo =
            [ 1 .. bias + 3 ]
            |> List.collect (fun k -> neighbourhood (if k <= 4 || k % 23 = 0 then 4 else 1) (float k * lnTwo))

        let powersOfTwo =
            [ 1 - bias - layout.FractionBits .. 10 ]
            |> List.collect (fun k -> neighbourhood 1 (Math.ScaleB (1.0, k)))

        let maxValue, epsilon, minNormal =
            match width with
            | Width.Binary64 -> Double.MaxValue, Double.Epsilon, Math.ScaleB (1.0, -1022)
            | Width.Binary32 -> float Single.MaxValue, float Single.Epsilon, Math.ScaleB (1.0, -126)

        let others =
            neighbourhood 8 (hyperbolicOverflowLandmark width)
            @ neighbourhood 4 epsilon
            @ neighbourhood 4 minNormal
            @ [ maxValue ; step -1 maxValue ]

        ownBoundaries @ multiplesOfLnTwo @ powersOfTwo @ others
        |> List.filter (fun x -> Double.IsFinite x && x > 0.0)
        |> List.collect (fun x -> [ x ; -x ])
        |> List.distinct

    /// `hyperbolicBoundaryArguments` with, in each binade near where `sinh x` first rounds to something other
    /// than `x`, the argument where it does.
    let private sinhBoundaryArguments (width : Width) : float list =
        let p = (layoutOfWidth width).FractionBits + 1

        // In the binade [2^k, 2^(k+1)), `sinh x - x ≈ x^3 / 6` first reaches half an ulp, 2^(k - p), at
        // `cbrt(3 * 2^(k - p + 1))`.
        [ -(p / 2 + 3) .. -(p / 2 - 3) ]
        |> List.map (fun k -> Math.Cbrt (3.0 * Math.ScaleB (1.0, k - p + 1)))
        |> hyperbolicBoundaryArguments width

    [<Test>]
    let ``sinh is correctly rounded at the overflow, where it leaves its argument, at multiples of ln 2, powers of two and ends of the range``
        ()
        : unit
        =
        [ Width.Binary64 ; Width.Binary32 ]
        |> List.collect (fun width ->
            let layout = layoutOfWidth width

            sinhBoundaryArguments width
            |> List.choose (fun x ->
                let actual = pawPrintSinh width x

                if isCorrectlyRoundedSinhIn layout x actual then
                    None
                else
                    Some
                        $"%A{width} sinh(%.17g{x}) gave sign %b{fst actual} and magnitude bits %O{snd actual}, which is not correctly rounded"
            )
        )
        |> reportFailures

    [<Test>]
    let ``the sinh oracle rejects the neighbours of the right answer`` () : unit =
        // `isCorrectlyRoundedSinhIn` is what every other sinh test leans on, so check it is not vacuous: of a
        // correctly rounded answer, the patterns either side of it with the same sign, and its negation, it
        // accepts exactly the answer.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let layout = layoutOfWidth width
            let top = infinityBits layout

            let property (x : float) : bool =
                let isNegative, magnitudeBits = pawPrintSinh width x

                let wrong =
                    [
                        isNegative, magnitudeBits - BigInteger.One
                        isNegative, magnitudeBits + BigInteger.One
                        not isNegative, magnitudeBits
                    ]
                    |> List.filter (fun (_, bits) -> bits.Sign >= 0 && bits <= top)

                isCorrectlyRoundedSinhIn layout x (isNegative, magnitudeBits)
                && wrong
                   |> List.forall (fun answer -> not (isCorrectlyRoundedSinhIn layout x answer))

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genHyperbolicArgument width)) property)

    [<Test>]
    let ``sinh is odd, bit for bit, at both widths`` () : unit =
        // IEEE 754-2019 clause 9.2 requires an operation defined by an odd function to be odd under
        // roundTiesToEven, so the sign is the only bit `-x` may change.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (x : float) : bool =
                let isNegative, magnitudeBits = pawPrintSinh width x
                pawPrintSinh width -x = (not isNegative, magnitudeBits)

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genHyperbolicArgument width)) property)

    [<Test>]
    let ``sinh moves away from zero, at both widths`` () : unit =
        // `|sinh x| > |x|` for every x other than zero, and `|x|` is a value of the format, so rounding cannot
        // bring the answer below it.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (x : float) : bool =
                let isNegative, magnitudeBits = pawPrintSinh width x

                isNegative = Double.IsNegative x
                && magnitudeBits >= BigInteger (magnitudePatternOf width x)

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genHyperbolicArgument width)) property)

    [<Test>]
    let ``sinh is monotone`` () : unit =
        // Correct rounding of an increasing function gives a non-decreasing one. Adjacent arguments are the
        // pairs most likely to be reordered, so each draw checks one such pair too.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let nextUp (x : float) : float =
                match width with
                | Width.Binary64 -> Math.BitIncrement x
                | Width.Binary32 -> float (MathF.BitIncrement (asSingle x))

            let property (a : float, b : float) : bool =
                let smaller, larger = if a <= b then a, b else b, a
                let above = nextUp a

                orderedPattern (pawPrintSinh width smaller)
                <= orderedPattern (pawPrintSinh width larger)
                && (not (Double.IsFinite above)
                    || orderedPattern (pawPrintSinh width a)
                       <= orderedPattern (pawPrintSinh width above))

            Check.One (
                propertyConfig,
                Prop.forAll (Arb.fromGen (Gen.zip (genHyperbolicArgument width) (genHyperbolicArgument width))) property
            )

    [<Test>]
    let ``sinh agrees with the host libm to within two ulps, at both widths`` () : unit =
        // A sanity check rather than a specification: where the two disagree it is PawPrint that is right, as
        // `sinh is correctly rounded` asserts. Measured against MPFR, glibc 2.44's `sinh` on x86-64 was correctly
        // rounded on all of six million doubles spread like `genHyperbolicArgument`'s, and its `sinhf` on every positive
        // finite float32. macOS/Arm's was not: one ulp out on 7 408 of the doubles and on 390 187 of the float32s,
        // and never more. The bound is two because a host outside the devshell may have an older glibc, which is
        // further out: 2.40's `sinhf` gives `0x3e66748e` for `0x3e648d8f`, on x86-64 and arm64 alike, two ulps
        // below the correctly rounded `0x3e667490`.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (x : float) : bool =
                BigInteger.Abs (orderedPattern (pawPrintSinh width x) - orderedPattern (hostSinh width x))
                <= BigInteger 2

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genHyperbolicArgument width)) property)

    [<Test>]
    let ``sinh is a pure function of its argument`` () : unit =
        let property (x : float) : bool =
            let single = float (float32 x)

            pawPrintSinh Width.Binary64 x = pawPrintSinh Width.Binary64 x
            && pawPrintSinh Width.Binary32 single = pawPrintSinh Width.Binary32 single

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    /// The IEEE 754-2019 / C17 F.10.2.5 `sinh` special cases at binary64, and a few exact answers, as
    /// (x, expected bits).
    let private sinhSpecialCases : (float * uint64) list =
        let ofBits (bits : uint64) : float = BitConverter.UInt64BitsToDouble bits

        [
            // sinh(±0) is ±0, sinh(±infinity) is ±infinity: the signs are specified.
            0.0, 0x0000000000000000UL
            -0.0, 0x8000000000000000UL
            infinity, 0x7FF0000000000000UL
            -infinity, 0xFFF0000000000000UL
            // The smallest subnormals are their own answers, and the largest doubles overflow.
            Double.Epsilon, 0x0000000000000001UL
            -Double.Epsilon, 0x8000000000000001UL
            Double.MaxValue, 0x7FF0000000000000UL
            Double.MinValue, 0xFFF0000000000000UL
            // sinh 1 = (e - 1/e) / 2, correctly rounded.
            1.0, 0x3FF2CD9FC44EB982UL
            -1.0, 0xBFF2CD9FC44EB982UL
            // A NaN propagates with its payload and sign intact, quieted if it was signalling. `Double.NaN` is the
            // *negative* quiet NaN.
            nan, 0xFFF8000000000000UL
            ofBits 0x7FF8000000000000UL, 0x7FF8000000000000UL
            ofBits 0x7FF8000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF8000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF0000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000001UL, 0x7FF8000000000001UL
        ]

    /// The same cases at binary32, as (x, expected bits).
    let private sinhSingleSpecialCases : (float32 * uint32) list =
        let ofBits (bits : uint32) : float32 = BitConverter.UInt32BitsToSingle bits

        [
            0.0f, 0x00000000u
            -0.0f, 0x80000000u
            infinityf, 0x7F800000u
            -infinityf, 0xFF800000u
            Single.Epsilon, 0x00000001u
            -Single.Epsilon, 0x80000001u
            Single.MaxValue, 0x7F800000u
            Single.MinValue, 0xFF800000u
            // sinh 1, correctly rounded to binary32.
            1.0f, 0x3F966CFEu
            -1.0f, 0xBF966CFEu
            nanf, 0xFFC00000u
            ofBits 0x7FC00000u, 0x7FC00000u
            ofBits 0x7FC00123u, 0x7FC00123u
            ofBits 0xFFC00123u, 0xFFC00123u
            ofBits 0x7F800123u, 0x7FC00123u
            ofBits 0xFF800123u, 0xFFC00123u
            ofBits 0x7F800001u, 0x7FC00001u
            ofBits 0x7FBFFFFFu, 0x7FFFFFFFu
        ]

    [<Test>]
    let ``sinh matches the C99 special cases`` () : unit =
        let doubles =
            sinhSpecialCases
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.sinh x)

                if actual = expected then
                    None
                else
                    Some $"sinh(%.17g{x}): expected bits %016x{expected}, got %016x{actual}"
            )

        let singles =
            sinhSingleSpecialCases
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.sinhSingle x)

                if actual = expected then
                    None
                else
                    Some
                        $"sinhSingle(bits %08x{BitConverter.SingleToUInt32Bits x}): expected bits %08x{expected}, got %08x{actual}"
            )

        doubles @ singles |> reportFailures

    [<Test>]
    let ``the host agrees about the sinh special cases`` () : unit =
        // `sinh` never generates a NaN, and glibc 2.44 (x86-64) and macOS/Arm's libm both quieten a signalling
        // one, so unlike the logarithms' tables this one admits no alternative answer. Measured.
        let doubles =
            sinhSpecialCases
            |> List.choose (fun (x, expected) ->
                let host = BitConverter.DoubleToUInt64Bits (Math.Sinh x)

                if host = expected then
                    None
                else
                    Some $"host Math.Sinh(%.17g{x}): expected bits %016x{expected}, got %016x{host}"
            )

        let singles =
            sinhSingleSpecialCases
            |> List.choose (fun (x, expected) ->
                let host = BitConverter.SingleToUInt32Bits (MathF.Sinh x)

                if host = expected then
                    None
                else
                    Some
                        $"host MathF.Sinh(bits %08x{BitConverter.SingleToUInt32Bits x}): expected bits %08x{expected}, got %08x{host}"
            )

        doubles @ singles |> reportFailures

    [<Test>]
    let ``sinhSingle returns every NaN quieted, with its sign and payload`` () : unit =
        let property (bits : uint32) : bool =
            BitConverter.SingleToUInt32Bits (DeterministicMath.sinhSingle (BitConverter.UInt32BitsToSingle bits)) = (bits
                                                                                                                     ||| 0x0040_0000u)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSingleNaNBits) property)

    [<Test>]
    let ``sinhSingle rounds once, where narrowing the correctly rounded double would not`` () : unit =
        // At this float32, sinh x lies just under the midpoint between x and the next float32 up, so close to it
        // that the correctly rounded double is that midpoint; narrowing it breaks the tie to the even neighbour
        // above, one ulp from the right answer, which is x itself. An exhaustive MPFR search over the positive
        // float32s found no other such argument, so with its negation these are the only two.
        let x = BitConverter.UInt32BitsToSingle 0x3A12_85FFu

        for x in [ x ; -x ] do
            let rounded = DeterministicMath.sinhSingle x
            let narrowed = float32 (DeterministicMath.sinh (float x))

            BitConverter.SingleToUInt32Bits rounded
            |> shouldEqual (BitConverter.SingleToUInt32Bits x)

            BitConverter.SingleToUInt32Bits narrowed
            |> shouldEqual (BitConverter.SingleToUInt32Bits x + 1u)

            isCorrectlyRoundedSinhIn binary32Layout (float x) (singleSignAndMagnitude rounded)
            |> shouldEqual true

    /// acosh of the dyadic `n * 2^e`, which must be at least 1, with `referenceBits` fractional bits, as
    /// `ln(m + sqrt(m^2 - 1))`: an exact integer square root, and `referenceLnOfDyadic`'s `atanh` series and
    /// `referenceLnTwo`, none of which `DeterministicMath.cosh` uses. `m^2 - 1` is formed exactly at
    /// `inverseHyperbolicArgumentBits` places and its root floored, so the logarithm's argument is off by under
    /// 2^-1500, relative as well since it is at least 1, however near 1 `m` is; and it is under 2^1026 for
    /// every midpoint either format has, so the result is good to under 2^-1370.
    let private referenceAcoshOfDyadic (n : BigInteger, e : int) : BigInteger =
        if e + inverseHyperbolicArgumentBits < 0 then
            failwith $"referenceAcoshOfDyadic: %O{n} * 2^%d{e} has bits below 2^-%d{inverseHyperbolicArgumentBits}"

        let m = n <<< (e + inverseHyperbolicArgumentBits)
        let one = BigInteger.One <<< inverseHyperbolicArgumentBits

        if m < one then
            failwith $"referenceAcoshOfDyadic: %O{n} * 2^%d{e} is below 1"

        let root = DeterministicMath.integerSqrt (m * m - one * one)
        referenceLnOfDyadic (m + root, -inverseHyperbolicArgumentBits)

    /// `referenceAcoshOfDyadic` of each midpoint the cosh oracle has needed: every tiny argument brackets the
    /// same midpoint above 1, and every overflowing one the same threshold.
    let private referenceAcoshCache =
        System.Collections.Concurrent.ConcurrentDictionary<struct (BigInteger * int), BigInteger> ()

    /// The sign of `cosh a - n * 2^e`, for a finite non-negative double `a` and a strictly positive dyadic
    /// `n * 2^e`, never 1. Below 1 the answer is +1, since `cosh a` is at least 1; otherwise, `cosh` being
    /// increasing on [0, infinity), it is the sign of `a - acosh(n * 2^e)`. Fails rather than guessing when
    /// those two are within 2^-1300 of each other, which `referenceAcoshOfDyadic` is not accurate enough to
    /// resolve.
    let private compareCoshWith (a : float) (n : BigInteger, e : int) : int =
        if Double.IsNegative a then
            failwith $"compareCoshWith: %.17g{a} is negative"

        let againstOne = compareDyadic (n, e) (BigInteger.One, 0)

        if againstOne = 0 then
            failwith "compareCoshWith: compared with exactly 1, which is no midpoint of either format"
        elif againstOne < 0 then
            1
        else

        let acoshValue =
            referenceAcoshCache.GetOrAdd (struct (n, e), (fun (struct (n, e)) -> referenceAcoshOfDyadic (n, e)))

        // Exact: the exponent of `a`'s last bit is at least -1074, above -referenceBits.
        let difference = atExponent -referenceBits a - acoshValue

        if BigInteger.Abs difference <= (BigInteger.One <<< (referenceBits - 1300)) then
            failwith
                $"compareCoshWith: %.17g{a} is within 2^-1300 of acosh(%O{n} * 2^%d{e}); the reference cannot decide"

        difference.Sign

    /// Whether the value of `layout` with sign `isNegative` and magnitude bit pattern `magnitudeBits` is
    /// `cosh x` rounded to nearest, for a finite double `x`. Decided without computing any hyperbolic cosine or
    /// exponential. `cosh` is positive and even, so the answer is positive and depends on `|x|` alone; and it
    /// is increasing in `|x|`, so the magnitude is the nearest exactly when `cosh |x|` lies between the
    /// midpoints the pattern makes with its neighbours, which `gridValue` and `midpointDyadic` form exactly
    /// and `compareCoshWith` places. A midpoint below 1, such as the one under the answer 1, lies below every
    /// `cosh x`. The top of the grid is infinity, whose lower midpoint is where IEEE 754 starts rounding to it.
    ///
    /// No tie can occur, so the bracketing is strict. `cosh 0` is 1, which is no midpoint; and for a non-zero
    /// rational `x`, `e^x` is transcendental (Lindemann–Weierstrass), and `cosh x = c` makes `e^x` a root of
    /// `t^2 - 2 c t + 1`, which it could not be for a rational `c`.
    let private isCorrectlyRoundedCoshIn
        (layout : BinaryLayout)
        (x : float)
        (isNegative : bool, magnitudeBits : BigInteger)
        : bool
        =
        let top = infinityBits layout

        if isNegative || magnitudeBits.Sign < 0 || magnitudeBits > top then
            false
        else

        let a = abs x
        let here = gridValue layout magnitudeBits

        let aboveLowerMidpoint =
            magnitudeBits.IsZero
            || compareCoshWith a (midpointDyadic (gridValue layout (magnitudeBits - BigInteger.One)) here) > 0

        let belowUpperMidpoint =
            magnitudeBits = top
            || compareCoshWith a (midpointDyadic here (gridValue layout (magnitudeBits + BigInteger.One))) < 0

        aboveLowerMidpoint && belowUpperMidpoint

    /// PawPrint's `cosh x` at `width`, as a sign and a magnitude bit pattern. At `Binary32`, `x` must be a
    /// float32 value.
    let private pawPrintCosh (width : Width) (x : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (DeterministicMath.cosh x)
        | Width.Binary32 -> singleSignAndMagnitude (DeterministicMath.coshSingle (asSingle x))

    /// The host's `Math.Cosh` or `MathF.Cosh`, as `pawPrintCosh`.
    let private hostCosh (width : Width) (x : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (Math.Cosh x)
        | Width.Binary32 -> singleSignAndMagnitude (MathF.Cosh (asSingle x))

    let private checkCoshIsCorrectlyRounded (width : Width) : unit =
        let layout = layoutOfWidth width

        let property (cover : HyperbolicRegion -> unit) (x : float) : bool =
            cover (classifyHyperbolicArgument width x)
            isCorrectlyRoundedCoshIn layout x (pawPrintCosh width x)

        let coverage =
            CoverageSample.check propertyConfig (Arb.fromGen (genHyperbolicArgument width)) property

        requireCoverage coverage (everyHyperbolicRegion |> List.map (fun region -> region, 25))

    [<Test>]
    let ``cosh is correctly rounded`` () : unit =
        checkCoshIsCorrectlyRounded Width.Binary64

    [<Test>]
    let ``coshSingle is correctly rounded`` () : unit =
        checkCoshIsCorrectlyRounded Width.Binary32

    /// `hyperbolicBoundaryArguments` with the first few arguments where `cosh x - 1 ≈ x^2 / 2` crosses a
    /// midpoint above 1, which are at `sqrt((2j + 1) 2^(1 - p))`, the first of them where `cosh x` stops
    /// rounding to 1; and the arguments where `cosh x` reaches 2, 4, 8 and 16 and its ulp doubles.
    let private coshBoundaryArguments (width : Width) : float list =
        let p = (layoutOfWidth width).FractionBits + 1

        let crossings =
            [ 0..3 ]
            |> List.map (fun j -> Math.Sqrt (float (2 * j + 1) * Math.ScaleB (1.0, 1 - p)))

        let binadeEdges = [ 1..4 ] |> List.map (fun k -> Math.Acosh (Math.ScaleB (1.0, k)))

        hyperbolicBoundaryArguments width (crossings @ binadeEdges)

    [<Test>]
    let ``cosh is correctly rounded at the overflow, where it leaves 1, at multiples of ln 2, powers of two and ends of the range``
        ()
        : unit
        =
        [ Width.Binary64 ; Width.Binary32 ]
        |> List.collect (fun width ->
            let layout = layoutOfWidth width

            coshBoundaryArguments width
            |> List.choose (fun x ->
                let actual = pawPrintCosh width x

                if isCorrectlyRoundedCoshIn layout x actual then
                    None
                else
                    Some
                        $"%A{width} cosh(%.17g{x}) gave sign %b{fst actual} and magnitude bits %O{snd actual}, which is not correctly rounded"
            )
        )
        |> reportFailures

    [<Test>]
    let ``the cosh oracle rejects the neighbours of the right answer`` () : unit =
        // `isCorrectlyRoundedCoshIn` is what every other cosh test leans on, so check it is not vacuous: of a
        // correctly rounded answer, the patterns either side of it, and its negation, it accepts exactly the
        // answer. Below the answer 1 that includes `1 - ulp`, whose upper midpoint is under 1.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let layout = layoutOfWidth width
            let top = infinityBits layout

            let property (x : float) : bool =
                let isNegative, magnitudeBits = pawPrintCosh width x

                let wrong =
                    [
                        isNegative, magnitudeBits - BigInteger.One
                        isNegative, magnitudeBits + BigInteger.One
                        not isNegative, magnitudeBits
                    ]
                    |> List.filter (fun (_, bits) -> bits.Sign >= 0 && bits <= top)

                isCorrectlyRoundedCoshIn layout x (isNegative, magnitudeBits)
                && wrong
                   |> List.forall (fun answer -> not (isCorrectlyRoundedCoshIn layout x answer))

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genHyperbolicArgument width)) property)

    [<Test>]
    let ``cosh is even, bit for bit, at both widths`` () : unit =
        // IEEE 754-2019 clause 9.2 requires an operation defined by an even function to be even, for every
        // rounding attribute.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (x : float) : bool =
                pawPrintCosh width -x = pawPrintCosh width x

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genHyperbolicArgument width)) property)

    [<Test>]
    let ``cosh is at least 1, at least |x| and at least |sinh x|, at both widths`` () : unit =
        // `cosh x` exceeds each of 1, `|x|` and `|sinh x|` for every x other than zero. The first two are values
        // of the format, so rounding cannot bring the answer below them; and correct rounding is monotone, so the
        // rounded `cosh x` is at least the rounded `|sinh x|`.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let one = BigInteger (magnitudePatternOf width 1.0)

            let property (x : float) : bool =
                let isNegative, magnitudeBits = pawPrintCosh width x
                let _, sinhMagnitudeBits = pawPrintSinh width x

                not isNegative
                && magnitudeBits >= one
                && magnitudeBits >= BigInteger (magnitudePatternOf width x)
                && magnitudeBits >= sinhMagnitudeBits

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genHyperbolicArgument width)) property)

    [<Test>]
    let ``cosh is monotone in the magnitude of its argument`` () : unit =
        // Correct rounding of a function increasing in `|x|` gives one non-decreasing in `|x|`. Adjacent
        // magnitudes are the pairs most likely to be reordered, so each draw checks one such pair too.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let nextUp (x : float) : float =
                match width with
                | Width.Binary64 -> Math.BitIncrement x
                | Width.Binary32 -> float (MathF.BitIncrement (asSingle x))

            let property (a : float, b : float) : bool =
                let smaller, larger = if abs a <= abs b then a, b else b, a
                let above = nextUp (abs a)

                orderedPattern (pawPrintCosh width smaller)
                <= orderedPattern (pawPrintCosh width larger)
                && (not (Double.IsFinite above)
                    || orderedPattern (pawPrintCosh width a)
                       <= orderedPattern (pawPrintCosh width above))

            Check.One (
                propertyConfig,
                Prop.forAll (Arb.fromGen (Gen.zip (genHyperbolicArgument width) (genHyperbolicArgument width))) property
            )

    [<Test>]
    let ``cosh agrees with the host libm to within two ulps, at both widths`` () : unit =
        // A sanity check rather than a specification: where the two disagree it is PawPrint that is right, as
        // `cosh is correctly rounded` asserts. Measured against MPFR, glibc 2.44's `cosh` on x86-64 was correctly
        // rounded on all of six million doubles spread like `genHyperbolicArgument`'s, and its `coshf` on every
        // positive finite float32. macOS/Arm's was not: one ulp out on 6 467 of the doubles and on 371 100 of the
        // float32s, and never more. The bound is two because a host outside the devshell may have an older
        // glibc, which is further out: 2.40's `cosh` on x86-64 was two ulps out on 4 245 of the doubles (at
        // `-0x1.631d3eb95713ap+9`, for one), and its `coshf` on 1 779 of the float32s (at `0x42b17fcc`, for one).
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (x : float) : bool =
                BigInteger.Abs (orderedPattern (pawPrintCosh width x) - orderedPattern (hostCosh width x))
                <= BigInteger 2

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genHyperbolicArgument width)) property)

    [<Test>]
    let ``cosh is a pure function of its argument`` () : unit =
        let property (x : float) : bool =
            let single = float (float32 x)

            pawPrintCosh Width.Binary64 x = pawPrintCosh Width.Binary64 x
            && pawPrintCosh Width.Binary32 single = pawPrintCosh Width.Binary32 single

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    /// The IEEE 754-2019 / C17 F.10.2.4 `cosh` special cases at binary64, and the ends of the range, as
    /// (x, expected bits).
    let private coshSpecialCases : (float * uint64) list =
        let ofBits (bits : uint64) : float = BitConverter.UInt64BitsToDouble bits

        [
            // cosh(±0) is 1 and cosh(±infinity) is +infinity, for either sign of the argument.
            0.0, 0x3FF0000000000000UL
            -0.0, 0x3FF0000000000000UL
            infinity, 0x7FF0000000000000UL
            -infinity, 0x7FF0000000000000UL
            // The smallest subnormals give 1, and the largest doubles overflow.
            Double.Epsilon, 0x3FF0000000000000UL
            -Double.Epsilon, 0x3FF0000000000000UL
            Double.MaxValue, 0x7FF0000000000000UL
            Double.MinValue, 0x7FF0000000000000UL
            // A NaN propagates with its payload and sign intact, quieted if it was signalling. `Double.NaN` is the
            // *negative* quiet NaN.
            nan, 0xFFF8000000000000UL
            ofBits 0x7FF8000000000000UL, 0x7FF8000000000000UL
            ofBits 0x7FF8000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF8000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF0000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000001UL, 0x7FF8000000000001UL
        ]

    /// The same cases at binary32, as (x, expected bits).
    let private coshSingleSpecialCases : (float32 * uint32) list =
        let ofBits (bits : uint32) : float32 = BitConverter.UInt32BitsToSingle bits

        [
            0.0f, 0x3F800000u
            -0.0f, 0x3F800000u
            infinityf, 0x7F800000u
            -infinityf, 0x7F800000u
            Single.Epsilon, 0x3F800000u
            -Single.Epsilon, 0x3F800000u
            Single.MaxValue, 0x7F800000u
            Single.MinValue, 0x7F800000u
            nanf, 0xFFC00000u
            ofBits 0x7FC00000u, 0x7FC00000u
            ofBits 0x7FC00123u, 0x7FC00123u
            ofBits 0xFFC00123u, 0xFFC00123u
            ofBits 0x7F800123u, 0x7FC00123u
            ofBits 0xFF800123u, 0xFFC00123u
            ofBits 0x7F800001u, 0x7FC00001u
            ofBits 0x7FBFFFFFu, 0x7FFFFFFFu
        ]

    [<Test>]
    let ``cosh matches the C99 special cases`` () : unit =
        let doubles =
            coshSpecialCases
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.cosh x)

                if actual = expected then
                    None
                else
                    Some $"cosh(%.17g{x}): expected bits %016x{expected}, got %016x{actual}"
            )

        let singles =
            coshSingleSpecialCases
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.coshSingle x)

                if actual = expected then
                    None
                else
                    Some
                        $"coshSingle(bits %08x{BitConverter.SingleToUInt32Bits x}): expected bits %08x{expected}, got %08x{actual}"
            )

        doubles @ singles |> reportFailures

    [<Test>]
    let ``cosh 1 is (e + 1/e) / 2, correctly rounded, at both widths`` () : unit =
        // Computed independently, from an 80-digit `decimal` e. Not in the special-case tables, which the host
        // is held to as well: glibc 2.40's `coshf` gives `0x3fc583aa` here, one ulp low.
        for x in [ 1.0 ; -1.0 ] do
            BitConverter.DoubleToUInt64Bits (DeterministicMath.cosh x)
            |> shouldEqual 0x3FF8B07551D9F550UL

            BitConverter.SingleToUInt32Bits (DeterministicMath.coshSingle (float32 x))
            |> shouldEqual 0x3FC583ABu

    /// Where a host libm may answer a row of `coshSpecialCases` other than as PawPrint does, as (x bits,
    /// permitted host bits).
    let private coshHostAlternatives : Map<uint64, uint64> =
        [
            // macOS/Arm's libm clears the sign of a NaN, as it would were it computing cosh |x|; IEEE 754-2019
            // clause 6.3 does not specify the sign of a NaN result. Measured; glibc 2.40 and 2.44 (x86-64) keep
            // it, as PawPrint does.
            0xFFF8000000000000UL, 0x7FF8000000000000UL
            0xFFF8000000000123UL, 0x7FF8000000000123UL
            0xFFF0000000000123UL, 0x7FF8000000000123UL
        ]
        |> Map.ofList

    /// `coshHostAlternatives` for `coshSingleSpecialCases`, for the same reason.
    let private coshSingleHostAlternatives : Map<uint32, uint32> =
        [
            0xFFC00000u, 0x7FC00000u
            0xFFC00123u, 0x7FC00123u
            0xFF800123u, 0x7FC00123u
        ]
        |> Map.ofList

    [<Test>]
    let ``the host agrees about the cosh special cases`` () : unit =
        // Every libm measured quietens a signalling NaN and keeps its payload, so the only freedom is the sign.
        let doubles =
            coshSpecialCases
            |> List.map (fun (x, expected) ->
                BitConverter.DoubleToUInt64Bits x, expected, BitConverter.DoubleToUInt64Bits (Math.Cosh x)
            )
            |> hostSpecialCaseFailures "Math.Cosh" coshHostAlternatives (sprintf "%016x")

        let singles =
            coshSingleSpecialCases
            |> List.map (fun (x, expected) ->
                BitConverter.SingleToUInt32Bits x, expected, BitConverter.SingleToUInt32Bits (MathF.Cosh x)
            )
            |> hostSpecialCaseFailures "MathF.Cosh" coshSingleHostAlternatives (sprintf "%08x")

        doubles @ singles |> reportFailures

    [<Test>]
    let ``coshSingle returns every NaN quieted, with its sign and payload`` () : unit =
        let property (bits : uint32) : bool =
            BitConverter.SingleToUInt32Bits (DeterministicMath.coshSingle (BitConverter.UInt32BitsToSingle bits)) = (bits
                                                                                                                     ||| 0x0040_0000u)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSingleNaNBits) property)

    /// The fractional bits `tanReferencePi` carries. The tan oracle subtracts up to 2^1023 multiples of it from
    /// an argument and still wants the difference good to 2474 places.
    let private tanReferencePiBits : int = 2600

    /// `atan(a / b)` with `bits` fractional bits, for integers with `0 <= a <= b / 2`, by Euler's accelerated
    /// series `atan t = sum over n >= 0 of (2^(2n) (n!)^2 / (2n + 1)!) t^(2n + 1) / (1 + t^2)^(n + 1)`, whose
    /// terms are positive and each at most `t^2 / (1 + t^2)`, a fifth here, of the one before. It is neither the
    /// Taylor series `DeterministicMath.pi` is summed with nor the one `referenceAtanReciprocal` is. Each term is
    /// truncated once, which with the shrinking carries an error under 1.25 units into the next, and there are
    /// under `bits / 2` of them, so the sum is off by under 2^-(bits - 12).
    let private eulerAtanSeries (bits : int) (a : BigInteger) (b : BigInteger) : BigInteger =
        if a.Sign < 0 || b.Sign <= 0 || a * BigInteger 2 > b then
            failwith $"eulerAtanSeries: %O{a} / %O{b} is not in [0, 1/2]"

        let aSquared = a * a
        let denominator = aSquared + b * b
        let mutable term = ((a * b) <<< bits) / denominator
        let mutable acc = BigInteger.Zero
        let mutable n = 0

        while not term.IsZero do
            acc <- acc + term
            n <- n + 1
            term <- term * aSquared * BigInteger (2 * n) / (denominator * BigInteger (2 * n + 1))

        acc

    /// pi with `tanReferencePiBits` fractional bits, by Euler's 1755 formula `pi = 20 atan(1/7) + 8 atan(3/79)`,
    /// each arctangent by `eulerAtanSeries`: neither the formula nor the series of `DeterministicMath.pi` or of
    /// `referencePi`. Off by under 28 * 2^-2588, under 2^-2583.
    let private tanReferencePi : BigInteger =
        BigInteger 20 * eulerAtanSeries tanReferencePiBits BigInteger.One (BigInteger 7)
        + BigInteger 8 * eulerAtanSeries tanReferencePiBits (BigInteger 3) (BigInteger 79)

    [<Test>]
    let ``the tan oracle's pi agrees with its published decimal expansion and with the other two`` () : unit =
        (tanReferencePi * BigInteger.Pow (BigInteger 10, 60)) >>> tanReferencePiBits
        |> shouldEqual (BigInteger.Parse "3141592653589793238462643383279502884197169399375105820974944")

        let atReferenceBits = tanReferencePi >>> (tanReferencePiBits - referenceBits)

        BigInteger.Abs (atReferenceBits - referencePi) >>> (referenceBits - 1300)
        |> shouldEqual BigInteger.Zero

        let machin = DeterministicMath.pi >>> (DeterministicMath.piBits - 1300)

        BigInteger.Abs (machin - (tanReferencePi >>> (tanReferencePiBits - 1300)))
        |> shouldBeSmallerThan (BigInteger 2)

    /// What `tanReferencePi` can be off by, in units of its last place: under 2^-2583 is under 2^17 of 2^-2600.
    let private tanReferencePiSlack : BigInteger = BigInteger.One <<< 17

    /// `None` when `value`, with `DeterministicMath.piBits` fractional bits, is within half a unit of pi / 2^`halvings`,
    /// judged against `tanReferencePi`, which neither Machin's formula nor its Taylor series computes; otherwise how far
    /// off it is, in units.
    let private piCorrectlyRoundedDiscrepancy (name : string) (value : BigInteger) (halvings : int) : string option =
        // In units of 2^-(tanReferencePiBits + halvings), pi / 2^halvings is `tanReferencePi`, give or take the slack.
        let shift = tanReferencePiBits + halvings - DeterministicMath.piBits
        let distance = BigInteger.Abs ((value <<< shift) - tanReferencePi)
        let halfUnit = BigInteger.One <<< (shift - 1)

        if distance + tanReferencePiSlack < halfUnit then
            None
        else
            let units = float (distance >>> (shift - 20)) / float (1 <<< 20)

            Some
                $"%s{name} is %.4f{units} units of 2^-%d{DeterministicMath.piBits} from its value, not within half a unit"

    [<Test>]
    let ``pi and pi/2 are each correctly rounded to piBits places`` () : unit =
        // `reduceModuloQuarterTurn` subtracts up to 2^1023 multiples of `piOverTwo`, so the error it leaves scales with
        // the multiple, and its accuracy argument takes `piOverTwo` within half a unit; `atan`, `asin`, `acos` and
        // `atan2` read `pi` and multiples of it at these places too.
        [
            piCorrectlyRoundedDiscrepancy "pi" DeterministicMath.pi 0
            piCorrectlyRoundedDiscrepancy "piOverTwo" DeterministicMath.piOverTwo 1
        ]
        |> List.choose id
        |> reportFailures

    [<Test>]
    let ``pi and pi/2 floored to fractionBits places are the floors of the real ones`` () : unit =
        // `atan`, `asin`, `acos` and `atan2` take pi/2 and pi floored to fixed point, and count each off by under
        // 2^-256. That holds when the floor of `pi` at those places is the floor of pi itself, which the reference
        // settles unless pi lies within its slack of a multiple of 2^-fractionBits.
        [
            for halvings in [ 0 ; 1 ] do
                let implementation =
                    DeterministicMath.pi
                    >>> (DeterministicMath.piBits + halvings - DeterministicMath.fractionBits)

                let shift = tanReferencePiBits + halvings - DeterministicMath.fractionBits
                let below = (tanReferencePi - tanReferencePiSlack) >>> shift
                let above = (tanReferencePi + tanReferencePiSlack) >>> shift

                if below <> above then
                    $"pi / 2^%d{halvings} lies too near a multiple of 2^-%d{DeterministicMath.fractionBits} for the reference to floor"
                elif implementation <> below then
                    $"pi / 2^%d{halvings} floored to %d{DeterministicMath.fractionBits} places is %O{implementation}, not %O{below}"
        ]
        |> reportFailures

    /// Kahan's witness for binary64 range reduction: the double from 1/2 up nearest a non-zero multiple of pi/2.
    let private kahansWitness : float =
        DeterministicMath.roundToDouble (BigInteger 6381956970095103L) 797

    /// Finite doubles for the quarter-turn reduction: `genFiniteDouble`'s, and as often again one from the top 64
    /// binades, where `k`, and with it the error `piOverTwo` contributes, is largest, and the largest double and
    /// Kahan's witness themselves.
    let private genReductionArgument : Gen<float> =
        let genHuge =
            gen {
                let! sign = Gen.elements [ 0UL ; 1UL ]
                let! biasedExponent = Gen.choose (2046 - 63, 2046)
                let! fraction = Gen.choose64 (0L, 0xF_FFFF_FFFF_FFFFL)

                return
                    BitConverter.UInt64BitsToDouble (
                        (sign <<< 63) ||| (uint64 biasedExponent <<< 52) ||| uint64 fraction
                    )
            }

        Gen.frequency
            [
                4, genFiniteDouble
                4, genHuge
                1, Gen.elements [ Double.MaxValue ; -Double.MaxValue ; kahansWitness ; -kahansWitness ]
            ]

    /// `None` when `reduceModuloQuarterTurn x` gives `(k % 4, r)` with `|x| - k pi/2 - r` within the bound
    /// `reduceModuloQuarterTurn` states, for `k` the integer nearest `|x| / (pi/2)`: at least `-k 2^-(piBits + 1)`,
    /// `piOverTwo`'s half unit times `k`, and below that plus 2^-fractionBits, the flooring of `r`. pi/2 is
    /// `tanReferencePi`'s, not the implementation's, so the bound covers the implementation's error in pi/2 too.
    let private quarterTurnReductionDiscrepancy (x : float) : string option =
        let quadrant, r = DeterministicMath.reduceModuloQuarterTurn x
        let mantissa, exponent = DeterministicMath.decompose (abs x)

        // In units of 2^-(tanReferencePiBits + 1), pi/2 is `tanReferencePi`, off by under the slack.
        let unitBits = tanReferencePiBits + 1
        let xUnits = mantissa <<< (exponent + unitBits)
        let k = (BigInteger 2 * xUnits + tanReferencePi) / (BigInteger 2 * tanReferencePi)
        let rUnits = r <<< (unitBits - DeterministicMath.fractionBits)
        let residual = xUnits - k * tanReferencePi - rUnits

        let reductionError =
            (k <<< (unitBits - DeterministicMath.piBits - 1)) + k * tanReferencePiSlack

        let flooring = BigInteger.One <<< (unitBits - DeterministicMath.fractionBits)

        if int (k &&& BigInteger 3) <> quadrant then
            Some $"%.17g{x}: the quadrant is %d{quadrant}, but the nearest multiple of pi/2 is %O{k}"
        elif residual < -reductionError || residual >= flooring + reductionError then
            let magnitude = BigInteger.Abs residual

            let log2Residual =
                if magnitude.IsZero then
                    Double.NegativeInfinity
                else
                    float (magnitude.GetBitLength ()) - float unitBits

            let sign = if residual.Sign < 0 then "-" else ""

            Some
                $"%.17g{x}: |x| - k pi/2 - r is %s{sign}2^%.0f{log2Residual} or so, outside [-k 2^-%d{DeterministicMath.piBits + 1}, 2^-%d{DeterministicMath.fractionBits} + k 2^-%d{DeterministicMath.piBits + 1})"
        else
            None

    [<Test>]
    let ``the quarter-turn reduction reconstructs its argument`` () : unit =
        // `|x| = k pi/2 + r` is the whole content of the reduction, so assert exactly that, against a pi/2 the
        // implementation did not compute, within the error its docstring states. A wrong quadrant shows up as the
        // wrong residue of `k`, and a remainder off by more than its stated error as a residual outside the bound.
        [ Double.MaxValue ; -Double.MaxValue ; kahansWitness ; -kahansWitness ]
        |> List.choose quarterTurnReductionDiscrepancy
        |> reportFailures

        let property (x : float) : bool =
            match quarterTurnReductionDiscrepancy x with
            | None -> true
            | Some failure -> failwith failure

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genReductionArgument) property)

    /// `sum over j < 60 of (-1)^j r^(2j + p) / (2j + q)!` exactly, as a numerator over a positive denominator, for
    /// `r = rFixed 2^-fractionBits`: `cos r` for `(p, q) = (0, 0)`, `sin r` for `(1, 1)` and `sin r / r` for `(0, 1)`.
    /// The series alternates, and for `|r| <= 1` its terms decrease, so what it leaves off is under the next term, at
    /// most `1 / 120!`, under 2^-660.
    let private exactTrigPartialSum (rFixed : BigInteger) (p : int) (q : int) : BigInteger * BigInteger =
        let terms = 60
        let topPower = 2 * (terms - 1) + p
        let topFactorialIndex = 2 * (terms - 1) + q

        // `n! / m!` for `m <= n`.
        let fallingFactorial (n : int) (m : int) : BigInteger =
            Seq.fold (fun (acc : BigInteger) (i : int) -> acc * BigInteger i) BigInteger.One (seq { m + 1 .. n })

        let denominator =
            (BigInteger.One <<< (DeterministicMath.fractionBits * topPower))
            * fallingFactorial topFactorialIndex 0

        let numerator =
            seq { 0 .. terms - 1 }
            |> Seq.sumBy (fun j ->
                let power = 2 * j + p
                let factorialIndex = 2 * j + q

                let magnitude =
                    (BigInteger.Pow (rFixed, power)
                     <<< (DeterministicMath.fractionBits * (topPower - power)))
                    * fallingFactorial topFactorialIndex factorialIndex

                if j % 2 = 0 then magnitude else -magnitude
            )

        numerator, denominator

    /// The error `trigSeries` states, in units of 2^-fractionBits: under 16 of them.
    let private trigSeriesBoundUnits : BigInteger = BigInteger 16

    /// `None` when `trigSeries`, seeded as `name` says and given `r^2` floored to fixed point, is within
    /// `trigSeriesBoundUnits` of the exact series of `rFixed 2^-fractionBits`; otherwise by how much it is off.
    let private trigSeriesDiscrepancy (name : string) (p : int) (q : int) (rFixed : BigInteger) : string option =
        let fractionBits = DeterministicMath.fractionBits
        let scale = BigInteger.One <<< fractionBits
        let rSquared = (rFixed * rFixed) >>> fractionBits
        let initialTerm = if p = 1 then rFixed else scale
        let actual = DeterministicMath.trigSeries initialTerm q rSquared
        let numerator, denominator = exactTrigPartialSum rFixed p q

        // `actual 2^-fractionBits - numerator / denominator`, times `denominator 2^fractionBits`.
        let difference = actual * denominator - (numerator <<< fractionBits)

        // The partial sum's own error, under 2^-660, is under `denominator 2^-404` in these units.
        if BigInteger.Abs difference + (denominator >>> 400) + BigInteger.One < trigSeriesBoundUnits * denominator then
            None
        else
            let units =
                float ((BigInteger.Abs difference <<< 20) / denominator) / float (1 <<< 20)

            Some $"%s{name} at r = %O{rFixed} * 2^-%d{fractionBits}: off by %.4f{units} units"

    /// Fixed-point arguments the reduction can hand the trig series: anywhere in [-pi/4, pi/4], concentrated as often
    /// again between 0.55 and 0.75 in magnitude, where the series' error is largest, and as often again on small
    /// magnitudes of every size down to 2^-128.
    let private genReducedArgument : Gen<BigInteger> =
        let scale = BigInteger.One <<< DeterministicMath.fractionBits

        let quarterTurn =
            DeterministicMath.pi
            >>> (DeterministicMath.piBits + 2 - DeterministicMath.fractionBits)

        // A uniform draw from [0, bound), from 64-bit pieces.
        let below (bound : BigInteger) : Gen<BigInteger> =
            let pieces = int (bound.GetBitLength () / 63L) + 2

            Gen.listOfLength pieces (Gen.choose64 (0L, Int64.MaxValue))
            |> Gen.map (fun words ->
                let wide =
                    words
                    |> List.fold (fun (acc : BigInteger) (w : int64) -> (acc <<< 63) + BigInteger w) BigInteger.Zero

                wide % bound
            )

        let middle = below ((scale * BigInteger 20) / BigInteger 100)

        let magnitude =
            Gen.frequency
                [
                    1, below (quarterTurn + BigInteger.One)
                    1, Gen.map (fun m -> m + (scale * BigInteger 55) / BigInteger 100) middle
                    1,
                    Gen.choose (128, DeterministicMath.fractionBits - 1)
                    |> Gen.bind (fun bits -> below (BigInteger.One <<< bits))
                ]

        gen {
            let! m = magnitude
            let! negative = Gen.elements [ false ; true ]
            return if negative then -m else m
        }

    [<Test>]
    let ``the trig series is within its stated error of the exact series`` () : unit =
        // `cos` and `sin` evaluate the series at the reduced argument, `(r, 1)` for sin r and `(1, 0)` for cos r, and
        // `tan` evaluates `(1, 1)`, sin r / r, beside the cosine. Each is checked against the Taylor series summed
        // exactly in rationals rather than term by term in fixed point.
        let check (rFixed : BigInteger) : string list =
            [
                trigSeriesDiscrepancy "cos" 0 0 rFixed
                trigSeriesDiscrepancy "sin" 1 1 rFixed
                trigSeriesDiscrepancy "sin r / r" 0 1 rFixed
            ]
            |> List.choose id

        let scale = BigInteger.One <<< DeterministicMath.fractionBits

        let quarterTurn =
            DeterministicMath.pi
            >>> (DeterministicMath.piBits + 2 - DeterministicMath.fractionBits)

        // 0.6875 is exact, and the cos series is several units off there; the ends of the interval are where the
        // terms are largest.
        [
            (scale * BigInteger 11) / BigInteger 16
            quarterTurn
            -quarterTurn
            BigInteger.One
        ]
        |> List.collect check
        |> reportFailures

        let property (rFixed : BigInteger) : bool =
            match check rFixed with
            | [] -> true
            | failures -> failwith (String.concat "\n" failures)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genReducedArgument) property)

    /// `atan(a / b)` with `bits` fractional bits, for integers `a >= 0` and `b > 0` and `bits` at most
    /// `tanReferencePiBits - 16`. The argument is brought into [0, 1/2] by `atan t = pi/2 - atan(1/t)` above 1 and
    /// `atan t = pi/4 - atan((1 - t) / (1 + t))` above 1/2, with `tanReferencePi` floored to `bits` places; so the
    /// result is off by under 2^-(bits - 13).
    let private referenceAtanOfRatio (bits : int) (a : BigInteger) (b : BigInteger) : BigInteger =
        let pi = tanReferencePi >>> (tanReferencePiBits - bits)

        let atMostOne (a : BigInteger) (b : BigInteger) : BigInteger =
            if a * BigInteger 2 > b then
                (pi >>> 2) - eulerAtanSeries bits (b - a) (b + a)
            else
                eulerAtanSeries bits a b

        if a > b then (pi >>> 1) - atMostOne b a else atMostOne a b

    /// `atan(n * 2^e)` with `bits` fractional bits, as `referenceAtanOfRatio`.
    let private referenceAtanOfDyadic (bits : int) (n : BigInteger, e : int) : BigInteger =
        let a, b =
            if e >= 0 then
                BigInteger.Abs n <<< e, BigInteger.One
            else
                BigInteger.Abs n, BigInteger.One <<< -e

        let magnitude = referenceAtanOfRatio bits a b
        if n.Sign < 0 then -magnitude else magnitude

    /// `(|x| - k pi, k)` for a finite double `x` and the integer `k` nearest `|x| / pi`, the first with
    /// `tanReferencePiBits` fractional bits. `|x|` is exact at that precision and `k pi` is off by under
    /// `k 2^-2583`, which is under 2^-1560 for any double.
    let private reduceModuloHalfTurn (x : float) : BigInteger * BigInteger =
        let mantissa, exponent = DeterministicMath.decompose (abs x)
        let xFixed = mantissa <<< (exponent + tanReferencePiBits)
        let k = (BigInteger 2 * xFixed + tanReferencePi) / (BigInteger 2 * tanReferencePi)
        xFixed - k * tanReferencePi, k

    /// The fractional bits the tan oracle works to for a non-zero finite `x`: 1400, and one more for each octave
    /// `|x|` lies below 1, so that it always resolves `|x|` to at least 1400 bits of its own magnitude. At most
    /// 2474, for the smallest subnormal.
    let private tanOracleBits (x : float) : int =
        let mantissa, exponent = DeterministicMath.decompose (abs x)
        let floorLog2 = int (mantissa.GetBitLength ()) - 1 + exponent
        1400 + max 0 -floorLog2

    /// The sign of `tan |x| - m`, for a finite non-zero double `x` and a dyadic `m = n * 2^e` of either sign.
    /// `|x|` lies in `(k pi - pi/2, k pi + pi/2)` for `k` the integer nearest `|x| / pi`, and on that interval
    /// `tan` increases from -infinity to +infinity, so this is the sign of `(|x| - k pi) - atan m`, with `atan m`
    /// in (-pi/2, pi/2). `reduceModuloHalfTurn` gives the first term and `referenceAtanOfDyadic` the second, and
    /// at `tanOracleBits x` places their difference is off by under 2^-(bits - 14). Fails rather than guessing
    /// when it is within 2^-(bits - 100).
    let private compareTanWith (x : float) (m : BigInteger * int) : int =
        let bits = tanOracleBits x
        let reduced, _ = reduceModuloHalfTurn x

        let difference =
            (reduced >>> (tanReferencePiBits - bits)) - referenceAtanOfDyadic bits m

        if BigInteger.Abs difference <= (BigInteger.One <<< 100) then
            let n, e = m

            failwith
                $"compareTanWith: tan |%.17g{x}| is too near %O{n} * 2^%d{e} for the reference to decide; the gap is under 2^-%d{bits - 100}"

        difference.Sign

    /// The patterns of the values of `layout` next below and next above the value with sign `isNegative` and
    /// magnitude bit pattern `magnitudeBits`, in the order of the reals, stepping through zero between the
    /// smallest subnormals of either sign; `None` past an infinity.
    let private signedNeighbours
        (layout : BinaryLayout)
        (isNegative : bool, magnitudeBits : BigInteger)
        : (bool * BigInteger) option * (bool * BigInteger) option
        =
        let top = infinityBits layout

        let below =
            if isNegative then
                if magnitudeBits = top then
                    None
                else
                    Some (true, magnitudeBits + BigInteger.One)
            elif magnitudeBits.IsZero then
                Some (true, BigInteger.One)
            else
                Some (false, magnitudeBits - BigInteger.One)

        let above =
            if not isNegative then
                if magnitudeBits = top then
                    None
                else
                    Some (false, magnitudeBits + BigInteger.One)
            elif magnitudeBits.IsZero then
                Some (false, BigInteger.One)
            else
                Some (true, magnitudeBits - BigInteger.One)

        below, above

    /// Whether the value of `layout` with sign `isNegative` and magnitude bit pattern `magnitudeBits` is `tan x`
    /// rounded to nearest, for a finite double `x`. Decided without computing any tangent, sine or cosine. `tan`
    /// is odd, so the answer for `x` is the negation of the one for `|x|`, and C17 F.10.1.7 gives `tan(±0) = ±0`.
    /// Otherwise the value claimed for `tan |x|` is the nearest exactly when `tan |x|` lies between the midpoints
    /// it makes with its neighbours, which `gridValue` and `midpointDyadic` form exactly and `compareTanWith`
    /// places; the midpoint with infinity is where IEEE 754 starts rounding to it.
    ///
    /// No tie can occur, so the bracketing is strict. For a non-zero rational `x`, `2ix` is a non-zero algebraic
    /// number, so `e^(2ix)` is transcendental (Lindemann–Weierstrass); were `tan x` a rational `q`, `e^(2ix)`
    /// would be `(1 + iq) / (1 - iq)`, which is algebraic.
    let private isCorrectlyRoundedTanIn
        (layout : BinaryLayout)
        (x : float)
        (isNegative : bool, magnitudeBits : BigInteger)
        : bool
        =
        if magnitudeBits.Sign < 0 || magnitudeBits > infinityBits layout then
            false
        elif x = 0.0 then
            isNegative = Double.IsNegative x && magnitudeBits.IsZero
        else

        let claimed = (isNegative <> Double.IsNegative x), magnitudeBits
        let here = signedGridValue layout claimed
        let below, above = signedNeighbours layout claimed

        let aboveLowerMidpoint =
            match below with
            | None -> true
            | Some neighbour -> compareTanWith x (midpointDyadic (signedGridValue layout neighbour) here) > 0

        aboveLowerMidpoint
        && (
            match above with
            | None -> true
            | Some neighbour -> compareTanWith x (midpointDyadic here (signedGridValue layout neighbour)) < 0
        )

    /// PawPrint's `tan x` at `width`, as a sign and a magnitude bit pattern. At `Binary32`, `x` must be a float32
    /// value.
    let private pawPrintTan (width : Width) (x : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (DeterministicMath.tan x)
        | Width.Binary32 -> singleSignAndMagnitude (DeterministicMath.tanSingle (asSingle x))

    /// The host's `Math.Tan` or `MathF.Tan`, as `pawPrintTan`.
    let private hostTan (width : Width) (x : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (Math.Tan x)
        | Width.Binary32 -> singleSignAndMagnitude (MathF.Tan (asSingle x))

    /// The value of `width` nearest the non-negative real `n * 2^e`.
    let private nearestOfWidth (width : Width) (n : BigInteger, e : int) : float =
        match width with
        | Width.Binary64 -> DeterministicMath.roundToDouble n e
        | Width.Binary32 -> float (DeterministicMath.roundToSingle n e)

    /// The non-negative value of `width` `steps` places from the non-negative `x` along the bit patterns, stopping
    /// at zero.
    let private stepPattern (width : Width) (steps : int) (x : float) : float =
        let pattern = int64 (magnitudePatternOf width x) + int64 steps
        ofMagnitudePattern width (uint64 (max 0L pattern))

    /// Where a finite `tan` argument lies, for a result of a given width with `p` significand bits. Only `|x|`
    /// matters, `tan` being odd. Below 1/2 the regions are `HyperbolicRegion`'s, for the same reason: `tan x` is
    /// `x` until `x^3 / 3` reaches half an ulp of it, near `|x| = 2^-(p/2)`.
    [<RequireQualifiedAccess>]
    type private TanRegion =
        /// A zero or a subnormal of the width.
        | Subnormal
        /// A normal below 2^-(p/2 + 2): `tan x - x` is under a sixteenth of an ulp of `x`.
        | FirstTermOnly
        /// `|x|` in [2^-(p/2 + 2), 2^-(p/2 - 3)]: straddles where `tan x` first rounds to something other than `x`,
        /// near `cbrt(3 ulp(x) / 2)`.
        | LeavingFirstTerm
        /// Above that, below 1/2.
        | Small
        /// From 1/2, within 2^-(p - p/2 - 4) of an odd multiple of pi/2 (2^-22 at binary64, 2^-8 at binary32):
        /// `|tan x|` is large.
        | NearPole
        /// From 1/2, within that of a non-zero multiple of pi: `|tan x|` is small.
        | NearZero
        /// From 1/2 and below 2^10, and neither of those.
        | Moderate
        /// From 2^10 to the largest finite value, and neither of those.
        | Huge

    let private everyTanRegion : TanRegion list =
        [
            TanRegion.Subnormal
            TanRegion.FirstTermOnly
            TanRegion.LeavingFirstTerm
            TanRegion.Small
            TanRegion.NearPole
            TanRegion.NearZero
            TanRegion.Moderate
            TanRegion.Huge
        ]

    let private classifyTanArgument (width : Width) (x : float) : TanRegion =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let half = (layout.FractionBits + 1) / 2
        let a = abs x

        if a < Math.ScaleB (1.0, 1 - bias) then
            TanRegion.Subnormal
        elif a < Math.ScaleB (1.0, -(half + 2)) then
            TanRegion.FirstTermOnly
        elif a <= Math.ScaleB (1.0, -(half - 3)) then
            TanRegion.LeavingFirstTerm
        elif a < 0.5 then
            TanRegion.Small
        else

        let reduced, k = reduceModuloHalfTurn x

        let near =
            BigInteger.One <<< (tanReferencePiBits + half + 4 - (layout.FractionBits + 1))

        if (tanReferencePi >>> 1) - BigInteger.Abs reduced <= near then
            TanRegion.NearPole
        elif not k.IsZero && BigInteger.Abs reduced <= near then
            TanRegion.NearZero
        elif a < 1024.0 then
            TanRegion.Moderate
        else
            TanRegion.Huge

    /// Finite arguments of `tan` that are values of `width`, of either sign, weighted evenly across every
    /// `TanRegion`. The arguments near a multiple of pi/2 are within four places of the value nearest one, for
    /// multiples below 2^(p/2) (2^27 at binary64, 2^12 at binary32), so below 2^(p/2 + 1), where four and a half
    /// ulps is under the 2^-(p - p/2 - 4) that `TanRegion` calls near.
    let private genTanArgument (width : Width) : Gen<float> =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let half = (layout.FractionBits + 1) / 2

        let fraction : Gen<float> =
            Gen.choose64 (0L, (1L <<< 52) - 1L)
            |> Gen.map (fun u -> float u / float (1L <<< 52))

        // A magnitude with binary exponent uniform in [lo, hi] and a uniform significand.
        let logUniform (lo : int) (hi : int) : Gen<float> =
            gen {
                let! exponent = Gen.choose (lo, hi)
                let! f = fraction
                return Math.ScaleB (1.0 + f, exponent)
            }

        // Zeros included.
        let subnormal =
            Gen.choose64 (0L, (1L <<< layout.FractionBits) - 1L)
            |> Gen.map (uint64 >> ofMagnitudePattern width)

        // Within four places of the value nearest `j pi/2`, for `j` drawn from `multiple`.
        let nearQuarterTurns (multiple : Gen<int>) : Gen<float> =
            gen {
                let! j = multiple
                let! steps = Gen.choose (-4, 4)

                let nearest =
                    nearestOfWidth width (BigInteger j * tanReferencePi, -(tanReferencePiBits + 1))

                return stepPattern width steps nearest
            }

        let regions =
            [
                subnormal
                logUniform (1 - bias) (-(half + 3))
                logUniform (-(half + 2)) (-(half - 2))
                logUniform (-(half - 3)) -2
                nearQuarterTurns (Gen.choose (0, (1 <<< (half - 1)) - 1) |> Gen.map (fun i -> 2 * i + 1))
                nearQuarterTurns (Gen.choose (1, (1 <<< (half - 1)) - 1) |> Gen.map (fun i -> 2 * i))
                fraction |> Gen.map (fun f -> 0.5 + 1023.5 * f)
                // Below the largest binade, so that narrowing to float32 cannot round up to infinity.
                logUniform 10 (bias - 1)
            ]

        gen {
            let! magnitude = Gen.oneof regions
            let! negative = Gen.elements [ false ; true ]
            let x = if negative then -magnitude else magnitude

            return
                match width with
                | Width.Binary64 -> x
                | Width.Binary32 -> float (float32 x)
        }

    let private checkTanIsCorrectlyRounded (width : Width) : unit =
        let layout = layoutOfWidth width

        let property (cover : TanRegion -> unit) (x : float) : bool =
            cover (classifyTanArgument width x)
            isCorrectlyRoundedTanIn layout x (pawPrintTan width x)

        let coverage =
            CoverageSample.check propertyConfig (Arb.fromGen (genTanArgument width)) property

        requireCoverage coverage (everyTanRegion |> List.map (fun region -> region, 25))

    [<Test>]
    let ``tan is correctly rounded`` () : unit =
        checkTanIsCorrectlyRounded Width.Binary64

    [<Test>]
    let ``tanSingle is correctly rounded`` () : unit =
        checkTanIsCorrectlyRounded Width.Binary32

    /// `v mod modulus`, in `[0, modulus)` whatever the sign of `v`.
    let private nonNegativeModulo (v : BigInteger) (modulus : BigInteger) : BigInteger =
        let r = BigInteger.Remainder (v, modulus)
        if r.Sign < 0 then r + modulus else r

    /// The least of `(a x + b) mod modulus` over `0 <= x < n`, for `n >= 1` and `0 <= a, b < modulus`, in about
    /// `log2 modulus` steps.
    let rec private minOfLinearModulo
        (n : BigInteger)
        (modulus : BigInteger)
        (a : BigInteger)
        (b : BigInteger)
        : BigInteger
        =
        if a.IsZero || n.IsOne then
            b
        elif a * BigInteger 2 > modulus then
            // Read backwards, from x = n - 1, the sequence climbs by `modulus - a` instead, which is the smaller.
            minOfLinearModulo n modulus (modulus - a) (nonNegativeModulo (a * (n - BigInteger.One) + b) modulus)
        else
            // The sequence climbs by `a` from `b`, so its least is `b` or the first value after one of its `wraps`
            // drops past a multiple of `modulus`; after the k-th that is `(b - k modulus) mod a`, itself a sequence
            // of the same shape modulo `a`, at most half of `modulus`.
            let wraps = (a * (n - BigInteger.One) + b) / modulus

            if wraps.IsZero then
                b
            else
                BigInteger.Min (
                    b,
                    minOfLinearModulo wraps a (nonNegativeModulo -modulus a) (nonNegativeModulo (b - modulus) a)
                )

    /// For each exponent `e` from `-p` to `maxExponent`, the value `m * 2^e` with `2^(p-1) <= m < 2^p` nearest a
    /// non-zero multiple of pi/2, as `(m, e, distance)`, with the distance from the multiple in fixed point at
    /// `tanReferencePiBits` places: so each binade's nearest, from the one holding 1/2 up.
    ///
    /// For `beta = 2^e (2/pi)`, `|m 2^e - k pi/2| = (pi/2) |m beta - k|`, so the nearest from above is the `m`
    /// whose `m beta` has the least fractional part, and the nearest from below the one whose `-m beta` does;
    /// `minOfLinearModulo` finds each exactly over the binade, with `beta`'s fractional part held as an integer
    /// over 2^`tanReferencePiBits`, and the `m` it belongs to is recovered by inverting that integer's odd part.
    /// The fractional part is floored from 2/pi at `tanReferencePiBits` places shifted by `e`, so off by under
    /// 2^-1620; the distances found, about 2^-61 and up, are recomputed from `m` and so exact to the reference pi.
    let private nearestToQuarterTurnsIn (p : int) (maxExponent : int) : (BigInteger * int * BigInteger) list =
        let low = BigInteger.One <<< (p - 1)
        let one = BigInteger.One <<< tanReferencePiBits
        let twoOverPi = (BigInteger.One <<< (2 * tanReferencePiBits + 1)) / tanReferencePi
        let halfPi = tanReferencePi >>> 1

        [
            for e in -p .. maxExponent do
                let beta = if e >= 0 then twoOverPi <<< e else twoOverPi >>> -e
                let fraction = nonNegativeModulo beta one

                if fraction.IsZero then
                    failwith $"2^%i{e} (2/pi) came out an integer at %i{tanReferencePiBits} places"

                // `m` from the residue `fraction * m mod one`, which fixes `m` modulo 2^(tanReferencePiBits - z),
                // `z` the trailing zeros of `fraction`, far above 2^p. The odd part's inverse is by Newton's
                // iteration, each step doubling the bits it is right to.
                let zeros = int (BigInteger.TrailingZeroCount fraction)
                let oddPart = fraction >>> zeros
                let oddModulus = one >>> zeros
                let mutable inverse = BigInteger.One

                for _ in 1..13 do
                    inverse <- nonNegativeModulo (inverse * (BigInteger 2 - oddPart * inverse)) oddModulus

                if not (nonNegativeModulo (inverse * oddPart) oddModulus).IsOne then
                    failwith $"no inverse found for the odd part of 2^%i{e} (2/pi)"

                let recover (residue : BigInteger) : BigInteger =
                    if not (nonNegativeModulo residue (BigInteger.One <<< zeros)).IsZero then
                        failwith $"residue %O{residue} is not a multiple of 2^%i{zeros}"

                    let m = nonNegativeModulo ((residue >>> zeros) * inverse) oddModulus

                    if m < low || m >= low * BigInteger 2 then
                        failwith $"recovered %O{m}, outside the binade, at 2^%i{e}"

                    m

                let first = nonNegativeModulo (fraction * low) one

                let aboveResidue = minOfLinearModulo low one fraction first

                let belowResidue =
                    minOfLinearModulo low one (nonNegativeModulo -fraction one) (nonNegativeModulo -first one)

                let candidate (m : BigInteger) (k : BigInteger) : (BigInteger * int * BigInteger) option =
                    if k.IsZero then
                        None
                    else
                        Some (m, e, BigInteger.Abs ((m <<< (e + tanReferencePiBits)) - k * halfPi))

                let above =
                    let m = recover aboveResidue
                    candidate m ((m * beta) >>> tanReferencePiBits)

                let below =
                    let m = recover (nonNegativeModulo -belowResidue one)
                    candidate m (((m * beta) >>> tanReferencePiBits) + BigInteger.One)

                match List.choose id [ above ; below ] with
                | [] -> failwith $"no non-zero multiple of pi/2 near the binade of 2^%i{e}"
                | candidates -> yield candidates |> List.minBy (fun (_, _, distance) -> distance)
        ]

    /// `nearestToQuarterTurnsIn` for the binades of `width` from the one holding 1/2 to the largest.
    let private nearestToQuarterTurns (width : Width) : (BigInteger * int * BigInteger) list =
        let layout = layoutOfWidth width
        let p = layout.FractionBits + 1
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let binades = nearestToQuarterTurnsIn p (bias - p + 1)

        // One per binade, from [1/2, 1) to the one holding the largest finite value.
        binades |> List.length |> shouldEqual (bias + 2)
        binades

    [<Test>]
    let ``each binade's value nearest a multiple of pi/2 is the one a search of every value finds`` () : unit =
        // At small precisions, where every significand of each binade can be tried.
        [
            for p in 2..12 do
                let low = BigInteger.One <<< (p - 1)
                let halfPi = tanReferencePi >>> 1

                for m, e, distance in nearestToQuarterTurnsIn p 40 do
                    let bruteForce =
                        [ low .. low * BigInteger 2 - BigInteger.One ]
                        |> List.map (fun candidate ->
                            let x = candidate <<< (e + tanReferencePiBits)
                            // The non-zero multiple nearest x: its quotient by pi/2, rounded, but at least 1.
                            let k = BigInteger.Max (BigInteger.One, (x + (halfPi >>> 1)) / halfPi)
                            BigInteger.Abs (x - k * halfPi)
                        )
                        |> List.min

                    if distance <> bruteForce then
                        $"p = %i{p}, binade of 2^%i{e}: the search found m = %O{m} at distance %O{distance}, but the least is %O{bruteForce}"
        ]
        |> reportFailures

    [<Test>]
    let ``no double from 1/2 up is nearer a non-zero multiple of pi/2 than Kahan's witness, 2^-60.9 away`` () : unit =
        // `DeterministicMath.tan` divides by the reduced argument in the odd quadrants and multiplies by it in the
        // even ones, so its accuracy rests on how near zero that can get. This finds the nearest of all, exactly,
        // binade by binade, rather than trusting the literature; and finds what the literature says.
        let m, e, distance =
            nearestToQuarterTurns Width.Binary64 |> List.minBy (fun (_, _, d) -> d)

        (m, e) |> shouldEqual (BigInteger 6381956970095103L, 797)
        distance |> shouldBeGreaterThan (BigInteger.One <<< (tanReferencePiBits - 61))
        distance |> shouldBeSmallerThan (BigInteger.One <<< (tanReferencePiBits - 60))

        // And of the float32s, the same search gives the bound their own accuracy rests on.
        let _, _, singleDistance =
            nearestToQuarterTurns Width.Binary32 |> List.minBy (fun (_, _, d) -> d)

        singleDistance
        |> shouldBeGreaterThan (BigInteger.One <<< (tanReferencePiBits - 61))

    [<Test>]
    let ``tan is correctly rounded at each binade's value nearest a multiple of pi/2, at both widths`` () : unit =
        // Where the reduced argument is smallest, so where `tan` is largest or smallest and its accuracy argument
        // is tightest: every one of them, rather than a sample.
        [ Width.Binary64 ; Width.Binary32 ]
        |> List.collect (fun width ->
            let layout = layoutOfWidth width

            nearestToQuarterTurns width
            |> List.collect (fun (m, e, _) ->
                let x = DeterministicMath.roundToDouble m e
                [ x ; -x ]
            )
            |> List.choose (fun x ->
                let actual = pawPrintTan width x

                if isCorrectlyRoundedTanIn layout x actual then
                    None
                else
                    Some
                        $"%A{width} tan(%.17g{x}) gave sign %b{fst actual} and magnitude bits %O{snd actual}, which is not correctly rounded"
            )
        )
        |> reportFailures

    /// Arguments of `width` that a random draw is unlikely to produce, each with its negation: two places either
    /// side of the value nearest each of the first 64 multiples of pi/2; four either side of 1/2, of the value
    /// nearest pi/4, and of each argument in the binades near where `tan x` first rounds to something other than
    /// `x`; every power of two up to 2^10 with its neighbours; the subnormals next to zero and to the smallest
    /// normal; and the ends of the range.
    let private tanBoundaryArguments (width : Width) : float list =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let p = layout.FractionBits + 1

        let neighbourhood (radius : int) (x : float) : float list =
            let x = nearestOfWidth width (DeterministicMath.decompose x)
            [ -radius .. radius ] |> List.map (fun steps -> stepPattern width steps x)

        let quarterTurns =
            [ 1..64 ]
            |> List.collect (fun j ->
                neighbourhood 2 (nearestOfWidth width (BigInteger j * tanReferencePi, -(tanReferencePiBits + 1)))
            )

        // In the binade [2^k, 2^(k+1)), `tan x - x ≈ x^3 / 3` first reaches half an ulp, 2^(k - p), at
        // `cbrt(3 * 2^(k - p))`.
        let leavingX =
            [ -(p / 2 + 3) .. -(p / 2 - 3) ]
            |> List.collect (fun k -> neighbourhood 4 (Math.Cbrt (3.0 * Math.ScaleB (1.0, k - p))))

        let powersOfTwo =
            [ 1 - bias - layout.FractionBits .. 10 ]
            |> List.collect (fun k -> neighbourhood 1 (Math.ScaleB (1.0, k)))

        let maxValue, epsilon, minNormal =
            match width with
            | Width.Binary64 -> Double.MaxValue, Double.Epsilon, Math.ScaleB (1.0, -1022)
            | Width.Binary32 -> float Single.MaxValue, float Single.Epsilon, Math.ScaleB (1.0, -126)

        let others =
            neighbourhood 4 0.5
            @ neighbourhood 4 (nearestOfWidth width (tanReferencePi, -(tanReferencePiBits + 2)))
            @ neighbourhood 4 epsilon
            @ neighbourhood 4 minNormal
            @ [ maxValue ; stepPattern width -1 maxValue ]

        quarterTurns @ leavingX @ powersOfTwo @ others
        |> List.filter (fun x -> Double.IsFinite x && x > 0.0)
        |> List.collect (fun x -> [ x ; -x ])
        |> List.distinct

    [<Test>]
    let ``tan is correctly rounded near multiples of pi/2, where it leaves its argument, at powers of two and ends of the range``
        ()
        : unit
        =
        [ Width.Binary64 ; Width.Binary32 ]
        |> List.collect (fun width ->
            let layout = layoutOfWidth width

            tanBoundaryArguments width
            |> List.choose (fun x ->
                let actual = pawPrintTan width x

                if isCorrectlyRoundedTanIn layout x actual then
                    None
                else
                    Some
                        $"%A{width} tan(%.17g{x}) gave sign %b{fst actual} and magnitude bits %O{snd actual}, which is not correctly rounded"
            )
        )
        |> reportFailures

    [<Test>]
    let ``the tan oracle rejects the neighbours of the right answer`` () : unit =
        // `isCorrectlyRoundedTanIn` is what every other tan test leans on, so check it is not vacuous: of a correctly
        // rounded answer, the patterns either side of it in the order of the reals, and its negation, it accepts
        // exactly the answer. Next to a zero answer the neighbours are the smallest subnormals of either sign.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let layout = layoutOfWidth width

            let property (x : float) : bool =
                let answer = pawPrintTan width x
                let below, above = signedNeighbours layout answer

                let wrong =
                    [
                        yield! Option.toList below
                        yield! Option.toList above
                        yield not (fst answer), snd answer
                    ]

                isCorrectlyRoundedTanIn layout x answer
                && wrong |> List.forall (fun wrong -> not (isCorrectlyRoundedTanIn layout x wrong))

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genTanArgument width)) property)

    [<Test>]
    let ``tan is odd, bit for bit, at both widths`` () : unit =
        // IEEE 754-2019 clause 9.2 requires an operation defined by an odd function to be odd under roundTiesToEven,
        // so the sign is the only bit `-x` may change.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (x : float) : bool =
                let isNegative, magnitudeBits = pawPrintTan width x
                pawPrintTan width -x = (not isNegative, magnitudeBits)

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genTanArgument width)) property)

    [<Test>]
    let ``tan moves away from zero below pi/2, at both widths`` () : unit =
        // `|tan x| > |x|` with the sign of `x` for every non-zero `|x| < pi/2`, and `|x|` is a value of the format,
        // so rounding cannot bring the answer below it.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (x : float) : bool =
                abs x >= 1.5
                || (let isNegative, magnitudeBits = pawPrintTan width x

                    isNegative = Double.IsNegative x
                    && magnitudeBits >= BigInteger (magnitudePatternOf width x))

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genTanArgument width)) property)

    [<Test>]
    let ``tan is monotone on each branch`` () : unit =
        // Correct rounding of a function increasing on `(k pi - pi/2, k pi + pi/2)` is non-decreasing there. Each
        // draw checks a pair of adjacent arguments, the pair most likely to be reordered, when no pole lies
        // between them; and a pair of draws when both lie on the branch through zero.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let nextUp (x : float) : float =
                match width with
                | Width.Binary64 -> Math.BitIncrement x
                | Width.Binary32 -> float (MathF.BitIncrement (asSingle x))

            // The `k` of the branch `(k pi - pi/2, k pi + pi/2)` holding `x`.
            let branch (x : float) : BigInteger =
                let _, k = reduceModuloHalfTurn x
                if Double.IsNegative x then -k else k

            let property (a : float, b : float) : bool =
                let above = nextUp a

                let adjacent =
                    not (Double.IsFinite above)
                    || branch a <> branch above
                    || orderedPattern (pawPrintTan width a) <= orderedPattern (pawPrintTan width above)

                let smaller, larger = if a <= b then a, b else b, a

                let drawn =
                    abs a >= 1.5
                    || abs b >= 1.5
                    || orderedPattern (pawPrintTan width smaller)
                       <= orderedPattern (pawPrintTan width larger)

                adjacent && drawn

            Check.One (
                propertyConfig,
                Prop.forAll (Arb.fromGen (Gen.zip (genTanArgument width) (genTanArgument width))) property
            )

    [<Test>]
    let ``tan agrees with sin x / cos x to within four ulps`` () : unit =
        // `sin` and `cos` are each correctly rounded, and their quotient rounds once more: a relative error under
        // 3 * 2^-53, which is under three ulps of the quotient, and so under four from the correctly rounded `tan`.
        // A check on which quadrant answers which, through an identity rather than an oracle.
        let property (x : float) : bool =
            let quotient = DeterministicMath.sin x / DeterministicMath.cos x
            ulpDistance (DeterministicMath.tan x) quotient <= 4.0

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genTanArgument Width.Binary64)) property)

    [<Test>]
    let ``tan agrees with the host libm to within three ulps, at both widths`` () : unit =
        // A sanity check rather than a specification: where the two disagree it is PawPrint that is right, as
        // `tan is correctly rounded` asserts. Measured against MPFR, on six million doubles drawn from the same
        // ranges as `genTanArgument`'s and on every positive finite float32: glibc's `tan` on x86-64, 2.40 and 2.44
        // alike, was one ulp out on 8 083 of the doubles and never more, and its `tanf` was correctly rounded
        // everywhere in 2.44 and one ulp out on 41 705 625 float32s in 2.40. macOS/Arm's is further out, and sets
        // the bound: its `tan` was one ulp out on 1 528 444 of the doubles, two on 49 977 and three on 126 (at
        // `0x1.220a77b818effp+953`, for one), and its `tanf` one ulp out on 82 117 233 float32s, never more.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (x : float) : bool =
                BigInteger.Abs (orderedPattern (pawPrintTan width x) - orderedPattern (hostTan width x))
                <= BigInteger 3

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genTanArgument width)) property)

    [<Test>]
    let ``tan is a pure function of its argument`` () : unit =
        let property (x : float) : bool =
            let single = float (float32 x)

            pawPrintTan Width.Binary64 x = pawPrintTan Width.Binary64 x
            && pawPrintTan Width.Binary32 single = pawPrintTan Width.Binary32 single

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    /// The IEEE 754-2019 / C17 F.10.1.7 `tan` special cases at binary64, as (x, expected bits).
    let private tanSpecialCases : (float * uint64) list =
        let ofBits (bits : uint64) : float = BitConverter.UInt64BitsToDouble bits

        [
            // tan(±0) is ±0: the sign is specified.
            0.0, 0x0000000000000000UL
            -0.0, 0x8000000000000000UL
            // An infinite argument names no point on the circle: a domain error, and the NaN generated for it is
            // the positive quiet NaN, as for `cos` and `sin`.
            infinity, 0x7FF8000000000000UL
            -infinity, 0x7FF8000000000000UL
            // The smallest subnormals are their own answers.
            Double.Epsilon, 0x0000000000000001UL
            -Double.Epsilon, 0x8000000000000001UL
            // A NaN propagates with its payload and sign intact, quieted if it was signalling. `Double.NaN` is the
            // *negative* quiet NaN.
            nan, 0xFFF8000000000000UL
            ofBits 0x7FF8000000000000UL, 0x7FF8000000000000UL
            ofBits 0x7FF8000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF8000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF0000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000001UL, 0x7FF8000000000001UL
        ]

    /// The same cases at binary32, as (x, expected bits).
    let private tanSingleSpecialCases : (float32 * uint32) list =
        let ofBits (bits : uint32) : float32 = BitConverter.UInt32BitsToSingle bits

        [
            0.0f, 0x00000000u
            -0.0f, 0x80000000u
            infinityf, 0x7FC00000u
            -infinityf, 0x7FC00000u
            Single.Epsilon, 0x00000001u
            -Single.Epsilon, 0x80000001u
            nanf, 0xFFC00000u
            ofBits 0x7FC00000u, 0x7FC00000u
            ofBits 0x7FC00123u, 0x7FC00123u
            ofBits 0xFFC00123u, 0xFFC00123u
            ofBits 0x7F800123u, 0x7FC00123u
            ofBits 0xFF800123u, 0xFFC00123u
            ofBits 0x7F800001u, 0x7FC00001u
            ofBits 0x7FBFFFFFu, 0x7FFFFFFFu
        ]

    [<Test>]
    let ``tan matches the C99 special cases`` () : unit =
        let doubles =
            tanSpecialCases
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.tan x)

                if actual = expected then
                    None
                else
                    Some $"tan(%.17g{x}): expected bits %016x{expected}, got %016x{actual}"
            )

        let singles =
            tanSingleSpecialCases
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.tanSingle x)

                if actual = expected then
                    None
                else
                    Some
                        $"tanSingle(bits %08x{BitConverter.SingleToUInt32Bits x}): expected bits %08x{expected}, got %08x{actual}"
            )

        doubles @ singles |> reportFailures

    [<Test>]
    let ``tan is correctly rounded at 1, at pi and pi/2 as the formats round them, and at the largest finite value``
        ()
        : unit
        =
        // From MPFR. Not in the special-case tables, which the host is held to as well: macOS/Arm's `tan` is a ulp
        // out at 1 and at the largest double.
        let doubles =
            [
                1.0, 0x3FF8EB245CBEE3A6UL
                Math.PI / 2.0, 0x434D02967C31CDB5UL
                Math.PI, 0xBCA1A62633145C07UL
                Double.MaxValue, 0xBF74530CFE729484UL
            ]
            |> List.collect (fun (x, bits) -> [ x, bits ; -x, bits ^^^ 0x8000000000000000UL ])
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.tan x)

                if actual = expected then
                    None
                else
                    Some $"tan(%.17g{x}): expected bits %016x{expected}, got %016x{actual}"
            )

        let singles =
            [
                1.0f, 0x3FC75923u
                MathF.PI / 2.0f, 0xCBAE8A4Au
                MathF.PI, 0x33BBBD2Eu
                Single.MaxValue, 0xBF1C9ECAu
            ]
            |> List.collect (fun (x, bits) -> [ x, bits ; -x, bits ^^^ 0x8000_0000u ])
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.tanSingle x)

                if actual = expected then
                    None
                else
                    Some
                        $"tanSingle(bits %08x{BitConverter.SingleToUInt32Bits x}): expected bits %08x{expected}, got %08x{actual}"
            )

        doubles @ singles |> reportFailures

    [<Test>]
    let ``tanSingle rounds once at the one float32 whose correctly rounded double tan is a binary32 midpoint``
        ()
        : unit
        =
        // An exhaustive MPFR search of the positive float32s found exactly one argument, `0x1.fa6748p+64`, whose tan
        // correctly rounded to binary64 is `0x1.a0d917p+0`, a binary32 midpoint; the real value is just above it.
        // Narrowing that double breaks the tie to the even `0x1.a0d918p+0`, which happens also to be the value
        // rounding once gives, so no float32 is a witness that narrowing the double result would be wrong; this is
        // the argument nearest to being one, and the hardest float32 for `tanSingle` and the oracle to place.
        let x = BitConverter.UInt32BitsToSingle 0x5FFD33A4u
        let narrowed = float32 (BitConverter.UInt64BitsToDouble 0x3FFA0D9170000000UL)

        if BitConverter.SingleToUInt32Bits narrowed <> 0x3FD06C8Cu then
            failwith $"narrowing the double midpoint gave bits %08x{BitConverter.SingleToUInt32Bits narrowed}"

        [ x, 0x3FD06C8Cu, 0x3FFA0D9170000000UL ; -x, 0xBFD06C8Cu, 0xBFFA0D9170000000UL ]
        |> List.collect (fun (x, expectedSingle, expectedDouble) ->
            let single = BitConverter.SingleToUInt32Bits (DeterministicMath.tanSingle x)
            let double = BitConverter.DoubleToUInt64Bits (DeterministicMath.tan (float x))

            [
                if single <> expectedSingle then
                    $"tanSingle(%.9g{x}): expected bits %08x{expectedSingle}, got %08x{single}"
                if double <> expectedDouble then
                    $"tan(%.9g{x}): expected bits %016x{expectedDouble}, got %016x{double}"
                if
                    not (
                        isCorrectlyRoundedTanIn
                            binary32Layout
                            (float x)
                            (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expectedSingle))
                    )
                then
                    $"the oracle rejects tanSingle(%.9g{x}) = bits %08x{expectedSingle}"
                if
                    not (
                        isCorrectlyRoundedTanIn
                            binary64Layout
                            (float x)
                            (doubleSignAndMagnitude (BitConverter.UInt64BitsToDouble expectedDouble))
                    )
                then
                    $"the oracle rejects tan(%.9g{x}) = bits %016x{expectedDouble}"
            ]
        )
        |> reportFailures

    /// Where a host libm may answer a row of `tanSpecialCases` other than as PawPrint does, as (x bits, permitted
    /// host bits).
    let private tanHostAlternatives : Map<uint64, uint64> =
        [
            // The NaN generated for an infinite argument is the hardware's: glibc reaches it through arithmetic on
            // the infinity rather than by naming a bit pattern, and x86 makes such a NaN the negative one. IEEE
            // 754-2019 clause 6.3 does not specify the sign of a NaN result. macOS/Arm gives the positive one.
            // Measured, with glibc 2.40 and 2.44 on x86-64.
            BitConverter.DoubleToUInt64Bits infinity, 0xFFF8000000000000UL
            BitConverter.DoubleToUInt64Bits -infinity, 0xFFF8000000000000UL
        ]
        |> Map.ofList

    /// `tanHostAlternatives` for `tanSingleSpecialCases`.
    let private tanSingleHostAlternatives : Map<uint32, uint32> =
        [
            BitConverter.SingleToUInt32Bits infinityf, 0xFFC00000u
            BitConverter.SingleToUInt32Bits -infinityf, 0xFFC00000u
        ]
        |> Map.ofList

    [<Test>]
    let ``the host agrees about the tan special cases`` () : unit =
        let doubles =
            tanSpecialCases
            |> List.map (fun (x, expected) ->
                BitConverter.DoubleToUInt64Bits x, expected, BitConverter.DoubleToUInt64Bits (Math.Tan x)
            )
            |> hostSpecialCaseFailures "Math.Tan" tanHostAlternatives (sprintf "%016x")

        let singles =
            tanSingleSpecialCases
            |> List.map (fun (x, expected) ->
                BitConverter.SingleToUInt32Bits x, expected, BitConverter.SingleToUInt32Bits (MathF.Tan x)
            )
            |> hostSpecialCaseFailures "MathF.Tan" tanSingleHostAlternatives (sprintf "%08x")

        doubles @ singles |> reportFailures

    [<Test>]
    let ``tanSingle returns every NaN quieted, with its sign and payload`` () : unit =
        let property (bits : uint32) : bool =
            BitConverter.SingleToUInt32Bits (DeterministicMath.tanSingle (BitConverter.UInt32BitsToSingle bits)) = (bits
                                                                                                                    ||| 0x0040_0000u)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSingleNaNBits) property)

    /// The sign of `sin |x| - m`, for a finite non-zero double `x` and a dyadic `m = n * 2^e` of either sign.
    /// `|x| = k pi + rho` for `k` the integer nearest `|x| / pi` and `rho` in [-pi/2, pi/2], so `sin |x|` is
    /// `(-1)^k sin rho`; and `sin` increases from -1 to 1 on that interval, so with `m' = (-1)^k m` this is
    /// `(-1)^k` times the sign of `-m'` where `|m'| >= 1`, and of `rho - asin m'` elsewhere. `rho` is
    /// `reduceModuloHalfTurn`'s, off by under 2^-1560; `asin m'` is `atan(|m'| / sqrt(1 - m'^2))` with the sign of
    /// `m'`, by `referenceAtanOfRatio` over a square root floored at `tanOracleBits x + 24` places, at least 2^-24
    /// of a unit there since `1 - m'^2` is a positive multiple of `2^(2e)`, which moves the arctangent by under
    /// 2^-(bits + 25). So at `tanOracleBits x` places the difference is off by under 2^-(bits - 14), and this
    /// fails rather than guessing when it is within 2^-(bits - 100). Computes no sine: Euler's pi and his
    /// arctangent series, neither of which `DeterministicMath.sin` uses.
    let private compareSinWith (x : float) (n : BigInteger, e : int) : int =
        if x = 0.0 || not (Double.IsFinite x) then
            failwith $"compareSinWith: %.17g{x} is zero or not finite"

        let bits = tanOracleBits x
        let reduced, k = reduceModuloHalfTurn x
        let parity = if k.IsEven then 1 else -1
        // m' = n' 2^e.
        let n' = if k.IsEven then n else -n
        let a = BigInteger.Abs n'

        let withinUnit = a.IsZero || (e < 0 && a < (BigInteger.One <<< -e))

        if not withinUnit then
            // `sin rho` is strictly inside (-1, 1): it is ±1 only where `|x|` is an odd multiple of pi/2.
            parity * -n'.Sign
        else

        let asinOfM =
            if a.IsZero then
                BigInteger.Zero
            else
                let b = BigInteger.One <<< -e
                let shift = bits + 24
                let root = DeterministicMath.integerSqrt ((b * b - a * a) <<< (2 * shift))
                let magnitude = referenceAtanOfRatio bits (a <<< shift) root
                if n'.Sign < 0 then -magnitude else magnitude

        let difference = (reduced >>> (tanReferencePiBits - bits)) - asinOfM

        if BigInteger.Abs difference <= (BigInteger.One <<< 100) then
            failwith
                $"compareSinWith: sin |%.17g{x}| is too near %O{n} * 2^%d{e} for the reference to decide; the gap is under 2^-%d{bits - 100}"

        parity * difference.Sign

    /// Whether the value of `layout` with sign `isNegative` and magnitude bit pattern `magnitudeBits` is `sin x`
    /// rounded to nearest, for a finite double `x`. Decided without computing any sine. `sin` is odd, so the answer
    /// for `x` is the negation of the one for `|x|`, and IEEE 754-2019 clause 9.2.1 gives `sin(±0) = ±0`. Otherwise
    /// the value claimed for `sin |x|` is the nearest exactly when `sin |x|` lies between the midpoints it makes with
    /// its neighbours, which `gridValue` and `midpointDyadic` form exactly and `compareSinWith` places; the midpoint
    /// with infinity is where IEEE 754 starts rounding to it.
    ///
    /// No tie can occur, so the bracketing is strict: for a non-zero rational `x`, `e^(ix)` is transcendental
    /// (Lindemann–Weierstrass), and a rational `sin x = s` would make it `±sqrt(1 - s^2) + is`, which is algebraic.
    let private isCorrectlyRoundedSinIn
        (layout : BinaryLayout)
        (x : float)
        (isNegative : bool, magnitudeBits : BigInteger)
        : bool
        =
        if magnitudeBits.Sign < 0 || magnitudeBits > infinityBits layout then
            false
        elif x = 0.0 then
            isNegative = Double.IsNegative x && magnitudeBits.IsZero
        else

        let claimed = (isNegative <> Double.IsNegative x), magnitudeBits
        let here = signedGridValue layout claimed
        let below, above = signedNeighbours layout claimed

        let aboveLowerMidpoint =
            match below with
            | None -> true
            | Some neighbour -> compareSinWith x (midpointDyadic (signedGridValue layout neighbour) here) > 0

        aboveLowerMidpoint
        && (
            match above with
            | None -> true
            | Some neighbour -> compareSinWith x (midpointDyadic here (signedGridValue layout neighbour)) < 0
        )

    /// PawPrint's `sin x` at `width`, as a sign and a magnitude bit pattern. At `Binary32`, `x` must be a float32
    /// value.
    let private pawPrintSin (width : Width) (x : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (DeterministicMath.sin x)
        | Width.Binary32 -> singleSignAndMagnitude (DeterministicMath.sinSingle (asSingle x))

    /// The host's `Math.Sin` or `MathF.Sin`, as `pawPrintSin`.
    let private hostSin (width : Width) (x : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (Math.Sin x)
        | Width.Binary32 -> singleSignAndMagnitude (MathF.Sin (asSingle x))

    /// Where a finite `sin` argument lies, for a result of a given width with `p` significand bits. Only `|x|`
    /// matters, `sin` being odd. Below 1/2 the regions are `TanRegion`'s, for the same reason: `sin x` is `x` until
    /// `x^3 / 6` reaches half an ulp of it, near `|x| = 2^-(p/2)`.
    [<RequireQualifiedAccess>]
    type private SinRegion =
        /// A zero or a subnormal of the width.
        | Subnormal
        /// A normal below 2^-(p/2 + 2): `x - sin x` is under a sixteenth of an ulp of `x`.
        | FirstTermOnly
        /// `|x|` in [2^-(p/2 + 2), 2^-(p/2 - 3)]: straddles where `sin x` first rounds to something other than `x`,
        /// near `cbrt(6 ulp(x) / 2)`.
        | LeavingFirstTerm
        /// Above that, below 1/2.
        | Small
        /// From 1/2, within 2^-(p - p/2 - 4) of an odd multiple of pi/2, as for `TanRegion.NearPole`: `1 - |sin x|` is
        /// under half the square of that, so `|sin x|` is within 2^-(2(p - p/2) - 7) of 1, among the 128 values of
        /// the format next below it.
        | NearExtremum
        /// From 1/2, within that of a non-zero multiple of pi: `|sin x|` is small, and the reduced argument has
        /// cancelled.
        | NearZero
        /// From 1/2 and below 2^10, and neither of those.
        | Moderate
        /// From 2^10 to the largest finite value, and neither of those.
        | Huge

    let private everySinRegion : SinRegion list =
        [
            SinRegion.Subnormal
            SinRegion.FirstTermOnly
            SinRegion.LeavingFirstTerm
            SinRegion.Small
            SinRegion.NearExtremum
            SinRegion.NearZero
            SinRegion.Moderate
            SinRegion.Huge
        ]

    let private classifySinArgument (width : Width) (x : float) : SinRegion =
        match classifyTanArgument width x with
        | TanRegion.Subnormal -> SinRegion.Subnormal
        | TanRegion.FirstTermOnly -> SinRegion.FirstTermOnly
        | TanRegion.LeavingFirstTerm -> SinRegion.LeavingFirstTerm
        | TanRegion.Small -> SinRegion.Small
        | TanRegion.NearPole -> SinRegion.NearExtremum
        | TanRegion.NearZero -> SinRegion.NearZero
        | TanRegion.Moderate -> SinRegion.Moderate
        | TanRegion.Huge -> SinRegion.Huge

    /// `genTanArgument`'s draws, which weight `SinRegion`'s regions evenly because `classifySinArgument` is
    /// `classifyTanArgument` renamed: an odd multiple of pi/2 is a pole of `tan` and an extremum of `sin`, and a
    /// multiple of pi a zero of both.
    let private genSinArgument (width : Width) : Gen<float> = genTanArgument width

    let private checkSinIsCorrectlyRounded (width : Width) : unit =
        let layout = layoutOfWidth width

        let property (cover : SinRegion -> unit) (x : float) : bool =
            cover (classifySinArgument width x)
            isCorrectlyRoundedSinIn layout x (pawPrintSin width x)

        let coverage =
            CoverageSample.check propertyConfig (Arb.fromGen (genSinArgument width)) property

        requireCoverage coverage (everySinRegion |> List.map (fun region -> region, 25))

    [<Test>]
    let ``sin is correctly rounded`` () : unit =
        checkSinIsCorrectlyRounded Width.Binary64

    [<Test>]
    let ``sinSingle is correctly rounded`` () : unit =
        checkSinIsCorrectlyRounded Width.Binary32

    [<Test>]
    let ``sin is correctly rounded at each binade's value nearest a multiple of pi/2, at both widths`` () : unit =
        // Where the reduced argument is nearest zero or nearest a quarter-turn, so where `sin` is nearest zero, or
        // nearest ±1: every one of them, rather than a sample.
        [ Width.Binary64 ; Width.Binary32 ]
        |> List.collect (fun width ->
            let layout = layoutOfWidth width

            nearestToQuarterTurns width
            |> List.collect (fun (m, e, _) ->
                let x = DeterministicMath.roundToDouble m e
                [ x ; -x ]
            )
            |> List.choose (fun x ->
                let actual = pawPrintSin width x

                if isCorrectlyRoundedSinIn layout x actual then
                    None
                else
                    Some
                        $"%A{width} sin(%.17g{x}) gave sign %b{fst actual} and magnitude bits %O{snd actual}, which is not correctly rounded"
            )
        )
        |> reportFailures

    [<Test>]
    let ``no float32 from 1/2 up is nearer a non-zero multiple of pi/2 than 16367173 * 2^72, about 2^-29.21 away``
        ()
        : unit
        =
        // `sinSingle` answers `sin r` or `cos r` for the reduced argument `r`, and in the quadrants answering `sin r`
        // its relative accuracy is the reduction's absolute accuracy over `|r|`; so its accuracy argument rests on
        // how near zero `r` can get for a float32 argument that takes any quarter-turns. This finds the nearest of
        // all, exactly, binade by binade, as the binary64 search above does.
        let m, e, distance =
            nearestToQuarterTurns Width.Binary32 |> List.minBy (fun (_, _, d) -> d)

        (m, e) |> shouldEqual (BigInteger 16367173, 72)
        distance |> shouldBeGreaterThan (BigInteger.One <<< (tanReferencePiBits - 30))
        distance |> shouldBeSmallerThan (BigInteger.One <<< (tanReferencePiBits - 29))

    /// Arguments of `width` that a random draw is unlikely to produce, each with its negation: two places either
    /// side of the value nearest each of the first 64 multiples of pi/2; four either side of 1/2, of the value
    /// nearest pi/4, of the small-argument threshold 2^-128, and of each argument in the binades near where `sin x`
    /// first rounds to something other than `x`; every power of two up to 2^10 with its neighbours; the subnormals
    /// next to zero and to the smallest normal; and the ends of the range.
    let private sinBoundaryArguments (width : Width) : float list =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let p = layout.FractionBits + 1

        let neighbourhood (radius : int) (x : float) : float list =
            let x = nearestOfWidth width (DeterministicMath.decompose x)
            [ -radius .. radius ] |> List.map (fun steps -> stepPattern width steps x)

        let quarterTurns =
            [ 1..64 ]
            |> List.collect (fun j ->
                neighbourhood 2 (nearestOfWidth width (BigInteger j * tanReferencePi, -(tanReferencePiBits + 1)))
            )

        // In the binade [2^k, 2^(k+1)), `x - sin x ≈ x^3 / 6` first reaches half an ulp, 2^(k - p), at
        // `cbrt(6 * 2^(k - p))`.
        let leavingX =
            [ -(p / 2 + 3) .. -(p / 2 - 3) ]
            |> List.collect (fun k -> neighbourhood 4 (Math.Cbrt (6.0 * Math.ScaleB (1.0, k - p))))

        let powersOfTwo =
            [ 1 - bias - layout.FractionBits .. 10 ]
            |> List.collect (fun k -> neighbourhood 1 (Math.ScaleB (1.0, k)))

        let maxValue, epsilon, minNormal =
            match width with
            | Width.Binary64 -> Double.MaxValue, Double.Epsilon, Math.ScaleB (1.0, -1022)
            | Width.Binary32 -> float Single.MaxValue, float Single.Epsilon, Math.ScaleB (1.0, -126)

        let others =
            neighbourhood 4 0.5
            @ neighbourhood 4 (nearestOfWidth width (tanReferencePi, -(tanReferencePiBits + 2)))
            @ neighbourhood 4 (Math.ScaleB (1.0, -128))
            @ neighbourhood 4 epsilon
            @ neighbourhood 4 minNormal
            @ [ maxValue ; stepPattern width -1 maxValue ]

        quarterTurns @ leavingX @ powersOfTwo @ others
        |> List.filter (fun x -> Double.IsFinite x && x > 0.0)
        |> List.collect (fun x -> [ x ; -x ])
        |> List.distinct

    [<Test>]
    let ``sin is correctly rounded near multiples of pi/2, where it leaves its argument, at powers of two and ends of the range``
        ()
        : unit
        =
        [ Width.Binary64 ; Width.Binary32 ]
        |> List.collect (fun width ->
            let layout = layoutOfWidth width

            sinBoundaryArguments width
            |> List.choose (fun x ->
                let actual = pawPrintSin width x

                if isCorrectlyRoundedSinIn layout x actual then
                    None
                else
                    Some
                        $"%A{width} sin(%.17g{x}) gave sign %b{fst actual} and magnitude bits %O{snd actual}, which is not correctly rounded"
            )
        )
        |> reportFailures

    [<Test>]
    let ``the sin oracle rejects the neighbours of the right answer`` () : unit =
        // `isCorrectlyRoundedSinIn` is what every other sin test at binary32 leans on, so check it is not vacuous: of
        // a correctly rounded answer, the patterns either side of it in the order of the reals, and its negation, it
        // accepts exactly the answer.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let layout = layoutOfWidth width

            let property (x : float) : bool =
                let answer = pawPrintSin width x
                let below, above = signedNeighbours layout answer

                let wrong =
                    [
                        yield! Option.toList below
                        yield! Option.toList above
                        yield not (fst answer), snd answer
                    ]

                isCorrectlyRoundedSinIn layout x answer
                && wrong |> List.forall (fun wrong -> not (isCorrectlyRoundedSinIn layout x wrong))

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genSinArgument width)) property)

    [<Test>]
    let ``sin is odd, bit for bit, at both widths`` () : unit =
        // IEEE 754-2019 clause 9.2 requires an operation defined by an odd function to be odd under roundTiesToEven,
        // so the sign is the only bit `-x` may change.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (x : float) : bool =
                let isNegative, magnitudeBits = pawPrintSin width x
                pawPrintSin width -x = (not isNegative, magnitudeBits)

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genSinArgument width)) property)

    [<Test>]
    let ``sin is no further from zero than its argument or 1, with its argument's sign below pi, at both widths``
        ()
        : unit
        =
        // `|sin x| <= min (|x|, 1)`, and both bounds are values of the format, so rounding cannot carry the answer
        // past either; and on (-pi, pi) `sin x` has the sign of `x`, zeros included.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let one = BigInteger (magnitudePatternOf width 1.0)

            let property (x : float) : bool =
                let isNegative, magnitudeBits = pawPrintSin width x

                magnitudeBits <= BigInteger (magnitudePatternOf width x)
                && magnitudeBits <= one
                && (abs x >= 3.0 || isNegative = Double.IsNegative x)

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genSinArgument width)) property)

    [<Test>]
    let ``sin is monotone between -pi/2 and pi/2, at both widths`` () : unit =
        // Correct rounding of a function increasing on [-pi/2, pi/2] is non-decreasing there. Each draw checks the
        // pair of adjacent arguments most likely to be reordered, and a pair of draws, when they lie inside it.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let nextUp (x : float) : float =
                match width with
                | Width.Binary64 -> Math.BitIncrement x
                | Width.Binary32 -> float (MathF.BitIncrement (asSingle x))

            let property (a : float, b : float) : bool =
                let above = nextUp a

                let adjacent =
                    abs a >= 1.5
                    || abs above >= 1.5
                    || orderedPattern (pawPrintSin width a) <= orderedPattern (pawPrintSin width above)

                let smaller, larger = if a <= b then a, b else b, a

                let drawn =
                    abs a >= 1.5
                    || abs b >= 1.5
                    || orderedPattern (pawPrintSin width smaller)
                       <= orderedPattern (pawPrintSin width larger)

                adjacent && drawn

            Check.One (
                propertyConfig,
                Prop.forAll (Arb.fromGen (Gen.zip (genSinArgument width) (genSinArgument width))) property
            )

    [<Test>]
    let ``sinSingle agrees with the host libm to within one ulp`` () : unit =
        // A sanity check rather than a specification: where the two disagree it is PawPrint that is right, as
        // `sinSingle is correctly rounded` asserts. Measured against MPFR on every positive finite float32: glibc's `sinf`
        // on x86-64, 2.40 and 2.44 alike, was one ulp out on 14 681 406 of them, and macOS/Arm's on 173 258 207, never
        // more.
        let property (x : float) : bool =
            BigInteger.Abs (
                orderedPattern (pawPrintSin Width.Binary32 x)
                - orderedPattern (hostSin Width.Binary32 x)
            )
            <= BigInteger.One

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genSinArgument Width.Binary32)) property)

    [<Test>]
    let ``sinSingle returns its argument on every float32 below 2^-12`` () : unit =
        // In the binade [2^k, 2^(k+1)), `x - sin x` is under `x^3 / 6`, under 2^(3k + 3) / 6, which for `k <= -13`
        // is under 2^(k - 25): half the gap to the float32 below `x` even where that gap is the narrower one, at a
        // power of two. So below 2^-12 the correctly rounded `sin x` is `x`. The draws straddle `sin`'s own
        // small-argument threshold, 2^-128, which is a subnormal float32: draws below it are answered by `x` and
        // draws above it by the reduction and the series.
        let genTinySingle : Gen<float32> =
            gen {
                let! sign = Gen.elements [ 0u ; 0x8000_0000u ]
                // Biased exponent 114 is the binade [2^-13, 2^-12).
                let! biasedExponent = Gen.choose (0, 114)
                let! fraction = Gen.choose (0, 0x7F_FFFF)
                return BitConverter.UInt32BitsToSingle (sign ||| (uint32 biasedExponent <<< 23) ||| uint32 fraction)
            }

        let property (x : float32) : bool =
            BitConverter.SingleToUInt32Bits (DeterministicMath.sinSingle x) = BitConverter.SingleToUInt32Bits x

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genTinySingle) property)

    /// The IEEE 754-2019 / C17 F.10.1.6 `sin` special cases at binary32, and the finite values every libm measured
    /// rounds correctly, as (x, expected bits).
    let private sinSingleSpecialCases : (float32 * uint32) list =
        let ofBits (bits : uint32) : float32 = BitConverter.UInt32BitsToSingle bits

        [
            // sin(±0) is ±0: the sign is specified (clause 9.2.1).
            0.0f, 0x00000000u
            -0.0f, 0x80000000u
            // An infinite argument names no point on the circle: a domain error, and the NaN generated for it is
            // the positive quiet NaN, as for `cos`, `sin` and `tan`.
            infinityf, 0x7FC00000u
            -infinityf, 0x7FC00000u
            // The smallest subnormals and the smallest normal are their own answers.
            Single.Epsilon, 0x00000001u
            -Single.Epsilon, 0x80000001u
            ofBits 0x00800000u, 0x00800000u
            // From MPFR, at 1, at pi/2, pi and 2 pi as float32 rounds them, and at the largest finite value.
            1.0f, 0x3F576AA4u
            -1.0f, 0xBF576AA4u
            ofBits 0x3FC90FDBu, 0x3F800000u
            ofBits 0x40490FDBu, 0xB3BBBD2Eu
            ofBits 0x40C90FDBu, 0x343BBD2Eu
            Single.MaxValue, 0xBF0599B3u
            -Single.MaxValue, 0x3F0599B3u
            // A NaN propagates with its payload and sign intact, quieted if it was signalling. `Single.NaN` is the
            // *negative* quiet NaN.
            nanf, 0xFFC00000u
            ofBits 0x7FC00000u, 0x7FC00000u
            ofBits 0x7FC00123u, 0x7FC00123u
            ofBits 0xFFC00123u, 0xFFC00123u
            ofBits 0x7F800123u, 0x7FC00123u
            ofBits 0xFF800123u, 0xFFC00123u
            ofBits 0x7F800001u, 0x7FC00001u
            ofBits 0x7FBFFFFFu, 0x7FFFFFFFu
        ]

    [<Test>]
    let ``sinSingle matches the special cases`` () : unit =
        sinSingleSpecialCases
        |> List.choose (fun (x, expected) ->
            let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.sinSingle x)

            if actual = expected then
                None
            else
                Some
                    $"sinSingle(bits %08x{BitConverter.SingleToUInt32Bits x}): expected bits %08x{expected}, got %08x{actual}"
        )
        |> reportFailures

    [<Test>]
    let ``the sinSingle special-case table agrees with the oracle wherever the argument is finite`` () : unit =
        sinSingleSpecialCases
        |> List.filter (fun (x, _) -> Single.IsFinite x)
        |> List.choose (fun (x, expected) ->
            let claimed = singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expected)

            if isCorrectlyRoundedSinIn binary32Layout (float x) claimed then
                None
            else
                Some
                    $"the oracle rejects sinSingle(bits %08x{BitConverter.SingleToUInt32Bits x}) = bits %08x{expected}"
        )
        |> reportFailures

    /// Where a host libm may answer a row of `sinSingleSpecialCases` other than as PawPrint does, as (x bits,
    /// permitted host bits).
    let private sinSingleHostAlternatives : Map<uint32, uint32> =
        [
            // The NaN generated for an infinite argument is the hardware's: glibc reaches it through arithmetic on
            // the infinity rather than by naming a bit pattern, and x86 makes such a NaN the negative one. IEEE
            // 754-2019 clause 6.3 does not specify the sign of a NaN result. macOS/Arm gives the positive one.
            // Measured, with glibc 2.40 and 2.44 on x86-64.
            BitConverter.SingleToUInt32Bits infinityf, 0xFFC00000u
            BitConverter.SingleToUInt32Bits -infinityf, 0xFFC00000u
        ]
        |> Map.ofList

    [<Test>]
    let ``the host agrees about the sinSingle special cases`` () : unit =
        sinSingleSpecialCases
        |> List.map (fun (x, expected) ->
            BitConverter.SingleToUInt32Bits x, expected, BitConverter.SingleToUInt32Bits (MathF.Sin x)
        )
        |> hostSpecialCaseFailures "MathF.Sin" sinSingleHostAlternatives (sprintf "%08x")
        |> reportFailures

    [<Test>]
    let ``sinSingle returns every NaN quieted, with its sign and payload`` () : unit =
        let property (bits : uint32) : bool =
            BitConverter.SingleToUInt32Bits (DeterministicMath.sinSingle (BitConverter.UInt32BitsToSingle bits)) = (bits
                                                                                                                    ||| 0x0040_0000u)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSingleNaNBits) property)

    /// The two positive float32s whose sine, correctly rounded to binary64, is a binary32 midpoint, as (x bits, the
    /// correctly rounded float32 bits, the correctly rounded double bits, whether narrowing that double misses).
    let private sinSingleMidpointWitnesses : (uint32 * uint32 * uint64 * bool) list =
        [
            0x4619_9998u, 0xBEB1FA5Du, 0xBFD63F4BB0000000UL, true
            0x7324_3F06u, 0x3E943A84u, 0x3FD2875070000000UL, false
        ]

    [<Test>]
    let ``sinSingle rounds once at the two float32s whose correctly rounded double sin is a binary32 midpoint``
        ()
        : unit
        =
        // An exhaustive MPFR search of the positive float32s found exactly two arguments whose sine, correctly rounded
        // to binary64, is a binary32 midpoint. At `0x1.33333p+13` the real value lies just inside the midpoint,
        // towards zero, and narrowing breaks the tie away from it, to the even neighbour, a ulp from the right answer:
        // with its negation, the only float32s where narrowing the double result would be wrong. At
        // `0x1.487e0cp+103` the real value lies just beyond the midpoint, and the tie happens to break the right way.
        sinSingleMidpointWitnesses
        |> List.collect (fun (bits, single, double, narrowingMisses) ->
            [
                bits, single, double, narrowingMisses
                bits ^^^ 0x8000_0000u, single ^^^ 0x8000_0000u, double ^^^ 0x8000_0000_0000_0000UL, narrowingMisses
            ]
        )
        |> List.collect (fun (bits, expectedSingle, expectedDouble, narrowingMisses) ->
            let x = BitConverter.UInt32BitsToSingle bits
            let single = BitConverter.SingleToUInt32Bits (DeterministicMath.sinSingle x)
            let double = BitConverter.DoubleToUInt64Bits (DeterministicMath.sin (float x))

            let narrowed =
                BitConverter.SingleToUInt32Bits (float32 (BitConverter.UInt64BitsToDouble expectedDouble))

            [
                if single <> expectedSingle then
                    $"sinSingle(bits %08x{bits}): expected bits %08x{expectedSingle}, got %08x{single}"
                if double <> expectedDouble then
                    $"sin(bits %08x{bits}): expected bits %016x{expectedDouble}, got %016x{double}"
                if (narrowed <> expectedSingle) <> narrowingMisses then
                    $"narrowing sin(bits %08x{bits}) gave bits %08x{narrowed}, against %08x{expectedSingle}"
                if
                    not (
                        isCorrectlyRoundedSinIn
                            binary32Layout
                            (float x)
                            (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expectedSingle))
                    )
                then
                    $"the oracle rejects sinSingle(bits %08x{bits}) = bits %08x{expectedSingle}"
                if
                    not (
                        isCorrectlyRoundedSinIn
                            binary64Layout
                            (float x)
                            (doubleSignAndMagnitude (BitConverter.UInt64BitsToDouble expectedDouble))
                    )
                then
                    $"the oracle rejects sin(bits %08x{bits}) = bits %016x{expectedDouble}"
            ]
        )
        |> reportFailures

    /// The positive float32s whose sine lies within 2^-26 binary32 ulp of a midpoint, as (x bits, the correctly
    /// rounded float32 bits, from MPFR).
    let private sinSingleNearMidpointWitnesses : (uint32 * uint32) list =
        [
            0x3D06_50EAu, 0x3D064AC0u
            0x3DCF_5597u, 0x3DCEFAF9u
            0x3EF3_830Fu, 0x3EEA6F45u
            0x42D4_4528u, 0xBF20C9A7u
            0x4371_ADE3u, 0x3E62DA56u
            0x45A8_ABB3u, 0x3E51ADE2u
            0x4619_9998u, 0xBEB1FA5Du
            0x4967_CB9Bu, 0x3EC9DF85u
            0x4A98_7933u, 0xBF70F319u
            0x4AA5_A796u, 0x3F7FF108u
            0x4DF9_47F3u, 0xBF1F1F91u
            0x4ECD_11C7u, 0x3F37516Cu
            0x4F45_DCABu, 0x3F3539DDu
            0x4FB5_6937u, 0xBF7FFCB7u
            0x5219_45EDu, 0xBD933A00u
            0x55CA_FB2Au, 0xBF7E7A17u
            0x55DA_572Eu, 0x3D9ED773u
            0x58DF_B085u, 0xBF5585AEu
            0x5A93_5F4Cu, 0x3F5F0FA8u
            0x5DAD_D689u, 0xBF74FC9Eu
            0x5DE7_8921u, 0xBE4A4B3Au
            0x5F20_8D82u, 0x3F2C7688u
            0x616D_8730u, 0x3F67EF01u
            0x61DF_C847u, 0xBF0094DFu
            0x6446_CEC0u, 0xBF6995BDu
            0x64E5_A461u, 0xBE9D4F71u
            0x6504_CEF1u, 0xBF141A50u
            0x653C_EE8Fu, 0x3F30DF39u
            0x6705_1B8Du, 0xBE7CCF49u
            0x67A9_242Bu, 0xBF7FAB81u
            0x6A3F_60FFu, 0xBF79EE5Fu
            0x6D73_4599u, 0xBF5B5135u
            0x6DCE_A82Eu, 0x3F40F5E1u
            0x6E64_9053u, 0xBEDF21A7u
            0x7324_3F06u, 0x3E943A84u
            0x79D1_F6D3u, 0xBF7A88EEu
            0x7A5A_ACDBu, 0x3EDA83BBu
            0x7A81_7B08u, 0x3E1B493Eu
            0x7C2E_964Au, 0xBEF4A5ECu
            0x7C5D_6B82u, 0x3EA0DDCFu
            0x7F2A_2CA7u, 0x3EFDC03Du
        ]

    [<Test>]
    let ``sinSingle is correctly rounded at every float32 whose sine lies within 2^-26 ulp of a binary32 midpoint``
        ()
        : unit
        =
        // An MPFR search of every positive normal float32, computing the sine at 120 bits, found exactly these 41
        // arguments whose sine lies within 2^-26 binary32 ulp of a midpoint; the nearest, 0x1.487e0cp+103, is about
        // 2^-31 ulp from one. Everywhere else the margin is far wider than `sinSingle`'s unrounded error, so these are
        // the float32s where rounding is hardest.
        sinSingleNearMidpointWitnesses
        |> List.collect (fun (bits, single) -> [ bits, single ; bits ^^^ 0x8000_0000u, single ^^^ 0x8000_0000u ])
        |> List.collect (fun (bits, expected) ->
            let x = BitConverter.UInt32BitsToSingle bits
            let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.sinSingle x)

            [
                if actual <> expected then
                    $"sinSingle(bits %08x{bits}): expected bits %08x{expected}, got %08x{actual}"
                if
                    not (
                        isCorrectlyRoundedSinIn
                            binary32Layout
                            (float x)
                            (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expected))
                    )
                then
                    $"the oracle rejects sinSingle(bits %08x{bits}) = bits %08x{expected}"
            ]
        )
        |> reportFailures

    /// The sign of `cos |x| - m`, for a finite non-zero double `x` and a dyadic `m = n * 2^e` of either sign.
    /// `|x| = k pi + rho` for `k` the integer nearest `|x| / pi` and `rho` in [-pi/2, pi/2], so `cos |x|` is
    /// `(-1)^k cos rho`. On that interval `cos rho` lies in [0, 1], is 0 only at `rho = ±pi/2` and 1 only at
    /// `rho = 0`, and falls as `|rho|` grows; neither end is reached, `|x|` being a non-zero rational and so never a
    /// multiple of pi/2. So with `m' = (-1)^k m` this is `(-1)^k` where `m' <= 0`, `-(-1)^k` where `m' >= 1`, and
    /// `(-1)^k` times the sign of `acos m' - |rho|` between. `rho` is `reduceModuloHalfTurn`'s, off by under
    /// 2^-1560; `acos m'` is `atan(sqrt(1 - m'^2) / m')`, by `referenceAtanOfRatio` over a square root floored at
    /// `tanOracleBits x + 24` places, which moves the ratio, and so the arctangent, by under 2^-(bits + 24), since
    /// `m'` is a positive multiple of 2^e. So at `tanOracleBits x` places the difference is off by under
    /// 2^-(bits - 14), and this fails rather than guessing when it is within 2^-(bits - 100). Computes no cosine:
    /// Euler's pi and his arctangent series, neither of which `DeterministicMath.cos` uses.
    let private compareCosWith (x : float) (n : BigInteger, e : int) : int =
        if x = 0.0 || not (Double.IsFinite x) then
            failwith $"compareCosWith: %.17g{x} is zero or not finite"

        let bits = tanOracleBits x
        let reduced, k = reduceModuloHalfTurn x
        let parity = if k.IsEven then 1 else -1
        // m' = n' 2^e.
        let n' = if k.IsEven then n else -n

        if n'.Sign <= 0 then
            parity
        elif e >= 0 || n' >= (BigInteger.One <<< -e) then
            -parity
        else

        let b = BigInteger.One <<< -e
        let shift = bits + 24
        let root = DeterministicMath.integerSqrt ((b * b - n' * n') <<< (2 * shift))
        let acosOfM = referenceAtanOfRatio bits root (n' <<< shift)

        let difference = acosOfM - (BigInteger.Abs reduced >>> (tanReferencePiBits - bits))

        if BigInteger.Abs difference <= (BigInteger.One <<< 100) then
            failwith
                $"compareCosWith: cos |%.17g{x}| is too near %O{n} * 2^%d{e} for the reference to decide; the gap is under 2^-%d{bits - 100}"

        parity * difference.Sign

    /// Whether the value of `layout` with sign `isNegative` and magnitude bit pattern `magnitudeBits` is `cos x`
    /// rounded to nearest, for a finite double `x`. Decided without computing any cosine. `cos` is even, so the
    /// answer depends on `|x|` alone, and C17 F.10.1.5 gives `cos(±0) = 1`. Otherwise the value claimed is the
    /// nearest exactly when `cos |x|` lies between the midpoints it makes with its neighbours, which `gridValue`
    /// and `midpointDyadic` form exactly and `compareCosWith` places; the midpoint with infinity is where IEEE 754
    /// starts rounding to it.
    ///
    /// No tie can occur, so the bracketing is strict: for a non-zero rational `x`, `e^(ix)` is transcendental
    /// (Lindemann–Weierstrass), and a rational `cos x = c` would make it `c ± i sqrt(1 - c^2)`, which is algebraic.
    let private isCorrectlyRoundedCosIn
        (layout : BinaryLayout)
        (x : float)
        (isNegative : bool, magnitudeBits : BigInteger)
        : bool
        =
        if magnitudeBits.Sign < 0 || magnitudeBits > infinityBits layout then
            false
        elif x = 0.0 then
            not isNegative
            && compareDyadic (gridValue layout magnitudeBits) (BigInteger.One, 0) = 0
        else

        let claimed = isNegative, magnitudeBits
        let here = signedGridValue layout claimed
        let below, above = signedNeighbours layout claimed

        let aboveLowerMidpoint =
            match below with
            | None -> true
            | Some neighbour -> compareCosWith x (midpointDyadic (signedGridValue layout neighbour) here) > 0

        aboveLowerMidpoint
        && (
            match above with
            | None -> true
            | Some neighbour -> compareCosWith x (midpointDyadic here (signedGridValue layout neighbour)) < 0
        )

    /// PawPrint's `cos x` at `width`, as a sign and a magnitude bit pattern. At `Binary32`, `x` must be a float32
    /// value.
    let private pawPrintCos (width : Width) (x : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (DeterministicMath.cos x)
        | Width.Binary32 -> singleSignAndMagnitude (DeterministicMath.cosSingle (asSingle x))

    /// The host's `Math.Cos` or `MathF.Cos`, as `pawPrintCos`.
    let private hostCos (width : Width) (x : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (Math.Cos x)
        | Width.Binary32 -> singleSignAndMagnitude (MathF.Cos (asSingle x))

    /// Where a finite `cos` argument lies, for a result of a given width with `p` significand bits. Only `|x|`
    /// matters, `cos` being even. Below 1/2 the regions are `TanRegion`'s boundaries read for `cos`: `cos x`
    /// rounds to 1 until `x^2 / 2` reaches half an ulp of the value below 1, 2^-(p + 1), at `|x| = 2^-(p/2)`.
    [<RequireQualifiedAccess>]
    type private CosRegion =
        /// A zero or a subnormal of the width.
        | Subnormal
        /// A normal below 2^-(p/2 + 2): `1 - cos x` is under a sixteenth of an ulp of the value below 1, so the
        /// answer is 1.
        | RoundsToOne
        /// `|x|` in [2^-(p/2 + 2), 2^-(p/2 - 3)]: straddles where `cos x` first rounds to something other than 1.
        | LeavingOne
        /// Above that, below 1/2.
        | Small
        /// From 1/2, within 2^-(p - p/2 - 4) of an odd multiple of pi/2, as for `TanRegion.NearPole`: `|cos x|` is
        /// small, and the reduced argument has cancelled.
        | NearZero
        /// From 1/2, within that of a non-zero multiple of pi: `|cos x|` is near 1.
        | NearExtremum
        /// From 1/2 and below 2^10, and neither of those.
        | Moderate
        /// From 2^10 to the largest finite value, and neither of those.
        | Huge

    let private everyCosRegion : CosRegion list =
        [
            CosRegion.Subnormal
            CosRegion.RoundsToOne
            CosRegion.LeavingOne
            CosRegion.Small
            CosRegion.NearZero
            CosRegion.NearExtremum
            CosRegion.Moderate
            CosRegion.Huge
        ]

    let private classifyCosArgument (width : Width) (x : float) : CosRegion =
        match classifyTanArgument width x with
        | TanRegion.Subnormal -> CosRegion.Subnormal
        | TanRegion.FirstTermOnly -> CosRegion.RoundsToOne
        | TanRegion.LeavingFirstTerm -> CosRegion.LeavingOne
        | TanRegion.Small -> CosRegion.Small
        | TanRegion.NearPole -> CosRegion.NearZero
        | TanRegion.NearZero -> CosRegion.NearExtremum
        | TanRegion.Moderate -> CosRegion.Moderate
        | TanRegion.Huge -> CosRegion.Huge

    /// `genTanArgument`'s draws, which weight `CosRegion`'s regions evenly because `classifyCosArgument` is
    /// `classifyTanArgument` renamed: an odd multiple of pi/2 is a pole of `tan` and a zero of `cos`, and a
    /// multiple of pi a zero of `tan` and an extremum of `cos`.
    let private genCosArgument (width : Width) : Gen<float> = genTanArgument width

    let private checkCosIsCorrectlyRounded (width : Width) : unit =
        let layout = layoutOfWidth width

        let property (cover : CosRegion -> unit) (x : float) : bool =
            cover (classifyCosArgument width x)
            isCorrectlyRoundedCosIn layout x (pawPrintCos width x)

        let coverage =
            CoverageSample.check propertyConfig (Arb.fromGen (genCosArgument width)) property

        requireCoverage coverage (everyCosRegion |> List.map (fun region -> region, 25))

    [<Test>]
    let ``cos is correctly rounded`` () : unit =
        checkCosIsCorrectlyRounded Width.Binary64

    [<Test>]
    let ``cosSingle is correctly rounded`` () : unit =
        checkCosIsCorrectlyRounded Width.Binary32

    [<Test>]
    let ``cos is correctly rounded at each binade's value nearest a multiple of pi/2, at both widths`` () : unit =
        // Where the reduced argument is nearest zero or nearest a quarter-turn, so where `cos` is nearest zero, or
        // nearest ±1: every one of them, rather than a sample.
        [ Width.Binary64 ; Width.Binary32 ]
        |> List.collect (fun width ->
            let layout = layoutOfWidth width

            nearestToQuarterTurns width
            |> List.collect (fun (m, e, _) ->
                let x = DeterministicMath.roundToDouble m e
                [ x ; -x ]
            )
            |> List.choose (fun x ->
                let actual = pawPrintCos width x

                if isCorrectlyRoundedCosIn layout x actual then
                    None
                else
                    Some
                        $"%A{width} cos(%.17g{x}) gave sign %b{fst actual} and magnitude bits %O{snd actual}, which is not correctly rounded"
            )
        )
        |> reportFailures

    /// Arguments of `width` that a random draw is unlikely to produce, each with its negation: two places either
    /// side of the value nearest each of the first 64 multiples of pi/2; four either side of 1/2, of the value
    /// nearest pi/4, and of each argument where `cos x` crosses one of the first eight midpoints below 1; every
    /// power of two up to 2^10 with its neighbours; the subnormals next to zero and to the smallest normal; and the
    /// ends of the range.
    let private cosBoundaryArguments (width : Width) : float list =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let p = layout.FractionBits + 1

        let neighbourhood (radius : int) (x : float) : float list =
            let x = nearestOfWidth width (DeterministicMath.decompose x)
            [ -radius .. radius ] |> List.map (fun steps -> stepPattern width steps x)

        let quarterTurns =
            [ 1..64 ]
            |> List.collect (fun j ->
                neighbourhood 2 (nearestOfWidth width (BigInteger j * tanReferencePi, -(tanReferencePiBits + 1)))
            )

        // Below 1 the values of the width are 2^-p apart, so the j-th midpoint below 1 is `1 - (2j + 1) 2^-(p + 1)`,
        // which `cos x ≈ 1 - x^2 / 2` crosses near `x = sqrt((2j + 1) 2^-p)`.
        let leavingOne =
            [ 0..7 ]
            |> List.collect (fun j -> neighbourhood 4 (Math.Sqrt (float (2 * j + 1) * Math.ScaleB (1.0, -p))))

        let powersOfTwo =
            [ 1 - bias - layout.FractionBits .. 10 ]
            |> List.collect (fun k -> neighbourhood 1 (Math.ScaleB (1.0, k)))

        let maxValue, epsilon, minNormal =
            match width with
            | Width.Binary64 -> Double.MaxValue, Double.Epsilon, Math.ScaleB (1.0, -1022)
            | Width.Binary32 -> float Single.MaxValue, float Single.Epsilon, Math.ScaleB (1.0, -126)

        let others =
            neighbourhood 4 0.5
            @ neighbourhood 4 (nearestOfWidth width (tanReferencePi, -(tanReferencePiBits + 2)))
            @ neighbourhood 4 epsilon
            @ neighbourhood 4 minNormal
            @ [ maxValue ; stepPattern width -1 maxValue ]

        quarterTurns @ leavingOne @ powersOfTwo @ others
        |> List.filter (fun x -> Double.IsFinite x && x > 0.0)
        |> List.collect (fun x -> [ x ; -x ])
        |> List.distinct

    [<Test>]
    let ``cos is correctly rounded near multiples of pi/2, where it leaves 1, at powers of two and ends of the range``
        ()
        : unit
        =
        [ Width.Binary64 ; Width.Binary32 ]
        |> List.collect (fun width ->
            let layout = layoutOfWidth width

            cosBoundaryArguments width
            |> List.choose (fun x ->
                let actual = pawPrintCos width x

                if isCorrectlyRoundedCosIn layout x actual then
                    None
                else
                    Some
                        $"%A{width} cos(%.17g{x}) gave sign %b{fst actual} and magnitude bits %O{snd actual}, which is not correctly rounded"
            )
        )
        |> reportFailures

    [<Test>]
    let ``the cos oracle rejects the neighbours of the right answer`` () : unit =
        // `isCorrectlyRoundedCosIn` is what every other cos test at binary32 leans on, so check it is not vacuous: of
        // a correctly rounded answer, the patterns either side of it in the order of the reals, and its negation, it
        // accepts exactly the answer.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let layout = layoutOfWidth width

            let property (x : float) : bool =
                let answer = pawPrintCos width x
                let below, above = signedNeighbours layout answer

                let wrong =
                    [
                        yield! Option.toList below
                        yield! Option.toList above
                        yield not (fst answer), snd answer
                    ]

                isCorrectlyRoundedCosIn layout x answer
                && wrong |> List.forall (fun wrong -> not (isCorrectlyRoundedCosIn layout x wrong))

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genCosArgument width)) property)

    [<Test>]
    let ``cos is even, bit for bit, at both widths`` () : unit =
        // IEEE 754-2019 clause 9.2 requires an operation defined by an even function to be even, for every rounding
        // attribute, so `-x` may change no bit of the result.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (x : float) : bool =
                pawPrintCos width -x = pawPrintCos width x

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genCosArgument width)) property)

    [<Test>]
    let ``cos is at most 1 in magnitude, and positive below 1.5, at both widths`` () : unit =
        // `|cos x| <= 1`, a value of the format, so rounding cannot carry the answer past it; and `cos x` is positive
        // on (-pi/2, pi/2), which holds 1.5 with room for any rounding (cos 1.5 is about 0.07).
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let one = BigInteger (magnitudePatternOf width 1.0)

            let property (x : float) : bool =
                let isNegative, magnitudeBits = pawPrintCos width x
                magnitudeBits <= one && (abs x >= 1.5 || not isNegative)

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genCosArgument width)) property)

    [<Test>]
    let ``cos is monotone between 0 and pi, at both widths`` () : unit =
        // Correct rounding of a function decreasing on [0, pi] is non-increasing there. Each draw checks the pair of
        // adjacent magnitudes most likely to be reordered, and a pair of draws, when they lie inside [0, 3].
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let nextUp (x : float) : float =
                match width with
                | Width.Binary64 -> Math.BitIncrement x
                | Width.Binary32 -> float (MathF.BitIncrement (asSingle x))

            let property (a : float, b : float) : bool =
                let a = abs a
                let b = abs b
                let above = nextUp a

                let adjacent =
                    above > 3.0
                    || orderedPattern (pawPrintCos width above) <= orderedPattern (pawPrintCos width a)

                let smaller, larger = if a <= b then a, b else b, a

                let drawn =
                    larger > 3.0
                    || orderedPattern (pawPrintCos width larger)
                       <= orderedPattern (pawPrintCos width smaller)

                adjacent && drawn

            Check.One (
                propertyConfig,
                Prop.forAll (Arb.fromGen (Gen.zip (genCosArgument width) (genCosArgument width))) property
            )

    [<Test>]
    let ``cosSingle agrees with the host libm to within one ulp`` () : unit =
        // A sanity check rather than a specification: where the two disagree it is PawPrint that is right, as
        // `cosSingle is correctly rounded` asserts. Measured against MPFR on every non-negative finite float32: glibc's
        // `cosf` on x86-64, 2.40 and 2.44 alike, was one ulp out on 14 104 821 of them, and macOS/Arm's on 147 570 937,
        // never more.
        let property (x : float) : bool =
            BigInteger.Abs (
                orderedPattern (pawPrintCos Width.Binary32 x)
                - orderedPattern (hostCos Width.Binary32 x)
            )
            <= BigInteger.One

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genCosArgument Width.Binary32)) property)

    [<Test>]
    let ``cosSingle is 1 on every float32 up to 2^-12 in magnitude, and not at the next`` () : unit =
        // `cos x > 1 - x^2 / 2` for `x <> 0`, so wherever `|x| <= 2^-12`, `cos x` is above 1 - 2^-25, the midpoint
        // between 1 and the float32 below it, and rounds to 1. At the next float32, `x = 2^-12 + 2^-35`,
        // `cos x < 1 - x^2 / 2 + x^4 / 24 = 1 - 2^-25 - 2^-47 - 2^-71 + x^4 / 24`, and `x^4 / 24` is under 2^-52, so
        // `cos x` lies below that midpoint, and well above the next, and rounds to 1 - 2^-24. `cosSingle` takes no
        // shortcut here: the reduction and the series find both answers, so this checks them at the threshold of
        // the width, which `cos` at binary64, whose threshold is near 2^-26.5, never reaches.
        let genTinySingle : Gen<float32> =
            gen {
                let! sign = Gen.elements [ 0u ; 0x8000_0000u ]
                // Biased exponent 114 is the binade [2^-13, 2^-12). Drawing the exponent first, then the fraction,
                // reaches every binade, the subnormals included.
                let! biasedExponent = Gen.choose (0, 114)
                let! fraction = Gen.choose (0, 0x7F_FFFF)
                return BitConverter.UInt32BitsToSingle (sign ||| (uint32 biasedExponent <<< 23) ||| uint32 fraction)
            }

        let property (x : float32) : bool =
            BitConverter.SingleToUInt32Bits (DeterministicMath.cosSingle x) = 0x3F80_0000u

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genTinySingle) property)

        [
            0x3980_0000u, 0x3F80_0000u
            0xB980_0000u, 0x3F80_0000u
            0x3980_0001u, 0x3F7F_FFFFu
            0xB980_0001u, 0x3F7F_FFFFu
        ]
        |> List.choose (fun (bits, expected) ->
            let actual =
                BitConverter.SingleToUInt32Bits (DeterministicMath.cosSingle (BitConverter.UInt32BitsToSingle bits))

            if actual = expected then
                None
            else
                Some $"cosSingle(bits %08x{bits}): expected bits %08x{expected}, got %08x{actual}"
        )
        |> reportFailures

    /// The IEEE 754-2019 / C17 F.10.1.5 `cos` special cases at binary32, and finite values every libm measured
    /// rounds correctly, as (x, expected bits).
    let private cosSingleSpecialCases : (float32 * uint32) list =
        let ofBits (bits : uint32) : float32 = BitConverter.UInt32BitsToSingle bits

        [
            // cos(±0) is 1, exactly (C17 F.10.1.5).
            0.0f, 0x3F800000u
            -0.0f, 0x3F800000u
            // An infinite argument names no point on the circle: a domain error, and the NaN generated for it is
            // the positive quiet NaN, as for `cos`, `sin` and `tan`.
            infinityf, 0x7FC00000u
            -infinityf, 0x7FC00000u
            // The smallest subnormals and the smallest normal; 2^-12, where the interval around zero on which the
            // cosine rounds to 1 ends, either side of zero; and the float32 next above 2^-12, whose cosine does not.
            Single.Epsilon, 0x3F800000u
            -Single.Epsilon, 0x3F800000u
            ofBits 0x00800000u, 0x3F800000u
            ofBits 0x39800000u, 0x3F800000u
            ofBits 0xB9800000u, 0x3F800000u
            ofBits 0x39800001u, 0x3F7FFFFFu
            ofBits 0xB9800001u, 0x3F7FFFFFu
            // From MPFR, at 1, at pi/2, pi, 3 pi/2 and 2 pi as float32 rounds them, and at the largest finite value.
            1.0f, 0x3F0A5140u
            -1.0f, 0x3F0A5140u
            ofBits 0x3FC90FDBu, 0xB33BBD2Eu
            ofBits 0xBFC90FDBu, 0xB33BBD2Eu
            ofBits 0x40490FDBu, 0xBF800000u
            ofBits 0x4096CBE4u, 0x324CDE2Eu
            ofBits 0x40C90FDBu, 0x3F800000u
            Single.MaxValue, 0x3F5A5F96u
            -Single.MaxValue, 0x3F5A5F96u
            // A NaN propagates with its payload and sign intact, quieted if it was signalling. `Single.NaN` is the
            // *negative* quiet NaN.
            nanf, 0xFFC00000u
            ofBits 0x7FC00000u, 0x7FC00000u
            ofBits 0x7FC00123u, 0x7FC00123u
            ofBits 0xFFC00123u, 0xFFC00123u
            ofBits 0x7F800123u, 0x7FC00123u
            ofBits 0xFF800123u, 0xFFC00123u
            ofBits 0x7F800001u, 0x7FC00001u
            ofBits 0x7FBFFFFFu, 0x7FFFFFFFu
        ]

    [<Test>]
    let ``cosSingle matches the special cases`` () : unit =
        cosSingleSpecialCases
        |> List.choose (fun (x, expected) ->
            let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.cosSingle x)

            if actual = expected then
                None
            else
                Some
                    $"cosSingle(bits %08x{BitConverter.SingleToUInt32Bits x}): expected bits %08x{expected}, got %08x{actual}"
        )
        |> reportFailures

    [<Test>]
    let ``the cosSingle special-case table agrees with the oracle wherever the argument is finite`` () : unit =
        cosSingleSpecialCases
        |> List.filter (fun (x, _) -> Single.IsFinite x)
        |> List.choose (fun (x, expected) ->
            let claimed = singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expected)

            if isCorrectlyRoundedCosIn binary32Layout (float x) claimed then
                None
            else
                Some
                    $"the oracle rejects cosSingle(bits %08x{BitConverter.SingleToUInt32Bits x}) = bits %08x{expected}"
        )
        |> reportFailures

    /// Where a host libm may answer a row of `cosSingleSpecialCases` other than as PawPrint does, as (x bits,
    /// permitted host bits). IEEE 754-2019 clause 6.3 does not specify the sign of a NaN result, so every row here
    /// differs from PawPrint's only in that.
    let private cosSingleHostAlternatives : Map<uint32, uint32> =
        [
            // The NaN generated for an infinite argument is the hardware's: glibc reaches it through arithmetic on
            // the infinity rather than by naming a bit pattern, and x86 makes such a NaN the negative one.
            // macOS/Arm gives the positive one. Measured, with glibc 2.40 and 2.44 on x86-64.
            BitConverter.SingleToUInt32Bits infinityf, 0xFFC00000u
            BitConverter.SingleToUInt32Bits -infinityf, 0xFFC00000u
            // macOS/Arm's `cosf` clears the sign of a NaN argument, keeping its payload, as its `cos` does.
            0xFFC00000u, 0x7FC00000u
            0xFFC00123u, 0x7FC00123u
            0xFF800123u, 0x7FC00123u
        ]
        |> Map.ofList

    [<Test>]
    let ``the host agrees about the cosSingle special cases`` () : unit =
        cosSingleSpecialCases
        |> List.map (fun (x, expected) ->
            BitConverter.SingleToUInt32Bits x, expected, BitConverter.SingleToUInt32Bits (MathF.Cos x)
        )
        |> hostSpecialCaseFailures "MathF.Cos" cosSingleHostAlternatives (sprintf "%08x")
        |> reportFailures

    [<Test>]
    let ``cosSingle returns every NaN quieted, with its sign and payload`` () : unit =
        let property (bits : uint32) : bool =
            BitConverter.SingleToUInt32Bits (DeterministicMath.cosSingle (BitConverter.UInt32BitsToSingle bits)) = (bits
                                                                                                                    ||| 0x0040_0000u)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSingleNaNBits) property)

    /// The four non-negative float32s whose cosine, correctly rounded to binary64, is a binary32 midpoint, as (x
    /// bits, the correctly rounded float32 bits, the correctly rounded double bits, whether narrowing that double
    /// misses).
    let private cosSingleMidpointWitnesses : (uint32 * uint32 * uint64 * bool) list =
        [
            0x5F18_B878u, 0x3F7F14BBu, 0x3FEFE29770000000UL, true
            0x6115_CB11u, 0x3F78142Fu, 0x3FEF0285D0000000UL, true
            0x5944_3C0Au, 0x3F425F62u, 0x3FE84BEC50000000UL, false
            0x7A4B_1A27u, 0x3F7C54DAu, 0x3FEF8A9B50000000UL, false
        ]

    [<Test>]
    let ``cosSingle rounds once at the four float32s whose correctly rounded double cos is a binary32 midpoint``
        ()
        : unit
        =
        // An exhaustive MPFR search of the non-negative float32s found exactly four arguments whose cosine, correctly
        // rounded to binary64, is a binary32 midpoint. At `0x1.3170fp+63` and `0x1.2b9622p+67` narrowing breaks the
        // tie to the even neighbour, a ulp from the right answer: with their negations, the only float32s where
        // narrowing the double result would be wrong. At `0x1.887814p+51` and `0x1.96344ep+117` the tie happens to
        // break the right way.
        cosSingleMidpointWitnesses
        |> List.collect (fun (bits, single, double, narrowingMisses) ->
            // `cos` is even, so the negation has the same answers.
            [
                bits, single, double, narrowingMisses
                bits ^^^ 0x8000_0000u, single, double, narrowingMisses
            ]
        )
        |> List.collect (fun (bits, expectedSingle, expectedDouble, narrowingMisses) ->
            let x = BitConverter.UInt32BitsToSingle bits
            let single = BitConverter.SingleToUInt32Bits (DeterministicMath.cosSingle x)
            let double = BitConverter.DoubleToUInt64Bits (DeterministicMath.cos (float x))

            let narrowed =
                BitConverter.SingleToUInt32Bits (float32 (BitConverter.UInt64BitsToDouble expectedDouble))

            [
                if single <> expectedSingle then
                    $"cosSingle(bits %08x{bits}): expected bits %08x{expectedSingle}, got %08x{single}"
                if double <> expectedDouble then
                    $"cos(bits %08x{bits}): expected bits %016x{expectedDouble}, got %016x{double}"
                if (narrowed <> expectedSingle) <> narrowingMisses then
                    $"narrowing cos(bits %08x{bits}) gave bits %08x{narrowed}, against %08x{expectedSingle}"
                if
                    not (
                        isCorrectlyRoundedCosIn
                            binary32Layout
                            (float x)
                            (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expectedSingle))
                    )
                then
                    $"the oracle rejects cosSingle(bits %08x{bits}) = bits %08x{expectedSingle}"
                if
                    not (
                        isCorrectlyRoundedCosIn
                            binary64Layout
                            (float x)
                            (doubleSignAndMagnitude (BitConverter.UInt64BitsToDouble expectedDouble))
                    )
                then
                    $"the oracle rejects cos(bits %08x{bits}) = bits %016x{expectedDouble}"
            ]
        )
        |> reportFailures

    /// The non-negative finite float32s whose cosine lies within 2^-26 binary32 ulp of a midpoint, as (x bits, the
    /// correctly rounded float32 bits, from MPFR's 120-bit value).
    let private cosSingleNearMidpointWitnesses : (uint32 * uint32) list =
        [
            0x3980_0000u, 0x3F800000u
            0x3A0F_1BBDu, 0x3F7FFFFDu
            0x3A54_4395u, 0x3F7FFFFBu
            0x3C10_7FE6u, 0x3F7FFD74u
            0x3E5F_A70Eu, 0x3F79EB10u
            0x4237_8DB8u, 0xBEA87A07u
            0x4247_90CEu, 0x3F6E4C01u
            0x46F8_5A22u, 0xBF4232B9u
            0x47A0_E238u, 0x3F7E19DDu
            0x4986_AFEEu, 0x3F090D16u
            0x4A01_DCA4u, 0x3F30B318u
            0x4E5B_65FFu, 0xBF62075Du
            0x504B_E581u, 0x3DF8DC9Cu
            0x51AB_F5AAu, 0xBCC6B7A4u
            0x52D9_D3FEu, 0xBF5E187Bu
            0x52F8_8494u, 0x3F5C5971u
            0x543F_6E04u, 0x3F0F0187u
            0x55E5_235Du, 0xBE83C11Au
            0x5922_AA80u, 0x3F08AEBFu
            0x5944_3C0Au, 0x3F425F62u
            0x5A1A_3626u, 0xBF5FDC79u
            0x5A8C_921Bu, 0x3F5EA913u
            0x5F18_B878u, 0x3F7F14BBu
            0x6115_CB11u, 0x3F78142Fu
            0x6170_3976u, 0x3EDACC56u
            0x6493_3B14u, 0x3D4BF754u
            0x6502_47D7u, 0x3F25BDC8u
            0x6978_E912u, 0xBD769CA5u
            0x7403_C71Cu, 0xBE84072Cu
            0x744F_D5D8u, 0x3F6CB54Au
            0x75DA_4C95u, 0x3F7AEABBu
            0x76D7_173Fu, 0x3F266B3Eu
            0x77F7_B624u, 0x3F67741Eu
            0x7908_CD73u, 0x3F798BB5u
            0x797C_EF4Fu, 0x3F7DE018u
            0x7A38_AB34u, 0x3F7B3195u
            0x7A4B_1A27u, 0x3F7C54DAu
            0x7C64_841Eu, 0xBF7FC6F8u
            0x7C69_AE1Eu, 0xBF7FF9FEu
            0x7DB9_1687u, 0x3EDFE26Du
            0x7E82_FEA4u, 0xBE0D7DA7u
        ]

    [<Test>]
    let ``cosSingle is correctly rounded at every float32 whose cosine lies within 2^-26 ulp of a binary32 midpoint``
        ()
        : unit
        =
        // An MPFR search of every non-negative finite float32, computing the cosine at 120 bits, found exactly these
        // 41 arguments whose cosine lies within 2^-26 binary32 ulp of a midpoint; the nearest, 0x1.2b9622p+67, is
        // about 2^-32 ulp from one. Everywhere else the margin is far wider than `cosSingle`'s unrounded error, so
        // these are the float32s where rounding is hardest.
        cosSingleNearMidpointWitnesses
        |> List.collect (fun (bits, single) -> [ bits, single ; bits ^^^ 0x8000_0000u, single ])
        |> List.collect (fun (bits, expected) ->
            let x = BitConverter.UInt32BitsToSingle bits
            let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.cosSingle x)

            [
                if actual <> expected then
                    $"cosSingle(bits %08x{bits}): expected bits %08x{expected}, got %08x{actual}"
                if
                    not (
                        isCorrectlyRoundedCosIn
                            binary32Layout
                            (float x)
                            (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expected))
                    )
                then
                    $"the oracle rejects cosSingle(bits %08x{bits}) = bits %08x{expected}"
            ]
        )
        |> reportFailures

    /// The bit pattern of `x` at `width`, widened to 64 bits. At `Binary32`, `x` must be a float32 value.
    let private patternOfWidth (width : Width) (x : float) : uint64 =
        match width with
        | Width.Binary64 -> BitConverter.DoubleToUInt64Bits x
        | Width.Binary32 -> uint64 (BitConverter.SingleToUInt32Bits (asSingle x))

    /// Where PawPrint's `SinCos` at `width` differs from its separate sine and cosine at the argument whose bit
    /// pattern of that width is `bits`, a message saying how.
    let private sinCosDisagreement (width : Width) (bits : uint64) : string option =
        let format, combined, separate =
            match width with
            | Width.Binary64 ->
                let x = BitConverter.UInt64BitsToDouble bits
                let sine, cosine = DeterministicMath.sinCos x

                sprintf "%016x",
                (BitConverter.DoubleToUInt64Bits sine, BitConverter.DoubleToUInt64Bits cosine),
                (BitConverter.DoubleToUInt64Bits (DeterministicMath.sin x),
                 BitConverter.DoubleToUInt64Bits (DeterministicMath.cos x))
            | Width.Binary32 ->
                let x = BitConverter.UInt32BitsToSingle (uint32 bits)

                let ofSingle (f : float32) : uint64 =
                    uint64 (BitConverter.SingleToUInt32Bits f)

                let sine, cosine = DeterministicMath.sinCosSingle x

                sprintf "%08x",
                (ofSingle sine, ofSingle cosine),
                (ofSingle (DeterministicMath.sinSingle x), ofSingle (DeterministicMath.cosSingle x))

        if combined = separate then
            None
        else
            Some
                $"%A{width} SinCos(bits %s{format bits}) gave (%s{format (fst combined)}, %s{format (snd combined)}), but the sine and cosine are (%s{format (fst separate)}, %s{format (snd separate)})"

    [<Test>]
    let ``sinCos is sin and cos, bit for bit, at both widths`` () : unit =
        // CoreCLR's SinCos FCall stores what the C library's `sincos` computes, and a correctly rounded `sincos` is the
        // correctly rounded sine and cosine; so PawPrint's must be its own `sin` and `cos`, whatever it shares between
        // them. `genSinArgument` weights the regions of both functions evenly, a zero or an extremum of the one being
        // an extremum or a zero of the other.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (cover : SinRegion -> unit) (x : float) : bool =
                cover (classifySinArgument width x)
                (sinCosDisagreement width (patternOfWidth width x)).IsNone

            let coverage =
                CoverageSample.check propertyConfig (Arb.fromGen (genSinArgument width)) property

            requireCoverage coverage (everySinRegion |> List.map (fun region -> region, 25))

    [<Test>]
    let ``sinCos is sin and cos at the boundary arguments, each binade's value nearest a multiple of pi/2, and the hardest float32s``
        ()
        : unit
        =
        // The arguments at which `sin` and `cos` are hardest to get right, and so where a `sinCos` sharing work between
        // the two would be likeliest to go wrong: every argument either function's boundary test checks, every one of
        // `nearestToQuarterTurns` (Kahan's witness among them), and at binary32 every float32 whose sine or cosine is
        // a binary32 midpoint at binary64, or lies within 2^-26 ulp of one, at both signs.
        [ Width.Binary64 ; Width.Binary32 ]
        |> List.collect (fun width ->
            let quarterTurns =
                nearestToQuarterTurns width
                |> List.collect (fun (m, e, _) ->
                    let x = DeterministicMath.roundToDouble m e
                    [ x ; -x ]
                )

            let hardest =
                match width with
                | Width.Binary64 -> []
                | Width.Binary32 ->
                    [
                        yield! sinSingleMidpointWitnesses |> List.map (fun (bits, _, _, _) -> bits)
                        yield! sinSingleNearMidpointWitnesses |> List.map fst
                        yield! cosSingleMidpointWitnesses |> List.map (fun (bits, _, _, _) -> bits)
                        yield! cosSingleNearMidpointWitnesses |> List.map fst
                    ]
                    |> List.collect (fun bits -> [ bits ; bits ^^^ 0x8000_0000u ])
                    |> List.map (fun bits -> float (BitConverter.UInt32BitsToSingle bits))

            sinBoundaryArguments width @ cosBoundaryArguments width @ quarterTurns @ hardest
            |> List.distinct
            |> List.choose (fun x -> sinCosDisagreement width (patternOfWidth width x))
        )
        |> reportFailures

    [<Test>]
    let ``sinCos is sin and cos on the special cases, at both widths`` () : unit =
        let doubles =
            sinSpecialCases @ cosSpecialCases
            |> List.map (fun (x, _) -> BitConverter.DoubleToUInt64Bits x)
            |> List.distinct
            |> List.choose (sinCosDisagreement Width.Binary64)

        let singles =
            sinSingleSpecialCases @ cosSingleSpecialCases
            |> List.map (fun (x, _) -> uint64 (BitConverter.SingleToUInt32Bits x))
            |> List.distinct
            |> List.choose (sinCosDisagreement Width.Binary32)

        doubles @ singles |> reportFailures

    /// The bit pattern of a double NaN of either sign, signalling or quiet, with its 52-bit payload drawn uniformly from
    /// the non-zero ones, so that every payload bit is as likely set as clear.
    let private genDoubleNaNBits : Gen<uint64> =
        gen {
            let! sign = Gen.elements [ 0UL ; 0x8000_0000_0000_0000UL ]
            let! payload = Gen.choose64 (1L, 0xF_FFFF_FFFF_FFFFL)
            return sign ||| 0x7FF0_0000_0000_0000UL ||| uint64 payload
        }

    [<Test>]
    let ``sinCos answers every NaN with itself quieted, keeping its sign and payload, as both results, at both widths``
        ()
        : unit
        =
        let doubles (bits : uint64) : bool =
            let sine, cosine = DeterministicMath.sinCos (BitConverter.UInt64BitsToDouble bits)
            let quieted = bits ||| 0x0008_0000_0000_0000UL

            BitConverter.DoubleToUInt64Bits sine = quieted
            && BitConverter.DoubleToUInt64Bits cosine = quieted

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genDoubleNaNBits) doubles)

        let singles (bits : uint32) : bool =
            let sine, cosine =
                DeterministicMath.sinCosSingle (BitConverter.UInt32BitsToSingle bits)

            let quieted = bits ||| 0x0040_0000u

            BitConverter.SingleToUInt32Bits sine = quieted
            && BitConverter.SingleToUInt32Bits cosine = quieted

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSingleNaNBits) singles)

    /// The host's `Math.SinCos` or `MathF.SinCos`, as a pair of `pawPrintSin`'s shape.
    let private hostSinCos (width : Width) (x : float) : (bool * BigInteger) * (bool * BigInteger) =
        match width with
        | Width.Binary64 ->
            let struct (sine, cosine) = Math.SinCos x
            doubleSignAndMagnitude sine, doubleSignAndMagnitude cosine
        | Width.Binary32 ->
            let struct (sine, cosine) = MathF.SinCos (asSingle x)
            singleSignAndMagnitude sine, singleSignAndMagnitude cosine

    [<Test>]
    let ``sinCos agrees with the host's SinCos to within one ulp, at both widths`` () : unit =
        // A sanity check rather than a specification, as for `sin` and `cos`: the host's SinCos is its C library's
        // `sincos`, which is not correctly rounded, and where the two disagree it is PawPrint that is right.
        // Measured: glibc's `sincos` and `sincosf` on x86-64, 2.40 and 2.44 alike, gave bit for bit what its `sin`
        // and `cos`, and `sinf` and `cosf`, gave, over 20 million doubles and every float32, so the bounds those are
        // held to hold here. macOS/Arm's `__sincos` gave a sine different from its `sin` on 555 of the 20 million
        // doubles, never more than one ulp from MPFR's, and the cosine its `cos` gave on every one. Its `__sincosf` is
        // another implementation from its `sinf` and `cosf`: of the finite float32s, it gave a different sine on
        // 346 334 914 and a different cosine on 295 004 952, and on every one of those it was within one ulp of MPFR's.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (x : float) : bool =
                let hostSine, hostCosine = hostSinCos width x

                BigInteger.Abs (orderedPattern (pawPrintSin width x) - orderedPattern hostSine)
                <= BigInteger.One
                && BigInteger.Abs (orderedPattern (pawPrintCos width x) - orderedPattern hostCosine)
                   <= BigInteger.One

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genSinArgument width)) property)

    /// Where a host's `sincosf` may answer the cosine of a row of `cosSingleSpecialCases` other than as PawPrint does,
    /// as (x bits, permitted host bits): `cosSingleHostAlternatives`, and the cosine at ±2^-12 besides.
    let private sinCosSingleCosineHostAlternatives : Map<uint32, uint32> =
        // macOS/Arm's `__sincosf` gives 1 - 2^-24 at ±2^-12, where the cosine, about 1 - 2^-25 + 2^-52.6, is just
        // above the midpoint and rounds to 1, as its `cosf` and every other libm measured round it.
        cosSingleHostAlternatives
        |> Map.add 0x3980_0000u 0x3F7F_FFFFu
        |> Map.add 0xB980_0000u 0x3F7F_FFFFu

    [<Test>]
    let ``the host's SinCos agrees about the sin and cos special cases, at both widths`` () : unit =
        // The host's SinCos answers each row as its `sin` and `cos` do, except at the rows
        // `sinCosSingleCosineHostAlternatives` adds, and where macOS/Arm's `__sincos` and `__sincosf` keep a NaN
        // argument's sign in the cosine, which PawPrint's answer already is, where its `cos` and `cosf` clear it.
        let doubleBits (x : float) : uint64 = BitConverter.DoubleToUInt64Bits x
        let singleBits (x : float32) : uint32 = BitConverter.SingleToUInt32Bits x

        let hostDouble (x : float) : uint64 * uint64 =
            let struct (sine, cosine) = Math.SinCos x
            doubleBits sine, doubleBits cosine

        let hostSingle (x : float32) : uint32 * uint32 =
            let struct (sine, cosine) = MathF.SinCos x
            singleBits sine, singleBits cosine

        [
            yield!
                sinSpecialCases
                |> List.map (fun (x, expected) -> doubleBits x, expected, fst (hostDouble x))
                |> hostSpecialCaseFailures "Math.SinCos's sine" sinHostAlternatives (sprintf "%016x")
            yield!
                cosSpecialCases
                |> List.map (fun (x, expected) -> doubleBits x, expected, snd (hostDouble x))
                |> hostSpecialCaseFailures "Math.SinCos's cosine" cosHostAlternatives (sprintf "%016x")
            yield!
                sinSingleSpecialCases
                |> List.map (fun (x, expected) -> singleBits x, expected, fst (hostSingle x))
                |> hostSpecialCaseFailures "MathF.SinCos's sine" sinSingleHostAlternatives (sprintf "%08x")
            yield!
                cosSingleSpecialCases
                |> List.map (fun (x, expected) -> singleBits x, expected, snd (hostSingle x))
                |> hostSpecialCaseFailures "MathF.SinCos's cosine" sinCosSingleCosineHostAlternatives (sprintf "%08x")
        ]
        |> reportFailures

    /// Whether the float32 with sign `isNegative` and magnitude bit pattern `magnitudeBits` is `tanh x` rounded to
    /// nearest, for a finite non-zero float32 `x`, decided as `isCorrectlyRoundedTanh` decides it at binary64 and
    /// without computing a hyperbolic tangent. `tanh` is odd and increasing, and `tanh |x|` lies in (0, 1), so the
    /// pattern is the nearest exactly when it has the sign of `x` and `|x|` lies strictly above `atanh` of the midpoint
    /// it makes with its neighbour below, and, unless it is 1, strictly below `atanh` of the one with its neighbour
    /// above; `compareWithAtanh` places `|x|` against each, and every float32 being a double, forms the midpoint
    /// exactly. A zero is never right: `tanh |x|` is at least `tanh 2^-149`, above half the smallest subnormal. No tie
    /// can occur: `tanh x` is transcendental for every non-zero rational `x`, by Lindemann–Weierstrass.
    let private isCorrectlyRoundedTanhSingle (x : float32) (isNegative : bool, magnitudeBits : BigInteger) : bool =
        if x = 0.0f || not (Single.IsFinite x) then
            failwith $"isCorrectlyRoundedTanhSingle: %.9g{x} is zero or not finite"

        let one = BigInteger 0x3F80_0000u

        if
            isNegative <> Single.IsNegative x
            || magnitudeBits.Sign <= 0
            || magnitudeBits > one
        then
            false
        else

        let valueOf (bits : BigInteger) : float =
            float (BitConverter.UInt32BitsToSingle (uint32 bits))

        let a = abs (float x)
        let c = valueOf magnitudeBits

        compareWithAtanh a (valueOf (magnitudeBits - BigInteger.One)) c > 0
        && (magnitudeBits = one
            || compareWithAtanh a c (valueOf (magnitudeBits + BigInteger.One)) < 0)

    /// PawPrint's `tanhSingle x`, as a sign and a magnitude bit pattern.
    let private pawPrintTanhSingle (x : float32) : bool * BigInteger =
        singleSignAndMagnitude (DeterministicMath.tanhSingle x)

    /// The host's `MathF.Tanh x`, as `pawPrintTanhSingle`.
    let private hostTanhSingle (x : float32) : bool * BigInteger = singleSignAndMagnitude (MathF.Tanh x)

    /// Where a finite non-zero float32 `tanh` argument lies. Only `|x|` matters, `tanh` being odd. The landmarks are
    /// `DeterministicMath`'s own: the small-argument shortcut below 2^-30, the step of `k = floor(2|x| / ln 2)` from 0
    /// to 1 at ln 2 / 2, and the saturation from 20; and binary32's: where the correctly rounded `tanh x` stops being
    /// `x`, near 2^-12, and where it becomes 1, near 9.01.
    [<RequireQualifiedAccess>]
    type private TanhSingleRegion =
        /// Below 2^-126.
        | Subnormal
        /// A normal below 2^-32: the shortcut answers.
        | BelowShortcut
        /// [2^-32, 2^-28]: straddles the shortcut's threshold, 2^-30.
        | NearShortcut
        /// (2^-28, 2^-14): the fixed-point path, answering `x` itself.
        | ReturnsArgument
        /// [2^-14, 2^-10]: straddles where the answer stops being `x`.
        | LeavingArgument
        /// (2^-10, ln 2 / 2): the fixed-point path with `k = 0`.
        | ZeroReduction
        /// [ln 2 / 2, 8): the fixed-point path with `k >= 1`.
        | PositiveReduction
        /// [8, 10]: straddles where the answer becomes 1.
        | NearSaturation
        /// (10, 19): the fixed-point path, answering 1.
        | SaturatedFixedPoint
        /// [19, 21]: straddles the shortcut's saturation, from 20.
        | NearLargeThreshold
        /// Above 21, to the largest finite float32.
        | Saturated

    /// Each `TanhSingleRegion` as the inclusive range of magnitude bit patterns it covers. 0x3EB17217 is the largest
    /// float32 below ln 2 / 2, and 0x3EB17218 the smallest above it.
    let private tanhSingleRegionBounds : (TanhSingleRegion * uint32 * uint32) list =
        [
            TanhSingleRegion.Subnormal, 0x0000_0001u, 0x007F_FFFFu
            TanhSingleRegion.BelowShortcut, 0x0080_0000u, 0x2F7F_FFFFu
            TanhSingleRegion.NearShortcut, 0x2F80_0000u, 0x3180_0000u
            TanhSingleRegion.ReturnsArgument, 0x3180_0001u, 0x387F_FFFFu
            TanhSingleRegion.LeavingArgument, 0x3880_0000u, 0x3A80_0000u
            TanhSingleRegion.ZeroReduction, 0x3A80_0001u, 0x3EB1_7217u
            TanhSingleRegion.PositiveReduction, 0x3EB1_7218u, 0x40FF_FFFFu
            TanhSingleRegion.NearSaturation, 0x4100_0000u, 0x4120_0000u
            TanhSingleRegion.SaturatedFixedPoint, 0x4120_0001u, 0x4197_FFFFu
            TanhSingleRegion.NearLargeThreshold, 0x4198_0000u, 0x41A8_0000u
            TanhSingleRegion.Saturated, 0x41A8_0001u, 0x7F7F_FFFFu
        ]

    let private classifyTanhSingleArgument (x : float32) : TanhSingleRegion =
        let magnitude = BitConverter.SingleToUInt32Bits x &&& 0x7FFF_FFFFu

        match
            tanhSingleRegionBounds
            |> List.tryFind (fun (_, lo, hi) -> lo <= magnitude && magnitude <= hi)
        with
        | Some (region, _, _) -> region
        | None -> failwith $"classifyTanhSingleArgument: bits %08x{magnitude} are zero or not finite"

    /// Finite non-zero float32s of either sign, weighted evenly across every `TanhSingleRegion`, and within each
    /// uniform over its bit patterns, so uniform over its binades and over each binade's values.
    let private genTanhSingleArgument : Gen<float32> =
        gen {
            let! _, lo, hi = Gen.elements tanhSingleRegionBounds
            let! magnitude = Gen.choose64 (int64 lo, int64 hi)
            let! sign = Gen.elements [ 0u ; 0x8000_0000u ]
            return BitConverter.UInt32BitsToSingle (sign ||| uint32 magnitude)
        }

    [<Test>]
    let ``tanhSingle is correctly rounded`` () : unit =
        let property (cover : TanhSingleRegion -> unit) (x : float32) : bool =
            cover (classifyTanhSingleArgument x)
            isCorrectlyRoundedTanhSingle x (pawPrintTanhSingle x)

        let coverage =
            CoverageSample.check propertyConfig (Arb.fromGen genTanhSingleArgument) property

        requireCoverage coverage (tanhSingleRegionBounds |> List.map (fun (region, _, _) -> region, 25))

    /// The magnitude bit pattern of the smallest positive float32 whose correctly rounded binary32 `tanh` is not the
    /// argument itself, 0x1.713746p-12; below it every one's is. `tanhSingle is x below the first float32 whose tanh
    /// is not, and 1 from the first whose tanh is` says where it comes from.
    let private tanhSingleLeavesArgument : uint32 = 0x39B8_9BA3u

    /// The magnitude bit pattern of the smallest positive float32 whose correctly rounded binary32 `tanh` is 1,
    /// 0x1.205968p+3; from it up every one's is.
    let private tanhSingleReachesOne : uint32 = 0x4110_2CB4u

    /// Float32s a random draw is unlikely to produce, each with its negation: four places either side of
    /// `DeterministicMath`'s thresholds 2^-30 and 20, of ln 2 / 2, and of binary32's own, where the answer stops being
    /// `x` and where it becomes 1; one place either side of the float32 nearest each multiple of ln 2 / 2 below 20,
    /// where `k` steps; every power of two with its neighbours; and the ends of the range.
    let private tanhSingleBoundaryArguments : float32 list =
        let ofBits (bits : uint32) : float32 = BitConverter.UInt32BitsToSingle bits

        let neighbourhood (radius : int) (bits : uint32) : uint32 list =
            [ -radius .. radius ]
            |> List.map (fun steps -> uint32 (int64 bits + int64 steps))

        let multiplesOfHalfLnTwo =
            [ 1..57 ]
            |> List.collect (fun k ->
                // The float32 nearest k ln 2 / 2.
                let x = float32 (float k * 0.34657359027997264)
                neighbourhood 1 (BitConverter.SingleToUInt32Bits x)
            )

        // 2^k for every k from -149 to 127: a subnormal below 2^-126, a normal from it up.
        let powersOfTwo =
            [ -149 .. 127 ]
            |> List.collect (fun k ->
                neighbourhood
                    1
                    (if k < -126 then
                         1u <<< (k + 149)
                     else
                         uint32 (k + 127) <<< 23)
            )

        let landmarks =
            [
                0x3080_0000u // 2^-30
                0x41A0_0000u // 20
                0x3EB1_7218u // above ln 2 / 2
                tanhSingleLeavesArgument
                tanhSingleReachesOne
                0x0080_0000u // the smallest normal
            ]
            |> List.collect (neighbourhood 4)

        multiplesOfHalfLnTwo @ powersOfTwo @ landmarks @ [ 0x7F7F_FFFFu ; 0x7F7F_FFFEu ]
        |> List.filter (fun bits -> bits > 0u && bits < 0x7F80_0000u)
        |> List.collect (fun bits -> [ ofBits bits ; ofBits (bits ||| 0x8000_0000u) ])
        |> List.distinct

    [<Test>]
    let ``tanhSingle is correctly rounded at its thresholds, binary32's, multiples of ln 2 / 2, powers of two and ends of the range``
        ()
        : unit
        =
        tanhSingleBoundaryArguments
        |> List.choose (fun x ->
            let actual = pawPrintTanhSingle x

            if isCorrectlyRoundedTanhSingle x actual then
                None
            else
                Some
                    $"tanhSingle(bits %08x{BitConverter.SingleToUInt32Bits x}) gave sign %b{fst actual} and magnitude bits %O{snd actual}, which is not correctly rounded"
        )
        |> reportFailures

    [<Test>]
    let ``the tanhSingle oracle rejects the neighbours of the right answer`` () : unit =
        // `isCorrectlyRoundedTanhSingle` is what every other tanhSingle test leans on, so check it is not vacuous: of a
        // correctly rounded answer, the patterns either side of it in the order of the reals, and its negation, it
        // accepts exactly the answer.
        let property (x : float32) : bool =
            let answer = pawPrintTanhSingle x
            let below, above = signedNeighbours binary32Layout answer

            let wrong =
                [
                    yield! Option.toList below
                    yield! Option.toList above
                    yield not (fst answer), snd answer
                ]

            isCorrectlyRoundedTanhSingle x answer
            && wrong |> List.forall (fun wrong -> not (isCorrectlyRoundedTanhSingle x wrong))

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genTanhSingleArgument) property)

    [<Test>]
    let ``tanhSingle is odd, bit for bit`` () : unit =
        // IEEE 754-2019 clause 9.2 requires an operation defined by an odd function to be odd under roundTiesToEven, so
        // `-x` may change only the sign bit of the result.
        let property (x : float32) : bool =
            BitConverter.SingleToUInt32Bits (DeterministicMath.tanhSingle -x) = (BitConverter.SingleToUInt32Bits (
                                                                                     DeterministicMath.tanhSingle x
                                                                                 )
                                                                                 ^^^ 0x8000_0000u)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genTanhSingleArgument) property)

    [<Test>]
    let ``tanhSingle keeps its argument's sign, moves towards zero, and stays within 1`` () : unit =
        // `0 < tanh |x| < min (|x|, 1)`, and both bounds are float32s, so rounding cannot carry the answer past either.
        let property (x : float32) : bool =
            let isNegative, magnitudeBits = pawPrintTanhSingle x
            let xMagnitude = BigInteger (BitConverter.SingleToUInt32Bits x &&& 0x7FFF_FFFFu)

            isNegative = Single.IsNegative x
            && magnitudeBits.Sign > 0
            && magnitudeBits <= xMagnitude
            && magnitudeBits <= BigInteger 0x3F80_0000u

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genTanhSingleArgument) property)

    [<Test>]
    let ``tanhSingle is monotone`` () : unit =
        // Correct rounding of an increasing function is non-decreasing. Each draw checks the pair of adjacent float32s
        // most likely to be reordered, and a pair of draws.
        let property (a : float32, b : float32) : bool =
            let above = MathF.BitIncrement a

            let adjacent =
                Single.IsInfinity above
                || orderedPattern (pawPrintTanhSingle a)
                   <= orderedPattern (pawPrintTanhSingle above)

            let smaller, larger = if a <= b then a, b else b, a

            adjacent
            && orderedPattern (pawPrintTanhSingle smaller)
               <= orderedPattern (pawPrintTanhSingle larger)

        Check.One (
            propertyConfig,
            Prop.forAll (Arb.fromGen (Gen.zip genTanhSingleArgument genTanhSingleArgument)) property
        )

    [<Test>]
    let ``tanhSingle agrees with the host libm to within two ulps`` () : unit =
        // A sanity check rather than a specification: where the two disagree it is PawPrint that is right, as
        // `tanhSingle is correctly rounded` asserts. Measured against MPFR on every non-negative finite float32: glibc
        // 2.44's `tanhf` on x86-64 was correctly rounded on every one, but glibc 2.40's was one ulp out on 58 972 266
        // of them and two on 364 891, and macOS/Arm's one ulp out on 2 210 673, never more.
        let property (x : float32) : bool =
            BigInteger.Abs (orderedPattern (pawPrintTanhSingle x) - orderedPattern (hostTanhSingle x))
            <= BigInteger 2

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genTanhSingleArgument) property)

    [<Test>]
    let ``tanhSingle is x below the first float32 whose tanh is not, and 1 from the first whose tanh is`` () : unit =
        // MPFR, over every positive finite float32, found the correctly rounded binary32 tanh to be the argument itself
        // on every float32 below `tanhSingleLeavesArgument`, 0x1.713746p-12, and on none from it up; and to be 1 on
        // every float32 from `tanhSingleReachesOne`, 0x1.205968p+3, up, and on none below. The first is where
        // `x - tanh x`, about `x^3 / 3`, reaches 2^-36, half an ulp in the binade [2^-12, 2^-11), near cbrt(3) 2^-12; the
        // second where `1 - tanh x = 2 / (e^(2x) + 1)` falls to 2^-25, half the gap below 1, at
        // `ln(2^26 - 1) / 2`, about 9.0109134. `DeterministicMath`'s shortcuts, below 2^-30 and from 20, lie outside
        // both, so the fixed-point path finds the answers either side of each.
        let genBelow : Gen<float32> =
            gen {
                let! magnitude = Gen.choose64 (1L, int64 tanhSingleLeavesArgument - 1L)
                let! sign = Gen.elements [ 0u ; 0x8000_0000u ]
                return BitConverter.UInt32BitsToSingle (sign ||| uint32 magnitude)
            }

        let genSaturated : Gen<float32> =
            gen {
                let! magnitude = Gen.choose64 (int64 tanhSingleReachesOne, 0x7F7F_FFFFL)
                let! sign = Gen.elements [ 0u ; 0x8000_0000u ]
                return BitConverter.UInt32BitsToSingle (sign ||| uint32 magnitude)
            }

        Check.One (
            propertyConfig,
            Prop.forAll
                (Arb.fromGen genBelow)
                (fun x ->
                    BitConverter.SingleToUInt32Bits (DeterministicMath.tanhSingle x) = BitConverter.SingleToUInt32Bits
                        x
                )
        )

        Check.One (
            propertyConfig,
            Prop.forAll
                (Arb.fromGen genSaturated)
                (fun x ->
                    BitConverter.SingleToUInt32Bits (DeterministicMath.tanhSingle x) = ((BitConverter.SingleToUInt32Bits
                                                                                             x
                                                                                         &&& 0x8000_0000u)
                                                                                        ||| 0x3F80_0000u)
                )
        )

        // As (x bits, expected bits), each also at its negation.
        [
            0x39B8_9BA1u, 0x39B8_9BA1u
            0x39B8_9BA2u, 0x39B8_9BA2u
            0x39B8_9BA3u, 0x39B8_9BA2u
            0x39B8_9BA4u, 0x39B8_9BA3u
            0x4110_2CB2u, 0x3F7F_FFFFu
            0x4110_2CB3u, 0x3F7F_FFFFu
            0x4110_2CB4u, 0x3F80_0000u
            0x4110_2CB5u, 0x3F80_0000u
        ]
        |> List.collect (fun (bits, expected) -> [ bits, expected ; bits ^^^ 0x8000_0000u, expected ^^^ 0x8000_0000u ])
        |> List.collect (fun (bits, expected) ->
            let x = BitConverter.UInt32BitsToSingle bits
            let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.tanhSingle x)

            [
                if actual <> expected then
                    $"tanhSingle(bits %08x{bits}): expected bits %08x{expected}, got %08x{actual}"
                if
                    not (
                        isCorrectlyRoundedTanhSingle
                            x
                            (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expected))
                    )
                then
                    $"the oracle rejects tanhSingle(bits %08x{bits}) = bits %08x{expected}"
            ]
        )
        |> reportFailures

    /// The IEEE 754-2019 / C17 F.10.2.6 `tanh` special cases at binary32, and finite values every libm measured
    /// rounds correctly, as (x, expected bits).
    let private tanhSingleSpecialCases : (float32 * uint32) list =
        let ofBits (bits : uint32) : float32 = BitConverter.UInt32BitsToSingle bits

        [
            // tanh(±0) is ±0, sign kept (clause 9.2.1, C17 F.10.2.6).
            0.0f, 0x00000000u
            -0.0f, 0x80000000u
            // tanh(±infinity) is ±1, exactly.
            infinityf, 0x3F800000u
            -infinityf, 0xBF800000u
            // The smallest subnormals and normals, 2^-30 and 2^-12 answer themselves.
            Single.Epsilon, 0x00000001u
            -Single.Epsilon, 0x80000001u
            ofBits 0x00800000u, 0x00800000u
            ofBits 0x80800000u, 0x80800000u
            ofBits 0x30800000u, 0x30800000u
            ofBits 0xB0800000u, 0xB0800000u
            ofBits 0x39800000u, 0x39800000u
            ofBits 0xB9800000u, 0xB9800000u
            // From MPFR, at 1/2 and 1; at 9, the float32 below 1; from 10 up, 1.
            0.5f, 0x3EEC9A9Fu
            1.0f, 0x3F42F7D6u
            -1.0f, 0xBF42F7D6u
            9.0f, 0x3F7FFFFFu
            10.0f, 0x3F800000u
            -10.0f, 0xBF800000u
            20.0f, 0x3F800000u
            -20.0f, 0xBF800000u
            Single.MaxValue, 0x3F800000u
            -Single.MaxValue, 0xBF800000u
            // A NaN propagates with its payload and sign intact, quieted if it was signalling. `Single.NaN` is the
            // *negative* quiet NaN.
            nanf, 0xFFC00000u
            ofBits 0x7FC00000u, 0x7FC00000u
            ofBits 0x7FC00123u, 0x7FC00123u
            ofBits 0xFFC00123u, 0xFFC00123u
            ofBits 0x7F800123u, 0x7FC00123u
            ofBits 0xFF800123u, 0xFFC00123u
            ofBits 0x7F800001u, 0x7FC00001u
            ofBits 0x7FBFFFFFu, 0x7FFFFFFFu
        ]

    [<Test>]
    let ``tanhSingle matches the special cases`` () : unit =
        tanhSingleSpecialCases
        |> List.choose (fun (x, expected) ->
            let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.tanhSingle x)

            if actual = expected then
                None
            else
                Some
                    $"tanhSingle(bits %08x{BitConverter.SingleToUInt32Bits x}): expected bits %08x{expected}, got %08x{actual}"
        )
        |> reportFailures

    [<Test>]
    let ``the tanhSingle special-case table agrees with the oracle wherever the argument is finite and non-zero``
        ()
        : unit
        =
        tanhSingleSpecialCases
        |> List.filter (fun (x, _) -> Single.IsFinite x && x <> 0.0f)
        |> List.choose (fun (x, expected) ->
            if isCorrectlyRoundedTanhSingle x (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expected)) then
                None
            else
                Some
                    $"the oracle rejects tanhSingle(bits %08x{BitConverter.SingleToUInt32Bits x}) = bits %08x{expected}"
        )
        |> reportFailures

    [<Test>]
    let ``the host agrees about the tanhSingle special cases`` () : unit =
        // No table of permitted alternatives accompanies this one: glibc 2.40 and 2.44 on x86-64 and macOS/Arm's libm
        // all match PawPrint bit for bit on every row, including all eight NaN shapes.
        tanhSingleSpecialCases
        |> List.map (fun (x, expected) ->
            BitConverter.SingleToUInt32Bits x, expected, BitConverter.SingleToUInt32Bits (MathF.Tanh x)
        )
        |> hostSpecialCaseFailures "MathF.Tanh" Map.empty (sprintf "%08x")
        |> reportFailures

    [<Test>]
    let ``tanhSingle returns every NaN quieted, with its sign and payload`` () : unit =
        let property (bits : uint32) : bool =
            BitConverter.SingleToUInt32Bits (DeterministicMath.tanhSingle (BitConverter.UInt32BitsToSingle bits)) = (bits
                                                                                                                     ||| 0x0040_0000u)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSingleNaNBits) property)

    [<Test>]
    let ``tanhSingle is correctly rounded at every float32 whose tanh lies within 2^-24 ulp of a binary32 midpoint``
        ()
        : unit
        =
        // MPFR, computing the tanh at 120 bits, found exactly these 15 non-negative finite float32s whose tanh lies
        // within 2^-24 binary32 ulp of a midpoint, searching [2^-13, 10). Below it `x - tanh x` is under `x^3 / 3`, which
        // is under 1/12 of an ulp of `x` (that much only just below 2^-13), and from it up `1 - tanh x` is under 0.07
        // ulp of 1, so the tanh is over 5/12 ulp from every midpoint. The nearest, 0x1.86fbc4p-10, is
        // about 2^-26.7 ulp from one, and a search of every non-negative finite float32 found no other within 2^-26.
        // These are the float32s where rounding is hardest; a rounding that dropped the bits below a midpoint would
        // miss them. As (x bits, the correctly rounded float32 bits, from MPFR).
        [
            0x3AC3_7DE2u, 0x3AC3_7DD9u
            0x3ADB_C904u, 0x3ADB_C8F6u
            0x3BC8_B605u, 0x3BC8_B561u
            0x3C96_AE2Eu, 0x3C96_A9D5u
            0x3CD4_1B91u, 0x3CD4_0F70u
            0x3D7C_3055u, 0x3D7B_DEE1u
            0x3EEE_0566u, 0x3EDE_3CBEu
            0x3EF6_AFEEu, 0x3EE5_37FEu
            0x3F20_B67Fu, 0x3F0E_786Bu
            0x3F97_FBC7u, 0x3F54_6B44u
            0x3FF8_BC7Eu, 0x3F75_B4DFu
            0x4013_CD84u, 0x3F7A_FFB3u
            0x40A6_EF82u, 0x3F7F_FC25u
            0x40AC_B4D0u, 0x3F7F_FD50u
            0x40C5_E8CAu, 0x3F7F_FF71u
        ]
        |> List.collect (fun (bits, expected) -> [ bits, expected ; bits ^^^ 0x8000_0000u, expected ^^^ 0x8000_0000u ])
        |> List.collect (fun (bits, expected) ->
            let x = BitConverter.UInt32BitsToSingle bits
            let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.tanhSingle x)

            [
                if actual <> expected then
                    $"tanhSingle(bits %08x{bits}): expected bits %08x{expected}, got %08x{actual}"
                if
                    not (
                        isCorrectlyRoundedTanhSingle
                            x
                            (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expected))
                    )
                then
                    $"the oracle rejects tanhSingle(bits %08x{bits}) = bits %08x{expected}"
            ]
        )
        |> reportFailures

    /// Whether the float32 with sign `isNegative` and magnitude bit pattern `magnitudeBits` is `ln x` rounded to
    /// nearest, for a strictly positive finite float32 `x`, decided as `isCorrectlyRoundedLog2In` decides it for
    /// `log2`, without computing a logarithm: `exp` is increasing, so the pattern is the nearest exactly when `x` lies
    /// strictly between the exponentials of the midpoints it makes with its neighbours below and above, which
    /// `signedGridValue` and `midpointDyadic` form exactly. `compareWithExp` places `x` against each, by its Taylor
    /// series of `exp` and `referenceLnTwo`'s `sum 1/(k 2^k)`, neither of which `DeterministicMath.log` uses.
    ///
    /// No tie can occur, so the bracketing is strict: a midpoint is rational, and by Lindemann–Weierstrass the
    /// logarithm of a rational other than 1 is not. `ln 1` is +0 (C17 F.10.3.7), so a negative zero is never right.
    let private isCorrectlyRoundedLogSingle (x : float32) (isNegative : bool, magnitudeBits : BigInteger) : bool =
        if not (Single.IsFinite x) || x <= 0.0f then
            failwith $"isCorrectlyRoundedLogSingle: %.9g{x} is not strictly positive and finite"

        if
            magnitudeBits.Sign < 0
            || magnitudeBits >= infinityBits binary32Layout
            || (isNegative && magnitudeBits.IsZero)
        then
            false
        else

        let here = signedGridValue binary32Layout (isNegative, magnitudeBits)

        // The sign of `x - e^m`, for `m` the midpoint of `here` and `neighbour`.
        let compareWithMidpoint (neighbour : bool * BigInteger) : int =
            let n, e = midpointDyadic (signedGridValue binary32Layout neighbour) here
            // `e` is at least one below the smallest subnormal's exponent, far above -referenceBits, so the shift is
            // left and exact.
            compareWithExp (float x) (n <<< (e + referenceBits))

        match signedNeighbours binary32Layout (isNegative, magnitudeBits) with
        | Some below, Some above -> compareWithMidpoint below > 0 && compareWithMidpoint above < 0
        | _ ->
            // `signedNeighbours` answers `None` only past an infinity, and `magnitudeBits` is finite.
            failwith $"isCorrectlyRoundedLogSingle: no neighbours for magnitude bits %O{magnitudeBits}"

    /// PawPrint's `logSingle x`, as a sign and a magnitude bit pattern.
    let private pawPrintLogSingle (x : float32) : bool * BigInteger =
        singleSignAndMagnitude (DeterministicMath.logSingle x)

    /// The host's `MathF.Log x`, as `pawPrintLogSingle`.
    let private hostLogSingle (x : float32) : bool * BigInteger = singleSignAndMagnitude (MathF.Log x)

    /// Strictly positive finite float32s, drawn as `genLog2Argument` draws them at binary32. `log2`'s landmarks are
    /// `log`'s too: both reduce `x` to `m 2^e` with `m` in [sqrt(1/2), sqrt 2), so a power of two is where the
    /// mantissa's logarithm is exactly zero and the answer is all `e ln 2`, a subnormal is where `decompose` supplies
    /// no implicit bit, and within 2^-12 of 1 is where the answer is tiny and comes from the mantissa alone.
    let private genLogSingleArgument : Gen<float32> =
        genLog2Argument Width.Binary32 |> Gen.map asSingle

    [<Test>]
    let ``logSingle is correctly rounded`` () : unit =
        let property (cover : Log2Region -> unit) (x : float32) : bool =
            cover (classifyLog2Argument Width.Binary32 (float x))
            isCorrectlyRoundedLogSingle x (pawPrintLogSingle x)

        let coverage =
            CoverageSample.check propertyConfig (Arb.fromGen genLogSingleArgument) property

        requireCoverage coverage (everyLog2Region |> List.map (fun region -> region, 25))

    [<Test>]
    let ``logSingle is correctly rounded at powers of two, next to one, at the reduction's boundary and at the ends of the range``
        ()
        : unit
        =
        log2BoundaryArguments Width.Binary32
        |> List.choose (fun x ->
            let x = asSingle x
            let actual = pawPrintLogSingle x

            if isCorrectlyRoundedLogSingle x actual then
                None
            else
                Some
                    $"logSingle(bits %08x{BitConverter.SingleToUInt32Bits x}) gave sign %b{fst actual} and magnitude bits %O{snd actual}, which is not correctly rounded"
        )
        |> reportFailures

    [<Test>]
    let ``logSingle is correctly rounded at every float32 within 2^-12 of 1`` () : unit =
        // Next to 1 the answer is as small as it gets, about 2^-24 at its smallest, and comes from the mantissa's
        // logarithm alone, so this is where the fixed-point value's error is largest relative to the answer. There are
        // 2^12 float32s below 1 and 2^11 above it within 2^-12, few enough to check every one.
        let one = int64 (BitConverter.SingleToUInt32Bits 1.0f)

        [ one - (1L <<< 12) .. one + (1L <<< 11) ]
        |> List.choose (fun bits ->
            let x = BitConverter.UInt32BitsToSingle (uint32 bits)
            let actual = pawPrintLogSingle x

            if isCorrectlyRoundedLogSingle x actual then
                None
            else
                Some
                    $"logSingle(bits %08x{bits}) gave sign %b{fst actual} and magnitude bits %O{snd actual}, which is not correctly rounded"
        )
        |> reportFailures

    [<Test>]
    let ``the logSingle oracle rejects the neighbours of the right answer`` () : unit =
        // `isCorrectlyRoundedLogSingle` is what every other logSingle test leans on, so check it is not vacuous: of a
        // correctly rounded answer, the patterns either side of it in the order of the reals, and its negation, it
        // accepts exactly the answer.
        let property (x : float32) : bool =
            let answer = pawPrintLogSingle x
            let below, above = signedNeighbours binary32Layout answer

            let wrong =
                [
                    yield! Option.toList below
                    yield! Option.toList above
                    yield not (fst answer), snd answer
                ]

            isCorrectlyRoundedLogSingle x answer
            && wrong |> List.forall (fun wrong -> not (isCorrectlyRoundedLogSingle x wrong))

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genLogSingleArgument) property)

    [<Test>]
    let ``logSingle is monotone`` () : unit =
        // Correct rounding of an increasing function is non-decreasing. Each draw checks the pair of adjacent float32s
        // most likely to be reordered, and a pair of draws.
        let property (a : float32, b : float32) : bool =
            let above = MathF.BitIncrement a

            let adjacent =
                Single.IsInfinity above
                || orderedPattern (pawPrintLogSingle a) <= orderedPattern (pawPrintLogSingle above)

            let smaller, larger = if a <= b then a, b else b, a

            adjacent
            && orderedPattern (pawPrintLogSingle smaller)
               <= orderedPattern (pawPrintLogSingle larger)

        Check.One (
            propertyConfig,
            Prop.forAll (Arb.fromGen (Gen.zip genLogSingleArgument genLogSingleArgument)) property
        )

    [<Test>]
    let ``logSingle agrees with the host libm to within one ulp`` () : unit =
        // A sanity check rather than a specification: where the two disagree it is PawPrint that is right, as
        // `logSingle is correctly rounded` asserts. Measured against MPFR on every positive finite float32: glibc
        // 2.40's and 2.44's `logf` on x86-64 gave the same answers, one ulp out on 416 908 of them, and macOS/Arm's one
        // ulp out on 13 540, never more.
        let property (x : float32) : bool =
            BigInteger.Abs (orderedPattern (pawPrintLogSingle x) - orderedPattern (hostLogSingle x))
            <= BigInteger.One

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genLogSingleArgument) property)

    [<Test>]
    let ``logSingle of every negative argument is the positive quiet NaN`` () : unit =
        // A domain error for every x < 0, -infinity included; the payload of the NaN it generates is PawPrint's choice,
        // as for every other generated NaN in this module.
        let genNegative =
            Gen.choose64 (1L, 0x7F80_0000L)
            |> Gen.map (fun magnitude -> BitConverter.UInt32BitsToSingle (0x8000_0000u ||| uint32 magnitude))

        let property (x : float32) : bool =
            BitConverter.SingleToUInt32Bits (DeterministicMath.logSingle x) = 0x7FC0_0000u

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genNegative) property)

    /// The IEEE 754-2019 / C17 F.10.3.7 `log` special cases at binary32, and finite values every libm measured rounds
    /// correctly, as (x, expected bits).
    let private logSingleSpecialCases : (float32 * uint32) list =
        let ofBits (bits : uint32) : float32 = BitConverter.UInt32BitsToSingle bits
        let positiveNaN = 0x7FC00000u

        [
            // log(1) is +0: the sign of this zero is specified.
            1.0f, 0x00000000u
            // log(±0) is -infinity, a pole: both zeros alike.
            0.0f, 0xFF800000u
            -0.0f, 0xFF800000u
            infinityf, 0x7F800000u
            // Every negative argument, -infinity included, is a domain error.
            -1.0f, positiveNaN
            -Single.Epsilon, positiveNaN
            Single.MinValue, positiveNaN
            -infinityf, positiveNaN
            // From MPFR: the ends of the range, the smallest normal, the neighbours of 1, 2 and 1/2, and the float32
            // nearest e, whose logarithm rounds to the float32 below 1.
            Single.Epsilon, 0xC2CE8ED0u
            ofBits 0x00800000u, 0xC2AEAC50u
            Single.MaxValue, 0x42B17218u
            ofBits 0x3F7FFFFFu, 0xB3800000u
            ofBits 0x3F800001u, 0x33FFFFFFu
            2.0f, 0x3F317218u
            0.5f, 0xBF317218u
            ofBits 0x402DF854u, 0x3F7FFFFFu
            // A NaN propagates with its payload and sign intact, quieted if it was signalling. `Single.NaN` is the
            // *negative* quiet NaN.
            nanf, 0xFFC00000u
            ofBits 0x7FC00000u, positiveNaN
            ofBits 0x7FC00123u, 0x7FC00123u
            ofBits 0xFFC00123u, 0xFFC00123u
            ofBits 0x7F800123u, 0x7FC00123u
            ofBits 0xFF800123u, 0xFFC00123u
            ofBits 0x7F800001u, 0x7FC00001u
            ofBits 0x7FBFFFFFu, 0x7FFFFFFFu
        ]

    [<Test>]
    let ``logSingle matches the special cases`` () : unit =
        logSingleSpecialCases
        |> List.choose (fun (x, expected) ->
            let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.logSingle x)

            if actual = expected then
                None
            else
                Some
                    $"logSingle(bits %08x{BitConverter.SingleToUInt32Bits x}): expected bits %08x{expected}, got %08x{actual}"
        )
        |> reportFailures

    [<Test>]
    let ``the logSingle special-case table agrees with the oracle wherever the argument is positive and finite``
        ()
        : unit
        =
        logSingleSpecialCases
        |> List.filter (fun (x, _) -> Single.IsFinite x && x > 0.0f)
        |> List.choose (fun (x, expected) ->
            if isCorrectlyRoundedLogSingle x (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expected)) then
                None
            else
                Some
                    $"the oracle rejects logSingle(bits %08x{BitConverter.SingleToUInt32Bits x}) = bits %08x{expected}"
        )
        |> reportFailures

    /// The rows of `logSingleSpecialCases` on which the host is allowed to disagree, with the one other answer it may
    /// give. Every row here is a NaN's payload or sign; the zeros, infinities and finite answers admit no alternative.
    let private logSingleHostAlternatives : Map<uint32, uint32> =
        let negativeNaN = 0xFFC00000u

        [
            // The payload of a *freshly generated* NaN is the hardware's: glibc 2.40 and 2.44 on x86-64 give the
            // negative quiet NaN, and macOS/Arm's libm the positive one, which is PawPrint's.
            BitConverter.SingleToUInt32Bits -1.0f, negativeNaN
            BitConverter.SingleToUInt32Bits -Single.Epsilon, negativeNaN
            BitConverter.SingleToUInt32Bits Single.MinValue, negativeNaN
            BitConverter.SingleToUInt32Bits -infinityf, negativeNaN
            // macOS/Arm's libm hands a *signalling* NaN back unquietened, where IEEE 754 clause 7.2 asks for the quiet
            // one; glibc quietens it. Both return a quiet NaN unchanged, sign included.
            0x7F800123u, 0x7F800123u
            0xFF800123u, 0xFF800123u
            0x7F800001u, 0x7F800001u
            0x7FBFFFFFu, 0x7FBFFFFFu
        ]
        |> Map.ofList

    [<Test>]
    let ``the host agrees about the logSingle special cases`` () : unit =
        logSingleSpecialCases
        |> List.map (fun (x, expected) ->
            BitConverter.SingleToUInt32Bits x, expected, BitConverter.SingleToUInt32Bits (MathF.Log x)
        )
        |> hostSpecialCaseFailures "MathF.Log" logSingleHostAlternatives (sprintf "%08x")
        |> reportFailures

    [<Test>]
    let ``logSingle returns every NaN quieted, with its sign and payload`` () : unit =
        let property (bits : uint32) : bool =
            BitConverter.SingleToUInt32Bits (DeterministicMath.logSingle (BitConverter.UInt32BitsToSingle bits)) = (bits
                                                                                                                    ||| 0x0040_0000u)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSingleNaNBits) property)

    [<Test>]
    let ``logSingle is correctly rounded at every float32 whose log lies within 2^-28 ulp of a binary32 midpoint``
        ()
        : unit
        =
        // MPFR, computing the logarithm at 160 bits, found exactly these 18 positive finite float32s whose log lies
        // within 2^-28 binary32 ulp of a midpoint, 8 of them below 1 and 10 above, of the 266 within 2^-24 ulp. The
        // nearest, 0x1.b121a6p+76, is about 2^-34 ulp from one. These are the float32s where rounding is hardest; a
        // rounding that dropped the bits below a midpoint would miss them. As (x bits, the correctly rounded float32
        // bits, from MPFR).
        [
            0x0DC8_BBA4u, 0xC289_BAC4u
            0x111C_87F8u, 0xC280_85DFu
            0x1A84_46CBu, 0xC24D_0A45u
            0x1F11_6AB8u, 0xC233_B53Eu
            0x2C4C_24B7u, 0xC1D4_8710u
            0x38DC_BE38u, 0xC112_8BA4u
            0x3BF8_6EF0u, 0xC09C_399Eu
            0x3C41_3D3Au, 0xC08E_158Fu
            0x4117_8FEBu, 0x400F_E5E7u
            0x464D_5B2Bu, 0x4117_BCF1u
            0x4665_A9A6u, 0x4119_8725u
            0x4C5D_65A5u, 0x418F_034Bu
            0x4D60_4EBEu, 0x419A_352Cu
            0x5EE8_984Eu, 0x422E_4A21u
            0x65D8_90D3u, 0x4254_D1F9u
            0x66A8_C860u, 0x4259_5E46u
            0x6F31_A8ECu, 0x4284_5A89u
            0x79E7_EC37u, 0x42A1_FFB7u
        ]
        |> List.collect (fun (bits, expected) ->
            let x = BitConverter.UInt32BitsToSingle bits
            let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.logSingle x)

            [
                if actual <> expected then
                    $"logSingle(bits %08x{bits}): expected bits %08x{expected}, got %08x{actual}"
                if
                    not (
                        isCorrectlyRoundedLogSingle
                            x
                            (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expected))
                    )
                then
                    $"the oracle rejects logSingle(bits %08x{bits}) = bits %08x{expected}"
            ]
        )
        |> reportFailures

    [<Test>]
    let ``logSingle is correctly rounded at every float32 whose correctly rounded double log is a binary32 midpoint``
        ()
        : unit
        =
        // MPFR found exactly these 8 positive finite float32s whose correctly rounded binary64 log is a binary32
        // midpoint. Narrowing that double to binary32 rounds a second time, to even, which is the wrong answer at the
        // five marked: rounding once, straight to binary32, is what gets them right. As (x bits, the correctly rounded
        // float32 bits, from MPFR, whether narrowing the double gets it wrong).
        [
            0x1F11_6AB8u, 0xC233_B53Eu, false
            0x3C41_3D3Au, 0xC08E_158Fu, true
            0x4117_8FEBu, 0x400F_E5E7u, true
            0x4C5D_65A5u, 0x418F_034Bu, true
            0x4D60_4EBEu, 0x419A_352Cu, false
            0x65D8_90D3u, 0x4254_D1F9u, true
            0x66A8_C860u, 0x4259_5E46u, false
            0x6F31_A8ECu, 0x4284_5A89u, true
        ]
        |> List.collect (fun (bits, expected, narrowingIsWrong) ->
            let x = BitConverter.UInt32BitsToSingle bits
            let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.logSingle x)

            let narrowed =
                BitConverter.SingleToUInt32Bits (float32 (DeterministicMath.log (float x)))

            [
                if actual <> expected then
                    $"logSingle(bits %08x{bits}): expected bits %08x{expected}, got %08x{actual}"
                if
                    not (
                        isCorrectlyRoundedLogSingle
                            x
                            (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expected))
                    )
                then
                    $"the oracle rejects logSingle(bits %08x{bits}) = bits %08x{expected}"
                if (narrowed <> expected) <> narrowingIsWrong then
                    $"log(bits %08x{bits}) narrowed to binary32 gave bits %08x{narrowed}, against the correctly rounded %08x{expected}"
            ]
        )
        |> reportFailures

    /// Whether the float32 with sign `isNegative` and magnitude bit pattern `magnitudeBits` is `log10 x` rounded to
    /// nearest, for a strictly positive finite float32 `x`, decided as `isCorrectlyRoundedLog10` decides it at
    /// binary64, without computing a logarithm: `10^t` is increasing, so the pattern is the nearest exactly when `x`
    /// lies strictly between 10 raised to the midpoints it makes with its neighbours below and above, which
    /// `signedGridValue` and `midpointDyadic` form exactly. `10^t` is `e^(t ln 10)`, by `compareWithExp`'s Taylor series
    /// of `exp` and `referenceLnTen`'s `sum 1/(k 5^k)`, neither of which `DeterministicMath.log10` uses; `t ln 10` is
    /// off by under 2^-1380 for any midpoint here (|t| is under 46, and `referenceLnTen` is off by a few thousand
    /// units of 2^-1400), far inside the 2^-1300 at which `compareWithExp` refuses.
    ///
    /// No tie can occur, so the bracketing is strict: `log10 x` is rational only when `x` is an integer power of ten,
    /// and then it is an integer, a float32 rather than a midpoint. `log10 1` is +0 (C17 F.10.3.8), so a negative zero
    /// is never right.
    let private isCorrectlyRoundedLog10Single (x : float32) (isNegative : bool, magnitudeBits : BigInteger) : bool =
        if not (Single.IsFinite x) || x <= 0.0f then
            failwith $"isCorrectlyRoundedLog10Single: %.9g{x} is not strictly positive and finite"

        if
            magnitudeBits.Sign < 0
            || magnitudeBits >= infinityBits binary32Layout
            || (isNegative && magnitudeBits.IsZero)
        then
            false
        else

        let here = signedGridValue binary32Layout (isNegative, magnitudeBits)

        // The sign of `x - 10^m`, for `m` the midpoint of `here` and `neighbour`.
        let compareWithMidpoint (neighbour : bool * BigInteger) : int =
            let n, e = midpointDyadic (signedGridValue binary32Layout neighbour) here
            // `e` is at least one below the smallest subnormal's exponent, far above -referenceBits, so the shift is
            // left and exact.
            let midpoint = n <<< (e + referenceBits)
            compareWithExp (float x) (floorDivide (midpoint * referenceLnTen) referenceScale)

        match signedNeighbours binary32Layout (isNegative, magnitudeBits) with
        | Some below, Some above -> compareWithMidpoint below > 0 && compareWithMidpoint above < 0
        | _ ->
            // `signedNeighbours` answers `None` only past an infinity, and `magnitudeBits` is finite.
            failwith $"isCorrectlyRoundedLog10Single: no neighbours for magnitude bits %O{magnitudeBits}"

    /// PawPrint's `log10Single x`, as a sign and a magnitude bit pattern.
    let private pawPrintLog10Single (x : float32) : bool * BigInteger =
        singleSignAndMagnitude (DeterministicMath.log10Single x)

    /// The host's `MathF.Log10 x`, as `pawPrintLog10Single`.
    let private hostLog10Single (x : float32) : bool * BigInteger = singleSignAndMagnitude (MathF.Log10 x)

    /// The float32 nearest to `10^k`, by the host's parser, which has rounded correctly since .NET Core 3.0. Used only
    /// to aim generators and edge lists at powers of ten, never as an oracle.
    let private nearestSinglePowerOfTen (k : int) : float32 =
        Single.Parse ($"1e%d{k}", Globalization.CultureInfo.InvariantCulture)

    /// The powers of ten whose float32 is positive and finite: 10^-45 rounds to the smallest subnormal, and 10^38 is
    /// below the largest finite float32.
    let private singlePowerOfTenExponents : int list = [ -45 .. 38 ]

    /// Where in the positive float32s a `log10Single` argument lies: first the places a power of ten makes, then
    /// `log2`'s, whose landmarks are the reduction's and so `log10`'s too. The first case that applies is the one.
    [<RequireQualifiedAccess>]
    type private Log10SingleRegion =
        /// 10^0 to 10^10, the powers of ten that are float32s: the answer is an integer.
        | PowerOfTen
        /// Within four ulps of the float32 nearest some 10^k, other than the power itself: the answer is just off
        /// an integer.
        | NextToPowerOfTen
        | Log2 of Log2Region

    let private classifyLog10SingleArgument (x : float32) : Log10SingleRegion =
        let bits = int64 (BitConverter.SingleToInt32Bits x)
        // The host's `log10` only picks which power of ten to compare against.
        let k = int (Math.Round (Math.Log10 (float x)))

        let nearest =
            if List.contains k singlePowerOfTenExponents then
                Some (int64 (BitConverter.SingleToInt32Bits (nearestSinglePowerOfTen k)))
            else
                None

        match nearest with
        | Some nearest when nearest = bits && k >= 0 && k <= 10 -> Log10SingleRegion.PowerOfTen
        | Some nearest when abs (bits - nearest) <= 4L -> Log10SingleRegion.NextToPowerOfTen
        | _ -> Log10SingleRegion.Log2 (classifyLog2Argument Width.Binary32 (float x))

    let private everyLog10SingleRegion : Log10SingleRegion list =
        [ Log10SingleRegion.PowerOfTen ; Log10SingleRegion.NextToPowerOfTen ]
        @ (everyLog2Region |> List.map Log10SingleRegion.Log2)

    /// Strictly positive finite float32s, drawn as `genLog2Argument` draws them at binary32, or as a power of ten that
    /// is a float32, or within four ulps of the float32 nearest some 10^k.
    let private genLog10SingleArgument : Gen<float32> =
        let powerOfTen =
            Gen.choose (0, 10)
            |> Gen.map (fun k -> float32 (BigInteger.Pow (BigInteger 10, k)))

        let nextToPowerOfTen =
            gen {
                let! k = Gen.elements singlePowerOfTenExponents
                let! offset = Gen.elements [ -4 ; -3 ; -2 ; -1 ; 1 ; 2 ; 3 ; 4 ]
                let bits = BitConverter.SingleToInt32Bits (nearestSinglePowerOfTen k)
                // Below the smallest subnormal the step goes upwards instead.
                let stepped = bits + offset
                return BitConverter.Int32BitsToSingle (if stepped > 0 then stepped else bits - offset)
            }

        Gen.frequency
            [
                // `genLog2Argument` is itself an even mixture of six kinds of draw.
                6, genLog2Argument Width.Binary32 |> Gen.map asSingle
                1, powerOfTen
                1, nextToPowerOfTen
            ]

    [<Test>]
    let ``log10Single is correctly rounded`` () : unit =
        let property (cover : Log10SingleRegion -> unit) (x : float32) : bool =
            cover (classifyLog10SingleArgument x)
            isCorrectlyRoundedLog10Single x (pawPrintLog10Single x)

        let coverage =
            CoverageSample.check propertyConfig (Arb.fromGen genLog10SingleArgument) property

        requireCoverage coverage (everyLog10SingleRegion |> List.map (fun region -> region, 25))

    [<Test>]
    let ``log10Single is correctly rounded at powers of two and of ten, next to one, at the reduction's boundary and at the ends of the range``
        ()
        : unit
        =
        let nearPowersOfTen =
            singlePowerOfTenExponents
            |> List.collect (fun k ->
                let bits = BitConverter.SingleToInt32Bits (nearestSinglePowerOfTen k)
                [ -2 .. 2 ] |> List.map (fun offset -> bits + offset)
            )
            |> List.filter (fun bits -> bits > 0)
            |> List.map (fun bits -> float (BitConverter.Int32BitsToSingle bits))

        log2BoundaryArguments Width.Binary32 @ nearPowersOfTen
        |> List.distinct
        |> List.choose (fun x ->
            let x = asSingle x
            let actual = pawPrintLog10Single x

            if isCorrectlyRoundedLog10Single x actual then
                None
            else
                Some
                    $"log10Single(bits %08x{BitConverter.SingleToUInt32Bits x}) gave sign %b{fst actual} and magnitude bits %O{snd actual}, which is not correctly rounded"
        )
        |> reportFailures

    [<Test>]
    let ``log10Single is correctly rounded at every float32 within 2^-12 of 1`` () : unit =
        // Next to 1 the answer is as small as it gets, about 2^-25 at its smallest, and comes from the mantissa's
        // logarithm alone, so this is where the fixed-point value's error is largest relative to the answer. There are
        // 2^12 float32s below 1 and 2^11 above it within 2^-12, few enough to check every one.
        let one = int64 (BitConverter.SingleToUInt32Bits 1.0f)

        [ one - (1L <<< 12) .. one + (1L <<< 11) ]
        |> List.choose (fun bits ->
            let x = BitConverter.UInt32BitsToSingle (uint32 bits)
            let actual = pawPrintLog10Single x

            if isCorrectlyRoundedLog10Single x actual then
                None
            else
                Some
                    $"log10Single(bits %08x{bits}) gave sign %b{fst actual} and magnitude bits %O{snd actual}, which is not correctly rounded"
        )
        |> reportFailures

    [<Test>]
    let ``the log10Single oracle rejects the neighbours of the right answer`` () : unit =
        // `isCorrectlyRoundedLog10Single` is what every other log10Single test leans on, so check it is not vacuous: of
        // a correctly rounded answer, the patterns either side of it in the order of the reals, and its negation, it
        // accepts exactly the answer.
        let property (x : float32) : bool =
            let answer = pawPrintLog10Single x
            let below, above = signedNeighbours binary32Layout answer

            let wrong =
                [
                    yield! Option.toList below
                    yield! Option.toList above
                    yield not (fst answer), snd answer
                ]

            isCorrectlyRoundedLog10Single x answer
            && wrong |> List.forall (fun wrong -> not (isCorrectlyRoundedLog10Single x wrong))

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genLog10SingleArgument) property)

    [<Test>]
    let ``log10Single of each power of ten that is a float32 is exactly its exponent, and its neighbours are correctly rounded``
        ()
        : unit
        =
        // 10^n = 2^n 5^n is a float32 exactly when 5^n fits in 24 bits, which is n <= 10. There the decimal logarithm
        // is the integer n itself, so the answer is pinned bit for bit, +0 at n = 0 included. 10^11 is checked not to
        // be a float32, so that the range is exactly the one `DeterministicMath.log10Single`'s comment argues about.
        // As (n, the correctly rounded float32 bits at the float32 below 10^n, and above it, from MPFR).
        let neighbours =
            [
                0, 0xB2DE_5BD9u, 0x335E_5BD8u
                1, 0x3F7F_FFFFu, 0x3F80_0000u
                2, 0x4000_0000u, 0x4000_0000u
                3, 0x4040_0000u, 0x4040_0000u
                4, 0x4080_0000u, 0x4080_0000u
                5, 0x40A0_0000u, 0x40A0_0000u
                6, 0x40C0_0000u, 0x40C0_0000u
                7, 0x40E0_0000u, 0x40E0_0000u
                8, 0x4100_0000u, 0x4100_0000u
                9, 0x4110_0000u, 0x4110_0000u
                10, 0x4120_0000u, 0x4120_0000u
            ]

        let isExactly (power : BigInteger) (x : float32) : bool =
            let mantissa, exponent = DeterministicMath.decompose (float x)

            if exponent >= 0 then
                (mantissa <<< exponent) = power
            else
                mantissa = (power <<< -exponent)

        let tenToThe11 = BigInteger.Pow (BigInteger 10, 11)

        let notASingle =
            if isExactly tenToThe11 (float32 tenToThe11) then
                [
                    "10^11 converted to a float32 exactly, so the powers of ten that are float32s go further than 10^10"
                ]
            else
                []

        let failures =
            neighbours
            |> List.collect (fun (n, belowExpected, aboveExpected) ->
                let power = BigInteger.Pow (BigInteger 10, n)
                let x = float32 power

                if not (isExactly power x) then
                    [ $"10^%d{n} did not convert to a float32 exactly" ]
                else

                let bits = BitConverter.SingleToUInt32Bits x

                [
                    bits, BitConverter.SingleToUInt32Bits (float32 n)
                    bits - 1u, belowExpected
                    bits + 1u, aboveExpected
                ]
                |> List.collect (fun (bits, expected) ->
                    let x = BitConverter.UInt32BitsToSingle bits
                    let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.log10Single x)

                    [
                        if actual <> expected then
                            $"log10Single(bits %08x{bits}): expected bits %08x{expected}, got %08x{actual}"
                        if
                            not (
                                isCorrectlyRoundedLog10Single
                                    x
                                    (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expected))
                            )
                        then
                            $"the oracle rejects log10Single(bits %08x{bits}) = bits %08x{expected}"
                    ]
                )
            )

        notASingle @ failures |> reportFailures

    [<Test>]
    let ``log10Single is monotone`` () : unit =
        // Correct rounding of an increasing function is non-decreasing. Each draw checks the pair of adjacent float32s
        // most likely to be reordered, and a pair of draws.
        let property (a : float32, b : float32) : bool =
            let above = MathF.BitIncrement a

            let adjacent =
                Single.IsInfinity above
                || orderedPattern (pawPrintLog10Single a)
                   <= orderedPattern (pawPrintLog10Single above)

            let smaller, larger = if a <= b then a, b else b, a

            adjacent
            && orderedPattern (pawPrintLog10Single smaller)
               <= orderedPattern (pawPrintLog10Single larger)

        Check.One (
            propertyConfig,
            Prop.forAll (Arb.fromGen (Gen.zip genLog10SingleArgument genLog10SingleArgument)) property
        )

    [<Test>]
    let ``log10Single of every negative argument is the positive quiet NaN`` () : unit =
        // A domain error for every x < 0, -infinity included; the payload of the NaN it generates is PawPrint's choice,
        // as for every other generated NaN in this module.
        let genNegative =
            Gen.choose64 (1L, 0x7F80_0000L)
            |> Gen.map (fun magnitude -> BitConverter.UInt32BitsToSingle (0x8000_0000u ||| uint32 magnitude))

        let property (x : float32) : bool =
            BitConverter.SingleToUInt32Bits (DeterministicMath.log10Single x) = 0x7FC0_0000u

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genNegative) property)

    /// The IEEE 754-2019 / C17 F.10.3.8 `log10` special cases at binary32, and finite values every libm measured rounds
    /// correctly, as (x, expected bits).
    let private log10SingleSpecialCases : (float32 * uint32) list =
        let ofBits (bits : uint32) : float32 = BitConverter.UInt32BitsToSingle bits
        let positiveNaN = 0x7FC00000u

        [
            // log10(1) is +0: the sign of this zero is specified.
            1.0f, 0x00000000u
            // log10(±0) is -infinity, a pole: both zeros alike.
            0.0f, 0xFF800000u
            -0.0f, 0xFF800000u
            infinityf, 0x7F800000u
            // Every negative argument, -infinity included, is a domain error.
            -1.0f, positiveNaN
            -10.0f, positiveNaN
            -Single.Epsilon, positiveNaN
            Single.MinValue, positiveNaN
            -infinityf, positiveNaN
            // From MPFR: the ends of the range, the smallest normal, the neighbours of 1, 10, 0.1f and 0.01f (whose
            // logarithms round to -1 and -2 exactly though neither is a power of ten), 2, and the float32 nearest pi.
            Single.Epsilon, 0xC23369F4u
            ofBits 0x00800000u, 0xC217B818u
            Single.MaxValue, 0x421A209Bu
            ofBits 0x3F7FFFFFu, 0xB2DE5BD9u
            ofBits 0x3F800001u, 0x335E5BD8u
            10.0f, 0x3F800000u
            ofBits 0x3DCCCCCDu, 0xBF800000u
            ofBits 0x3C23D70Au, 0xC0000000u
            2.0f, 0x3E9A209Bu
            ofBits 0x40490FDBu, 0x3EFE8A6Eu
            // A NaN propagates with its payload and sign intact, quieted if it was signalling. `Single.NaN` is the
            // *negative* quiet NaN.
            nanf, 0xFFC00000u
            ofBits 0x7FC00000u, positiveNaN
            ofBits 0x7FC00123u, 0x7FC00123u
            ofBits 0xFFC00123u, 0xFFC00123u
            ofBits 0x7F800123u, 0x7FC00123u
            ofBits 0xFF800123u, 0xFFC00123u
            ofBits 0x7F800001u, 0x7FC00001u
            ofBits 0x7FBFFFFFu, 0x7FFFFFFFu
        ]

    [<Test>]
    let ``log10Single matches the special cases`` () : unit =
        log10SingleSpecialCases
        |> List.choose (fun (x, expected) ->
            let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.log10Single x)

            if actual = expected then
                None
            else
                Some
                    $"log10Single(bits %08x{BitConverter.SingleToUInt32Bits x}): expected bits %08x{expected}, got %08x{actual}"
        )
        |> reportFailures

    [<Test>]
    let ``the log10Single special-case table agrees with the oracle wherever the argument is positive and finite``
        ()
        : unit
        =
        log10SingleSpecialCases
        |> List.filter (fun (x, _) -> Single.IsFinite x && x > 0.0f)
        |> List.choose (fun (x, expected) ->
            if isCorrectlyRoundedLog10Single x (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expected)) then
                None
            else
                Some
                    $"the oracle rejects log10Single(bits %08x{BitConverter.SingleToUInt32Bits x}) = bits %08x{expected}"
        )
        |> reportFailures

    [<Test>]
    let ``log10Single returns every NaN quieted, with its sign and payload`` () : unit =
        let property (bits : uint32) : bool =
            BitConverter.SingleToUInt32Bits (DeterministicMath.log10Single (BitConverter.UInt32BitsToSingle bits)) = (bits
                                                                                                                      ||| 0x0040_0000u)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSingleNaNBits) property)

    [<Test>]
    let ``log10Single agrees with the host libm to within two ulps`` () : unit =
        // A sanity check rather than a specification: where the two disagree it is PawPrint that is right, as
        // `log10Single is correctly rounded` asserts. Measured against MPFR on every positive finite float32: glibc
        // 2.44's `log10f` on x86-64 was correctly rounded on every one, but glibc 2.40's was one ulp out on 29 724 835
        // of them and two on 62 225, and macOS/Arm's one ulp out on 511, never more.
        let property (x : float32) : bool =
            BigInteger.Abs (orderedPattern (pawPrintLog10Single x) - orderedPattern (hostLog10Single x))
            <= BigInteger 2

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genLog10SingleArgument) property)

    /// The rows of `log10SingleSpecialCases` on which the host is allowed to disagree, with the one other answer it
    /// may give. Every row here is a NaN's payload or sign; the zeros, infinities and finite answers admit no
    /// alternative.
    let private log10SingleHostAlternatives : Map<uint32, uint32> =
        let negativeNaN = 0xFFC00000u

        [
            // The payload of a *freshly generated* NaN is the libm's or the hardware's: glibc 2.44 on x86-64 gives the
            // negative quiet NaN, and glibc 2.40 on x86-64 and macOS/Arm's libm the positive one, which is PawPrint's.
            BitConverter.SingleToUInt32Bits -1.0f, negativeNaN
            BitConverter.SingleToUInt32Bits -10.0f, negativeNaN
            BitConverter.SingleToUInt32Bits -Single.Epsilon, negativeNaN
            BitConverter.SingleToUInt32Bits Single.MinValue, negativeNaN
            BitConverter.SingleToUInt32Bits -infinityf, negativeNaN
            // macOS/Arm's libm hands a *signalling* NaN back unquietened, where IEEE 754 clause 7.2 asks for the quiet
            // one; glibc quietens it. Both return a quiet NaN unchanged, sign included.
            0x7F800123u, 0x7F800123u
            0xFF800123u, 0xFF800123u
            0x7F800001u, 0x7F800001u
            0x7FBFFFFFu, 0x7FBFFFFFu
        ]
        |> Map.ofList

    [<Test>]
    let ``the host agrees about the log10Single special cases`` () : unit =
        log10SingleSpecialCases
        |> List.map (fun (x, expected) ->
            BitConverter.SingleToUInt32Bits x, expected, BitConverter.SingleToUInt32Bits (MathF.Log10 x)
        )
        |> hostSpecialCaseFailures "MathF.Log10" log10SingleHostAlternatives (sprintf "%08x")
        |> reportFailures

    [<Test>]
    let ``log10Single is correctly rounded at every float32 whose log10 lies within 2^-28 ulp of a binary32 midpoint``
        ()
        : unit
        =
        // MPFR, computing the decimal logarithm at 160 bits, found exactly these 17 positive finite float32s whose log10
        // lies within 2^-28 binary32 ulp of a midpoint, 7 of them below 1 and 10 above, of the 237 within 2^-24 ulp.
        // The nearest, 0x1.0acfc8p+67 and ten times it, 0x1.4d83bap+70, are about 2^-32 ulp from one. These are the
        // float32s where rounding is hardest; a rounding that dropped the bits below a midpoint would miss them. As
        // (x bits, the correctly rounded float32 bits, from MPFR).
        [
            0x0A4D_4CE8u, 0xC200_0527u
            0x0E10_C607u, 0xC1ED_FCE8u
            0x0EFE_EE7Au, 0xC1E9_9D23u
            0x120B_93DCu, 0xC1DA_D957u
            0x13AE_78D3u, 0xC1D2_D957u
            0x2B1B_73F9u, 0xC144_201Du
            0x2F14_9212u, 0xC11D_E885u
            0x427A_28E9u, 0x3FE5_E87Du
            0x4307_9CCEu, 0x4008_7799u
            0x45BD_EDC8u, 0x4072_28D0u
            0x4DFF_4DDCu, 0x410B_A8B4u
            0x5D61_0FE9u, 0x4190_0C01u
            0x604D_F02Cu, 0x419E_3014u
            0x6105_67E4u, 0x41A1_7EECu
            0x62A6_C1DDu, 0x41A9_7EECu
            0x6590_3D25u, 0x41B7_70F4u
            0x6F59_2C3Cu, 0x41E6_9E9Cu
        ]
        |> List.collect (fun (bits, expected) ->
            let x = BitConverter.UInt32BitsToSingle bits
            let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.log10Single x)

            [
                if actual <> expected then
                    $"log10Single(bits %08x{bits}): expected bits %08x{expected}, got %08x{actual}"
                if
                    not (
                        isCorrectlyRoundedLog10Single
                            x
                            (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expected))
                    )
                then
                    $"the oracle rejects log10Single(bits %08x{bits}) = bits %08x{expected}"
            ]
        )
        |> reportFailures

    [<Test>]
    let ``log10Single is correctly rounded at every float32 whose correctly rounded double log10 is a binary32 midpoint``
        ()
        : unit
        =
        // MPFR found exactly these 4 positive finite float32s whose correctly rounded binary64 log10 is a binary32
        // midpoint. Narrowing that double to binary32 rounds a second time, to even, which is the wrong answer at the
        // one marked: rounding once, straight to binary32, is what gets it right. As (x bits, the correctly rounded
        // float32 bits, from MPFR, whether narrowing the double gets it wrong).
        [
            0x0EFE_EE7Au, 0xC1E9_9D23u, true
            0x45BD_EDC8u, 0x4072_28D0u, false
            0x6105_67E4u, 0x41A1_7EECu, false
            0x62A6_C1DDu, 0x41A9_7EECu, false
        ]
        |> List.collect (fun (bits, expected, narrowingIsWrong) ->
            let x = BitConverter.UInt32BitsToSingle bits
            let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.log10Single x)

            let narrowed =
                BitConverter.SingleToUInt32Bits (float32 (DeterministicMath.log10 (float x)))

            [
                if actual <> expected then
                    $"log10Single(bits %08x{bits}): expected bits %08x{expected}, got %08x{actual}"
                if
                    not (
                        isCorrectlyRoundedLog10Single
                            x
                            (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expected))
                    )
                then
                    $"the oracle rejects log10Single(bits %08x{bits}) = bits %08x{expected}"
                if (narrowed <> expected) <> narrowingIsWrong then
                    $"log10(bits %08x{bits}) narrowed to binary32 gave bits %08x{narrowed}, against the correctly rounded %08x{expected}"
            ]
        )
        |> reportFailures

    /// `(sin m, cos m)` with `bits` fractional bits, for a dyadic `m = n * 2^e` in [0, 2] with `e >= -bits`, by
    /// their Taylor series summed term by term. `m` is exact at `bits` places and `m^2` is floored; each term is
    /// the last times `m^2 / ((j + 1)(j + 2))`, at most two thirds, and is truncated twice, so it carries an error
    /// under three units, and there are under `bits / 4` terms of either series; so each is off by under
    /// 2^-(bits - 10). `DeterministicMath.atan` evaluates no sine or cosine.
    let private referenceSinCosOfDyadic (bits : int) (n : BigInteger, e : int) : BigInteger * BigInteger =
        if n.Sign < 0 || e < -bits then
            failwith $"referenceSinCosOfDyadic: %O{n} * 2^%d{e} is negative or below 2^-%d{bits}"

        let m = n <<< (e + bits)

        if m > (BigInteger 2 <<< bits) then
            failwith $"referenceSinCosOfDyadic: %O{n} * 2^%d{e} is above 2"

        let mSquared = (m * m) >>> bits

        let series (first : BigInteger) (firstIndex : int) : BigInteger =
            let mutable term = first
            let mutable acc = BigInteger.Zero
            let mutable j = firstIndex

            while not term.IsZero do
                acc <- acc + term
                term <- -((term * mSquared) >>> bits) / BigInteger ((j + 1) * (j + 2))
                j <- j + 2

            acc

        series m 1, series (BigInteger.One <<< bits) 0

    /// The fractional bits the atan oracle works to for a non-zero finite `x`: 1400, and one more for each octave
    /// `|x|` lies below 1, so that it resolves `|x|`, and every midpoint near `atan |x|`, to at least 1400 bits of
    /// its own magnitude. At most 2474, for the smallest subnormal.
    let private atanOracleBits (x : float) : int =
        let mantissa, exponent = DeterministicMath.decompose (abs x)
        let floorLog2 = int (mantissa.GetBitLength ()) - 1 + exponent
        1400 + max 0 -floorLog2

    /// The sign of `atan |x| - m`, for a finite non-zero double `x` and a strictly positive dyadic `m = n * 2^e`.
    /// `atan |x|` lies in (0, pi/2), so a midpoint at or above pi/2, by `tanReferencePi`, is above it. Below pi/2,
    /// `tan` is increasing and `cos m` positive, so this is the sign of `|x| - tan m`, and of `|x| cos m - sin m`,
    /// which `referenceSinCosOfDyadic` gives at `atanOracleBits x` places off by under `(|x| + 1) 2^-(bits - 11)`.
    /// Fails rather than guessing when that is within `(|x| + 1) 2^-(bits - 100)` of zero.
    let private compareAtanWith (x : float) (n : BigInteger, e : int) : int =
        if n.Sign <= 0 then
            failwith $"compareAtanWith: %O{n} * 2^%d{e} is not strictly positive"

        // `e` is at least one below the exponent of the smallest subnormal, so every shift here is left and exact.
        let againstHalfPi = (n <<< (e + tanReferencePiBits + 1)) - tanReferencePi

        if BigInteger.Abs againstHalfPi <= (BigInteger.One <<< 100) then
            failwith $"compareAtanWith: %O{n} * 2^%d{e} is too near pi/2 for the reference to decide"

        if againstHalfPi.Sign > 0 then
            -1
        else

        let bits = atanOracleBits x
        let mantissa, exponent = DeterministicMath.decompose (abs x)
        let magnitude = mantissa <<< (exponent + bits)
        let one = BigInteger.One <<< bits
        let sine, cosine = referenceSinCosOfDyadic bits (n, e)
        let difference = magnitude * cosine - sine * one

        if BigInteger.Abs difference <= ((magnitude + one) <<< 100) then
            failwith
                $"compareAtanWith: atan |%.17g{x}| is too near %O{n} * 2^%d{e} for the reference to decide; the gap is under (|x| + 1) 2^-%d{bits - 100}"

        difference.Sign

    /// Whether the value of `layout` with sign `isNegative` and magnitude bit pattern `magnitudeBits` is `atan x`
    /// rounded to nearest, for a finite double `x`. Decided without computing any arctangent: `atan` is odd, so the
    /// answer carries the sign of `x`, a zero's included, as C17 F.10.1.3 asks of `atan(±0)`; and it is increasing,
    /// so the magnitude is the nearest exactly when `atan |x|` lies between the midpoints the pattern makes with its
    /// neighbours, which `gridValue` and `midpointDyadic` form exactly and `compareAtanWith` places by evaluating
    /// `tan` at each. The bottom of the grid has no lower midpoint.
    ///
    /// No tie can occur, so the bracketing is strict. A midpoint is a non-zero rational `q`, and `atan |x| = q` would
    /// make `tan q = |x|` rational, which for a non-zero rational `q` it is not: `e^(2iq)` is transcendental by
    /// Lindemann–Weierstrass, and a rational `tan q = t` would make it `(1 + it) / (1 - it)`, which is algebraic.
    let private isCorrectlyRoundedAtanIn
        (layout : BinaryLayout)
        (x : float)
        (isNegative : bool, magnitudeBits : BigInteger)
        : bool
        =
        let top = infinityBits layout

        if
            isNegative <> Double.IsNegative x
            || magnitudeBits.Sign < 0
            || magnitudeBits > top
        then
            false
        elif x = 0.0 then
            magnitudeBits.IsZero
        else

        let here = gridValue layout magnitudeBits

        let aboveLowerMidpoint =
            magnitudeBits.IsZero
            || compareAtanWith x (midpointDyadic (gridValue layout (magnitudeBits - BigInteger.One)) here) > 0

        let belowUpperMidpoint =
            magnitudeBits = top
            || compareAtanWith x (midpointDyadic here (gridValue layout (magnitudeBits + BigInteger.One))) < 0

        aboveLowerMidpoint && belowUpperMidpoint

    /// PawPrint's `atan x` at `width`, as a sign and a magnitude bit pattern. At `Binary32`, `x` must be a float32
    /// value.
    let private pawPrintAtan (width : Width) (x : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (DeterministicMath.atan x)
        | Width.Binary32 -> singleSignAndMagnitude (DeterministicMath.atanSingle (asSingle x))

    /// The host's `Math.Atan` or `MathF.Atan`, as `pawPrintAtan`.
    let private hostAtan (width : Width) (x : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (Math.Atan x)
        | Width.Binary32 -> singleSignAndMagnitude (MathF.Atan (asSingle x))

    /// pi/2 rounded to `width`, from `tanReferencePi`: the value `atan` saturates to.
    let private roundedHalfPi (width : Width) : float =
        nearestOfWidth width (tanReferencePi, -(tanReferencePiBits + 1))

    /// Approximately the argument above which `atan` at `width` rounds to `roundedHalfPi`: where `pi/2 - 1/x`, the
    /// first two terms of `atan x` for large `x`, crosses the midpoint below `roundedHalfPi`. It only classifies and
    /// generates arguments, and never judges an answer.
    let private atanSaturationLandmark (width : Width) : float =
        let layout = layoutOfWidth width
        // `roundedHalfPi` is in [1, 2), so the value below it is one ulp, 2^-(p-1), down, and the midpoint half that.
        let n, e =
            subtractDyadic
                (DeterministicMath.decompose (roundedHalfPi width))
                (BigInteger.One, -(layout.FractionBits + 1))

        let gap = tanReferencePi - (n <<< (e + tanReferencePiBits + 1))
        nearestOfWidth width ((BigInteger.One <<< (2 * tanReferencePiBits + 2)) / gap, -(tanReferencePiBits + 1))

    /// Where a finite `atan` argument lies, for a result of a given width with `p` significand bits. Only `|x|`
    /// matters, `atan` being odd. Below 1/2 the regions are `TanRegion`'s, for the same reason: `atan x` is `x`
    /// until `x^3 / 3` reaches half an ulp of it, near `|x| = 2^-(p/2)`. From 2 up, `atan x` is `pi/2 - 1/x` to
    /// within `1/(3 x^3)`, and rounds to `roundedHalfPi` from `atanSaturationLandmark`, near 2^(p-1) at binary64 and
    /// 2^(p+2) at binary32.
    [<RequireQualifiedAccess>]
    type private AtanRegion =
        /// A zero or a subnormal of the width.
        | Subnormal
        /// A normal below 2^-(p/2 + 2): `x - atan x` is under a sixteenth of an ulp of `x`.
        | FirstTermOnly
        /// `|x|` in [2^-(p/2 + 2), 2^-(p/2 - 3)]: straddles where `atan x` first rounds to something other than `x`,
        /// near `cbrt(3 ulp(x) / 2)`.
        | LeavingFirstTerm
        /// Above that, below 1/2.
        | Small
        /// [1/2, 2]: around 1, where `atan x` is pi/4 and `atan(1/x)` crosses over to be the smaller.
        | NearOne
        /// Above 2, below 2^(p-3).
        | Large
        /// [2^(p-3), 2^(p+3)]: straddles `atanSaturationLandmark`.
        | NearSaturation
        /// Above 2^(p+3), to the largest finite value: the result is `roundedHalfPi`.
        | Saturated

    let private everyAtanRegion : AtanRegion list =
        [
            AtanRegion.Subnormal
            AtanRegion.FirstTermOnly
            AtanRegion.LeavingFirstTerm
            AtanRegion.Small
            AtanRegion.NearOne
            AtanRegion.Large
            AtanRegion.NearSaturation
            AtanRegion.Saturated
        ]

    let private classifyAtanArgument (width : Width) (x : float) : AtanRegion =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let p = layout.FractionBits + 1
        let half = p / 2
        let a = abs x

        if a < Math.ScaleB (1.0, 1 - bias) then
            AtanRegion.Subnormal
        elif a < Math.ScaleB (1.0, -(half + 2)) then
            AtanRegion.FirstTermOnly
        elif a <= Math.ScaleB (1.0, -(half - 3)) then
            AtanRegion.LeavingFirstTerm
        elif a < 0.5 then
            AtanRegion.Small
        elif a <= 2.0 then
            AtanRegion.NearOne
        elif a < Math.ScaleB (1.0, p - 3) then
            AtanRegion.Large
        elif a <= Math.ScaleB (1.0, p + 3) then
            AtanRegion.NearSaturation
        else
            AtanRegion.Saturated

    /// Finite arguments of `atan` that are values of `width`, of either sign, weighted evenly across every
    /// `AtanRegion`.
    let private genAtanArgument (width : Width) : Gen<float> =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let p = layout.FractionBits + 1
        let half = p / 2

        let fraction : Gen<float> =
            Gen.choose64 (0L, (1L <<< 52) - 1L)
            |> Gen.map (fun u -> float u / float (1L <<< 52))

        // A magnitude with binary exponent uniform in [lo, hi] and a uniform significand.
        let logUniform (lo : int) (hi : int) : Gen<float> =
            gen {
                let! exponent = Gen.choose (lo, hi)
                let! f = fraction
                return Math.ScaleB (1.0 + f, exponent)
            }

        // Zeros included.
        let subnormal =
            Gen.choose64 (0L, (1L <<< layout.FractionBits) - 1L)
            |> Gen.map (uint64 >> ofMagnitudePattern width)

        let regions =
            [
                subnormal
                logUniform (1 - bias) (-(half + 3))
                logUniform (-(half + 2)) (-(half - 2))
                logUniform (-(half - 3)) -2
                fraction |> Gen.map (fun f -> 0.5 + 1.5 * f)
                logUniform 1 (p - 4)
                logUniform (p - 3) (p + 2)
                // Below the largest binade, so that narrowing to float32 cannot round up to infinity.
                logUniform (p + 3) (bias - 1)
            ]

        gen {
            let! magnitude = Gen.oneof regions
            let! negative = Gen.elements [ false ; true ]
            let x = if negative then -magnitude else magnitude

            return
                match width with
                | Width.Binary64 -> x
                | Width.Binary32 -> float (float32 x)
        }

    let private checkAtanIsCorrectlyRounded (width : Width) : unit =
        let layout = layoutOfWidth width

        let property (cover : AtanRegion -> unit) (x : float) : bool =
            cover (classifyAtanArgument width x)
            isCorrectlyRoundedAtanIn layout x (pawPrintAtan width x)

        let coverage =
            CoverageSample.check propertyConfig (Arb.fromGen (genAtanArgument width)) property

        requireCoverage coverage (everyAtanRegion |> List.map (fun region -> region, 25))

    [<Test>]
    let ``atan is correctly rounded`` () : unit =
        checkAtanIsCorrectlyRounded Width.Binary64

    [<Test>]
    let ``atanSingle is correctly rounded`` () : unit =
        checkAtanIsCorrectlyRounded Width.Binary32

    /// Arguments of `width` that a random draw is unlikely to produce, each with its negation: four places either
    /// side of 1/8, 16/63 and 2016/3713 (where `tan` of a halving of `atan` lands on 1/8, once and twice) and their
    /// reciprocals, of 1 and of 1/2 and 2, and of each argument in the binades near where `atan x` first rounds to
    /// something other than `x` and near where it first rounds to `roundedHalfPi`; every power of two with its
    /// neighbours; the subnormals next to zero and to the smallest normal; and the ends of the range.
    let private atanBoundaryArguments (width : Width) : float list =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let p = layout.FractionBits + 1

        let neighbourhood (radius : int) (x : float) : float list =
            let x = nearestOfWidth width (DeterministicMath.decompose x)
            [ -radius .. radius ] |> List.map (fun steps -> stepPattern width steps x)

        let ratios =
            [ 1.0 / 8.0 ; 16.0 / 63.0 ; 2016.0 / 3713.0 ; 0.5 ; 1.0 ]
            |> List.collect (fun r -> neighbourhood 4 r @ neighbourhood 4 (1.0 / r))

        // In the binade [2^k, 2^(k+1)), `x - atan x ≈ x^3 / 3` first reaches half an ulp, 2^(k - p), at
        // `cbrt(3 * 2^(k - p))`.
        let leavingX =
            [ -(p / 2 + 3) .. -(p / 2 - 3) ]
            |> List.collect (fun k -> neighbourhood 4 (Math.Cbrt (3.0 * Math.ScaleB (1.0, k - p))))

        let powersOfTwo =
            [ 1 - bias - layout.FractionBits .. bias ]
            |> List.collect (fun k -> neighbourhood 1 (Math.ScaleB (1.0, k)))

        let maxValue, epsilon, minNormal =
            match width with
            | Width.Binary64 -> Double.MaxValue, Double.Epsilon, Math.ScaleB (1.0, -1022)
            | Width.Binary32 -> float Single.MaxValue, float Single.Epsilon, Math.ScaleB (1.0, -126)

        let others =
            neighbourhood 4 (atanSaturationLandmark width)
            @ neighbourhood 4 epsilon
            @ neighbourhood 4 minNormal
            @ [ maxValue ; stepPattern width -1 maxValue ]

        ratios @ leavingX @ powersOfTwo @ others
        |> List.filter (fun x -> Double.IsFinite x && x > 0.0)
        |> List.collect (fun x -> [ x ; -x ])
        |> List.distinct

    [<Test>]
    let ``atan is correctly rounded where it leaves its argument, where it reaches pi/2, at powers of two and ends of the range``
        ()
        : unit
        =
        [ Width.Binary64 ; Width.Binary32 ]
        |> List.collect (fun width ->
            let layout = layoutOfWidth width

            atanBoundaryArguments width
            |> List.choose (fun x ->
                let actual = pawPrintAtan width x

                if isCorrectlyRoundedAtanIn layout x actual then
                    None
                else
                    Some
                        $"%A{width} atan(%.17g{x}) gave sign %b{fst actual} and magnitude bits %O{snd actual}, which is not correctly rounded"
            )
        )
        |> reportFailures

    [<Test>]
    let ``the atan oracle rejects the neighbours of the right answer`` () : unit =
        // `isCorrectlyRoundedAtanIn` is what every other atan test leans on, so check it is not vacuous: of a correctly
        // rounded answer, the patterns either side of it in the order of the reals, and its negation, it accepts
        // exactly the answer. Next to a zero answer the neighbours are the smallest subnormals of either sign.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let layout = layoutOfWidth width

            let property (x : float) : bool =
                let answer = pawPrintAtan width x
                let below, above = signedNeighbours layout answer

                let wrong =
                    [
                        yield! Option.toList below
                        yield! Option.toList above
                        yield not (fst answer), snd answer
                    ]

                isCorrectlyRoundedAtanIn layout x answer
                && wrong
                   |> List.forall (fun wrong -> not (isCorrectlyRoundedAtanIn layout x wrong))

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genAtanArgument width)) property)

    [<Test>]
    let ``atan is odd, bit for bit, at both widths`` () : unit =
        // IEEE 754-2019 clause 9.2 requires an operation defined by an odd function to be odd under roundTiesToEven,
        // so the sign is the only bit `-x` may change.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (x : float) : bool =
                let isNegative, magnitudeBits = pawPrintAtan width x
                pawPrintAtan width -x = (not isNegative, magnitudeBits)

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genAtanArgument width)) property)

    [<Test>]
    let ``atan moves towards zero and stays within pi/2, at both widths`` () : unit =
        // `|atan x| < |x|` and `|atan x| < pi/2` with the sign of `x` for every non-zero `x`, and `|x|` and
        // `roundedHalfPi` are values of the format, so rounding cannot take the answer past either.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let halfPi = BigInteger (magnitudePatternOf width (roundedHalfPi width))

            let property (x : float) : bool =
                let isNegative, magnitudeBits = pawPrintAtan width x

                isNegative = Double.IsNegative x
                && magnitudeBits <= BigInteger (magnitudePatternOf width x)
                && magnitudeBits <= halfPi

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genAtanArgument width)) property)

    [<Test>]
    let ``atan is monotone`` () : unit =
        // Correct rounding of an increasing function is non-decreasing. Each draw checks a pair of adjacent
        // arguments, the pair most likely to be reordered, and a pair of draws.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let nextUp (x : float) : float =
                match width with
                | Width.Binary64 -> Math.BitIncrement x
                | Width.Binary32 -> float (MathF.BitIncrement (asSingle x))

            let property (a : float, b : float) : bool =
                let above = nextUp a

                let adjacent =
                    not (Double.IsFinite above)
                    || orderedPattern (pawPrintAtan width a)
                       <= orderedPattern (pawPrintAtan width above)

                let smaller, larger = if a <= b then a, b else b, a

                adjacent
                && orderedPattern (pawPrintAtan width smaller)
                   <= orderedPattern (pawPrintAtan width larger)

            Check.One (
                propertyConfig,
                Prop.forAll (Arb.fromGen (Gen.zip (genAtanArgument width) (genAtanArgument width))) property
            )

    [<Test>]
    let ``atan x and atan (1/x) sum to pi/2 to within two ulps`` () : unit =
        // For x > 0, atan x + atan(1/x) = pi/2. Each arctangent is correctly rounded, within half an ulp of pi/2
        // (they are at most pi/2); `1/x` rounds once, which moves `atan(1/x)` by under a quarter of one; and the
        // sum rounds once more, by at most half: under two ulps of pi/2 in all. A check on the reciprocal branch
        // through an identity rather than an oracle.
        let halfPi = roundedHalfPi Width.Binary64

        let property (x : float) : bool =
            let x = abs x

            x = 0.0
            || ulpDistance (DeterministicMath.atan x + DeterministicMath.atan (1.0 / x)) halfPi
               <= 2.0

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genAtanArgument Width.Binary64)) property)

    [<Test>]
    let ``atan agrees with the host libm to within one ulp, at both widths`` () : unit =
        // A sanity check rather than a specification: where the two disagree it is PawPrint that is right, as
        // `atan is correctly rounded` asserts. Measured against MPFR, on six million doubles drawn from ranges like
        // `genAtanArgument`'s and on every positive finite float32, no libm was ever more than one ulp out: glibc's
        // `atan` on x86-64, 2.40 and 2.44 alike, on 552 of the doubles, and macOS/Arm's on 17 648; glibc 2.44's `atanf`
        // was correctly rounded everywhere, glibc 2.40's one ulp out on 10 544 732 float32s, and macOS/Arm's on
        // 863 002 519, two in five of them.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (x : float) : bool =
                BigInteger.Abs (orderedPattern (pawPrintAtan width x) - orderedPattern (hostAtan width x))
                <= BigInteger.One

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genAtanArgument width)) property)

    [<Test>]
    let ``atan is a pure function of its argument`` () : unit =
        let property (x : float) : bool =
            let single = float (float32 x)

            pawPrintAtan Width.Binary64 x = pawPrintAtan Width.Binary64 x
            && pawPrintAtan Width.Binary32 single = pawPrintAtan Width.Binary32 single

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genFiniteDouble) property)

    /// The IEEE 754-2019 / C17 F.10.1.3 `atan` special cases at binary64, as (x, expected bits).
    let private atanSpecialCases : (float * uint64) list =
        let ofBits (bits : uint64) : float = BitConverter.UInt64BitsToDouble bits

        [
            // atan(±0) is ±0: the sign is specified.
            0.0, 0x0000000000000000UL
            -0.0, 0x8000000000000000UL
            // atan(±infinity) is ±pi/2, correctly rounded.
            infinity, 0x3FF921FB54442D18UL
            -infinity, 0xBFF921FB54442D18UL
            // The smallest subnormals are their own answers.
            Double.Epsilon, 0x0000000000000001UL
            -Double.Epsilon, 0x8000000000000001UL
            // A NaN propagates with its payload and sign intact, quieted if it was signalling. `Double.NaN` is the
            // *negative* quiet NaN.
            nan, 0xFFF8000000000000UL
            ofBits 0x7FF8000000000000UL, 0x7FF8000000000000UL
            ofBits 0x7FF8000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF8000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF0000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000001UL, 0x7FF8000000000001UL
        ]

    /// The same cases at binary32, as (x, expected bits).
    let private atanSingleSpecialCases : (float32 * uint32) list =
        let ofBits (bits : uint32) : float32 = BitConverter.UInt32BitsToSingle bits

        [
            0.0f, 0x00000000u
            -0.0f, 0x80000000u
            infinityf, 0x3FC90FDBu
            -infinityf, 0xBFC90FDBu
            Single.Epsilon, 0x00000001u
            -Single.Epsilon, 0x80000001u
            nanf, 0xFFC00000u
            ofBits 0x7FC00000u, 0x7FC00000u
            ofBits 0x7FC00123u, 0x7FC00123u
            ofBits 0xFFC00123u, 0xFFC00123u
            ofBits 0x7F800123u, 0x7FC00123u
            ofBits 0xFF800123u, 0xFFC00123u
            ofBits 0x7F800001u, 0x7FC00001u
            ofBits 0x7FBFFFFFu, 0x7FFFFFFFu
        ]

    [<Test>]
    let ``atan matches the C99 special cases`` () : unit =
        let doubles =
            atanSpecialCases
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.atan x)

                if actual = expected then
                    None
                else
                    Some $"atan(%.17g{x}): expected bits %016x{expected}, got %016x{actual}"
            )

        let singles =
            atanSingleSpecialCases
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.atanSingle x)

                if actual = expected then
                    None
                else
                    Some
                        $"atanSingle(bits %08x{BitConverter.SingleToUInt32Bits x}): expected bits %08x{expected}, got %08x{actual}"
            )

        doubles @ singles |> reportFailures

    [<Test>]
    let ``the special-case table's pi/2 is the one the oracle rounds`` () : unit =
        // The table gives atan(±infinity) as literal bits; check them against `tanReferencePi`, rounded by the
        // test's own grid, rather than trusting the transcription.
        let double = roundedHalfPi Width.Binary64
        let single = float32 (roundedHalfPi Width.Binary32)

        BitConverter.DoubleToUInt64Bits double |> shouldEqual 0x3FF921FB54442D18UL
        BitConverter.SingleToUInt32Bits single |> shouldEqual 0x3FC90FDBu

        isCorrectlyRoundedIn binary64Layout (tanReferencePi, -(tanReferencePiBits + 1)) (doubleSignAndMagnitude double)
        |> shouldEqual true

        isCorrectlyRoundedIn binary32Layout (tanReferencePi, -(tanReferencePiBits + 1)) (singleSignAndMagnitude single)
        |> shouldEqual true

    [<Test>]
    let ``atan is correctly rounded at 1, at pi/2 and pi as the formats round them, either side of where it leaves its argument, near where it reaches pi/2, and at the largest finite value``
        ()
        : unit
        =
        // From MPFR. Not in the special-case tables, which the host is held to as well: macOS/Arm's `atan` is a ulp
        // out at `Math.PI` and its `atanf` at the largest float32, and glibc 2.40's `atanf` at 2^25.
        let doubles =
            [
                1.0, 0x3FE921FB54442D18UL
                Math.PI / 2.0, 0x3FF00FE987ED02FFUL
                Math.PI, 0x3FF433B8A322DDD3UL
                Math.ScaleB (1.0, -27), 0x3E40000000000000UL
                Math.ScaleB (1.0, -26), 0x3E4FFFFFFFFFFFFFUL
                Math.ScaleB (1.0, 53), 0x3FF921FB54442D18UL
                Double.MaxValue, 0x3FF921FB54442D18UL
            ]
            |> List.collect (fun (x, bits) -> [ x, bits ; -x, bits ^^^ 0x8000000000000000UL ])
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.atan x)

                if actual = expected then
                    None
                else
                    Some $"atan(%.17g{x}): expected bits %016x{expected}, got %016x{actual}"
            )

        let singles =
            [
                1.0f, 0x3F490FDBu
                MathF.PI / 2.0f, 0x3F807F4Cu
                MathF.PI, 0x3FA19DC5u
                MathF.ScaleB (1.0f, -12), 0x39800000u
                MathF.ScaleB (1.0f, -11), 0x39FFFFFFu
                MathF.ScaleB (1.0f, 24), 0x3FC90FDAu
                MathF.ScaleB (1.0f, 25), 0x3FC90FDAu
                Single.MaxValue, 0x3FC90FDBu
            ]
            |> List.collect (fun (x, bits) -> [ x, bits ; -x, bits ^^^ 0x8000_0000u ])
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.atanSingle x)

                if actual = expected then
                    None
                else
                    Some
                        $"atanSingle(bits %08x{BitConverter.SingleToUInt32Bits x}): expected bits %08x{expected}, got %08x{actual}"
            )

        doubles @ singles |> reportFailures

    [<Test>]
    let ``atanSingle rounds once at the one float32 where narrowing the correctly rounded double atan is wrong``
        ()
        : unit
        =
        // An exhaustive MPFR search of the positive float32s found exactly one argument, `0x1.1ad646p-4`, whose atan
        // correctly rounded to binary64 is `0x1.1a6385p-4`, a binary32 midpoint; the real value is just above it, so
        // the correctly rounded float32 is `0x1.1a6386p-4`, but narrowing the double breaks the tie to the even
        // `0x1.1a6384p-4`. It is the only float32 at which that double rounding goes wrong.
        let x = BitConverter.UInt32BitsToSingle 0x3D8D6B23u
        let narrowed = float32 (BitConverter.UInt64BitsToDouble 0x3FB1A63850000000UL)

        if BitConverter.SingleToUInt32Bits narrowed <> 0x3D8D31C2u then
            failwith $"narrowing the double midpoint gave bits %08x{BitConverter.SingleToUInt32Bits narrowed}"

        [ x, 0x3D8D31C3u, 0x3FB1A63850000000UL ; -x, 0xBD8D31C3u, 0xBFB1A63850000000UL ]
        |> List.collect (fun (x, expectedSingle, expectedDouble) ->
            let single = BitConverter.SingleToUInt32Bits (DeterministicMath.atanSingle x)
            let double = BitConverter.DoubleToUInt64Bits (DeterministicMath.atan (float x))

            [
                if single <> expectedSingle then
                    $"atanSingle(%.9g{x}): expected bits %08x{expectedSingle}, got %08x{single}"
                if double <> expectedDouble then
                    $"atan(%.9g{x}): expected bits %016x{expectedDouble}, got %016x{double}"
                if
                    not (
                        isCorrectlyRoundedAtanIn
                            binary32Layout
                            (float x)
                            (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expectedSingle))
                    )
                then
                    $"the oracle rejects atanSingle(%.9g{x}) = bits %08x{expectedSingle}"
                if
                    not (
                        isCorrectlyRoundedAtanIn
                            binary64Layout
                            (float x)
                            (doubleSignAndMagnitude (BitConverter.UInt64BitsToDouble expectedDouble))
                    )
                then
                    $"the oracle rejects atan(%.9g{x}) = bits %016x{expectedDouble}"
            ]
        )
        |> reportFailures


    /// Where a host libm may answer a row of `atanSpecialCases` other than as PawPrint does, as (x bits, permitted
    /// host bits): nowhere. glibc 2.40 and 2.44 on x86-64 and macOS/Arm all give every row exactly, NaNs included,
    /// measured.
    let private atanHostAlternatives : Map<uint64, uint64> = Map.empty

    /// `atanHostAlternatives` for `atanSingleSpecialCases`.
    let private atanSingleHostAlternatives : Map<uint32, uint32> =
        [
            // macOS/Arm's `atanf` rounds pi/2 down, a ulp below the correctly rounded `0x3FC90FDB`, at either
            // infinity (and at the largest finite value). glibc 2.40 and 2.44 give it correctly. Measured.
            BitConverter.SingleToUInt32Bits infinityf, 0x3FC90FDAu
            BitConverter.SingleToUInt32Bits -infinityf, 0xBFC90FDAu
        ]
        |> Map.ofList

    [<Test>]
    let ``the host agrees about the atan special cases`` () : unit =
        let doubles =
            atanSpecialCases
            |> List.map (fun (x, expected) ->
                BitConverter.DoubleToUInt64Bits x, expected, BitConverter.DoubleToUInt64Bits (Math.Atan x)
            )
            |> hostSpecialCaseFailures "Math.Atan" atanHostAlternatives (sprintf "%016x")

        let singles =
            atanSingleSpecialCases
            |> List.map (fun (x, expected) ->
                BitConverter.SingleToUInt32Bits x, expected, BitConverter.SingleToUInt32Bits (MathF.Atan x)
            )
            |> hostSpecialCaseFailures "MathF.Atan" atanSingleHostAlternatives (sprintf "%08x")

        doubles @ singles |> reportFailures

    [<Test>]
    let ``atanSingle returns every NaN quieted, with its sign and payload`` () : unit =
        let property (bits : uint32) : bool =
            BitConverter.SingleToUInt32Bits (DeterministicMath.atanSingle (BitConverter.UInt32BitsToSingle bits)) = (bits
                                                                                                                     ||| 0x0040_0000u)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSingleNaNBits) property)

    /// `(sin m, cos m)` with `bits` fractional bits, for a dyadic `m = n * 2^e` with `|m|` at most 4 and `e > -bits`.
    /// Up to 2 in magnitude it is `referenceSinCosOfDyadic` of `|m|`; above, the same of `|m| / 2`, doubled by
    /// `sin 2h = 2 sin h cos h` and `cos 2h = cos^2 h - sin^2 h`, each truncated once. Then `sin` takes the sign of
    /// `m`, `cos` being even. The half angle's sine and cosine are each off by under 2^-(bits - 10) and at most 1 in
    /// magnitude, so the doubled ones are off by under 2^-(bits - 12).
    let private referenceSinCosOfSignedDyadic (bits : int) (n : BigInteger, e : int) : BigInteger * BigInteger =
        let magnitude = BigInteger.Abs n

        if compareDyadic (magnitude, e) (BigInteger 4, 0) > 0 then
            failwith $"referenceSinCosOfSignedDyadic: %O{n} * 2^%d{e} is above 4 in magnitude"

        let sine, cosine =
            if compareDyadic (magnitude, e) (BigInteger 2, 0) <= 0 then
                referenceSinCosOfDyadic bits (magnitude, e)
            else
                let s, c = referenceSinCosOfDyadic bits (magnitude, e - 1)
                (BigInteger 2 * s * c) >>> bits, (c * c - s * s) >>> bits

        (if n.Sign < 0 then -sine else sine), cosine

    /// The sign of `m - k pi/2`, for a dyadic `m = n * 2^e` with `e >= -(tanReferencePiBits + 1)` and an integer `k`
    /// of at most 4 in magnitude, by `tanReferencePi`. Fails rather than guessing when they are within 2^-2500 of each
    /// other, which for a non-zero `k` no value or midpoint of either format is, pi being irrational and the
    /// reference good to 2^-2583.
    let private compareWithQuarterTurns (n : BigInteger, e : int) (k : int) : int =
        if k = 0 then
            n.Sign
        else

        let difference =
            (n <<< (e + tanReferencePiBits + 1)) - BigInteger k * tanReferencePi

        if BigInteger.Abs difference <= (BigInteger.One <<< 100) then
            failwith $"compareWithQuarterTurns: %O{n} * 2^%d{e} is too near %d{k} pi/2 for the reference to decide"

        difference.Sign

    /// The fractional bits the atan2 oracle works to against a midpoint `m`: 1400, and three more for each octave `|m|`
    /// lies below 1. The three are for the angle whose ratio `y / x` is `m` itself, which happens for a tiny `m`, a
    /// subnormal midpoint with a short significand: then `atan(y / x)` lies only about `m^3 / 3` below `m`.
    let private atan2OracleBits (n : BigInteger, e : int) : int =
        let floorLog2 = int ((BigInteger.Abs n).GetBitLength ()) - 1 + e
        1400 + 3 * max 0 -floorLog2

    /// The sign of `θ - m`, where `θ = atan2(y, x)` for finite non-zero doubles `y` and `x` and `m = n * 2^e` is a
    /// dyadic with `e >= -1100`. `θ` lies strictly inside the open quadrant the signs of `y` and `x` name, so an `m`
    /// outside it is decided against the quadrant's ends by `compareWithQuarterTurns`. Inside, `|θ - m| < pi/2`, so
    /// the sign is that of `sin(θ - m)`, and `y cos m - x sin m` is `ρ sin(θ - m)` with `ρ = sqrt(x^2 + y^2)`, so it is
    /// the sign of that: `referenceSinCosOfSignedDyadic` gives it at `atan2OracleBits m` places, exactly in `x` and
    /// `y`, off by under `(|x| + |y|) 2^-(bits - 12)`. Fails rather than guessing when that is within
    /// `(|x| + |y|) 2^-(bits - 112)` of zero. Computes no arctangent.
    let private compareAtan2With (y : float) (x : float) (n : BigInteger, e : int) : int =
        // The quadrant's ends, in quarter-turns.
        let lower, upper =
            match Double.IsNegative y, Double.IsNegative x with
            | false, false -> 0, 1
            | false, true -> 1, 2
            | true, true -> -2, -1
            | true, false -> -1, 0

        if compareWithQuarterTurns (n, e) lower <= 0 then
            1
        elif compareWithQuarterTurns (n, e) upper >= 0 then
            -1
        else

        let bits = atan2OracleBits (n, e)
        let sine, cosine = referenceSinCosOfSignedDyadic bits (n, e)
        let yMantissa, yExponent = DeterministicMath.decompose y
        let xMantissa, xExponent = DeterministicMath.decompose x
        let common = min yExponent xExponent
        let yScaled = yMantissa <<< (yExponent - common)
        let xScaled = xMantissa <<< (xExponent - common)
        let difference = yScaled * cosine - xScaled * sine

        if
            BigInteger.Abs difference
            <= ((BigInteger.Abs yScaled + BigInteger.Abs xScaled) <<< 112)
        then
            failwith
                $"compareAtan2With: atan2(%.17g{y}, %.17g{x}) is too near %O{n} * 2^%d{e} for the reference to decide; the gap is under 2^-%d{bits - 112} relative"

        difference.Sign

    /// `atan2(y, x)` as `k pi/4`, for neither argument a NaN and one a zero or an infinity, as C17 F.10.1.4 gives it;
    /// `None` when both are finite and non-zero. A result of `k = 0` is a zero with the sign of `y`.
    let private atan2EighthTurns (y : float) (x : float) : int option =
        let sign = if Double.IsNegative y then -1 else 1

        if y = 0.0 then
            // atan2(±0, x) is ±pi for x < 0 or x = -0, and ±0 for x > 0 or x = +0.
            Some (if Double.IsNegative x then 4 * sign else 0)
        elif x = 0.0 then
            // atan2(y, ±0) is ±pi/2 for y of either sign, infinities included.
            Some (2 * sign)
        elif Double.IsInfinity y then
            // atan2(±infinity, x) is ±pi/2 for finite x, ±3pi/4 for x = -infinity and ±pi/4 for x = +infinity.
            if not (Double.IsInfinity x) then Some (2 * sign)
            elif Double.IsNegative x then Some (3 * sign)
            else Some sign
        elif Double.IsInfinity x then
            // atan2(±y, -infinity) is ±pi and atan2(±y, +infinity) is ±0, for finite y > 0.
            Some (if Double.IsNegative x then 4 * sign else 0)
        else
            None

    /// Whether the value of `layout` with sign `isNegative` and magnitude bit pattern `magnitudeBits` is `atan2(y, x)`
    /// rounded to nearest, for non-NaN doubles `y` and `x`. Decided without computing any arctangent. With an argument
    /// a zero or an infinity the angle is `atan2EighthTurns`'s multiple of pi/4, rounded by `isCorrectlyRoundedIn` from
    /// `tanReferencePi`. Otherwise the angle has the sign of `y`, a zero result's included, and is increasing along the
    /// reals, so the value claimed is the nearest exactly when the angle lies between the midpoints it makes with its
    /// neighbours, which `gridValue` and `midpointDyadic` form exactly and `compareAtan2With` places.
    ///
    /// No tie can occur, so the bracketing is strict. A midpoint is a non-zero rational `q`. Were the angle `q`, then
    /// `tan q` would be `y / x`, rational, which for a non-zero rational `q` it is not: `e^(2iq)` is transcendental by
    /// Lindemann–Weierstrass, and a rational `tan q = t` would make it `(1 + it) / (1 - it)`, which is algebraic.
    let private isCorrectlyRoundedAtan2In
        (layout : BinaryLayout)
        (y : float)
        (x : float)
        (isNegative : bool, magnitudeBits : BigInteger)
        : bool
        =
        if
            Double.IsNaN y
            || Double.IsNaN x
            || magnitudeBits.Sign < 0
            || magnitudeBits > infinityBits layout
        then
            false
        else

        match atan2EighthTurns y x with
        | Some 0 -> magnitudeBits.IsZero && isNegative = Double.IsNegative y
        | Some k ->
            isCorrectlyRoundedIn
                layout
                (BigInteger k * tanReferencePi, -(tanReferencePiBits + 2))
                (isNegative, magnitudeBits)
        | None ->

        if magnitudeBits.IsZero && isNegative <> Double.IsNegative y then
            false
        else

        let claimed = isNegative, magnitudeBits
        let here = signedGridValue layout claimed
        let below, above = signedNeighbours layout claimed

        let aboveLowerMidpoint =
            match below with
            | None -> true
            | Some neighbour -> compareAtan2With y x (midpointDyadic (signedGridValue layout neighbour) here) > 0

        aboveLowerMidpoint
        && (
            match above with
            | None -> true
            | Some neighbour -> compareAtan2With y x (midpointDyadic here (signedGridValue layout neighbour)) < 0
        )

    /// PawPrint's `atan2(y, x)` at `width`, as a sign and a magnitude bit pattern. At `Binary32`, `y` and `x` must be
    /// float32 values.
    let private pawPrintAtan2 (width : Width) (y : float) (x : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (DeterministicMath.atan2 y x)
        | Width.Binary32 -> singleSignAndMagnitude (DeterministicMath.atan2Single (asSingle y) (asSingle x))

    /// The host's `Math.Atan2` or `MathF.Atan2`, as `pawPrintAtan2`.
    let private hostAtan2 (width : Width) (y : float) (x : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (Math.Atan2 (y, x))
        | Width.Binary32 -> singleSignAndMagnitude (MathF.Atan2 (asSingle y, asSingle x))

    /// `floor(log2 |x|)` for a finite non-zero `x`.
    let private floorLog2 (x : float) : int =
        let mantissa, exponent = DeterministicMath.decompose (abs x)
        int (mantissa.GetBitLength ()) - 1 + exponent

    /// How far apart the magnitudes of `atan2`'s finite non-zero arguments lie, by
    /// `D = floor(log2 |y|) - floor(log2 |x|)`, so that `|y / x|` is in `(2^(D - 1), 2^(D + 1))`, for a result of a
    /// format with `p` significand bits, smallest subnormal `2^u` and smallest normal `2^(1 - bias)`. With `x` positive
    /// ("on the right") the angle is `atan |y / x|` with the sign of `y`, and with `x` negative ("on the left")
    /// `pi - atan |y / x|`.
    [<RequireQualifiedAccess>]
    type private Atan2Ratio =
        /// `D <= u - 2`: on the right the angle is under half the smallest subnormal, and rounds to a zero; on the
        /// left it rounds to `±pi`.
        | Underflow
        /// `D` in `[u - 1, -bias]`: on the right the angle is around the subnormals.
        | Subnormal
        /// `D` in `[1 - bias, -(p + 4)]`: on the right the angle is `y / x` to far under an ulp, and on the left it
        /// rounds to `±pi`.
        | Tiny
        /// `D` in `[-(p + 3), -(p - 3)]`: on the left, straddles where the angle first rounds to something other
        /// than `±pi`.
        | NearUlpOfPi
        /// `D` in `[-(p - 4), -(p/2 + 3)]`.
        | BelowHalfPrecision
        /// `D` in `[-(p/2 + 2), -(p/2 - 3)]`: on the right, straddles where `atan |y / x|` first rounds to something
        /// other than `|y / x|`.
        | LeavingFirstTerm
        /// `D` in `[-(p/2 - 4), -2]`.
        | Small
        /// `D` in `[-1, 1]`: around `|y| = |x|`, where the angle is `±pi/4` or `±3pi/4`.
        | NearOne
        /// `D` in `[2, p - 4]`.
        | Large
        /// `D` in `[p - 3, p + 3]`: straddles where the angle first rounds to `±pi/2`, from either side.
        | NearSaturation
        /// `D >= p + 4`: the angle rounds to `±pi/2`.
        | Saturated

    /// Each `Atan2Ratio` at `width` with the least and greatest `D` it holds; together they cover every `D` two finite
    /// non-zero values of the width can make.
    let private atan2RatioBands (width : Width) : (Atan2Ratio * int * int) list =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let p = layout.FractionBits + 1
        let u = 1 - bias - layout.FractionBits
        let widest = bias - u

        [
            Atan2Ratio.Underflow, -widest, u - 2
            Atan2Ratio.Subnormal, u - 1, -bias
            Atan2Ratio.Tiny, 1 - bias, -(p + 4)
            Atan2Ratio.NearUlpOfPi, -(p + 3), -(p - 3)
            Atan2Ratio.BelowHalfPrecision, -(p - 4), -(p / 2 + 3)
            Atan2Ratio.LeavingFirstTerm, -(p / 2 + 2), -(p / 2 - 3)
            Atan2Ratio.Small, -(p / 2 - 4), -2
            Atan2Ratio.NearOne, -1, 1
            Atan2Ratio.Large, 2, p - 4
            Atan2Ratio.NearSaturation, p - 3, p + 3
            Atan2Ratio.Saturated, p + 4, widest
        ]

    /// What a pair of finite non-zero `atan2` arguments exercises: its `Atan2Ratio` and the sign of `x`, and whether
    /// either argument is a subnormal of the width.
    [<RequireQualifiedAccess>]
    type private Atan2Case =
        | Ratio of Atan2Ratio * xIsNegative : bool
        | SubnormalY
        | SubnormalX

    let private everyAtan2Case (width : Width) : Atan2Case list =
        [
            for ratio, _, _ in atan2RatioBands width do
                Atan2Case.Ratio (ratio, false)
                Atan2Case.Ratio (ratio, true)
            Atan2Case.SubnormalY
            Atan2Case.SubnormalX
        ]

    let private classifyAtan2Arguments (width : Width) (y : float) (x : float) : Atan2Case list =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let d = floorLog2 y - floorLog2 x

        let ratio =
            atan2RatioBands width
            |> List.find (fun (_, least, greatest) -> least <= d && d <= greatest)
            |> fun (ratio, _, _) -> ratio

        [
            Atan2Case.Ratio (ratio, Double.IsNegative x)
            if floorLog2 y < 1 - bias then
                Atan2Case.SubnormalY
            if floorLog2 x < 1 - bias then
                Atan2Case.SubnormalX
        ]

    /// A positive value of `width` with `floor(log2)` equal to `e`, which may be a subnormal's, and uniformly random
    /// significand bits below its leading one.
    let private genValueWithFloorLog2 (width : Width) (e : int) : Gen<float> =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let lowBits = min layout.FractionBits (e - (1 - bias - layout.FractionBits))

        Gen.choose64 (0L, (1L <<< lowBits) - 1L)
        |> Gen.map (fun low -> nearestOfWidth width ((BigInteger.One <<< lowBits) + BigInteger low, e - lowBits))

    /// Finite non-zero pairs `(y, x)` of values of `width`, of every combination of signs: mostly a uniformly chosen
    /// `Atan2Ratio` with `x`'s exponent uniform over what keeps `y`'s in range, and sometimes a subnormal against any
    /// value, either way round.
    let private genAtan2Arguments (width : Width) : Gen<float * float> =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let u = 1 - bias - layout.FractionBits

        let byRatio =
            gen {
                let! _, least, greatest = Gen.elements (atan2RatioBands width)
                let! d = Gen.choose (least, greatest)
                let! xLog = Gen.choose (max u (u - d), min bias (bias - d))
                let! x = genValueWithFloorLog2 width xLog
                let! y = genValueWithFloorLog2 width (xLog + d)
                return y, x
            }

        let withSubnormal =
            gen {
                let! subnormal = Gen.choose (u, -bias) |> Gen.bind (genValueWithFloorLog2 width)
                let! other = Gen.choose (u, bias) |> Gen.bind (genValueWithFloorLog2 width)
                let! subnormalIsY = Gen.elements [ false ; true ]
                return if subnormalIsY then subnormal, other else other, subnormal
            }

        gen {
            let! y, x = Gen.frequency [ 6, byRatio ; 1, withSubnormal ]
            let! yIsNegative = Gen.elements [ false ; true ]
            let! xIsNegative = Gen.elements [ false ; true ]
            return (if yIsNegative then -y else y), (if xIsNegative then -x else x)
        }

    /// The pair `(h, k)` of positive integers below `bound` whose ratio `h / k` is the last convergent of the continued
    /// fraction of `numerator / denominator` (both positive) with both terms below `bound`: as near it as any such ratio
    /// with a smaller denominator. `(1, 1)` if there is none.
    let private bestRatioBelow
        (bound : BigInteger)
        (numerator : BigInteger)
        (denominator : BigInteger)
        : BigInteger * BigInteger
        =
        let mutable a = numerator
        let mutable b = denominator
        // h_{j-1}, h_{j-2}, k_{j-1}, k_{j-2}
        let mutable h1 = BigInteger.One
        let mutable h2 = BigInteger.Zero
        let mutable k1 = BigInteger.Zero
        let mutable k2 = BigInteger.One
        let mutable best = BigInteger.One, BigInteger.One
        let mutable fits = true

        while fits && not b.IsZero do
            let q = a / b
            let h = q * h1 + h2
            let k = q * k1 + k2

            if h >= bound || k >= bound then
                fits <- false
            else
                if h.Sign > 0 then
                    best <- h, k

                h2 <- h1
                h1 <- h
                k2 <- k1
                k1 <- k
                let r = a - q * b
                a <- b
                b <- r

        best

    /// Finite non-zero pairs `(y, x)` of values of `width` whose angle is unusually near a midpoint `M` of the width:
    /// `M` is drawn from the midpoints in (0, pi) above 2^-30, and `|y / x|` is `h / k * 2^-n`, where `2^n` brings
    /// `|tan M|` into (1/2, 2) and `h / k` is the continued fraction convergent of that with `h` and `k` under 2^p, so
    /// that the angle is within about 2^-2p of `M`; `x` is `k` at a random scale, negative when `M` is past pi/2, and
    /// `y` of either sign. `tan M` is the oracle's own `referenceSinCosOfSignedDyadic`, at 400 places, which only
    /// places the pairs and never judges an answer.
    let private genAtan2NearMidpoint (width : Width) : Gen<float * float> =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let p = layout.FractionBits + 1
        let u = 1 - bias - layout.FractionBits
        let bound = BigInteger.One <<< p

        gen {
            // M = (2j + 1) 2^(e - p) with 2j + 1 in [2^p, 2^(p+1)), so in [2^e, 2^(e + 1)).
            let! e = Gen.choose (-30, 1)
            let! j = Gen.choose64 (1L <<< (p - 1), (1L <<< p) - 1L)
            let odd = BigInteger (2L * j + 1L)

            // Below pi: halving a midpoint of [2, 4) gives one of [1, 2).
            let midpoint =
                if compareWithQuarterTurns (odd, e - p) 2 >= 0 then
                    odd, e - p - 1
                else
                    odd, e - p

            let sine, cosine = referenceSinCosOfSignedDyadic 400 midpoint
            // Without the normalisation, a `tan M` below 2^-p has no convergent with `k` under 2^p at all.
            let n = int (cosine.GetBitLength ()) - int (sine.GetBitLength ())
            let numerator = BigInteger.Abs sine <<< max n 0
            let denominator = BigInteger.Abs cosine <<< max -n 0
            let h, k = bestRatioBelow bound numerator denominator

            // A convergent is within 1 / (k k') of the ratio it approximates, where the next denominator k' is at
            // least 2^(p-1) since the next numerator is at least 2^p and the ratio is under 2.
            if (BigInteger.Abs (h * denominator - k * numerator) <<< (p - 2)) >= k * numerator then
                failwith
                    $"genAtan2NearMidpoint: %O{h} / %O{k} is no convergent of %O{numerator} / %O{denominator} within 2^-%d{p - 2}"

            // A scale that keeps both `h 2^(s - n)` and `k 2^s` exact and finite.
            let! s = Gen.choose (u + max n 0, bias + 1 - p + min n 0)
            let! yIsNegative = Gen.elements [ false ; true ]
            let y = nearestOfWidth width (h, s - n)
            let x = nearestOfWidth width (k, s)

            return (if yIsNegative then -y else y), (if cosine.Sign < 0 then -x else x)
        }

    let private atan2Config : Config = Config.QuickThrowOnFailure.WithMaxTest 1500

    let private checkAtan2IsCorrectlyRounded (width : Width) : unit =
        let layout = layoutOfWidth width

        let property (cover : Atan2Case -> unit) (y : float, x : float) : bool =
            classifyAtan2Arguments width y x |> List.iter cover
            isCorrectlyRoundedAtan2In layout y x (pawPrintAtan2 width y x)

        let coverage =
            CoverageSample.check atan2Config (Arb.fromGen (genAtan2Arguments width)) property

        requireCoverage coverage (everyAtan2Case width |> List.map (fun case -> case, 25))

    [<Test>]
    let ``atan2 is correctly rounded`` () : unit =
        checkAtan2IsCorrectlyRounded Width.Binary64

    [<Test>]
    let ``atan2Single is correctly rounded`` () : unit =
        checkAtan2IsCorrectlyRounded Width.Binary32

    [<Test>]
    let ``atan2 is correctly rounded where the angle is nearest a midpoint, at both widths`` () : unit =
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let layout = layoutOfWidth width

            let property (y : float, x : float) : bool =
                isCorrectlyRoundedAtan2In layout y x (pawPrintAtan2 width y x)

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genAtan2NearMidpoint width)) property)

    /// Pairs of `width` that a random draw is unlikely to produce, each in all four sign combinations: every pair from the
    /// ends of the range and the values near 1; a power of two against 1 and 1 against a power of two, for the powers
    /// at the ends of the range, about the smallest normal, and within `p + 8` octaves of 1; the near-diagonal; and the
    /// odd multiples of the smallest subnormal over 2, 4 and 8, whose exact ratios are subnormal midpoints.
    let private atan2BoundaryArguments (width : Width) : (float * float) list =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let p = layout.FractionBits + 1
        let u = 1 - bias - layout.FractionBits

        let epsilon, minNormal, maxValue =
            match width with
            | Width.Binary64 -> Double.Epsilon, Math.ScaleB (1.0, -1022), Double.MaxValue
            | Width.Binary32 -> float Single.Epsilon, Math.ScaleB (1.0, -126), float Single.MaxValue

        let magnitudes =
            [
                epsilon
                3.0 * epsilon
                stepPattern width -1 minNormal
                minNormal
                0.5
                stepPattern width -1 1.0
                1.0
                stepPattern width 1 1.0
                2.0
                stepPattern width -1 maxValue
                maxValue
            ]

        let corners =
            [
                for a in magnitudes do
                    for b in magnitudes do
                        a, b
            ]

        let powers =
            [ u .. u + 3 ]
            @ [ -bias - 2 .. 2 - bias ]
            @ [ -(p + 8) .. p + 8 ]
            @ [ bias - 3 .. bias ]
            |> List.collect (fun i ->
                let power = nearestOfWidth width (BigInteger.One, i)
                [ power, 1.0 ; 1.0, power ]
            )

        let diagonal =
            [ -4 .. 4 ] |> List.map (fun steps -> stepPattern width steps 1.0, 1.0)

        let subnormalMidpoints =
            [
                for j in 0..8 do
                    for k in 1..3 do
                        float (2 * j + 1) * epsilon, Math.ScaleB (1.0, k)
            ]

        corners @ powers @ diagonal @ subnormalMidpoints
        |> List.collect (fun (y, x) -> [ y, x ; -y, x ; y, -x ; -y, -x ])
        |> List.distinct

    [<Test>]
    let ``atan2 is correctly rounded at the ends of the range, at powers of two, near the diagonal and where the ratio is a subnormal midpoint``
        ()
        : unit
        =
        [ Width.Binary64 ; Width.Binary32 ]
        |> List.collect (fun width ->
            let layout = layoutOfWidth width

            atan2BoundaryArguments width
            |> List.choose (fun (y, x) ->
                let actual = pawPrintAtan2 width y x

                if isCorrectlyRoundedAtan2In layout y x actual then
                    None
                else
                    Some
                        $"%A{width} atan2(%.17g{y}, %.17g{x}) gave sign %b{fst actual} and magnitude bits %O{snd actual}, which is not correctly rounded"
            )
        )
        |> reportFailures

    [<Test>]
    let ``the atan2 oracle rejects the neighbours of the right answer`` () : unit =
        // `isCorrectlyRoundedAtan2In` is what every other atan2 test leans on, so check it is not vacuous: of a correctly
        // rounded answer, the patterns either side of it in the order of the reals, and its negation, it accepts
        // exactly the answer. Next to a zero answer the neighbours are the smallest subnormals of either sign, and the
        // negation is the other zero.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let layout = layoutOfWidth width

            let property (y : float, x : float) : bool =
                let answer = pawPrintAtan2 width y x
                let below, above = signedNeighbours layout answer

                let wrong =
                    [
                        yield! Option.toList below
                        yield! Option.toList above
                        yield not (fst answer), snd answer
                    ]

                isCorrectlyRoundedAtan2In layout y x answer
                && wrong
                   |> List.forall (fun wrong -> not (isCorrectlyRoundedAtan2In layout y x wrong))

            Check.One (
                propertyConfig,
                Prop.forAll (Arb.fromGen (Gen.oneof [ genAtan2Arguments width ; genAtan2NearMidpoint width ])) property
            )

    [<Test>]
    let ``atan2 is odd in y, bit for bit, at both widths`` () : unit =
        // atan2(-y, x) = -atan2(y, x) for every x, and rounding to nearest is symmetric, so the sign of the result is
        // the only bit `-y` may change; C17 F.10.1.4 states it for its own cases too.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (y : float, x : float) : bool =
                let isNegative, magnitudeBits = pawPrintAtan2 width y x
                pawPrintAtan2 width -y x = (not isNegative, magnitudeBits)

            Check.One (
                propertyConfig,
                Prop.forAll (Arb.fromGen (Gen.oneof [ genAtan2Arguments width ; genAtan2NearMidpoint width ])) property
            )

    /// `v * 2^k` for a value `v` of `width`, when that is itself a value of the width: no bit lost to the subnormals and
    /// no overflow.
    let private scaleExactly (width : Width) (k : int) (v : float) : float option =
        let mantissa, exponent = DeterministicMath.decompose v
        let scaled = nearestOfWidth width (BigInteger.Abs mantissa, exponent + k)

        if
            Double.IsFinite scaled
            && compareDyadic (DeterministicMath.decompose scaled) (BigInteger.Abs mantissa, exponent + k) = 0
        then
            Some (if mantissa.Sign < 0 then -scaled else scaled)
        else
            None

    [<Test>]
    let ``atan2 depends on its arguments only through their ratio and signs, bit for bit, at both widths`` () : unit =
        // The angle of (2^k x, 2^k y) is the angle of (x, y), so where scaling both by 2^k is exact the answer may not
        // change in any bit. This holds across the subnormals and across the regions the implementation splits on.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let reach =
                match width with
                | Width.Binary64 -> 1100
                | Width.Binary32 -> 160

            let property ((y : float, x : float), k : int) : bool =
                match scaleExactly width k y, scaleExactly width k x with
                | Some scaledY, Some scaledX -> pawPrintAtan2 width scaledY scaledX = pawPrintAtan2 width y x
                | _ -> true

            Check.One (
                propertyConfig,
                Prop.forAll
                    (Arb.fromGen (
                        Gen.zip
                            (Gen.oneof [ genAtan2Arguments width ; genAtan2NearMidpoint width ])
                            (Gen.choose (-reach, reach))
                    ))
                    property
            )

    /// pi rounded to `width`, from `tanReferencePi`.
    let private roundedPi (width : Width) : float =
        nearestOfWidth width (tanReferencePi, -tanReferencePiBits)

    [<Test>]
    let ``atan2 has the sign of y and stays in its half-plane, at both widths`` () : unit =
        // For finite non-zero arguments the angle has the sign of `y`, a zero result's included; its magnitude is at
        // most pi/2 when `x` is positive and at least pi/2 when it is negative, and never above pi; and pi/2 and pi
        // rounded are values of the format, so rounding cannot take the answer past them.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let halfPi = BigInteger (magnitudePatternOf width (roundedHalfPi width))
            let pi = BigInteger (magnitudePatternOf width (roundedPi width))

            let property (y : float, x : float) : bool =
                let isNegative, magnitudeBits = pawPrintAtan2 width y x

                isNegative = Double.IsNegative y
                && magnitudeBits <= pi
                && (if Double.IsNegative x then
                        magnitudeBits >= halfPi
                    else
                        magnitudeBits <= halfPi)

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genAtan2Arguments width)) property)

    [<Test>]
    let ``atan2 is monotone in each argument, at both widths`` () : unit =
        // For a fixed `x > 0` the angle increases with `y`, through zero; for a fixed `y` it decreases with `x` when `y`
        // is positive and increases with it when `y` is negative, through `x = ±0` where it is ±pi/2. Correct rounding
        // of a monotone function is monotone the same way. Each draw checks a pair of `y` and a pair of `x`.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property ((y1 : float, x1 : float), (y2 : float, x2 : float)) : bool =
                let angle (y : float) (x : float) : BigInteger =
                    orderedPattern (pawPrintAtan2 width y x)

                let yLow, yHigh = if y1 <= y2 then y1, y2 else y2, y1
                let xLow, xHigh = if x1 <= x2 then x1, x2 else x2, x1
                let inY = angle yLow (abs x1) <= angle yHigh (abs x1)

                let inX =
                    if Double.IsNegative y1 then
                        angle y1 xLow <= angle y1 xHigh
                    else
                        angle y1 xLow >= angle y1 xHigh

                inY && inX

            Check.One (
                propertyConfig,
                Prop.forAll (Arb.fromGen (Gen.zip (genAtan2Arguments width) (genAtan2Arguments width))) property
            )

    [<Test>]
    let ``atan2 agrees with the host libm to within one ulp, at both widths`` () : unit =
        // A sanity check rather than a specification: where the two disagree it is PawPrint that is right, as
        // `atan2 is correctly rounded` asserts. Measured against MPFR, on six million pairs of doubles drawn from ranges
        // like `genAtan2Arguments`'s, and on uniformly random pairs of float32 bit patterns (four billion for each glibc,
        // 200 million for macOS/Arm), no libm was ever more than one ulp out.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (y : float, x : float) : bool =
                BigInteger.Abs (orderedPattern (pawPrintAtan2 width y x) - orderedPattern (hostAtan2 width y x))
                <= BigInteger.One

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genAtan2Arguments width)) property)

    [<Test>]
    let ``atan2 is a pure function of its arguments`` () : unit =
        let property (y : float, x : float) : bool =
            let singleY = float (float32 y)
            let singleX = float (float32 x)

            pawPrintAtan2 Width.Binary64 y x = pawPrintAtan2 Width.Binary64 y x
            && pawPrintAtan2 Width.Binary32 singleY singleX = pawPrintAtan2 Width.Binary32 singleY singleX

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (Gen.zip genFiniteDouble genFiniteDouble)) property)

    /// The IEEE 754-2019 / C17 F.10.1.4 `atan2` special cases at binary64, as (y, x, expected bits).
    let private atan2SpecialCases : (float * float * uint64) list =
        let ofBits (bits : uint64) : float = BitConverter.UInt64BitsToDouble bits
        let pi = 0x400921FB54442D18UL
        let halfPi = 0x3FF921FB54442D18UL
        let quarterPi = 0x3FE921FB54442D18UL
        let threeQuarterPi = 0x4002D97C7F3321D2UL
        let negative = 0x8000000000000000UL

        [
            // atan2(±0, x) is ±0 for x > 0 or x = +0, and ±pi for x < 0 or x = -0: the sign of a zero `x` decides.
            0.0, 0.0, 0x0000000000000000UL
            -0.0, 0.0, negative
            0.0, -0.0, pi
            -0.0, -0.0, pi ||| negative
            0.0, 1.0, 0x0000000000000000UL
            -0.0, 1.0, negative
            0.0, -1.0, pi
            -0.0, -1.0, pi ||| negative
            0.0, infinity, 0x0000000000000000UL
            -0.0, infinity, negative
            0.0, -infinity, pi
            -0.0, -infinity, pi ||| negative
            0.0, Double.Epsilon, 0x0000000000000000UL
            -0.0, -Double.Epsilon, pi ||| negative
            // atan2(y, ±0) is ±pi/2 with the sign of y, for y non-zero, infinities included.
            1.0, 0.0, halfPi
            1.0, -0.0, halfPi
            -1.0, 0.0, halfPi ||| negative
            -1.0, -0.0, halfPi ||| negative
            Double.Epsilon, -0.0, halfPi
            infinity, 0.0, halfPi
            -infinity, -0.0, halfPi ||| negative
            // atan2(±y, -infinity) is ±pi and atan2(±y, +infinity) is ±0, for finite y > 0.
            1.0, -infinity, pi
            -1.0, -infinity, pi ||| negative
            1.0, infinity, 0x0000000000000000UL
            -1.0, infinity, negative
            Double.MaxValue, -infinity, pi
            -Double.Epsilon, infinity, negative
            // atan2(±infinity, x) is ±pi/2 for finite x.
            infinity, 1.0, halfPi
            infinity, -1.0, halfPi
            -infinity, Double.MaxValue, halfPi ||| negative
            -infinity, -Double.Epsilon, halfPi ||| negative
            // atan2(±infinity, -infinity) is ±3pi/4 and atan2(±infinity, +infinity) is ±pi/4.
            infinity, -infinity, threeQuarterPi
            -infinity, -infinity, threeQuarterPi ||| negative
            infinity, infinity, quarterPi
            -infinity, infinity, quarterPi ||| negative
            // A NaN argument propagates with its payload and sign, quieted if it was signalling, whatever the other
            // argument, zeros and infinities included. `Double.NaN` is the *negative* quiet NaN.
            nan, 1.0, 0xFFF8000000000000UL
            1.0, nan, 0xFFF8000000000000UL
            ofBits 0x7FF8000000000123UL, 0.0, 0x7FF8000000000123UL
            -0.0, ofBits 0xFFF8000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000123UL, -infinity, 0x7FF8000000000123UL
            infinity, ofBits 0xFFF0000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000001UL, -1.0, 0x7FF8000000000001UL
            // When both are NaNs, the first, `y`, is the one that propagates, whichever is signalling.
            ofBits 0x7FF8000000000123UL, ofBits 0xFFF8000000000456UL, 0x7FF8000000000123UL
            ofBits 0xFFF8000000000456UL, ofBits 0x7FF8000000000123UL, 0xFFF8000000000456UL
            ofBits 0x7FF0000000000123UL, ofBits 0x7FF8000000000456UL, 0x7FF8000000000123UL
            ofBits 0x7FF8000000000123UL, ofBits 0xFFF0000000000456UL, 0x7FF8000000000123UL
            ofBits 0xFFF0000000000123UL, ofBits 0x7FF0000000000456UL, 0xFFF8000000000123UL
        ]

    /// The same cases at binary32, as (y, x, expected bits).
    let private atan2SingleSpecialCases : (float32 * float32 * uint32) list =
        let ofBits (bits : uint32) : float32 = BitConverter.UInt32BitsToSingle bits
        let pi = 0x40490FDBu
        let halfPi = 0x3FC90FDBu
        let quarterPi = 0x3F490FDBu
        let threeQuarterPi = 0x4016CBE4u
        let negative = 0x8000_0000u

        [
            0.0f, 0.0f, 0x00000000u
            -0.0f, 0.0f, negative
            0.0f, -0.0f, pi
            -0.0f, -0.0f, pi ||| negative
            0.0f, 1.0f, 0x00000000u
            -0.0f, 1.0f, negative
            0.0f, -1.0f, pi
            -0.0f, -1.0f, pi ||| negative
            0.0f, infinityf, 0x00000000u
            -0.0f, infinityf, negative
            0.0f, -infinityf, pi
            -0.0f, -infinityf, pi ||| negative
            0.0f, Single.Epsilon, 0x00000000u
            -0.0f, -Single.Epsilon, pi ||| negative
            1.0f, 0.0f, halfPi
            1.0f, -0.0f, halfPi
            -1.0f, 0.0f, halfPi ||| negative
            -1.0f, -0.0f, halfPi ||| negative
            Single.Epsilon, -0.0f, halfPi
            infinityf, 0.0f, halfPi
            -infinityf, -0.0f, halfPi ||| negative
            1.0f, -infinityf, pi
            -1.0f, -infinityf, pi ||| negative
            1.0f, infinityf, 0x00000000u
            -1.0f, infinityf, negative
            Single.MaxValue, -infinityf, pi
            -Single.Epsilon, infinityf, negative
            infinityf, 1.0f, halfPi
            infinityf, -1.0f, halfPi
            -infinityf, Single.MaxValue, halfPi ||| negative
            -infinityf, -Single.Epsilon, halfPi ||| negative
            infinityf, -infinityf, threeQuarterPi
            -infinityf, -infinityf, threeQuarterPi ||| negative
            infinityf, infinityf, quarterPi
            -infinityf, infinityf, quarterPi ||| negative
            nanf, 1.0f, 0xFFC00000u
            1.0f, nanf, 0xFFC00000u
            ofBits 0x7FC00123u, 0.0f, 0x7FC00123u
            -0.0f, ofBits 0xFFC00123u, 0xFFC00123u
            ofBits 0x7F800123u, -infinityf, 0x7FC00123u
            infinityf, ofBits 0xFF800123u, 0xFFC00123u
            ofBits 0x7F800001u, -1.0f, 0x7FC00001u
            ofBits 0x7FBFFFFFu, 1.0f, 0x7FFFFFFFu
            ofBits 0x7FC00123u, ofBits 0xFFC00456u, 0x7FC00123u
            ofBits 0xFFC00456u, ofBits 0x7FC00123u, 0xFFC00456u
            ofBits 0x7F800123u, ofBits 0x7FC00456u, 0x7FC00123u
            ofBits 0x7FC00123u, ofBits 0xFF800456u, 0x7FC00123u
            ofBits 0xFF800123u, ofBits 0x7F800456u, 0xFFC00123u
        ]

    [<Test>]
    let ``atan2 matches the C99 special cases`` () : unit =
        let doubles =
            atan2SpecialCases
            |> List.choose (fun (y, x, expected) ->
                let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.atan2 y x)

                if actual = expected then
                    None
                else
                    Some $"atan2(%.17g{y}, %.17g{x}): expected bits %016x{expected}, got %016x{actual}"
            )

        let singles =
            atan2SingleSpecialCases
            |> List.choose (fun (y, x, expected) ->
                let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.atan2Single y x)

                if actual = expected then
                    None
                else
                    Some
                        $"atan2Single(bits %08x{BitConverter.SingleToUInt32Bits y}, bits %08x{BitConverter.SingleToUInt32Bits x}): expected bits %08x{expected}, got %08x{actual}"
            )

        doubles @ singles |> reportFailures

    [<Test>]
    let ``the atan2 special-case tables agree with the oracle wherever no NaN is involved`` () : unit =
        // The tables give their multiples of pi/4 as literal bits; check every number row against
        // `isCorrectlyRoundedAtan2In`, which rounds `tanReferencePi` by the test's own grid, rather than trusting the
        // transcription.
        let doubles =
            atan2SpecialCases
            |> List.filter (fun (y, x, _) -> not (Double.IsNaN y || Double.IsNaN x))
            |> List.choose (fun (y, x, expected) ->
                if
                    isCorrectlyRoundedAtan2In
                        binary64Layout
                        y
                        x
                        (doubleSignAndMagnitude (BitConverter.UInt64BitsToDouble expected))
                then
                    None
                else
                    Some $"the oracle rejects atan2(%.17g{y}, %.17g{x}) = bits %016x{expected}"
            )

        let singles =
            atan2SingleSpecialCases
            |> List.filter (fun (y, x, _) -> not (Single.IsNaN y || Single.IsNaN x))
            |> List.choose (fun (y, x, expected) ->
                if
                    isCorrectlyRoundedAtan2In
                        binary32Layout
                        (float y)
                        (float x)
                        (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expected))
                then
                    None
                else
                    Some $"the oracle rejects atan2Single(%.9g{y}, %.9g{x}) = bits %08x{expected}"
            )

        doubles @ singles |> reportFailures

    /// A message for each `((y, x), expected, host)` of `cases`, all bit patterns, where the host's answer is neither
    /// `expected` nor the alternative `alternatives` permits at `(y, x)`: `hostSpecialCaseFailures` for a function of
    /// two arguments.
    let private hostSpecialCaseFailuresOfPairs<'bits when 'bits : comparison>
        (name : string)
        (alternatives : Map<'bits * 'bits, 'bits>)
        (format : 'bits -> string)
        (cases : (('bits * 'bits) * 'bits * 'bits) list)
        : string list
        =
        cases
        |> List.choose (fun ((y, x), expected, host) ->
            let permitted =
                match Map.tryFind (y, x) alternatives with
                | None -> [ expected ]
                | Some alternative -> [ expected ; alternative ]

            if List.contains host permitted then
                None
            else
                let permitted = permitted |> List.map format |> String.concat " or "

                Some
                    $"host %s{name}(bits %s{format y}, bits %s{format x}): expected bits %s{permitted}, got %s{format host}"
        )

    /// Where a host libm may answer a row of `atan2SpecialCases` other than as PawPrint does, as ((y bits, x bits),
    /// permitted host bits): where both arguments are NaNs, with the second, `x`, quieted. Measured, glibc's `atan2` on
    /// x86-64, 2.40 and 2.44 alike, always gives `x`; macOS/Arm's gives a signalling `x` when `y` is quiet, and `y`
    /// otherwise. IEEE 754-2019 clause 6.2.3 leaves the choice open.
    let private atan2HostAlternatives : Map<uint64 * uint64, uint64> =
        atan2SpecialCases
        |> List.filter (fun (y, x, _) -> Double.IsNaN y && Double.IsNaN x)
        |> List.map (fun (y, x, _) ->
            (BitConverter.DoubleToUInt64Bits y, BitConverter.DoubleToUInt64Bits x),
            BitConverter.DoubleToUInt64Bits x ||| 0x0008_0000_0000_0000UL
        )
        |> Map.ofList

    /// `atan2HostAlternatives` for `atan2SingleSpecialCases`. Where both arguments are NaNs, `x`, quieted: glibc 2.40's
    /// `atan2f` on x86-64 always gives it, macOS/Arm's when only `x` is signalling, and glibc 2.44's never. And where
    /// the angle is ±pi, pi rounded down a ulp, `0x40490FDA`, with the sign of `y`, which macOS/Arm's `atan2f` gives at
    /// every such row, as its `atanf` rounds pi/2 down. All measured.
    let private atan2SingleHostAlternatives : Map<uint32 * uint32, uint32> =
        atan2SingleSpecialCases
        |> List.choose (fun (y, x, expected) ->
            let key = BitConverter.SingleToUInt32Bits y, BitConverter.SingleToUInt32Bits x

            if Single.IsNaN y && Single.IsNaN x then
                Some (key, BitConverter.SingleToUInt32Bits x ||| 0x0040_0000u)
            elif expected &&& 0x7FFF_FFFFu = 0x40490FDBu then
                Some (key, expected - 1u)
            else
                None
        )
        |> Map.ofList

    [<Test>]
    let ``the host agrees about the atan2 special cases`` () : unit =
        let doubles =
            atan2SpecialCases
            |> List.map (fun (y, x, expected) ->
                (BitConverter.DoubleToUInt64Bits y, BitConverter.DoubleToUInt64Bits x),
                expected,
                BitConverter.DoubleToUInt64Bits (Math.Atan2 (y, x))
            )
            |> hostSpecialCaseFailuresOfPairs "Math.Atan2" atan2HostAlternatives (sprintf "%016x")

        let singles =
            atan2SingleSpecialCases
            |> List.map (fun (y, x, expected) ->
                (BitConverter.SingleToUInt32Bits y, BitConverter.SingleToUInt32Bits x),
                expected,
                BitConverter.SingleToUInt32Bits (MathF.Atan2 (y, x))
            )
            |> hostSpecialCaseFailuresOfPairs "MathF.Atan2" atan2SingleHostAlternatives (sprintf "%08x")

        doubles @ singles |> reportFailures

    [<Test>]
    let ``atan2 returns its first NaN argument quieted, with its sign and payload, at both widths`` () : unit =
        // Each argument is a NaN half the time, and otherwise any bit pattern, so that NaNs meet numbers, zeros,
        // infinities and each other.
        let anyDouble =
            Gen.two (Gen.choose (Int32.MinValue, Int32.MaxValue))
            |> Gen.map (fun (high, low) -> (uint64 (uint32 high) <<< 32) ||| uint64 (uint32 low))

        let doubleProperty (yBits : uint64, xBits : uint64) : bool =
            let y = BitConverter.UInt64BitsToDouble yBits
            let x = BitConverter.UInt64BitsToDouble xBits
            let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.atan2 y x)

            if Double.IsNaN y then
                actual = (yBits ||| 0x0008_0000_0000_0000UL)
            elif Double.IsNaN x then
                actual = (xBits ||| 0x0008_0000_0000_0000UL)
            else
                true

        let doubleArgument = Gen.oneof [ genDoubleNaNBits ; anyDouble ]
        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (Gen.zip doubleArgument doubleArgument)) doubleProperty)

        let anySingle = Gen.choose64 (0L, int64 UInt32.MaxValue) |> Gen.map uint32

        let singleProperty (yBits : uint32, xBits : uint32) : bool =
            let y = BitConverter.UInt32BitsToSingle yBits
            let x = BitConverter.UInt32BitsToSingle xBits
            let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.atan2Single y x)

            if Single.IsNaN y then actual = (yBits ||| 0x0040_0000u)
            elif Single.IsNaN x then actual = (xBits ||| 0x0040_0000u)
            else true

        let singleArgument = Gen.oneof [ genSingleNaNBits ; anySingle ]
        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (Gen.zip singleArgument singleArgument)) singleProperty)

    [<Test>]
    let ``atan2 rounds the angle, not the ratio, where the ratio is a subnormal midpoint`` () : unit =
        // atan2(3 epsilon, 2) is atan of 3 epsilon / 2, the midpoint between epsilon and 2 epsilon, and lies just below
        // it, by about its cube over three; so the answer is epsilon, where rounding the ratio would tie to the even
        // 2 epsilon. Likewise for 7 and 11 epsilon over 2, and atan2(epsilon, 2) is just below half the smallest
        // subnormal and rounds to zero. All at either width, at both signs of y; and on the left, the same ratio leaves
        // the angle at pi rounded.
        let doubles =
            [
                3.0 * Double.Epsilon, 2.0, 0x0000000000000001UL
                Double.Epsilon, 2.0, 0x0000000000000000UL
                7.0 * Double.Epsilon, 2.0, 0x0000000000000003UL
                11.0 * Double.Epsilon, 2.0, 0x0000000000000005UL
                3.0 * Double.Epsilon, -2.0, 0x400921FB54442D18UL
            ]
            |> List.collect (fun (y, x, bits) -> [ y, x, bits ; -y, x, bits ^^^ 0x8000000000000000UL ])
            |> List.choose (fun (y, x, expected) ->
                let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.atan2 y x)

                if actual = expected then
                    None
                else
                    Some $"atan2(%.17g{y}, %.17g{x}): expected bits %016x{expected}, got %016x{actual}"
            )

        let singles =
            [
                3.0f * Single.Epsilon, 2.0f, 0x00000001u
                Single.Epsilon, 2.0f, 0x00000000u
                7.0f * Single.Epsilon, 2.0f, 0x00000003u
                11.0f * Single.Epsilon, 2.0f, 0x00000005u
                // Here t^2 floors to one unit of `atanSeries`'s argument, whose first correction then truncates to
                // zero.
                BitConverter.UInt32BitsToSingle 0x00400003u, 2.0f, 0x00200001u
                // The largest subnormal: here t^2 floors to three units, and the product falls below t.
                BitConverter.UInt32BitsToSingle 0x007FFFFFu, 2.0f, 0x003FFFFFu
                3.0f * Single.Epsilon, -2.0f, 0x40490FDBu
            ]
            |> List.collect (fun (y, x, bits) -> [ y, x, bits ; -y, x, bits ^^^ 0x8000_0000u ])
            |> List.choose (fun (y, x, expected) ->
                let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.atan2Single y x)

                if actual = expected then
                    None
                else
                    Some $"atan2Single(%.9g{y}, %.9g{x}): expected bits %08x{expected}, got %08x{actual}"
            )

        doubles @ singles |> reportFailures

    [<Test>]
    let ``atan2Single rounds once at float32 pairs where narrowing the correctly rounded double atan2 is wrong``
        ()
        : unit
        =
        // Pairs whose angle correctly rounded to binary64 is exactly a binary32 midpoint M, so that narrowing that
        // double ties to even, while the angle itself lies on the other side of M. Such pairs are not rare. The first
        // four come from an MPFR search of the continued fractions of tan M, which found 272 among about 160 000
        // midpoints M it drew; they lie either side of pi/2 and round both up and down. The last three come from four
        // billion uniformly random pairs of float32 bit patterns checked against MPFR, and lie at extreme exponents,
        // near pi/2 and pi.
        let cases =
            [
                // (y bits, x bits, correctly rounded float32 bits, correctly rounded double bits)
                0x4B7469A1u, 0x4A81CFECu, 0x3FA7D651u, 0x3FF4FACA10000000UL
                0x4AD84E98u, 0x4AD4DDEEu, 0x3F4B1D27u, 0x3FE963A4F0000000UL
                0x4AB2E370u, 0xCAC0CCF2u, 0x401930D9u, 0x4003261B30000000UL
                0x4AD6093Cu, 0xCA42977Cu, 0x3FFFAC71u, 0x3FFFF58E10000000UL
                0x50314E99u, 0x433D1CA0u, 0x3FC90FDBu, 0x3FF921FB50000000UL
                0x16B6C687u, 0x9F7CD4AEu, 0x40490FC3u, 0x400921F870000000UL
                0x0262E907u, 0x8ED4BEFAu, 0x40490FDBu, 0x400921FB50000000UL
            ]

        cases
        |> List.collect (fun (yBits, xBits, expectedSingle, expectedDouble) ->
            [
                yBits, xBits, expectedSingle, expectedDouble
                yBits ^^^ 0x8000_0000u, xBits, expectedSingle ^^^ 0x8000_0000u, expectedDouble ^^^ 0x8000000000000000UL
            ]
        )
        |> List.collect (fun (yBits, xBits, expectedSingle, expectedDouble) ->
            let y = BitConverter.UInt32BitsToSingle yBits
            let x = BitConverter.UInt32BitsToSingle xBits
            let single = BitConverter.SingleToUInt32Bits (DeterministicMath.atan2Single y x)

            let double =
                BitConverter.DoubleToUInt64Bits (DeterministicMath.atan2 (float y) (float x))

            let narrowed =
                BitConverter.SingleToUInt32Bits (float32 (BitConverter.UInt64BitsToDouble expectedDouble))

            [
                if narrowed = expectedSingle then
                    $"narrowing the double atan2(%.9g{y}, %.9g{x}) gives the right float32, so this is no witness"
                if single <> expectedSingle then
                    $"atan2Single(%.9g{y}, %.9g{x}): expected bits %08x{expectedSingle}, got %08x{single}"
                if double <> expectedDouble then
                    $"atan2(%.9g{y}, %.9g{x}): expected bits %016x{expectedDouble}, got %016x{double}"
                if
                    not (
                        isCorrectlyRoundedAtan2In
                            binary32Layout
                            (float y)
                            (float x)
                            (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expectedSingle))
                    )
                then
                    $"the oracle rejects atan2Single(%.9g{y}, %.9g{x}) = bits %08x{expectedSingle}"
                if
                    not (
                        isCorrectlyRoundedAtan2In
                            binary64Layout
                            (float y)
                            (float x)
                            (doubleSignAndMagnitude (BitConverter.UInt64BitsToDouble expectedDouble))
                    )
                then
                    $"the oracle rejects atan2(%.9g{y}, %.9g{x}) = bits %016x{expectedDouble}"
            ]
        )
        |> reportFailures

    /// The sign of `asin |x| - m`, for a double `x` with `0 < |x| <= 1` and a strictly positive dyadic `m = n * 2^e`.
    /// `asin |x|` lies in (0, pi/2], and is pi/2 only at `|x| = 1`, so `compareWithQuarterTurns` decides a midpoint
    /// above pi/2, which is above every `asin |x|`, and one below pi/2 against `asin 1`. Otherwise `m` is below pi/2,
    /// where `sin` is increasing, so this is the sign of `|x| - sin m`, which `referenceSinCosOfDyadic` gives at
    /// `atanOracleBits x` places, off by under 2^-(bits - 10): enough to resolve `|x|`, and every midpoint near
    /// `asin |x|`, to at least 1400 bits of its own magnitude. Fails rather than guessing when that is within
    /// 2^-(bits - 100) of zero. Computes no arcsine.
    let private compareAsinWith (x : float) (n : BigInteger, e : int) : int =
        if n.Sign <= 0 then
            failwith $"compareAsinWith: %O{n} * 2^%d{e} is not strictly positive"

        if not (abs x > 0.0 && abs x <= 1.0) then
            failwith $"compareAsinWith: %.17g{x} is zero or outside [-1, 1]"

        if compareWithQuarterTurns (n, e) 1 > 0 then
            -1
        elif abs x = 1.0 then
            1
        else

        let bits = atanOracleBits x
        let mantissa, exponent = DeterministicMath.decompose (abs x)
        let sine, _ = referenceSinCosOfDyadic bits (n, e)
        let difference = (mantissa <<< (exponent + bits)) - sine

        if BigInteger.Abs difference <= (BigInteger.One <<< 100) then
            failwith
                $"compareAsinWith: asin |%.17g{x}| is too near %O{n} * 2^%d{e} for the reference to decide; the gap is under 2^-%d{bits - 100}"

        difference.Sign

    /// Whether the value of `layout` with sign `isNegative` and magnitude bit pattern `magnitudeBits` is `asin x` rounded
    /// to nearest, for a double `x` in [-1, 1]. Decided without computing any arcsine: `asin` is odd, so the answer
    /// carries the sign of `x`, a zero's included, as C17 F.10.1.2 asks of `asin(±0)`; and it is increasing, so the
    /// magnitude is the nearest exactly when `asin |x|` lies between the midpoints the pattern makes with its
    /// neighbours, which `gridValue` and `midpointDyadic` form exactly and `compareAsinWith` places by evaluating `sin`
    /// at each. The bottom of the grid has no lower midpoint.
    ///
    /// No tie can occur, so the bracketing is strict. A midpoint is a non-zero rational `q`. `asin 1` is pi/2, which is
    /// irrational; and for any other `x`, `asin |x| = q` would make `sin q = |x|` rational, which for a non-zero rational
    /// `q` it is not: `e^(iq)` is transcendental by Lindemann–Weierstrass, and a rational `sin q = s` would make it
    /// `±sqrt(1 - s^2) + is`, which is algebraic.
    let private isCorrectlyRoundedAsinIn
        (layout : BinaryLayout)
        (x : float)
        (isNegative : bool, magnitudeBits : BigInteger)
        : bool
        =
        if not (abs x <= 1.0) then
            failwith $"isCorrectlyRoundedAsinIn: %.17g{x} is outside [-1, 1]"

        let top = infinityBits layout

        if
            isNegative <> Double.IsNegative x
            || magnitudeBits.Sign < 0
            || magnitudeBits > top
        then
            false
        elif x = 0.0 then
            magnitudeBits.IsZero
        else

        let here = gridValue layout magnitudeBits

        let aboveLowerMidpoint =
            magnitudeBits.IsZero
            || compareAsinWith x (midpointDyadic (gridValue layout (magnitudeBits - BigInteger.One)) here) > 0

        let belowUpperMidpoint =
            magnitudeBits = top
            || compareAsinWith x (midpointDyadic here (gridValue layout (magnitudeBits + BigInteger.One))) < 0

        aboveLowerMidpoint && belowUpperMidpoint

    /// PawPrint's `asin x` at `width`, as a sign and a magnitude bit pattern. At `Binary32`, `x` must be a float32
    /// value.
    let private pawPrintAsin (width : Width) (x : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (DeterministicMath.asin x)
        | Width.Binary32 -> singleSignAndMagnitude (DeterministicMath.asinSingle (asSingle x))

    /// The host's `Math.Asin` or `MathF.Asin`, as `pawPrintAsin`.
    let private hostAsin (width : Width) (x : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (Math.Asin x)
        | Width.Binary32 -> singleSignAndMagnitude (MathF.Asin (asSingle x))

    /// Where an `asin` argument in [-1, 1] lies, for a result of a given width with `p` significand bits, `half` being
    /// `p / 2` rounded down. Only `|x|` matters, `asin` being odd. `asin x - x` is about `x^3 / 6`, which first
    /// reaches half an ulp of `x` near `|x| = 2^-(p/2)`. Towards 1, `asin x` is `pi/2 - sqrt(2 (1 - |x|))` to first
    /// order: the last `2^half` values below 1, which reach `1 - 2^(half - p)`, take results spread over the last
    /// `2^((p + half - 1) / 2)` or so ulps below pi/2, which are `2^(1 - p)` apart.
    [<RequireQualifiedAccess>]
    type private AsinRegion =
        /// A zero or a subnormal of the width.
        | Subnormal
        /// A normal below 2^-(half + 2): `asin x - x` is under a sixteenth of an ulp of `x`.
        | FirstTermOnly
        /// `|x|` in [2^-(half + 2), 2^-(half - 3)]: straddles where `asin x` first rounds to something other than `x`,
        /// near `cbrt(3 ulp(x))`.
        | LeavingFirstTerm
        /// Above that, below 1/4.
        | Small
        /// [1/4, 1/2).
        | Moderate
        /// [1/2, 1 - 2^(half - p)].
        | UpperHalf
        /// Within `2^half` ulps of 1, below it: `1 - x^2` is under 2^(half + 1 - p).
        | NearOne
        /// 1 itself, where `asin` is pi/2.
        | One

    let private everyAsinRegion : AsinRegion list =
        [
            AsinRegion.Subnormal
            AsinRegion.FirstTermOnly
            AsinRegion.LeavingFirstTerm
            AsinRegion.Small
            AsinRegion.Moderate
            AsinRegion.UpperHalf
            AsinRegion.NearOne
            AsinRegion.One
        ]

    let private classifyAsinArgument (width : Width) (x : float) : AsinRegion =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let p = layout.FractionBits + 1
        let half = p / 2
        let a = abs x

        if a < Math.ScaleB (1.0, 1 - bias) then
            AsinRegion.Subnormal
        elif a < Math.ScaleB (1.0, -(half + 2)) then
            AsinRegion.FirstTermOnly
        elif a <= Math.ScaleB (1.0, -(half - 3)) then
            AsinRegion.LeavingFirstTerm
        elif a < 0.25 then
            AsinRegion.Small
        elif a < 0.5 then
            AsinRegion.Moderate
        elif a <= 1.0 - Math.ScaleB (1.0, half - p) then
            AsinRegion.UpperHalf
        elif a < 1.0 then
            AsinRegion.NearOne
        else
            AsinRegion.One

    /// Arguments of `asin` in [-1, 1] that are values of `width`, of either sign, weighted evenly across every
    /// `AsinRegion`.
    let private genAsinArgument (width : Width) : Gen<float> =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let p = layout.FractionBits + 1
        let half = p / 2

        let fraction : Gen<float> =
            Gen.choose64 (0L, (1L <<< 52) - 1L)
            |> Gen.map (fun u -> float u / float (1L <<< 52))

        // A magnitude with binary exponent uniform in [lo, hi] and a uniform significand.
        let logUniform (lo : int) (hi : int) : Gen<float> =
            gen {
                let! exponent = Gen.choose (lo, hi)
                let! f = fraction
                return Math.ScaleB (1.0 + f, exponent)
            }

        // Zeros included.
        let subnormal =
            Gen.choose64 (0L, (1L <<< layout.FractionBits) - 1L)
            |> Gen.map (uint64 >> ofMagnitudePattern width)

        // 1 less a count of ulps of the binade below it, 2^-p, log-uniform below 2^half.
        let nearOne =
            gen {
                let! k = Gen.choose (0, half - 1)
                let! low = Gen.choose64 (0L, (1L <<< k) - 1L)
                return nearestOfWidth width ((BigInteger.One <<< p) - BigInteger ((1L <<< k) + low), -p)
            }

        let regions =
            [
                subnormal
                logUniform (1 - bias) (-(half + 3))
                logUniform (-(half + 2)) (-(half - 2))
                logUniform (-(half - 3)) -3
                fraction |> Gen.map (fun f -> 0.25 + 0.25 * f)
                fraction |> Gen.map (fun f -> 0.5 + 0.5 * f)
                nearOne
                Gen.constant 1.0
            ]

        gen {
            let! magnitude = Gen.oneof regions
            let! negative = Gen.elements [ false ; true ]
            let x = if negative then -magnitude else magnitude

            return
                match width with
                | Width.Binary64 -> x
                | Width.Binary32 -> float (float32 x)
        }

    let private checkAsinIsCorrectlyRounded (width : Width) : unit =
        let layout = layoutOfWidth width

        let property (cover : AsinRegion -> unit) (x : float) : bool =
            cover (classifyAsinArgument width x)
            isCorrectlyRoundedAsinIn layout x (pawPrintAsin width x)

        let coverage =
            CoverageSample.check propertyConfig (Arb.fromGen (genAsinArgument width)) property

        requireCoverage coverage (everyAsinRegion |> List.map (fun region -> region, 25))

    [<Test>]
    let ``asin is correctly rounded`` () : unit =
        checkAsinIsCorrectlyRounded Width.Binary64

    [<Test>]
    let ``asinSingle is correctly rounded`` () : unit =
        checkAsinIsCorrectlyRounded Width.Binary32

    /// Arguments of `width` in [-1, 1] that a random draw is unlikely to produce, each with its negation: four places
    /// either side of 1/sqrt 65 and 1/sqrt 2 (where `x / sqrt(1 - x^2)` is 1/8 and 1), of 1/4 and 1/2, and of each
    /// argument in the binades near where `asin x` first rounds to something other than `x`; the last sixteen values
    /// below 1, and 1 itself; every power of two up to 1 with its neighbours; and the subnormals next to zero and to
    /// the smallest normal.
    let private asinBoundaryArguments (width : Width) : float list =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let p = layout.FractionBits + 1

        let neighbourhood (radius : int) (x : float) : float list =
            let x = nearestOfWidth width (DeterministicMath.decompose x)
            [ -radius .. radius ] |> List.map (fun steps -> stepPattern width steps x)

        let landmarks =
            [ 1.0 / sqrt 65.0 ; 1.0 / sqrt 2.0 ; 0.25 ; 0.5 ]
            |> List.collect (neighbourhood 4)

        // In the binade [2^k, 2^(k+1)), `asin x - x ≈ x^3 / 6` first reaches half an ulp, 2^(k - p), at
        // `cbrt(6 * 2^(k - p))`.
        let leavingX =
            [ -(p / 2 + 3) .. -(p / 2 - 3) ]
            |> List.collect (fun k -> neighbourhood 4 (Math.Cbrt (6.0 * Math.ScaleB (1.0, k - p))))

        let belowOne = [ -16 .. 0 ] |> List.map (fun steps -> stepPattern width steps 1.0)

        let powersOfTwo =
            [ 1 - bias - layout.FractionBits .. 0 ]
            |> List.collect (fun k -> neighbourhood 1 (Math.ScaleB (1.0, k)))

        let epsilon, minNormal =
            match width with
            | Width.Binary64 -> Double.Epsilon, Math.ScaleB (1.0, -1022)
            | Width.Binary32 -> float Single.Epsilon, Math.ScaleB (1.0, -126)

        landmarks
        @ leavingX
        @ belowOne
        @ powersOfTwo
        @ neighbourhood 4 epsilon
        @ neighbourhood 4 minNormal
        |> List.filter (fun x -> x > 0.0 && x <= 1.0)
        |> List.collect (fun x -> [ x ; -x ])
        |> List.distinct

    [<Test>]
    let ``asin is correctly rounded where it leaves its argument, where its method changes, near 1 and at powers of two``
        ()
        : unit
        =
        [ Width.Binary64 ; Width.Binary32 ]
        |> List.collect (fun width ->
            let layout = layoutOfWidth width

            asinBoundaryArguments width
            |> List.choose (fun x ->
                let actual = pawPrintAsin width x

                if isCorrectlyRoundedAsinIn layout x actual then
                    None
                else
                    Some
                        $"%A{width} asin(%.17g{x}) gave sign %b{fst actual} and magnitude bits %O{snd actual}, which is not correctly rounded"
            )
        )
        |> reportFailures

    [<Test>]
    let ``the asin oracle rejects the neighbours of the right answer`` () : unit =
        // `isCorrectlyRoundedAsinIn` is what every other asin test leans on, so check it is not vacuous: of a correctly
        // rounded answer, the patterns either side of it in the order of the reals, and its negation, it accepts
        // exactly the answer. Next to a zero answer the neighbours are the smallest subnormals of either sign.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let layout = layoutOfWidth width

            let property (x : float) : bool =
                let answer = pawPrintAsin width x
                let below, above = signedNeighbours layout answer

                let wrong =
                    [
                        yield! Option.toList below
                        yield! Option.toList above
                        yield not (fst answer), snd answer
                    ]

                isCorrectlyRoundedAsinIn layout x answer
                && wrong
                   |> List.forall (fun wrong -> not (isCorrectlyRoundedAsinIn layout x wrong))

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genAsinArgument width)) property)

    [<Test>]
    let ``asin is odd, bit for bit, at both widths`` () : unit =
        // IEEE 754-2019 clause 9.2 requires an operation defined by an odd function to be odd under roundTiesToEven,
        // so the sign is the only bit `-x` may change.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (x : float) : bool =
                let isNegative, magnitudeBits = pawPrintAsin width x
                pawPrintAsin width -x = (not isNegative, magnitudeBits)

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genAsinArgument width)) property)

    [<Test>]
    let ``asin moves away from zero and stays within pi/2, at both widths`` () : unit =
        // `|asin x| >= |x|` and `|asin x| <= pi/2` with the sign of `x` for every `x` in [-1, 1], and `|x|` and
        // `roundedHalfPi` are values of the format, so rounding cannot take the answer past either.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let halfPi = BigInteger (magnitudePatternOf width (roundedHalfPi width))

            let property (x : float) : bool =
                let isNegative, magnitudeBits = pawPrintAsin width x

                isNegative = Double.IsNegative x
                && magnitudeBits >= BigInteger (magnitudePatternOf width x)
                && magnitudeBits <= halfPi

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genAsinArgument width)) property)

    [<Test>]
    let ``asin is monotone`` () : unit =
        // Correct rounding of an increasing function is non-decreasing. Each draw checks a pair of adjacent
        // arguments, the pair most likely to be reordered, and a pair of draws.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let nextUp (x : float) : float =
                match width with
                | Width.Binary64 -> Math.BitIncrement x
                | Width.Binary32 -> float (MathF.BitIncrement (asSingle x))

            let property (a : float, b : float) : bool =
                let above = nextUp a

                let adjacent =
                    above > 1.0
                    || orderedPattern (pawPrintAsin width a)
                       <= orderedPattern (pawPrintAsin width above)

                let smaller, larger = if a <= b then a, b else b, a

                adjacent
                && orderedPattern (pawPrintAsin width smaller)
                   <= orderedPattern (pawPrintAsin width larger)

            Check.One (
                propertyConfig,
                Prop.forAll (Arb.fromGen (Gen.zip (genAsinArgument width) (genAsinArgument width))) property
            )

    [<Test>]
    let ``asin agrees with the host libm to within one ulp, at both widths`` () : unit =
        // A sanity check rather than a specification: where the two disagree it is PawPrint that is right, as
        // `asin is correctly rounded` asserts. Measured against MPFR, on six million doubles drawn from ranges like
        // `genAsinArgument`'s and on every float32 in (0, 1], no libm was ever more than one ulp out: glibc's `asin` on
        // x86-64, 2.40 and 2.44 alike, on 1 533 of the doubles, and macOS/Arm's on 56 053; glibc 2.44's `asinf` was
        // correctly rounded everywhere, glibc 2.40's one ulp out on 2 290 850 float32s, and macOS/Arm's on 290 624.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (x : float) : bool =
                BigInteger.Abs (orderedPattern (pawPrintAsin width x) - orderedPattern (hostAsin width x))
                <= BigInteger.One

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genAsinArgument width)) property)

    [<Test>]
    let ``asin is a pure function of its argument`` () : unit =
        let property (x : float) : bool =
            let single = float (float32 x)

            pawPrintAsin Width.Binary64 x = pawPrintAsin Width.Binary64 x
            && pawPrintAsin Width.Binary32 single = pawPrintAsin Width.Binary32 single

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genAsinArgument Width.Binary64)) property)

    /// The IEEE 754-2019 / C17 F.10.1.2 `asin` special cases at binary64, as (x, expected bits).
    let private asinSpecialCases : (float * uint64) list =
        let ofBits (bits : uint64) : float = BitConverter.UInt64BitsToDouble bits

        [
            // asin(±0) is ±0: the sign is specified.
            0.0, 0x0000000000000000UL
            -0.0, 0x8000000000000000UL
            // asin(±1) is ±pi/2, correctly rounded.
            1.0, 0x3FF921FB54442D18UL
            -1.0, 0xBFF921FB54442D18UL
            // The smallest subnormals are their own answers.
            Double.Epsilon, 0x0000000000000001UL
            -Double.Epsilon, 0x8000000000000001UL
            // |x| > 1 is a domain error, infinities included, and gives `DeterministicMath.quietNaN`.
            ofBits 0x3FF0000000000001UL, 0x7FF8000000000000UL
            ofBits 0xBFF0000000000001UL, 0x7FF8000000000000UL
            2.0, 0x7FF8000000000000UL
            -2.0, 0x7FF8000000000000UL
            Double.MaxValue, 0x7FF8000000000000UL
            infinity, 0x7FF8000000000000UL
            -infinity, 0x7FF8000000000000UL
            // A NaN propagates with its payload and sign intact, quieted if it was signalling. `Double.NaN` is the
            // *negative* quiet NaN.
            nan, 0xFFF8000000000000UL
            ofBits 0x7FF8000000000000UL, 0x7FF8000000000000UL
            ofBits 0x7FF8000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF8000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF0000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000001UL, 0x7FF8000000000001UL
        ]

    /// The same cases at binary32, as (x, expected bits).
    let private asinSingleSpecialCases : (float32 * uint32) list =
        let ofBits (bits : uint32) : float32 = BitConverter.UInt32BitsToSingle bits

        [
            0.0f, 0x00000000u
            -0.0f, 0x80000000u
            1.0f, 0x3FC90FDBu
            -1.0f, 0xBFC90FDBu
            Single.Epsilon, 0x00000001u
            -Single.Epsilon, 0x80000001u
            ofBits 0x3F800001u, 0x7FC00000u
            ofBits 0xBF800001u, 0x7FC00000u
            2.0f, 0x7FC00000u
            -2.0f, 0x7FC00000u
            Single.MaxValue, 0x7FC00000u
            infinityf, 0x7FC00000u
            -infinityf, 0x7FC00000u
            nanf, 0xFFC00000u
            ofBits 0x7FC00000u, 0x7FC00000u
            ofBits 0x7FC00123u, 0x7FC00123u
            ofBits 0xFFC00123u, 0xFFC00123u
            ofBits 0x7F800123u, 0x7FC00123u
            ofBits 0xFF800123u, 0xFFC00123u
            ofBits 0x7F800001u, 0x7FC00001u
            ofBits 0x7FBFFFFFu, 0x7FFFFFFFu
        ]

    [<Test>]
    let ``asin matches the C99 special cases`` () : unit =
        let doubles =
            asinSpecialCases
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.asin x)

                if actual = expected then
                    None
                else
                    Some $"asin(%.17g{x}): expected bits %016x{expected}, got %016x{actual}"
            )

        let singles =
            asinSingleSpecialCases
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.asinSingle x)

                if actual = expected then
                    None
                else
                    Some
                        $"asinSingle(bits %08x{BitConverter.SingleToUInt32Bits x}): expected bits %08x{expected}, got %08x{actual}"
            )

        doubles @ singles |> reportFailures

    [<Test>]
    let ``the asin special-case tables agree with the oracle wherever the argument is in the domain`` () : unit =
        // The tables give asin(±1) as literal bits; check every row in [-1, 1] against `isCorrectlyRoundedAsinIn`, which
        // rounds `tanReferencePi` by the test's own grid, rather than trusting the transcription.
        let doubles =
            asinSpecialCases
            |> List.filter (fun (x, _) -> abs x <= 1.0)
            |> List.choose (fun (x, expected) ->
                if
                    isCorrectlyRoundedAsinIn
                        binary64Layout
                        x
                        (doubleSignAndMagnitude (BitConverter.UInt64BitsToDouble expected))
                then
                    None
                else
                    Some $"the oracle rejects asin(%.17g{x}) = bits %016x{expected}"
            )

        let singles =
            asinSingleSpecialCases
            |> List.filter (fun (x, _) -> abs x <= 1.0f)
            |> List.choose (fun (x, expected) ->
                if
                    isCorrectlyRoundedAsinIn
                        binary32Layout
                        (float x)
                        (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expected))
                then
                    None
                else
                    Some $"the oracle rejects asinSingle(%.9g{x}) = bits %08x{expected}"
            )

        doubles @ singles |> reportFailures

    /// Where a host libm may answer a row of `asinSpecialCases` other than as PawPrint does, as (x bits, permitted host
    /// bits): where a negative `x` is outside the domain, the negative quiet NaN. Measured, glibc's `asin` on x86-64, 2.40 and
    /// 2.44 alike, gives the positive quiet NaN `DeterministicMath.quietNaN` for every argument beyond 1 in magnitude, and
    /// macOS/Arm's gives it the sign of the argument. Every libm keeps a NaN argument's sign and payload.
    let private asinHostAlternatives : Map<uint64, uint64> =
        asinSpecialCases
        |> List.filter (fun (x, _) -> abs x > 1.0 && Double.IsNegative x)
        |> List.map (fun (x, _) -> BitConverter.DoubleToUInt64Bits x, 0xFFF8000000000000UL)
        |> Map.ofList

    /// `asinHostAlternatives` for `asinSingleSpecialCases`. Where the argument is outside the domain, the negative quiet NaN,
    /// which glibc 2.44's `asinf` on x86-64 gives at either sign where glibc 2.40's and macOS/Arm's give the positive one;
    /// and at ±1, pi/2 rounded down a ulp, `0x3FC90FDA`, with the sign of the argument, which macOS/Arm's `asinf` gives
    /// as its `atanf` gives it at the infinities. All measured.
    let private asinSingleHostAlternatives : Map<uint32, uint32> =
        asinSingleSpecialCases
        |> List.choose (fun (x, expected) ->
            let key = BitConverter.SingleToUInt32Bits x

            if abs x > 1.0f then Some (key, 0xFFC00000u)
            elif abs x = 1.0f then Some (key, expected - 1u)
            else None
        )
        |> Map.ofList

    [<Test>]
    let ``the host agrees about the asin special cases`` () : unit =
        let doubles =
            asinSpecialCases
            |> List.map (fun (x, expected) ->
                BitConverter.DoubleToUInt64Bits x, expected, BitConverter.DoubleToUInt64Bits (Math.Asin x)
            )
            |> hostSpecialCaseFailures "Math.Asin" asinHostAlternatives (sprintf "%016x")

        let singles =
            asinSingleSpecialCases
            |> List.map (fun (x, expected) ->
                BitConverter.SingleToUInt32Bits x, expected, BitConverter.SingleToUInt32Bits (MathF.Asin x)
            )
            |> hostSpecialCaseFailures "MathF.Asin" asinSingleHostAlternatives (sprintf "%08x")

        doubles @ singles |> reportFailures

    [<Test>]
    let ``asin of an argument beyond 1 in magnitude is the quiet NaN, at both widths`` () : unit =
        // Bit patterns above 1's, up to and including the infinity's: within sixteen ulps of 1 half the time, and
        // otherwise anywhere, at either sign.
        let beyondOne (onePattern : int64) (infinityPattern : int64) : Gen<int64 * bool> =
            Gen.zip
                (Gen.oneof
                    [
                        Gen.choose (1, 16) |> Gen.map (fun steps -> onePattern + int64 steps)
                        Gen.choose64 (onePattern + 1L, infinityPattern)
                    ])
                (Gen.elements [ false ; true ])

        let doubleProperty (pattern : int64, negative : bool) : bool =
            let magnitude = BitConverter.Int64BitsToDouble pattern
            let x = if negative then -magnitude else magnitude
            BitConverter.DoubleToUInt64Bits (DeterministicMath.asin x) = 0x7FF8000000000000UL

        Check.One (
            propertyConfig,
            Prop.forAll
                (Arb.fromGen (beyondOne (BitConverter.DoubleToInt64Bits 1.0) (BitConverter.DoubleToInt64Bits infinity)))
                doubleProperty
        )

        let singleProperty (pattern : int64, negative : bool) : bool =
            let magnitude = BitConverter.Int32BitsToSingle (int32 pattern)
            let x = if negative then -magnitude else magnitude
            BitConverter.SingleToUInt32Bits (DeterministicMath.asinSingle x) = 0x7FC00000u

        Check.One (
            propertyConfig,
            Prop.forAll
                (Arb.fromGen (
                    beyondOne
                        (int64 (BitConverter.SingleToInt32Bits 1.0f))
                        (int64 (BitConverter.SingleToInt32Bits infinityf))
                ))
                singleProperty
        )

    [<Test>]
    let ``asin returns every NaN quieted, with its sign and payload, at both widths`` () : unit =
        let doubleProperty (bits : uint64) : bool =
            BitConverter.DoubleToUInt64Bits (DeterministicMath.asin (BitConverter.UInt64BitsToDouble bits)) = (bits
                                                                                                               ||| 0x0008_0000_0000_0000UL)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genDoubleNaNBits) doubleProperty)

        let singleProperty (bits : uint32) : bool =
            BitConverter.SingleToUInt32Bits (DeterministicMath.asinSingle (BitConverter.UInt32BitsToSingle bits)) = (bits
                                                                                                                     ||| 0x0040_0000u)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSingleNaNBits) singleProperty)

    [<Test>]
    let ``asin is correctly rounded at 1/2, just below 1, and either side of where it leaves its argument`` () : unit =
        // From MPFR. Not in the special-case tables, which the host is held to as well: macOS/Arm's `asin` is a ulp out
        // at 1/2.
        let doubles =
            [
                0.5, 0x3FE0C152382D7366UL
                Math.BitDecrement 1.0, 0x3FF921FB50442D18UL
                Math.ScaleB (1.0, -27), 0x3E40000000000000UL
                Math.BitDecrement (Math.ScaleB (1.0, -26)), 0x3E4FFFFFFFFFFFFFUL
                Math.ScaleB (1.0, -26), 0x3E50000000000000UL
                Math.ScaleB (1.0, -25), 0x3E60000000000001UL
            ]
            |> List.collect (fun (x, bits) -> [ x, bits ; -x, bits ^^^ 0x8000000000000000UL ])
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.asin x)

                if actual = expected then
                    None
                else
                    Some $"asin(%.17g{x}): expected bits %016x{expected}, got %016x{actual}"
            )

        let singles =
            [
                0.5f, 0x3F060A92u
                MathF.BitDecrement 1.0f, 0x3FC9048Au
                MathF.ScaleB (1.0f, -12), 0x39800000u
                MathF.BitDecrement (MathF.ScaleB (1.0f, -11)), 0x3A000000u
                MathF.ScaleB (1.0f, -11), 0x3A000000u
                MathF.ScaleB (1.0f, -10), 0x3A800001u
            ]
            |> List.collect (fun (x, bits) -> [ x, bits ; -x, bits ^^^ 0x8000_0000u ])
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.asinSingle x)

                if actual = expected then
                    None
                else
                    Some
                        $"asinSingle(bits %08x{BitConverter.SingleToUInt32Bits x}): expected bits %08x{expected}, got %08x{actual}"
            )

        doubles @ singles |> reportFailures

    [<Test>]
    let ``asinSingle is correctly rounded at the one float32 whose correctly rounded double asin is a binary32 midpoint``
        ()
        : unit
        =
        // An exhaustive MPFR search of the float32s in (0, 1] found no argument where narrowing the correctly rounded
        // double asin gives the wrong float32, and exactly one, `0x1.107434p-1`, where that double, `0x1.1f4b65p-1`, is a
        // binary32 midpoint. There the real value is just below it, so tying to even happens to give the right float32,
        // `0x1.1f4b64p-1`; but rounding straight to binary32 has to decide from the value itself which side it is on.
        let x = BitConverter.UInt32BitsToSingle 0x3F083A1Au

        [ x, 0x3F0FA5B2u, 0x3FE1F4B650000000UL ; -x, 0xBF0FA5B2u, 0xBFE1F4B650000000UL ]
        |> List.collect (fun (x, expectedSingle, expectedDouble) ->
            let single = BitConverter.SingleToUInt32Bits (DeterministicMath.asinSingle x)
            let double = BitConverter.DoubleToUInt64Bits (DeterministicMath.asin (float x))

            [
                if single <> expectedSingle then
                    $"asinSingle(%.9g{x}): expected bits %08x{expectedSingle}, got %08x{single}"
                if double <> expectedDouble then
                    $"asin(%.9g{x}): expected bits %016x{expectedDouble}, got %016x{double}"
                if
                    not (
                        isCorrectlyRoundedAsinIn
                            binary32Layout
                            (float x)
                            (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expectedSingle))
                    )
                then
                    $"the oracle rejects asinSingle(%.9g{x}) = bits %08x{expectedSingle}"
                if
                    not (
                        isCorrectlyRoundedAsinIn
                            binary64Layout
                            (float x)
                            (doubleSignAndMagnitude (BitConverter.UInt64BitsToDouble expectedDouble))
                    )
                then
                    $"the oracle rejects asin(%.9g{x}) = bits %016x{expectedDouble}"
            ]
        )
        |> reportFailures

    /// The fractional bits the acos oracle works to. A fixed count serves every argument, because `acos` never comes
    /// near zero except at 1, where it is exactly zero: for every double `x` in (-1, 1), `acos x` is at least 2^-26 and
    /// its slope, `-1 / sqrt(1 - x^2)`, at most 2^26.5 in magnitude.
    let private acosOracleBits : int = 1500

    /// The sign of `acos x - m`, for a double `x` in [-1, 1] and a strictly positive dyadic `m = n * 2^e` with
    /// `e > -acosOracleBits`. `acos x` lies in [0, pi], and is pi only at `x = -1` and 0 only at `x = 1`, so
    /// `compareWithQuarterTurns` decides a midpoint above pi, which is above every `acos x`, and the two ends are
    /// decided outright. Otherwise `m` and `acos x` are both in (0, pi), where `cos` is decreasing, so this is the
    /// sign of `cos m - x`, which `referenceSinCosOfSignedDyadic` gives at `acosOracleBits` places, off by under
    /// 2^-(bits - 12). Fails rather than guessing when that is within 2^-(bits - 100) of zero. Near `acos x` the
    /// difference is `sqrt(1 - x^2)`, at least 2^-26.5, times the gap, so that resolves every midpoint near `acos x`
    /// to better than 2^-1370 relative. Computes no arccosine.
    let private compareAcosWith (x : float) (n : BigInteger, e : int) : int =
        if n.Sign <= 0 then
            failwith $"compareAcosWith: %O{n} * 2^%d{e} is not strictly positive"

        if not (abs x <= 1.0) then
            failwith $"compareAcosWith: %.17g{x} is outside [-1, 1]"

        if compareWithQuarterTurns (n, e) 2 > 0 then
            -1
        elif x = -1.0 then
            1
        elif x = 1.0 then
            -1
        else

        let bits = acosOracleBits
        let mantissa, exponent = DeterministicMath.decompose x
        let _, cosine = referenceSinCosOfSignedDyadic bits (n, e)
        let difference = cosine - (mantissa <<< (exponent + bits))

        if BigInteger.Abs difference <= (BigInteger.One <<< 100) then
            failwith
                $"compareAcosWith: acos(%.17g{x}) is too near %O{n} * 2^%d{e} for the reference to decide; the gap is under 2^-%d{bits - 100}"

        difference.Sign

    /// Whether the value of `layout` with sign `isNegative` and magnitude bit pattern `magnitudeBits` is `acos x` rounded
    /// to nearest, for a double `x` in [-1, 1]. Decided without computing any arccosine: `acos x` is never negative, and
    /// C17 F.10.1.1 makes `acos 1` the positive zero, so the answer is positive; and `acos` is decreasing, so the answer
    /// is the nearest exactly when `acos x` lies between the midpoints the pattern makes with its neighbours, which
    /// `gridValue` and `midpointDyadic` form exactly and `compareAcosWith` places by evaluating `cos` at each. The
    /// bottom of the grid has no lower midpoint.
    ///
    /// No tie can occur, so the bracketing is strict. A midpoint is a positive rational `q`. `acos(-1)` is pi, and
    /// `acos 0` pi/2, both irrational; `acos 1` is zero, which is no midpoint; and for any other `x`, `acos x = q`
    /// would make `cos q = x` rational, which for a non-zero rational `q` it is not: `e^(iq)` is transcendental by
    /// Lindemann–Weierstrass, and a rational `cos q = c` would make it `c ± i sqrt(1 - c^2)`, which is algebraic.
    let private isCorrectlyRoundedAcosIn
        (layout : BinaryLayout)
        (x : float)
        (isNegative : bool, magnitudeBits : BigInteger)
        : bool
        =
        if not (abs x <= 1.0) then
            failwith $"isCorrectlyRoundedAcosIn: %.17g{x} is outside [-1, 1]"

        let top = infinityBits layout

        if isNegative || magnitudeBits.Sign < 0 || magnitudeBits > top then
            false
        else

        let here = gridValue layout magnitudeBits

        let aboveLowerMidpoint =
            magnitudeBits.IsZero
            || compareAcosWith x (midpointDyadic (gridValue layout (magnitudeBits - BigInteger.One)) here) > 0

        let belowUpperMidpoint =
            magnitudeBits = top
            || compareAcosWith x (midpointDyadic here (gridValue layout (magnitudeBits + BigInteger.One))) < 0

        aboveLowerMidpoint && belowUpperMidpoint

    /// PawPrint's `acos x` at `width`, as a sign and a magnitude bit pattern. At `Binary32`, `x` must be a float32
    /// value.
    let private pawPrintAcos (width : Width) (x : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (DeterministicMath.acos x)
        | Width.Binary32 -> singleSignAndMagnitude (DeterministicMath.acosSingle (asSingle x))

    /// The host's `Math.Acos` or `MathF.Acos`, as `pawPrintAcos`.
    let private hostAcos (width : Width) (x : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (Math.Acos x)
        | Width.Binary32 -> singleSignAndMagnitude (MathF.Acos (asSingle x))

    /// Where the magnitude of an `acos` argument in [-1, 1] lies, for a result of a given width with `p` significand
    /// bits, `half` being `p / 2` rounded down; `acos` is not odd, so each region is meant at both signs. `acos x` is
    /// `pi/2 - x` to within `|x|^3 / 6`, and an ulp of pi/2 is 2^(1 - p), so it first rounds to something other than pi/2
    /// rounded near `|x| = 2^-p`. Towards 1, `acos x` is `sqrt(2 (1 - x))` to first order, and towards -1 it is pi less
    /// that: the last `2^half` values below 1 in magnitude, which reach `1 - 2^(half - p)`, take results below
    /// 2^((half + 1 - p) / 2) and within that of pi.
    [<RequireQualifiedAccess>]
    type private AcosRegion =
        /// A zero or a subnormal of the width.
        | Subnormal
        /// A normal below 2^-(p + 3): `acos x` is within a sixteenth of an ulp of pi/2.
        | RoundsLikeHalfPi
        /// `|x|` in [2^-(p + 3), 2^-(p - 3)]: straddles where `acos x` first rounds to something other than pi/2
        /// rounded.
        | LeavingHalfPi
        /// Above that, below 1/4.
        | Small
        /// [1/4, 1/2).
        | Moderate
        /// [1/2, 1 - 2^(half - p)]: across 1/sqrt 2, where `sqrt(1 - x^2) / |x|` is 1.
        | UpperHalf
        /// Within `2^half` ulps of 1, below it: `acos x` is tiny, or within as little of pi.
        | NearOne
        /// 1 itself, where `acos` is 0 or pi.
        | One

    let private everyAcosRegion : AcosRegion list =
        [
            AcosRegion.Subnormal
            AcosRegion.RoundsLikeHalfPi
            AcosRegion.LeavingHalfPi
            AcosRegion.Small
            AcosRegion.Moderate
            AcosRegion.UpperHalf
            AcosRegion.NearOne
            AcosRegion.One
        ]

    let private classifyAcosArgument (width : Width) (x : float) : AcosRegion =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let p = layout.FractionBits + 1
        let half = p / 2
        let a = abs x

        if a < Math.ScaleB (1.0, 1 - bias) then
            AcosRegion.Subnormal
        elif a < Math.ScaleB (1.0, -(p + 3)) then
            AcosRegion.RoundsLikeHalfPi
        elif a <= Math.ScaleB (1.0, -(p - 3)) then
            AcosRegion.LeavingHalfPi
        elif a < 0.25 then
            AcosRegion.Small
        elif a < 0.5 then
            AcosRegion.Moderate
        elif a <= 1.0 - Math.ScaleB (1.0, half - p) then
            AcosRegion.UpperHalf
        elif a < 1.0 then
            AcosRegion.NearOne
        else
            AcosRegion.One

    /// Arguments of `acos` in [-1, 1] that are values of `width`, of either sign, weighted evenly across every
    /// `AcosRegion`.
    let private genAcosArgument (width : Width) : Gen<float> =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let p = layout.FractionBits + 1
        let half = p / 2

        let fraction : Gen<float> =
            Gen.choose64 (0L, (1L <<< 52) - 1L)
            |> Gen.map (fun u -> float u / float (1L <<< 52))

        // A magnitude with binary exponent uniform in [lo, hi] and a uniform significand.
        let logUniform (lo : int) (hi : int) : Gen<float> =
            gen {
                let! exponent = Gen.choose (lo, hi)
                let! f = fraction
                return Math.ScaleB (1.0 + f, exponent)
            }

        // Zeros included.
        let subnormal =
            Gen.choose64 (0L, (1L <<< layout.FractionBits) - 1L)
            |> Gen.map (uint64 >> ofMagnitudePattern width)

        // 1 less a count of ulps of the binade below it, 2^-p, log-uniform below 2^half.
        let nearOne =
            gen {
                let! k = Gen.choose (0, half - 1)
                let! low = Gen.choose64 (0L, (1L <<< k) - 1L)
                return nearestOfWidth width ((BigInteger.One <<< p) - BigInteger ((1L <<< k) + low), -p)
            }

        let regions =
            [
                subnormal
                logUniform (1 - bias) (-(p + 4))
                logUniform (-(p + 3)) (-(p - 4))
                logUniform (-(p - 3)) -3
                fraction |> Gen.map (fun f -> 0.25 + 0.25 * f)
                fraction |> Gen.map (fun f -> 0.5 + 0.5 * f)
                nearOne
                Gen.constant 1.0
            ]

        gen {
            let! magnitude = Gen.oneof regions
            let! negative = Gen.elements [ false ; true ]
            let x = if negative then -magnitude else magnitude

            return
                match width with
                | Width.Binary64 -> x
                | Width.Binary32 -> float (float32 x)
        }

    let private checkAcosIsCorrectlyRounded (width : Width) : unit =
        let layout = layoutOfWidth width

        let property (cover : AcosRegion * bool -> unit) (x : float) : bool =
            cover (classifyAcosArgument width x, Double.IsNegative x)
            isCorrectlyRoundedAcosIn layout x (pawPrintAcos width x)

        let coverage =
            CoverageSample.check propertyConfig (Arb.fromGen (genAcosArgument width)) property

        requireCoverage
            coverage
            (everyAcosRegion
             |> List.collect (fun region -> [ (region, false), 12 ; (region, true), 12 ]))

    [<Test>]
    let ``acos is correctly rounded`` () : unit =
        checkAcosIsCorrectlyRounded Width.Binary64

    [<Test>]
    let ``acosSingle is correctly rounded`` () : unit =
        checkAcosIsCorrectlyRounded Width.Binary32

    /// Arguments of `width` in [-1, 1] that a random draw is unlikely to produce, each with its negation: four places
    /// either side of 1/sqrt 2 (where `sqrt(1 - x^2) / |x|` is 1), of 1/4 and 1/2, and of the distance from pi/2 to each
    /// midpoint either side of pi/2 rounded, where `acos x` first rounds to something else; the last sixteen values
    /// below 1, and 1 itself; every power of two up to 1 with its neighbours; and the subnormals next to zero and to
    /// the smallest normal.
    let private acosBoundaryArguments (width : Width) : float list =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1

        let neighbourhood (radius : int) (x : float) : float list =
            let x = nearestOfWidth width (DeterministicMath.decompose x)
            [ -radius .. radius ] |> List.map (fun steps -> stepPattern width steps x)

        let landmarks = [ 1.0 / sqrt 2.0 ; 0.25 ; 0.5 ] |> List.collect (neighbourhood 4)

        // pi/2 rounded is in [1, 2), where half an ulp is 2^-(FractionBits + 1); its midpoints with its neighbours are
        // that either side of it, and `acos x` is `pi/2 - x` to well within an ulp of `x` here.
        let leavingHalfPi =
            let halfPi = DeterministicMath.decompose (roundedHalfPi width)
            let halfUlpExponent = -(layout.FractionBits + 1)

            [
                subtractDyadic halfPi (BigInteger.One, halfUlpExponent)
                subtractDyadic halfPi (BigInteger.MinusOne, halfUlpExponent)
            ]
            |> List.collect (fun (n, e) ->
                let gap = BigInteger.Abs ((n <<< (e + tanReferencePiBits + 1)) - tanReferencePi)
                neighbourhood 4 (nearestOfWidth width (gap, -(tanReferencePiBits + 1)))
            )

        let belowOne = [ -16 .. 0 ] |> List.map (fun steps -> stepPattern width steps 1.0)

        let powersOfTwo =
            [ 1 - bias - layout.FractionBits .. 0 ]
            |> List.collect (fun k -> neighbourhood 1 (Math.ScaleB (1.0, k)))

        let epsilon, minNormal =
            match width with
            | Width.Binary64 -> Double.Epsilon, Math.ScaleB (1.0, -1022)
            | Width.Binary32 -> float Single.Epsilon, Math.ScaleB (1.0, -126)

        landmarks
        @ leavingHalfPi
        @ belowOne
        @ powersOfTwo
        @ neighbourhood 4 epsilon
        @ neighbourhood 4 minNormal
        |> List.filter (fun x -> x >= 0.0 && x <= 1.0)
        |> List.collect (fun x -> [ x ; -x ])
        |> List.distinct

    [<Test>]
    let ``acos is correctly rounded where it leaves pi/2, where its method changes, near both ends and at powers of two``
        ()
        : unit
        =
        [ Width.Binary64 ; Width.Binary32 ]
        |> List.collect (fun width ->
            let layout = layoutOfWidth width

            acosBoundaryArguments width
            |> List.choose (fun x ->
                let actual = pawPrintAcos width x

                if isCorrectlyRoundedAcosIn layout x actual then
                    None
                else
                    Some
                        $"%A{width} acos(%.17g{x}) gave sign %b{fst actual} and magnitude bits %O{snd actual}, which is not correctly rounded"
            )
        )
        |> reportFailures

    [<Test>]
    let ``the acos oracle rejects the neighbours of the right answer`` () : unit =
        // `isCorrectlyRoundedAcosIn` is what every other acos test leans on, so check it is not vacuous: of a correctly
        // rounded answer, the patterns either side of it in the order of the reals, and its negation, it accepts
        // exactly the answer. Next to the zero `acos 1` the neighbours are the smallest subnormals of either sign.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let layout = layoutOfWidth width

            let property (x : float) : bool =
                let answer = pawPrintAcos width x
                let below, above = signedNeighbours layout answer

                let wrong =
                    [
                        yield! Option.toList below
                        yield! Option.toList above
                        yield not (fst answer), snd answer
                    ]

                isCorrectlyRoundedAcosIn layout x answer
                && wrong
                   |> List.forall (fun wrong -> not (isCorrectlyRoundedAcosIn layout x wrong))

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genAcosArgument width)) property)

    [<Test>]
    let ``acos is positive, at most pi, and on the side of pi/2 its argument's sign gives, at both widths`` () : unit =
        // `acos x` is in [0, pi/2] for `x >= 0` and in [pi/2, pi] for `x <= 0`, and pi/2 and pi rounded are values of
        // the format, so rounding cannot take the answer past either. Its sign is positive, a zero's included.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let halfPi = BigInteger (magnitudePatternOf width (roundedHalfPi width))
            let pi = BigInteger (magnitudePatternOf width (roundedPi width))

            let property (x : float) : bool =
                let isNegative, magnitudeBits = pawPrintAcos width x

                not isNegative
                && magnitudeBits <= pi
                && (if Double.IsNegative x then
                        magnitudeBits >= halfPi
                    else
                        magnitudeBits <= halfPi)

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genAcosArgument width)) property)

    [<Test>]
    let ``acos is monotone`` () : unit =
        // Correct rounding of a decreasing function is non-increasing. Each draw checks a pair of adjacent arguments,
        // the pair most likely to be reordered, and a pair of draws.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let nextUp (x : float) : float =
                match width with
                | Width.Binary64 -> Math.BitIncrement x
                | Width.Binary32 -> float (MathF.BitIncrement (asSingle x))

            let property (a : float, b : float) : bool =
                let above = nextUp a

                let adjacent =
                    above > 1.0
                    || orderedPattern (pawPrintAcos width a)
                       >= orderedPattern (pawPrintAcos width above)

                let smaller, larger = if a <= b then a, b else b, a

                adjacent
                && orderedPattern (pawPrintAcos width smaller)
                   >= orderedPattern (pawPrintAcos width larger)

            Check.One (
                propertyConfig,
                Prop.forAll (Arb.fromGen (Gen.zip (genAcosArgument width) (genAcosArgument width))) property
            )

    [<Test>]
    let ``acos agrees with the host libm to within one ulp, at both widths`` () : unit =
        // A sanity check rather than a specification: where the two disagree it is PawPrint that is right, as
        // `acos is correctly rounded` asserts. Measured against MPFR, on six million doubles drawn from ranges like
        // `genAcosArgument`'s and on every float32 in [-1, 1], no libm was ever more than one ulp out: glibc's `acos` on
        // x86-64, 2.40 and 2.44 alike, on 1 253 of the doubles, and macOS/Arm's on 565 934; glibc 2.44's `acosf` was
        // correctly rounded everywhere, glibc 2.40's one ulp out on 5 422 146 float32s, and macOS/Arm's on 475 118.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (x : float) : bool =
                BigInteger.Abs (orderedPattern (pawPrintAcos width x) - orderedPattern (hostAcos width x))
                <= BigInteger.One

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genAcosArgument width)) property)

    [<Test>]
    let ``acos is a pure function of its argument`` () : unit =
        let property (x : float) : bool =
            let single = float (float32 x)

            pawPrintAcos Width.Binary64 x = pawPrintAcos Width.Binary64 x
            && pawPrintAcos Width.Binary32 single = pawPrintAcos Width.Binary32 single

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genAcosArgument Width.Binary64)) property)

    /// The IEEE 754-2019 / C17 F.10.1.1 `acos` special cases at binary64, as (x, expected bits).
    let private acosSpecialCases : (float * uint64) list =
        let ofBits (bits : uint64) : float = BitConverter.UInt64BitsToDouble bits

        [
            // acos(1) is +0: the sign is specified.
            1.0, 0x0000000000000000UL
            // acos(-1) is pi, and acos(±0) pi/2, correctly rounded.
            -1.0, 0x400921FB54442D18UL
            0.0, 0x3FF921FB54442D18UL
            -0.0, 0x3FF921FB54442D18UL
            // The smallest subnormals are far too small to move pi/2.
            Double.Epsilon, 0x3FF921FB54442D18UL
            -Double.Epsilon, 0x3FF921FB54442D18UL
            // |x| > 1 is a domain error, infinities included, and gives `DeterministicMath.quietNaN`.
            ofBits 0x3FF0000000000001UL, 0x7FF8000000000000UL
            ofBits 0xBFF0000000000001UL, 0x7FF8000000000000UL
            2.0, 0x7FF8000000000000UL
            -2.0, 0x7FF8000000000000UL
            Double.MaxValue, 0x7FF8000000000000UL
            -Double.MaxValue, 0x7FF8000000000000UL
            infinity, 0x7FF8000000000000UL
            -infinity, 0x7FF8000000000000UL
            // A NaN propagates with its payload and sign intact, quieted if it was signalling. `Double.NaN` is the
            // *negative* quiet NaN.
            nan, 0xFFF8000000000000UL
            ofBits 0x7FF8000000000000UL, 0x7FF8000000000000UL
            ofBits 0x7FF8000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF8000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF0000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000001UL, 0x7FF8000000000001UL
        ]

    /// The same cases at binary32, as (x, expected bits).
    let private acosSingleSpecialCases : (float32 * uint32) list =
        let ofBits (bits : uint32) : float32 = BitConverter.UInt32BitsToSingle bits

        [
            1.0f, 0x00000000u
            -1.0f, 0x40490FDBu
            0.0f, 0x3FC90FDBu
            -0.0f, 0x3FC90FDBu
            Single.Epsilon, 0x3FC90FDBu
            -Single.Epsilon, 0x3FC90FDBu
            ofBits 0x3F800001u, 0x7FC00000u
            ofBits 0xBF800001u, 0x7FC00000u
            2.0f, 0x7FC00000u
            -2.0f, 0x7FC00000u
            Single.MaxValue, 0x7FC00000u
            -Single.MaxValue, 0x7FC00000u
            infinityf, 0x7FC00000u
            -infinityf, 0x7FC00000u
            nanf, 0xFFC00000u
            ofBits 0x7FC00000u, 0x7FC00000u
            ofBits 0x7FC00123u, 0x7FC00123u
            ofBits 0xFFC00123u, 0xFFC00123u
            ofBits 0x7F800123u, 0x7FC00123u
            ofBits 0xFF800123u, 0xFFC00123u
            ofBits 0x7F800001u, 0x7FC00001u
            ofBits 0x7FBFFFFFu, 0x7FFFFFFFu
        ]

    [<Test>]
    let ``acos matches the C99 special cases`` () : unit =
        let doubles =
            acosSpecialCases
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.acos x)

                if actual = expected then
                    None
                else
                    Some $"acos(%.17g{x}): expected bits %016x{expected}, got %016x{actual}"
            )

        let singles =
            acosSingleSpecialCases
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.acosSingle x)

                if actual = expected then
                    None
                else
                    Some
                        $"acosSingle(bits %08x{BitConverter.SingleToUInt32Bits x}): expected bits %08x{expected}, got %08x{actual}"
            )

        doubles @ singles |> reportFailures

    [<Test>]
    let ``the acos special-case tables agree with the oracle wherever the argument is in the domain`` () : unit =
        // The tables give pi and pi/2 as literal bits; check every row in [-1, 1] against `isCorrectlyRoundedAcosIn`,
        // which rounds `tanReferencePi` by the test's own grid, rather than trusting the transcription.
        let doubles =
            acosSpecialCases
            |> List.filter (fun (x, _) -> abs x <= 1.0)
            |> List.choose (fun (x, expected) ->
                if
                    isCorrectlyRoundedAcosIn
                        binary64Layout
                        x
                        (doubleSignAndMagnitude (BitConverter.UInt64BitsToDouble expected))
                then
                    None
                else
                    Some $"the oracle rejects acos(%.17g{x}) = bits %016x{expected}"
            )

        let singles =
            acosSingleSpecialCases
            |> List.filter (fun (x, _) -> abs x <= 1.0f)
            |> List.choose (fun (x, expected) ->
                if
                    isCorrectlyRoundedAcosIn
                        binary32Layout
                        (float x)
                        (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expected))
                then
                    None
                else
                    Some $"the oracle rejects acosSingle(%.9g{x}) = bits %08x{expected}"
            )

        doubles @ singles |> reportFailures

    /// Where a host libm may answer a row of `acosSpecialCases` other than as PawPrint does, as (x bits, permitted host
    /// bits): where `x` is a NaN, the same NaN quieted with its sign flipped, which macOS/Arm's `acos` gives. Measured,
    /// glibc's `acos` on x86-64, 2.40 and 2.44 alike, keeps a NaN argument's sign and payload, and every libm gives the
    /// positive quiet NaN `DeterministicMath.quietNaN` for every argument beyond 1 in magnitude.
    let private acosHostAlternatives : Map<uint64, uint64> =
        acosSpecialCases
        |> List.filter (fun (x, _) -> Double.IsNaN x)
        |> List.map (fun (x, expected) -> BitConverter.DoubleToUInt64Bits x, expected ^^^ 0x8000000000000000UL)
        |> Map.ofList

    /// `acosHostAlternatives` for `acosSingleSpecialCases`. Where the argument is outside the domain, the negative quiet
    /// NaN, which glibc 2.44's `acosf` on x86-64 gives at either sign where glibc 2.40's and macOS/Arm's give the
    /// positive one; and at -1, pi rounded down a ulp, `0x40490FDA`, which macOS/Arm's `acosf` gives. All measured; every
    /// libm measured keeps a NaN argument's sign and payload at binary32.
    let private acosSingleHostAlternatives : Map<uint32, uint32> =
        acosSingleSpecialCases
        |> List.choose (fun (x, expected) ->
            let key = BitConverter.SingleToUInt32Bits x

            if abs x > 1.0f then Some (key, 0xFFC00000u)
            elif x = -1.0f then Some (key, expected - 1u)
            else None
        )
        |> Map.ofList

    [<Test>]
    let ``the host agrees about the acos special cases`` () : unit =
        let doubles =
            acosSpecialCases
            |> List.map (fun (x, expected) ->
                BitConverter.DoubleToUInt64Bits x, expected, BitConverter.DoubleToUInt64Bits (Math.Acos x)
            )
            |> hostSpecialCaseFailures "Math.Acos" acosHostAlternatives (sprintf "%016x")

        let singles =
            acosSingleSpecialCases
            |> List.map (fun (x, expected) ->
                BitConverter.SingleToUInt32Bits x, expected, BitConverter.SingleToUInt32Bits (MathF.Acos x)
            )
            |> hostSpecialCaseFailures "MathF.Acos" acosSingleHostAlternatives (sprintf "%08x")

        doubles @ singles |> reportFailures

    [<Test>]
    let ``acos of an argument beyond 1 in magnitude is the quiet NaN, at both widths`` () : unit =
        // Bit patterns above 1's, up to and including the infinity's: within sixteen ulps of 1 half the time, and
        // otherwise anywhere, at either sign.
        let beyondOne (onePattern : int64) (infinityPattern : int64) : Gen<int64 * bool> =
            Gen.zip
                (Gen.oneof
                    [
                        Gen.choose (1, 16) |> Gen.map (fun steps -> onePattern + int64 steps)
                        Gen.choose64 (onePattern + 1L, infinityPattern)
                    ])
                (Gen.elements [ false ; true ])

        let doubleProperty (pattern : int64, negative : bool) : bool =
            let magnitude = BitConverter.Int64BitsToDouble pattern
            let x = if negative then -magnitude else magnitude
            BitConverter.DoubleToUInt64Bits (DeterministicMath.acos x) = 0x7FF8000000000000UL

        Check.One (
            propertyConfig,
            Prop.forAll
                (Arb.fromGen (beyondOne (BitConverter.DoubleToInt64Bits 1.0) (BitConverter.DoubleToInt64Bits infinity)))
                doubleProperty
        )

        let singleProperty (pattern : int64, negative : bool) : bool =
            let magnitude = BitConverter.Int32BitsToSingle (int32 pattern)
            let x = if negative then -magnitude else magnitude
            BitConverter.SingleToUInt32Bits (DeterministicMath.acosSingle x) = 0x7FC00000u

        Check.One (
            propertyConfig,
            Prop.forAll
                (Arb.fromGen (
                    beyondOne
                        (int64 (BitConverter.SingleToInt32Bits 1.0f))
                        (int64 (BitConverter.SingleToInt32Bits infinityf))
                ))
                singleProperty
        )

    [<Test>]
    let ``acos returns every NaN quieted, with its sign and payload, at both widths`` () : unit =
        let doubleProperty (bits : uint64) : bool =
            BitConverter.DoubleToUInt64Bits (DeterministicMath.acos (BitConverter.UInt64BitsToDouble bits)) = (bits
                                                                                                               ||| 0x0008_0000_0000_0000UL)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genDoubleNaNBits) doubleProperty)

        let singleProperty (bits : uint32) : bool =
            BitConverter.SingleToUInt32Bits (DeterministicMath.acosSingle (BitConverter.UInt32BitsToSingle bits)) = (bits
                                                                                                                     ||| 0x0040_0000u)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSingleNaNBits) singleProperty)

    [<Test>]
    let ``acos is correctly rounded at ±1/2, next to ±1, and either side of where it leaves pi/2`` () : unit =
        // From MPFR. Not in the special-case tables, which the host is held to as well: macOS/Arm's `acos` is a ulp out
        // at 1/2 and at -2^-54.
        let doubles =
            [
                0.5, 0x3FF0C152382D7366UL
                -0.5, 0x4000C152382D7366UL
                Math.BitDecrement 1.0, 0x3E50000000000000UL
                -(Math.BitDecrement 1.0), 0x400921FB52442D18UL
                Math.ScaleB (1.0, -54), 0x3FF921FB54442D18UL
                -(Math.ScaleB (1.0, -54)), 0x3FF921FB54442D19UL
                Math.ScaleB (1.0, -53), 0x3FF921FB54442D18UL
                -(Math.ScaleB (1.0, -53)), 0x3FF921FB54442D19UL
            ]
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.acos x)

                if actual = expected then
                    None
                else
                    Some $"acos(%.17g{x}): expected bits %016x{expected}, got %016x{actual}"
            )

        let singles =
            [
                0.5f, 0x3F860A92u
                -0.5f, 0x40060A92u
                MathF.BitDecrement 1.0f, 0x39B504F3u
                -(MathF.BitDecrement 1.0f), 0x40490A32u
                MathF.ScaleB (1.0f, -24), 0x3FC90FDAu
                -(MathF.ScaleB (1.0f, -24)), 0x3FC90FDBu
                MathF.ScaleB (1.0f, -23), 0x3FC90FDAu
                -(MathF.ScaleB (1.0f, -23)), 0x3FC90FDCu
            ]
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.acosSingle x)

                if actual = expected then
                    None
                else
                    Some
                        $"acosSingle(bits %08x{BitConverter.SingleToUInt32Bits x}): expected bits %08x{expected}, got %08x{actual}"
            )

        doubles @ singles |> reportFailures

    [<Test>]
    let ``acosSingle is correctly rounded at the two float32s whose correctly rounded double acos is a binary32 midpoint``
        ()
        : unit
        =
        // An exhaustive MPFR search of the float32s in [-1, 1] found exactly two arguments, `0x1.110b46p-26` and
        // `0x1.04c444p-12`, where the correctly rounded double acos is a binary32 midpoint, and at both the real value
        // is above it while tying to even goes down: narrowing that double gives the float32 a ulp below the right one.
        // Rounding straight to binary32 has to decide from the value itself which side it is on.
        [
            0x328885A3u, 0x3FC90FDBu, 0x3FF921FB50000000UL
            0x39826222u, 0x3FC907B5u, 0x3FF920F690000000UL
        ]
        |> List.collect (fun (xBits, expectedSingle, expectedDouble) ->
            let x = BitConverter.UInt32BitsToSingle xBits
            let single = BitConverter.SingleToUInt32Bits (DeterministicMath.acosSingle x)
            let double = BitConverter.DoubleToUInt64Bits (DeterministicMath.acos (float x))

            [
                if single <> expectedSingle then
                    $"acosSingle(%.9g{x}): expected bits %08x{expectedSingle}, got %08x{single}"
                if double <> expectedDouble then
                    $"acos(%.9g{x}): expected bits %016x{expectedDouble}, got %016x{double}"
                if
                    not (
                        isCorrectlyRoundedAcosIn
                            binary32Layout
                            (float x)
                            (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expectedSingle))
                    )
                then
                    $"the oracle rejects acosSingle(%.9g{x}) = bits %08x{expectedSingle}"
                if
                    not (
                        isCorrectlyRoundedAcosIn
                            binary64Layout
                            (float x)
                            (doubleSignAndMagnitude (BitConverter.UInt64BitsToDouble expectedDouble))
                    )
                then
                    $"the oracle rejects acos(%.9g{x}) = bits %016x{expectedDouble}"
            ]
        )
        |> reportFailures

    /// `sum over j >= 0 of u^j / (2j + first)!` in fixed point with `referenceBits` fractional bits, for `u` in fixed
    /// point in [0, 1] and `first` of 1 or 2: with `u = m^2`, `sinh m / m` for `first = 1`, and `(cosh m - 1) / m^2`
    /// for `first = 2`. Every term is positive and the first exact, and each of the at most hundred or so terms is
    /// truncated twice, so the sum is off from that of the `u` given by under 2^-1390, on a value of at least 1/2.
    let private referenceHyperbolicSeries (first : int) (u : BigInteger) : BigInteger =
        if first <> 1 && first <> 2 then
            failwith $"referenceHyperbolicSeries: first term index %d{first} is neither 1 nor 2"

        let mutable term = referenceScale / BigInteger first
        let mutable series = BigInteger.Zero
        let mutable k = first

        while not term.IsZero do
            series <- series + term
            term <- referenceMultiply term u / BigInteger ((k + 1) * (k + 2))
            k <- k + 2

        series

    /// `m^2` for a dyadic `m = n * 2^e`, in fixed point with `referenceBits` fractional bits, floored.
    let private referenceSquare (n : BigInteger, e : int) : BigInteger =
        let shift = 2 * e + referenceBits
        if shift >= 0 then (n * n) <<< shift else (n * n) >>> -shift

    /// `e^m` and `e^-m` for a dyadic `m = n * 2^e` of at least 1 with no bits below 2^-`referenceBits`, as
    /// `(up, down, exponent)` with `e^m ≈ up * 2^exponent` and `e^-m ≈ down * 2^exponent`. Both come from
    /// `referenceExpOfFixed`, `m` being exact at `referenceBits` places, and are good to under 2^-1370 relative for `m`
    /// below 1024, where `k`, the multiple of ln 2 taken out, is under 1480. `caller` names the function in a failure.
    let private referenceExpAndInverse (caller : string) (n : BigInteger, e : int) : BigInteger * BigInteger * int =
        if e + referenceBits < 0 then
            failwith $"%s{caller}: %O{n} * 2^%d{e} has bits below 2^-%d{referenceBits}"

        // e^m = expR * 2^(k - referenceBits), with k at least 2 since m is at least 1; and
        // e^-m = 2^(referenceBits - k) / expR = (referenceScale^2 / expR) * 2^(-k - referenceBits).
        let expR, k = referenceExpOfFixed (n <<< (e + referenceBits))
        expR <<< (2 * k), (referenceScale * referenceScale) / expR, -referenceBits - k

    /// The sign of `a * 2^aExponent - value * 2^valueExponent`, for a positive `value` known to far better than
    /// 2^-1300 relative; `None` where the two are within 2^-1300 of each other relative to `value`, too close for that
    /// knowledge to decide.
    let private signAgainstReference
        (a : BigInteger, aExponent : int)
        (value : BigInteger, valueExponent : int)
        : int option
        =
        let common = min aExponent valueExponent
        let lhs = a <<< (aExponent - common)
        let rhs = value <<< (valueExponent - common)
        let difference = lhs - rhs

        if BigInteger.Abs difference <= (rhs >>> 1300) then
            None
        else
            Some difference.Sign

    /// The sign of `a - sinh(n * 2^e)`, for a finite non-negative double `a` and a strictly positive dyadic `n * 2^e`.
    /// `sinh` is evaluated on the test side, from its Taylor series below 1 and from `referenceExpOfFixed` above, neither
    /// of which shares anything with `DeterministicMath.asinh`'s logarithm or series; from 1024 up it exceeds every
    /// double, so the answer there is -1 without evaluating it.
    ///
    /// Below 1, `sinh m = m S` with `S = referenceHyperbolicSeries 1` of `m^2` floored, which moves `S` by under
    /// 2^-1399, so `S` is off by under 2^-1390 on a value of at least 1, and `m S` is formed exactly, so is good to
    /// that relative to `sinh m` however small `m` is. From 1, `sinh m = (E - 1/E) / 2` with `E = e^m` and `1/E` from
    /// `referenceExpAndInverse`, each good to under 2^-1370 relative; the difference is then good to `coth 1` times
    /// that, under 2^-1369. Fails rather than guessing when `a` is within 2^-1300 of `sinh m` relative to it.
    let private compareSinhWith (a : float) (n : BigInteger, e : int) : int =
        if n.Sign <= 0 then
            failwith $"compareSinhWith: %O{n} * 2^%d{e} is not strictly positive"

        if not (Double.IsFinite a) || Double.IsNegative a then
            failwith $"compareSinhWith: %.17g{a} is not finite and non-negative"

        if compareDyadic (n, e) (BigInteger.One, 10) >= 0 then
            // sinh 1024 > e^1024 / 4 > 2^1475, beyond every double.
            -1
        else

        // sinh m = value * 2^valueExponent.
        let value, valueExponent =
            if compareDyadic (n, e) (BigInteger.One, 0) < 0 then
                n * referenceHyperbolicSeries 1 (referenceSquare (n, e)), e - referenceBits
            else
                let up, down, exponent = referenceExpAndInverse "compareSinhWith" (n, e)
                up - down, exponent - 1

        match signAgainstReference (DeterministicMath.decompose a) (value, valueExponent) with
        | Some sign -> sign
        | None ->
            failwith
                $"compareSinhWith: %.17g{a} is within 2^-1300 of sinh(%O{n} * 2^%d{e}); the reference cannot decide"

    /// Whether the value of `layout` with sign `isNegative` and magnitude bit pattern `magnitudeBits` is `asinh x`
    /// rounded to nearest, for a finite double `x`. Decided without computing any logarithm or inverse hyperbolic
    /// function. `asinh` is odd, so the answer carries the sign of `x`, a zero's included, as C17 F.10.2.2 asks of
    /// `asinh(±0)`; and it is increasing, so the magnitude is the nearest exactly when `|x|` lies between the
    /// hyperbolic sines of the midpoints the pattern makes with its neighbours, which `gridValue` and `midpointDyadic`
    /// form exactly and `compareSinhWith` places. The bottom of the grid has no lower midpoint; the top is infinity,
    /// which no finite `x` reaches.
    ///
    /// No tie can occur, so the bracketing is strict. A midpoint is a non-zero rational `q`, and `asinh x = q` would make
    /// `sinh q = x` rational, which it is not: `e^q` is transcendental by Lindemann–Weierstrass, and `sinh q = s` makes
    /// `e^q` a root of `t^2 - 2 s t - 1`, which it could not be for a rational `s`.
    let private isCorrectlyRoundedAsinhIn
        (layout : BinaryLayout)
        (x : float)
        (isNegative : bool, magnitudeBits : BigInteger)
        : bool
        =
        if not (Double.IsFinite x) then
            failwith $"isCorrectlyRoundedAsinhIn: %.17g{x} is not finite"

        let top = infinityBits layout

        if
            isNegative <> Double.IsNegative x
            || magnitudeBits.Sign < 0
            || magnitudeBits > top
        then
            false
        elif x = 0.0 then
            magnitudeBits.IsZero
        else

        let a = abs x
        let here = gridValue layout magnitudeBits

        let aboveLowerMidpoint =
            magnitudeBits.IsZero
            || compareSinhWith a (midpointDyadic (gridValue layout (magnitudeBits - BigInteger.One)) here) > 0

        let belowUpperMidpoint =
            magnitudeBits = top
            || compareSinhWith a (midpointDyadic here (gridValue layout (magnitudeBits + BigInteger.One))) < 0

        aboveLowerMidpoint && belowUpperMidpoint

    /// PawPrint's `asinh x` at `width`, as a sign and a magnitude bit pattern. At `Binary32`, `x` must be a float32
    /// value.
    let private pawPrintAsinh (width : Width) (x : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (DeterministicMath.asinh x)
        | Width.Binary32 -> singleSignAndMagnitude (DeterministicMath.asinhSingle (asSingle x))

    /// The host's `Math.Asinh` or `MathF.Asinh`, as `pawPrintAsinh`.
    let private hostAsinh (width : Width) (x : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (Math.Asinh x)
        | Width.Binary32 -> singleSignAndMagnitude (MathF.Asinh (asSingle x))

    /// Where a finite `asinh` argument lies, for a result of a given width with `p` significand bits, `half` being
    /// `p / 2` rounded down. Only `|x|` matters, `asinh` being odd. `asinh x` is `x` until `x^3 / 6` reaches half an
    /// ulp of it, near `|x| = 2^-half`; and `asinh x` is `ln(2 |x|) + 1 / (4 x^2)` to within `3 / (32 x^4)`, the
    /// second term falling below half an ulp of the first near `|x| = 2^(half - 2)`.
    [<RequireQualifiedAccess>]
    type private AsinhRegion =
        /// A zero or a subnormal of the width.
        | Subnormal
        /// A normal below 2^-(half + 2): `x - asinh x` is under a sixteenth of an ulp of `x`.
        | ReturnsArgument
        /// `|x|` in [2^-(half + 2), 2^-(half - 3)]: straddles where `asinh x` first rounds to something other than `x`.
        | LeavingArgument
        /// Above that, below 1/4.
        | Small
        /// [1/4, 4).
        | Moderate
        /// [4, 2^(half + 4)): `1 / (4 x^2)` still moves the result.
        | Large
        /// [2^(half + 4), 2^emax): `asinh x` is `ln(2 |x|)` to well within an ulp.
        | Huge
        /// The top binade, up to the largest finite value, where `x^2` overflows the format many times over.
        | TopBinade

    let private everyAsinhRegion : AsinhRegion list =
        [
            AsinhRegion.Subnormal
            AsinhRegion.ReturnsArgument
            AsinhRegion.LeavingArgument
            AsinhRegion.Small
            AsinhRegion.Moderate
            AsinhRegion.Large
            AsinhRegion.Huge
            AsinhRegion.TopBinade
        ]

    let private classifyAsinhArgument (width : Width) (x : float) : AsinhRegion =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let half = (layout.FractionBits + 1) / 2
        let a = abs x

        if a < Math.ScaleB (1.0, 1 - bias) then
            AsinhRegion.Subnormal
        elif a < Math.ScaleB (1.0, -(half + 2)) then
            AsinhRegion.ReturnsArgument
        elif a <= Math.ScaleB (1.0, -(half - 3)) then
            AsinhRegion.LeavingArgument
        elif a < 0.25 then
            AsinhRegion.Small
        elif a < 4.0 then
            AsinhRegion.Moderate
        elif a < Math.ScaleB (1.0, half + 4) then
            AsinhRegion.Large
        elif a < Math.ScaleB (1.0, bias) then
            AsinhRegion.Huge
        else
            AsinhRegion.TopBinade

    /// Finite arguments of `asinh` that are values of `width`, of either sign, weighted evenly across every
    /// `AsinhRegion`.
    let private genAsinhArgument (width : Width) : Gen<float> =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let half = (layout.FractionBits + 1) / 2

        let fraction : Gen<float> =
            Gen.choose64 (0L, (1L <<< 52) - 1L)
            |> Gen.map (fun u -> float u / float (1L <<< 52))

        // A magnitude with binary exponent uniform in [lo, hi] and a uniform significand.
        let logUniform (lo : int) (hi : int) : Gen<float> =
            gen {
                let! exponent = Gen.choose (lo, hi)
                let! f = fraction
                return Math.ScaleB (1.0 + f, exponent)
            }

        // Zeros included.
        let subnormal =
            Gen.choose64 (0L, (1L <<< layout.FractionBits) - 1L)
            |> Gen.map (uint64 >> ofMagnitudePattern width)

        // Every pattern of the top binade, its largest finite value included, which narrowing a double drawn from
        // the binade to float32 could round past.
        let topBinade =
            Gen.choose64 (0L, (1L <<< layout.FractionBits) - 1L)
            |> Gen.map (fun low ->
                ofMagnitudePattern width ((uint64 (2 * bias) <<< layout.FractionBits) ||| uint64 low)
            )

        let regions =
            [
                subnormal
                logUniform (1 - bias) (-(half + 3))
                logUniform (-(half + 2)) (-(half - 3) - 1)
                logUniform (-(half - 3)) -3
                fraction |> Gen.map (fun f -> 0.25 + 3.75 * f)
                logUniform 2 (half + 3)
                logUniform (half + 4) (bias - 1)
                topBinade
            ]

        gen {
            let! magnitude = Gen.oneof regions
            let! negative = Gen.elements [ false ; true ]
            let x = if negative then -magnitude else magnitude

            return
                match width with
                | Width.Binary64 -> x
                | Width.Binary32 -> float (float32 x)
        }

    let private checkAsinhIsCorrectlyRounded (width : Width) : unit =
        let layout = layoutOfWidth width

        let property (cover : AsinhRegion -> unit) (x : float) : bool =
            cover (classifyAsinhArgument width x)
            isCorrectlyRoundedAsinhIn layout x (pawPrintAsinh width x)

        let coverage =
            CoverageSample.check propertyConfig (Arb.fromGen (genAsinhArgument width)) property

        requireCoverage coverage (everyAsinhRegion |> List.map (fun region -> region, 25))

    [<Test>]
    let ``asinh is correctly rounded`` () : unit =
        checkAsinhIsCorrectlyRounded Width.Binary64

    [<Test>]
    let ``asinhSingle is correctly rounded`` () : unit =
        checkAsinhIsCorrectlyRounded Width.Binary32

    /// Arguments of `width` that a random draw is unlikely to produce, each with its negation: in each binade near
    /// where `asinh x` first rounds to something other than `x`, the argument where it does, with four neighbours either
    /// side; four places either side of 1/8, 1/4, 1/2, 1, 2 and 4, and of `1 / (2 sqrt 2)`, where `|x| + sqrt(x^2 + 1)`
    /// is `sqrt 2`; one place either side of `sinh(j ln 2 / 2)` for every `j` up to the top of the range, where the
    /// result crosses a multiple of `ln 2 / 2`; every power of two with its neighbours; the subnormals next to zero and
    /// to the smallest normal; and the largest finite value and the one below it.
    let private asinhBoundaryArguments (width : Width) : float list =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let p = layout.FractionBits + 1
        let half = p / 2

        let neighbourhood (radius : int) (x : float) : float list =
            let x = nearestOfWidth width (DeterministicMath.decompose x)
            [ -radius .. radius ] |> List.map (fun steps -> stepPattern width steps x)

        // In the binade [2^k, 2^(k+1)), `x - asinh x ≈ x^3 / 6` first reaches half an ulp, 2^(k - p), at
        // `cbrt(3 * 2^(k - p + 1))`.
        let leavingArgument =
            [ -(half + 3) .. -(half - 3) ]
            |> List.collect (fun k -> neighbourhood 4 (Math.Cbrt (3.0 * Math.ScaleB (1.0, k - p + 1))))

        let landmarks =
            [ 0.125 ; 0.25 ; 0.5 ; 1.0 ; 2.0 ; 4.0 ; 1.0 / (2.0 * sqrt 2.0) ]
            |> List.collect (neighbourhood 4)

        // sinh(j ln 2 / 2) = (2^(j/2) - 2^(-j/2)) / 2 = sqrt(2^j) (2^j - 1) 2^(-j - 1): for even `j` the exact dyadic
        // `(2^j - 1) 2^(-j/2 - 1)`, and for odd `j` that with sqrt 2 floored to 200 places, rounded to the width.
        let multiplesOfHalfLnTwo =
            let rootTwo = DeterministicMath.integerSqrt (BigInteger 2 <<< 400)

            [ 1 .. 2 * (bias + 2) ]
            |> List.map (fun j ->
                let numerator = (BigInteger.One <<< j) - BigInteger.One

                if j % 2 = 0 then
                    nearestOfWidth width (numerator, -(j / 2) - 1)
                else
                    nearestOfWidth width (rootTwo * numerator, -200 - (j + 1) / 2 - 1)
            )
            |> List.filter Double.IsFinite
            |> List.collect (neighbourhood 1)

        let powersOfTwo =
            [ 1 - bias - layout.FractionBits .. bias ]
            |> List.collect (fun k -> neighbourhood 1 (Math.ScaleB (1.0, k)))

        let maxPattern = (uint64 (2 * bias + 1) <<< layout.FractionBits) - 1UL

        let epsilon, minNormal =
            match width with
            | Width.Binary64 -> Double.Epsilon, Math.ScaleB (1.0, -1022)
            | Width.Binary32 -> float Single.Epsilon, Math.ScaleB (1.0, -126)

        leavingArgument
        @ landmarks
        @ multiplesOfHalfLnTwo
        @ powersOfTwo
        @ neighbourhood 4 epsilon
        @ neighbourhood 4 minNormal
        @ [
            ofMagnitudePattern width maxPattern
            ofMagnitudePattern width (maxPattern - 1UL)
        ]
        |> List.filter (fun x -> Double.IsFinite x && x > 0.0)
        |> List.collect (fun x -> [ x ; -x ])
        |> List.distinct

    [<Test>]
    let ``asinh is correctly rounded where it leaves its argument, at multiples of ln 2 / 2, powers of two and ends of the range``
        ()
        : unit
        =
        [ Width.Binary64 ; Width.Binary32 ]
        |> List.collect (fun width ->
            let layout = layoutOfWidth width

            asinhBoundaryArguments width
            |> List.choose (fun x ->
                let actual = pawPrintAsinh width x

                if isCorrectlyRoundedAsinhIn layout x actual then
                    None
                else
                    Some
                        $"%A{width} asinh(%.17g{x}) gave sign %b{fst actual} and magnitude bits %O{snd actual}, which is not correctly rounded"
            )
        )
        |> reportFailures

    [<Test>]
    let ``the asinh oracle rejects the neighbours of the right answer`` () : unit =
        // `isCorrectlyRoundedAsinhIn` is what every other asinh test leans on, so check it is not vacuous: of a correctly
        // rounded answer, the patterns either side of it in the order of the reals, and its negation, it accepts
        // exactly the answer. Next to a zero the neighbours are the smallest subnormals of either sign.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let layout = layoutOfWidth width

            let property (x : float) : bool =
                let answer = pawPrintAsinh width x
                let below, above = signedNeighbours layout answer

                let wrong =
                    [
                        yield! Option.toList below
                        yield! Option.toList above
                        yield not (fst answer), snd answer
                    ]

                isCorrectlyRoundedAsinhIn layout x answer
                && wrong
                   |> List.forall (fun wrong -> not (isCorrectlyRoundedAsinhIn layout x wrong))

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genAsinhArgument width)) property)

    [<Test>]
    let ``asinh is odd, bit for bit, at both widths`` () : unit =
        // IEEE 754-2019 clause 9.2 requires an operation defined by an odd function to be odd under roundTiesToEven, so
        // the sign is the only bit `-x` may change.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (x : float) : bool =
                let isNegative, magnitudeBits = pawPrintAsinh width x
                pawPrintAsinh width -x = (not isNegative, magnitudeBits)

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genAsinhArgument width)) property)

    [<Test>]
    let ``asinh keeps its argument's sign and moves towards zero, at both widths`` () : unit =
        // `0 < asinh x < x` for every positive x, and `x` is a value of the format, so rounding cannot take the answer
        // past it.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (x : float) : bool =
                let isNegative, magnitudeBits = pawPrintAsinh width x

                isNegative = Double.IsNegative x
                && magnitudeBits <= BigInteger (magnitudePatternOf width x)

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genAsinhArgument width)) property)

    [<Test>]
    let ``asinh is monotone`` () : unit =
        // Correct rounding of an increasing function gives a non-decreasing one. Adjacent arguments are the pairs most
        // likely to be reordered, so each draw checks one such pair too.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let nextUp (x : float) : float =
                match width with
                | Width.Binary64 -> Math.BitIncrement x
                | Width.Binary32 -> float (MathF.BitIncrement (asSingle x))

            let property (a : float, b : float) : bool =
                let smaller, larger = if a <= b then a, b else b, a
                let above = nextUp a

                orderedPattern (pawPrintAsinh width smaller)
                <= orderedPattern (pawPrintAsinh width larger)
                && (not (Double.IsFinite above)
                    || orderedPattern (pawPrintAsinh width a)
                       <= orderedPattern (pawPrintAsinh width above))

            Check.One (
                propertyConfig,
                Prop.forAll (Arb.fromGen (Gen.zip (genAsinhArgument width) (genAsinhArgument width))) property
            )

    [<Test>]
    let ``asinh agrees with the host libm to within two ulps, at both widths`` () : unit =
        // A sanity check rather than a specification: where the two disagree it is PawPrint that is right, as `asinh is
        // correctly rounded` asserts. Measured against MPFR, on six million doubles spread like `genAsinhArgument`'s and
        // on every finite float32: glibc 2.44's `asinh` and `asinhf` on x86-64 were correctly rounded on every one;
        // macOS/Arm's `asinh` was one ulp out on 745 633 of the doubles, and its `asinhf` on 374 056 of the float32s,
        // never more. The bound is two because a host outside the devshell may have an older glibc, which is further
        // out: 2.40's `asinh` was one ulp out on 747 395 of the doubles and two on 20, and its `asinhf` one ulp out on
        // 619 605 428 of the float32s and two on 2 748, never more.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (x : float) : bool =
                BigInteger.Abs (orderedPattern (pawPrintAsinh width x) - orderedPattern (hostAsinh width x))
                <= BigInteger 2

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genAsinhArgument width)) property)

    [<Test>]
    let ``asinh is a pure function of its argument`` () : unit =
        let property (x : float) : bool =
            let single = float (float32 x)

            pawPrintAsinh Width.Binary64 x = pawPrintAsinh Width.Binary64 x
            && pawPrintAsinh Width.Binary32 single = pawPrintAsinh Width.Binary32 single

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genAsinhArgument Width.Binary64)) property)

    /// The IEEE 754-2019 / C17 F.10.2.2 `asinh` special cases at binary64, and a few exact answers, as (x, expected
    /// bits).
    let private asinhSpecialCases : (float * uint64) list =
        let ofBits (bits : uint64) : float = BitConverter.UInt64BitsToDouble bits

        [
            // asinh(±0) is ±0, asinh(±infinity) is ±infinity: the signs are specified.
            0.0, 0x0000000000000000UL
            -0.0, 0x8000000000000000UL
            infinity, 0x7FF0000000000000UL
            -infinity, 0xFFF0000000000000UL
            // The smallest subnormals and the smallest normal are their own answers.
            Double.Epsilon, 0x0000000000000001UL
            -Double.Epsilon, 0x8000000000000001UL
            Math.ScaleB (1.0, -1022), 0x0010000000000000UL
            // asinh 1 = ln(1 + sqrt 2), correctly rounded.
            1.0, 0x3FEC34366179D427UL
            -1.0, 0xBFEC34366179D427UL
            // The largest doubles, whose squares overflow, give ln(2 |x|) correctly rounded.
            Double.MaxValue, 0x408633CE8FB9F87EUL
            Double.MinValue, 0xC08633CE8FB9F87EUL
            // A NaN propagates with its payload and sign intact, quieted if it was signalling. `Double.NaN` is the
            // *negative* quiet NaN.
            nan, 0xFFF8000000000000UL
            ofBits 0x7FF8000000000000UL, 0x7FF8000000000000UL
            ofBits 0x7FF8000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF8000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF0000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000001UL, 0x7FF8000000000001UL
        ]

    /// The same cases at binary32, as (x, expected bits).
    let private asinhSingleSpecialCases : (float32 * uint32) list =
        let ofBits (bits : uint32) : float32 = BitConverter.UInt32BitsToSingle bits

        [
            0.0f, 0x00000000u
            -0.0f, 0x80000000u
            infinityf, 0x7F800000u
            -infinityf, 0xFF800000u
            Single.Epsilon, 0x00000001u
            -Single.Epsilon, 0x80000001u
            MathF.ScaleB (1.0f, -126), 0x00800000u
            1.0f, 0x3F61A1B3u
            -1.0f, 0xBF61A1B3u
            Single.MaxValue, 0x42B2D4FCu
            Single.MinValue, 0xC2B2D4FCu
            nanf, 0xFFC00000u
            ofBits 0x7FC00000u, 0x7FC00000u
            ofBits 0x7FC00123u, 0x7FC00123u
            ofBits 0xFFC00123u, 0xFFC00123u
            ofBits 0x7F800123u, 0x7FC00123u
            ofBits 0xFF800123u, 0xFFC00123u
            ofBits 0x7F800001u, 0x7FC00001u
            ofBits 0x7FBFFFFFu, 0x7FFFFFFFu
        ]

    [<Test>]
    let ``asinh matches the C99 special cases`` () : unit =
        let doubles =
            asinhSpecialCases
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.asinh x)

                if actual = expected then
                    None
                else
                    Some $"asinh(%.17g{x}): expected bits %016x{expected}, got %016x{actual}"
            )

        let singles =
            asinhSingleSpecialCases
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.asinhSingle x)

                if actual = expected then
                    None
                else
                    Some
                        $"asinhSingle(bits %08x{BitConverter.SingleToUInt32Bits x}): expected bits %08x{expected}, got %08x{actual}"
            )

        doubles @ singles |> reportFailures

    [<Test>]
    let ``the asinh special-case tables agree with the oracle wherever the argument is finite`` () : unit =
        // The tables give asinh 1 and asinh of the largest values as literal bits, from MPFR; check every finite row
        // against `isCorrectlyRoundedAsinhIn` rather than trusting the transcription.
        let doubles =
            asinhSpecialCases
            |> List.filter (fun (x, _) -> Double.IsFinite x)
            |> List.choose (fun (x, expected) ->
                if
                    isCorrectlyRoundedAsinhIn
                        binary64Layout
                        x
                        (doubleSignAndMagnitude (BitConverter.UInt64BitsToDouble expected))
                then
                    None
                else
                    Some $"the oracle rejects asinh(%.17g{x}) = bits %016x{expected}"
            )

        let singles =
            asinhSingleSpecialCases
            |> List.filter (fun (x, _) -> Single.IsFinite x)
            |> List.choose (fun (x, expected) ->
                if
                    isCorrectlyRoundedAsinhIn
                        binary32Layout
                        (float x)
                        (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expected))
                then
                    None
                else
                    Some $"the oracle rejects asinhSingle(%.9g{x}) = bits %08x{expected}"
            )

        doubles @ singles |> reportFailures

    /// Where a host libm may answer a row of `asinhSpecialCases` other than as PawPrint does, as (x bits, permitted host
    /// bits): at the largest finite values, `ln(2 |x|)` a ulp below the correctly rounded value in magnitude, which
    /// glibc 2.40's `asinh` on x86-64 and macOS/Arm's give. Measured; glibc 2.44's is correctly rounded there, and every
    /// libm measured keeps a NaN argument's sign and payload, quietening it.
    let private asinhHostAlternatives : Map<uint64, uint64> =
        asinhSpecialCases
        |> List.filter (fun (x, _) -> abs x = Double.MaxValue)
        |> List.map (fun (x, expected) -> BitConverter.DoubleToUInt64Bits x, expected - 1UL)
        |> Map.ofList

    [<Test>]
    let ``the host agrees about the asinh special cases`` () : unit =
        // Every libm measured, glibc 2.40 and 2.44 on x86-64 and macOS/Arm's, agrees with every row of the binary32
        // table, so it admits no alternative.
        let doubles =
            asinhSpecialCases
            |> List.map (fun (x, expected) ->
                BitConverter.DoubleToUInt64Bits x, expected, BitConverter.DoubleToUInt64Bits (Math.Asinh x)
            )
            |> hostSpecialCaseFailures "Math.Asinh" asinhHostAlternatives (sprintf "%016x")

        let singles =
            asinhSingleSpecialCases
            |> List.map (fun (x, expected) ->
                BitConverter.SingleToUInt32Bits x, expected, BitConverter.SingleToUInt32Bits (MathF.Asinh x)
            )
            |> hostSpecialCaseFailures "MathF.Asinh" Map.empty (sprintf "%08x")

        doubles @ singles |> reportFailures

    [<Test>]
    let ``asinh returns every NaN quieted, with its sign and payload, at both widths`` () : unit =
        let doubleProperty (bits : uint64) : bool =
            BitConverter.DoubleToUInt64Bits (DeterministicMath.asinh (BitConverter.UInt64BitsToDouble bits)) = (bits
                                                                                                                ||| 0x0008_0000_0000_0000UL)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genDoubleNaNBits) doubleProperty)

        let singleProperty (bits : uint32) : bool =
            BitConverter.SingleToUInt32Bits (DeterministicMath.asinhSingle (BitConverter.UInt32BitsToSingle bits)) = (bits
                                                                                                                      ||| 0x0040_0000u)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSingleNaNBits) singleProperty)

    [<Test>]
    let ``asinh is correctly rounded at small powers of two and at 1/8, 1/2 and 2`` () : unit =
        // From MPFR. Not in the special-case tables, which the host is held to as well: glibc 2.40's `asinh` and
        // macOS/Arm's are a ulp out at 1/8, and glibc 2.40's `asinhf` at 1/2. At 2^-11, `asinhf` is the float32 below
        // its argument, since the ulp below a power of two is half the one above it.
        let doubles =
            [
                0.125, 0x3FBFEAD0B6996973UL
                0.5, 0x3FDECC2CAEC5160AUL
                2.0, 0x3FF719218313D087UL
                Math.ScaleB (1.0, -27), 0x3E40000000000000UL
                Math.ScaleB (1.0, -26), 0x3E50000000000000UL
            ]
            |> List.collect (fun (x, bits) -> [ x, bits ; -x, bits ||| 0x8000000000000000UL ])
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.asinh x)

                if actual = expected then
                    None
                else
                    Some $"asinh(%.17g{x}): expected bits %016x{expected}, got %016x{actual}"
            )

        let singles =
            [
                0.125f, 0x3DFF5686u
                0.5f, 0x3EF66165u
                2.0f, 0x3FB8C90Cu
                MathF.ScaleB (1.0f, -12), 0x39800000u
                MathF.ScaleB (1.0f, -11), 0x39FFFFFFu
            ]
            |> List.collect (fun (x, bits) -> [ x, bits ; -x, bits ||| 0x80000000u ])
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.asinhSingle x)

                if actual = expected then
                    None
                else
                    Some
                        $"asinhSingle(bits %08x{BitConverter.SingleToUInt32Bits x}): expected bits %08x{expected}, got %08x{actual}"
            )

        doubles @ singles |> reportFailures

    [<Test>]
    let ``asinhSingle is correctly rounded at the float32s whose correctly rounded double asinh is a binary32 midpoint``
        ()
        : unit
        =
        // An exhaustive MPFR search of the positive finite float32s found exactly five arguments where the correctly
        // rounded double asinh is a binary32 midpoint. At three of them, `0x1.bacb4ap+24`, `0x1.b121a6p+75` and
        // `0x1.6351d8p+94`, the real value is above the midpoint while tying to even goes down, so narrowing that double
        // gives the float32 a ulp below the right one; at the other two, `0x1.c09d7cp+26` and `0x1.5190cp+77`, tying to
        // even happens to go the right way. Rounding straight to binary32 has to decide from the value itself which side
        // it is on, at every one of them and at their negations.
        [
            0x4BDD65A5u, 0x418F034Bu, 0x4031E06950000000UL
            0x655890D3u, 0x4254D1F9u, 0x404A9A3F10000000UL
            0x6EB1A8ECu, 0x42845A89u, 0x40508B5110000000UL
            0x4CE04EBEu, 0x419A352Cu, 0x403346A570000000UL
            0x6628C860u, 0x42595E46u, 0x404B2BC8B0000000UL
        ]
        |> List.collect (fun (xBits, single, double) ->
            [
                xBits, single, double
                xBits ||| 0x80000000u, single ||| 0x80000000u, double ||| 0x8000000000000000UL
            ]
        )
        |> List.collect (fun (xBits, expectedSingle, expectedDouble) ->
            let x = BitConverter.UInt32BitsToSingle xBits
            let single = BitConverter.SingleToUInt32Bits (DeterministicMath.asinhSingle x)
            let double = BitConverter.DoubleToUInt64Bits (DeterministicMath.asinh (float x))

            [
                if single <> expectedSingle then
                    $"asinhSingle(%.9g{x}): expected bits %08x{expectedSingle}, got %08x{single}"
                if double <> expectedDouble then
                    $"asinh(%.9g{x}): expected bits %016x{expectedDouble}, got %016x{double}"
                if
                    not (
                        isCorrectlyRoundedAsinhIn
                            binary32Layout
                            (float x)
                            (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expectedSingle))
                    )
                then
                    $"the oracle rejects asinhSingle(%.9g{x}) = bits %08x{expectedSingle}"
                if
                    not (
                        isCorrectlyRoundedAsinhIn
                            binary64Layout
                            (float x)
                            (doubleSignAndMagnitude (BitConverter.UInt64BitsToDouble expectedDouble))
                    )
                then
                    $"the oracle rejects asinh(%.9g{x}) = bits %016x{expectedDouble}"
            ]
        )
        |> reportFailures

    /// The sign of `a - cosh(n * 2^e)`, for a finite double `a` of at least 1 and a strictly positive dyadic `n * 2^e`.
    /// `cosh` is evaluated on the test side, from its Taylor series below 1 and from `referenceExpAndInverse` above,
    /// neither of which shares anything with `DeterministicMath.acosh`'s logarithm or square root; from 1024 up it
    /// exceeds every double, so the answer there is -1 without evaluating it.
    ///
    /// Below 1 the comparison is of `a - 1`, exact, with `cosh m - 1 = m^2 C`, `C = referenceHyperbolicSeries 2` of `m^2`
    /// floored, which moves `C` by under 2^-1400: `C` is off by under 2^-1390 on a value of at least 1/2, and `m^2 C` is
    /// formed exactly, so it is good to under 2^-1389 relative to `cosh m - 1` however small `m` is. That is what tells
    /// the steep results next to `a = 1` apart, where `a` and `cosh m` agree in all but their last few dozen bits. From
    /// 1, `cosh m = (E + 1/E) / 2`, a sum of two positive values each good to under 2^-1370 relative. Fails rather than
    /// guessing when the two sides are within 2^-1300 of each other, relative to the side with `cosh`.
    let private compareWithCoshOf (a : float) (n : BigInteger, e : int) : int =
        if n.Sign <= 0 then
            failwith $"compareWithCoshOf: %O{n} * 2^%d{e} is not strictly positive"

        if not (Double.IsFinite a) || not (a >= 1.0) then
            failwith $"compareWithCoshOf: %.17g{a} is not finite and at least 1"

        if compareDyadic (n, e) (BigInteger.One, 10) >= 0 then
            // cosh 1024 > e^1024 / 2 > 2^1476, beyond every double.
            -1
        else

        let sign =
            if compareDyadic (n, e) (BigInteger.One, 0) < 0 then
                // cosh m - 1 = (n^2 C) * 2^(2e - referenceBits).
                signAgainstReference
                    (subtractDyadic (DeterministicMath.decompose a) (BigInteger.One, 0))
                    (n * n * referenceHyperbolicSeries 2 (referenceSquare (n, e)), 2 * e - referenceBits)
            else
                let up, down, exponent = referenceExpAndInverse "compareWithCoshOf" (n, e)
                signAgainstReference (DeterministicMath.decompose a) (up + down, exponent - 1)

        match sign with
        | Some sign -> sign
        | None ->
            failwith
                $"compareWithCoshOf: %.17g{a} is within 2^-1300 of cosh(%O{n} * 2^%d{e}); the reference cannot decide"

    /// Whether the value of `layout` with sign `isNegative` and magnitude bit pattern `magnitudeBits` is `acosh x`
    /// rounded to nearest, for a finite double `x` of at least 1. Decided without computing any logarithm or inverse
    /// hyperbolic function. `acosh` is non-negative, and C17 F.10.2.1 gives `acosh 1 = +0`; elsewhere it is increasing,
    /// so the magnitude is the nearest exactly when `x` lies between the hyperbolic cosines of the midpoints the pattern
    /// makes with its neighbours, which `gridValue` and `midpointDyadic` form exactly and `compareWithCoshOf` places.
    /// Zero has no lower midpoint, `acosh` being non-negative; the top is infinity, which no finite `x` reaches.
    ///
    /// No tie can occur, so the bracketing is strict. A midpoint is a non-zero rational `q`, and `acosh x = q` would make
    /// `cosh q = x` rational, which it is not: `e^q` is transcendental by Lindemann–Weierstrass, and `cosh q = c` makes
    /// `e^q` a root of `t^2 - 2 c t + 1`, which it could not be for a rational `c`.
    let private isCorrectlyRoundedAcoshIn
        (layout : BinaryLayout)
        (x : float)
        (isNegative : bool, magnitudeBits : BigInteger)
        : bool
        =
        if not (Double.IsFinite x) || not (x >= 1.0) then
            failwith $"isCorrectlyRoundedAcoshIn: %.17g{x} is not finite and at least 1"

        let top = infinityBits layout

        if isNegative || magnitudeBits.Sign < 0 || magnitudeBits > top then
            false
        elif x = 1.0 then
            magnitudeBits.IsZero
        else

        let here = gridValue layout magnitudeBits

        let aboveLowerMidpoint =
            magnitudeBits.IsZero
            || compareWithCoshOf x (midpointDyadic (gridValue layout (magnitudeBits - BigInteger.One)) here) > 0

        let belowUpperMidpoint =
            magnitudeBits = top
            || compareWithCoshOf x (midpointDyadic here (gridValue layout (magnitudeBits + BigInteger.One))) < 0

        aboveLowerMidpoint && belowUpperMidpoint

    /// PawPrint's `acosh x` at `width`, as a sign and a magnitude bit pattern. At `Binary32`, `x` must be a float32
    /// value.
    let private pawPrintAcosh (width : Width) (x : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (DeterministicMath.acosh x)
        | Width.Binary32 -> singleSignAndMagnitude (DeterministicMath.acoshSingle (asSingle x))

    /// The host's `Math.Acosh` or `MathF.Acosh`, as `pawPrintAcosh`.
    let private hostAcosh (width : Width) (x : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (Math.Acosh x)
        | Width.Binary32 -> singleSignAndMagnitude (MathF.Acosh (asSingle x))

    /// Where an `acosh` argument of at least 1 lies, for a result of a given width with `p` significand bits, `half`
    /// being `p / 2` rounded down. Next to 1, `acosh x` is `sqrt(2 (x - 1))` to first order: small, and steep in `x`.
    /// Far above it, `acosh x = ln(2x) - 1 / (4 x^2) - ...`, the second term falling below half an ulp of the first
    /// near `x = 2^(half - 2)`.
    [<RequireQualifiedAccess>]
    type private AcoshRegion =
        /// 1 and the 256 values of the width above it: the smallest results, from `x - 1` of a few ulps of 1.
        | NextToOne
        /// `x - 1` from there up to 1/16.
        | NearOne
        /// [1 + 1/16, 4).
        | Moderate
        /// [4, 2^(half + 4)): `1 / (4 x^2)` still moves the result.
        | Large
        /// [2^(half + 4), 2^emax): `acosh x` is `ln(2x)` to well within an ulp.
        | Huge
        /// The top binade, up to the largest finite value, where `x^2` overflows the format many times over.
        | TopBinade

    let private everyAcoshRegion : AcoshRegion list =
        [
            AcoshRegion.NextToOne
            AcoshRegion.NearOne
            AcoshRegion.Moderate
            AcoshRegion.Large
            AcoshRegion.Huge
            AcoshRegion.TopBinade
        ]

    let private classifyAcoshArgument (width : Width) (x : float) : AcoshRegion =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let half = (layout.FractionBits + 1) / 2

        // Exact wherever either of the first two tests can hold, `x` being in [1, 2) there.
        let offset = x - 1.0

        if offset <= Math.ScaleB (256.0, -layout.FractionBits) then
            AcoshRegion.NextToOne
        elif offset < 0.0625 then
            AcoshRegion.NearOne
        elif x < 4.0 then
            AcoshRegion.Moderate
        elif x < Math.ScaleB (1.0, half + 4) then
            AcoshRegion.Large
        elif x < Math.ScaleB (1.0, bias) then
            AcoshRegion.Huge
        else
            AcoshRegion.TopBinade

    /// Finite arguments of `acosh` of at least 1 that are values of `width`, weighted evenly across every
    /// `AcoshRegion`.
    let private genAcoshArgument (width : Width) : Gen<float> =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let half = (layout.FractionBits + 1) / 2
        let onePattern = magnitudePatternOf width 1.0

        let fraction : Gen<float> =
            Gen.choose64 (0L, (1L <<< 52) - 1L)
            |> Gen.map (fun u -> float u / float (1L <<< 52))

        // A magnitude with binary exponent uniform in [lo, hi] and a uniform significand.
        let logUniform (lo : int) (hi : int) : Gen<float> =
            gen {
                let! exponent = Gen.choose (lo, hi)
                let! f = fraction
                return Math.ScaleB (1.0 + f, exponent)
            }

        // 1 included.
        let nextToOne =
            Gen.choose (0, 256)
            |> Gen.map (fun steps -> ofMagnitudePattern width (onePattern + uint64 steps))

        // `x - 1` from 2^(9 - fractionBits), 512 ulps of 1, to 1/16, before rounding to the width.
        let nearOne = logUniform (9 - layout.FractionBits) -5 |> Gen.map (fun t -> 1.0 + t)

        // Every pattern of the top binade, its largest finite value included, which narrowing a double drawn from
        // the binade to float32 could round past.
        let topBinade =
            Gen.choose64 (0L, (1L <<< layout.FractionBits) - 1L)
            |> Gen.map (fun low ->
                ofMagnitudePattern width ((uint64 (2 * bias) <<< layout.FractionBits) ||| uint64 low)
            )

        let regions =
            [
                nextToOne
                nearOne
                fraction |> Gen.map (fun f -> 1.0625 + 2.9375 * f)
                logUniform 2 (half + 3)
                logUniform (half + 4) (bias - 1)
                topBinade
            ]

        gen {
            let! x = Gen.oneof regions

            return
                match width with
                | Width.Binary64 -> x
                | Width.Binary32 -> float (float32 x)
        }

    let private checkAcoshIsCorrectlyRounded (width : Width) : unit =
        let layout = layoutOfWidth width

        let property (cover : AcoshRegion -> unit) (x : float) : bool =
            cover (classifyAcoshArgument width x)
            isCorrectlyRoundedAcoshIn layout x (pawPrintAcosh width x)

        let coverage =
            CoverageSample.check propertyConfig (Arb.fromGen (genAcoshArgument width)) property

        requireCoverage coverage (everyAcoshRegion |> List.map (fun region -> region, 25))

    [<Test>]
    let ``acosh is correctly rounded`` () : unit =
        checkAcoshIsCorrectlyRounded Width.Binary64

    [<Test>]
    let ``acoshSingle is correctly rounded`` () : unit =
        checkAcoshIsCorrectlyRounded Width.Binary32

    /// Arguments of `width` that a random draw is unlikely to produce: 1 and the sixteen values above it; `1 + 2^-k`
    /// for every `k` the width can hold, with its neighbours, where `x - 1` is a power of two; four places either side
    /// of 1 + 1/16, 3/2, 2 and 4; one place either side of `cosh(j ln 2 / 2)` for every `j` up to the top of the range,
    /// where `x + sqrt(x^2 - 1)` is `2^(j/2)` and the result crosses a multiple of `ln 2 / 2`; every power of two with its
    /// neighbours; and the largest finite value and the one below it.
    let private acoshBoundaryArguments (width : Width) : float list =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1

        let neighbourhood (radius : int) (x : float) : float list =
            let x = nearestOfWidth width (DeterministicMath.decompose x)
            [ -radius .. radius ] |> List.map (fun steps -> stepPattern width steps x)

        let nextToOne = [ 0..16 ] |> List.map (fun steps -> stepPattern width steps 1.0)

        let offsetsOfPowersOfTwo =
            [ 1 .. layout.FractionBits ]
            |> List.collect (fun k -> neighbourhood 1 (1.0 + Math.ScaleB (1.0, -k)))

        let landmarks = [ 1.0625 ; 1.5 ; 2.0 ; 4.0 ] |> List.collect (neighbourhood 4)

        // cosh(j ln 2 / 2) = (2^(j/2) + 2^(-j/2)) / 2 = sqrt(2^j) (2^j + 1) 2^(-j - 1): for even `j` the exact dyadic
        // `(2^j + 1) 2^(-j/2 - 1)`, and for odd `j` that with sqrt 2 floored to 200 places, rounded to the width.
        let multiplesOfHalfLnTwo =
            let rootTwo = DeterministicMath.integerSqrt (BigInteger 2 <<< 400)

            [ 1 .. 2 * (bias + 2) ]
            |> List.map (fun j ->
                let numerator = (BigInteger.One <<< j) + BigInteger.One

                if j % 2 = 0 then
                    nearestOfWidth width (numerator, -(j / 2) - 1)
                else
                    nearestOfWidth width (rootTwo * numerator, -200 - (j + 1) / 2 - 1)
            )
            |> List.filter Double.IsFinite
            |> List.collect (neighbourhood 1)

        let powersOfTwo =
            [ 0..bias ] |> List.collect (fun k -> neighbourhood 1 (Math.ScaleB (1.0, k)))

        let maxPattern = (uint64 (2 * bias + 1) <<< layout.FractionBits) - 1UL

        nextToOne
        @ offsetsOfPowersOfTwo
        @ landmarks
        @ multiplesOfHalfLnTwo
        @ powersOfTwo
        @ [
            ofMagnitudePattern width maxPattern
            ofMagnitudePattern width (maxPattern - 1UL)
        ]
        |> List.filter (fun x -> Double.IsFinite x && x >= 1.0)
        |> List.distinct

    [<Test>]
    let ``acosh is correctly rounded next to 1, at multiples of ln 2 / 2, powers of two and the top of the range``
        ()
        : unit
        =
        [ Width.Binary64 ; Width.Binary32 ]
        |> List.collect (fun width ->
            let layout = layoutOfWidth width

            acoshBoundaryArguments width
            |> List.choose (fun x ->
                let actual = pawPrintAcosh width x

                if isCorrectlyRoundedAcoshIn layout x actual then
                    None
                else
                    Some
                        $"%A{width} acosh(%.17g{x}) gave sign %b{fst actual} and magnitude bits %O{snd actual}, which is not correctly rounded"
            )
        )
        |> reportFailures

    [<Test>]
    let ``the acosh oracle rejects the neighbours of the right answer`` () : unit =
        // `isCorrectlyRoundedAcoshIn` is what every other acosh test leans on, so check it is not vacuous: of a correctly
        // rounded answer, the patterns either side of it in the order of the reals, and its negation, it accepts
        // exactly the answer. Next to the +0 of acosh 1 the neighbours are the smallest subnormals of either sign.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let layout = layoutOfWidth width

            let property (x : float) : bool =
                let answer = pawPrintAcosh width x
                let below, above = signedNeighbours layout answer

                let wrong =
                    [
                        yield! Option.toList below
                        yield! Option.toList above
                        yield not (fst answer), snd answer
                    ]

                isCorrectlyRoundedAcoshIn layout x answer
                && wrong
                   |> List.forall (fun wrong -> not (isCorrectlyRoundedAcoshIn layout x wrong))

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genAcoshArgument width)) property)

    [<Test>]
    let ``acosh is non-negative and below its argument, at both widths`` () : unit =
        // `0 <= acosh x < x` for every x >= 1, and `x` is a value of the format, so rounding cannot take the answer
        // past it.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (x : float) : bool =
                let isNegative, magnitudeBits = pawPrintAcosh width x
                not isNegative && magnitudeBits < BigInteger (magnitudePatternOf width x)

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genAcoshArgument width)) property)

    [<Test>]
    let ``acosh is monotone`` () : unit =
        // Correct rounding of an increasing function gives a non-decreasing one. Adjacent arguments are the pairs most
        // likely to be reordered, so each draw checks one such pair too.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let nextUp (x : float) : float =
                match width with
                | Width.Binary64 -> Math.BitIncrement x
                | Width.Binary32 -> float (MathF.BitIncrement (asSingle x))

            let property (a : float, b : float) : bool =
                let smaller, larger = if a <= b then a, b else b, a
                let above = nextUp a

                orderedPattern (pawPrintAcosh width smaller)
                <= orderedPattern (pawPrintAcosh width larger)
                && (not (Double.IsFinite above)
                    || orderedPattern (pawPrintAcosh width a)
                       <= orderedPattern (pawPrintAcosh width above))

            Check.One (
                propertyConfig,
                Prop.forAll (Arb.fromGen (Gen.zip (genAcoshArgument width) (genAcoshArgument width))) property
            )

    [<Test>]
    let ``acosh agrees with the host libm to within two ulps, at both widths`` () : unit =
        // A sanity check rather than a specification: where the two disagree it is PawPrint that is right, as `acosh is
        // correctly rounded` asserts. Measured against MPFR, on six million doubles spread like `genAcoshArgument`'s and
        // on every finite float32 from 1 up: glibc 2.44's `acosh` and `acoshf` on x86-64 were correctly rounded on every
        // one; macOS/Arm's `acosh` was one ulp out on 1 456 791 of the doubles and two on 928, and its `acoshf` one ulp
        // out on 8 257 of the float32s, never more; glibc 2.40's `acosh` was one ulp out on 1 431 692 of the doubles and
        // two on 585, and its `acoshf` one ulp out on 243 410 757 of the float32s and two on 2 698, never more. The worst
        // are next to 1, where the result is steepest.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (x : float) : bool =
                BigInteger.Abs (orderedPattern (pawPrintAcosh width x) - orderedPattern (hostAcosh width x))
                <= BigInteger 2

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genAcoshArgument width)) property)

    [<Test>]
    let ``acosh is a pure function of its argument`` () : unit =
        let property (x : float) : bool =
            let single = float (float32 x)

            pawPrintAcosh Width.Binary64 x = pawPrintAcosh Width.Binary64 x
            && pawPrintAcosh Width.Binary32 single = pawPrintAcosh Width.Binary32 single

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genAcoshArgument Width.Binary64)) property)

    /// The IEEE 754-2019 / C17 F.10.2.1 `acosh` special cases at binary64, and a few exact answers on which every libm
    /// measured agrees, as (x, expected bits).
    let private acoshSpecialCases : (float * uint64) list =
        let ofBits (bits : uint64) : float = BitConverter.UInt64BitsToDouble bits

        [
            // acosh(1) is +0, and acosh(+infinity) is +infinity.
            1.0, 0x0000000000000000UL
            infinity, 0x7FF0000000000000UL
            // acosh(5/4) = ln 2 and acosh(3/2) = ln((3 + sqrt 5) / 2), correctly rounded.
            1.25, 0x3FE62E42FEFA39EFUL
            1.5, 0x3FEECC2CAEC5160AUL
            // The largest double, whose square overflows, gives ln(2x) correctly rounded.
            Double.MaxValue, 0x408633CE8FB9F87EUL
            // x < 1 is a domain error, -infinity and both zeros included, and gives `DeterministicMath.quietNaN`.
            ofBits 0x3FEFFFFFFFFFFFFFUL, 0x7FF8000000000000UL
            0.5, 0x7FF8000000000000UL
            Double.Epsilon, 0x7FF8000000000000UL
            0.0, 0x7FF8000000000000UL
            -0.0, 0x7FF8000000000000UL
            -Double.Epsilon, 0x7FF8000000000000UL
            -1.0, 0x7FF8000000000000UL
            -2.0, 0x7FF8000000000000UL
            Double.MinValue, 0x7FF8000000000000UL
            -infinity, 0x7FF8000000000000UL
            // A NaN propagates with its payload and sign intact, quieted if it was signalling. `Double.NaN` is the
            // *negative* quiet NaN.
            nan, 0xFFF8000000000000UL
            ofBits 0x7FF8000000000000UL, 0x7FF8000000000000UL
            ofBits 0x7FF8000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF8000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF0000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000001UL, 0x7FF8000000000001UL
        ]

    /// The same cases at binary32, as (x, expected bits).
    let private acoshSingleSpecialCases : (float32 * uint32) list =
        let ofBits (bits : uint32) : float32 = BitConverter.UInt32BitsToSingle bits

        [
            1.0f, 0x00000000u
            infinityf, 0x7F800000u
            1.25f, 0x3F317218u
            2.0f, 0x3FA89214u
            4.0f, 0x40040F5Au
            Single.MaxValue, 0x42B2D4FCu
            ofBits 0x7F7FFFFEu, 0x42B2D4FCu
            ofBits 0x3F7FFFFFu, 0x7FC00000u
            0.5f, 0x7FC00000u
            Single.Epsilon, 0x7FC00000u
            0.0f, 0x7FC00000u
            -0.0f, 0x7FC00000u
            -Single.Epsilon, 0x7FC00000u
            -1.0f, 0x7FC00000u
            -2.0f, 0x7FC00000u
            Single.MinValue, 0x7FC00000u
            -infinityf, 0x7FC00000u
            nanf, 0xFFC00000u
            ofBits 0x7FC00000u, 0x7FC00000u
            ofBits 0x7FC00123u, 0x7FC00123u
            ofBits 0xFFC00123u, 0xFFC00123u
            ofBits 0x7F800123u, 0x7FC00123u
            ofBits 0xFF800123u, 0xFFC00123u
            ofBits 0x7F800001u, 0x7FC00001u
            ofBits 0x7FBFFFFFu, 0x7FFFFFFFu
        ]

    [<Test>]
    let ``acosh matches the C99 special cases`` () : unit =
        let doubles =
            acoshSpecialCases
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.acosh x)

                if actual = expected then
                    None
                else
                    Some $"acosh(%.17g{x}): expected bits %016x{expected}, got %016x{actual}"
            )

        let singles =
            acoshSingleSpecialCases
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.acoshSingle x)

                if actual = expected then
                    None
                else
                    Some
                        $"acoshSingle(bits %08x{BitConverter.SingleToUInt32Bits x}): expected bits %08x{expected}, got %08x{actual}"
            )

        doubles @ singles |> reportFailures

    [<Test>]
    let ``the acosh special-case tables agree with the oracle wherever the argument is in the domain`` () : unit =
        // The tables give acosh of 5/4, 3/2 and the largest values as literal bits, from MPFR; check every finite row
        // from 1 up against `isCorrectlyRoundedAcoshIn` rather than trusting the transcription.
        let doubles =
            acoshSpecialCases
            |> List.filter (fun (x, _) -> Double.IsFinite x && x >= 1.0)
            |> List.choose (fun (x, expected) ->
                if
                    isCorrectlyRoundedAcoshIn
                        binary64Layout
                        x
                        (doubleSignAndMagnitude (BitConverter.UInt64BitsToDouble expected))
                then
                    None
                else
                    Some $"the oracle rejects acosh(%.17g{x}) = bits %016x{expected}"
            )

        let singles =
            acoshSingleSpecialCases
            |> List.filter (fun (x, _) -> Single.IsFinite x && x >= 1.0f)
            |> List.choose (fun (x, expected) ->
                if
                    isCorrectlyRoundedAcoshIn
                        binary32Layout
                        (float x)
                        (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expected))
                then
                    None
                else
                    Some $"the oracle rejects acoshSingle(%.9g{x}) = bits %08x{expected}"
            )

        doubles @ singles |> reportFailures

    /// Where a host libm may answer a row of `acoshSpecialCases` other than as PawPrint does, as (x bits, permitted host
    /// bits). Where the argument is below 1, the negative quiet NaN, which glibc's `acosh` on x86-64, 2.40 and 2.44
    /// alike, gives at every such argument; macOS/Arm's gives `DeterministicMath.quietNaN`. And at the largest double,
    /// `ln(2x)` a ulp below the correctly rounded value, which glibc 2.40's and macOS/Arm's give. All measured; every
    /// libm measured keeps a NaN argument's sign and payload, quietening it.
    let private acoshHostAlternatives : Map<uint64, uint64> =
        acoshSpecialCases
        |> List.choose (fun (x, expected) ->
            let key = BitConverter.DoubleToUInt64Bits x

            if x < 1.0 then Some (key, 0xFFF8000000000000UL)
            elif x = Double.MaxValue then Some (key, expected - 1UL)
            else None
        )
        |> Map.ofList

    /// `acoshHostAlternatives` for `acoshSingleSpecialCases`: where the argument is below 1, the negative quiet NaN,
    /// which glibc's `acoshf` on x86-64, 2.40 and 2.44 alike, gives at every such float32; macOS/Arm's gives the positive
    /// one. Measured; every libm measured agrees with every other row.
    let private acoshSingleHostAlternatives : Map<uint32, uint32> =
        acoshSingleSpecialCases
        |> List.filter (fun (x, _) -> x < 1.0f)
        |> List.map (fun (x, _) -> BitConverter.SingleToUInt32Bits x, 0xFFC00000u)
        |> Map.ofList

    [<Test>]
    let ``the host agrees about the acosh special cases`` () : unit =
        let doubles =
            acoshSpecialCases
            |> List.map (fun (x, expected) ->
                BitConverter.DoubleToUInt64Bits x, expected, BitConverter.DoubleToUInt64Bits (Math.Acosh x)
            )
            |> hostSpecialCaseFailures "Math.Acosh" acoshHostAlternatives (sprintf "%016x")

        let singles =
            acoshSingleSpecialCases
            |> List.map (fun (x, expected) ->
                BitConverter.SingleToUInt32Bits x, expected, BitConverter.SingleToUInt32Bits (MathF.Acosh x)
            )
            |> hostSpecialCaseFailures "MathF.Acosh" acoshSingleHostAlternatives (sprintf "%08x")

        doubles @ singles |> reportFailures

    [<Test>]
    let ``acosh of an argument below 1 is the quiet NaN, at both widths`` () : unit =
        // Positive patterns below 1's, within sixteen ulps of 1 a third of the time and otherwise anywhere down to +0;
        // and every negative pattern up to and including -infinity's, -0 included.
        let belowOne (onePattern : int64) (infinityPattern : int64) : Gen<int64 * bool> =
            Gen.oneof
                [
                    Gen.choose (1, 16) |> Gen.map (fun steps -> onePattern - int64 steps, false)
                    Gen.choose64 (0L, onePattern - 1L) |> Gen.map (fun pattern -> pattern, false)
                    Gen.choose64 (0L, infinityPattern) |> Gen.map (fun pattern -> pattern, true)
                ]

        let doubleProperty (pattern : int64, negative : bool) : bool =
            let magnitude = BitConverter.Int64BitsToDouble pattern
            let x = if negative then -magnitude else magnitude
            BitConverter.DoubleToUInt64Bits (DeterministicMath.acosh x) = 0x7FF8000000000000UL

        Check.One (
            propertyConfig,
            Prop.forAll
                (Arb.fromGen (belowOne (BitConverter.DoubleToInt64Bits 1.0) (BitConverter.DoubleToInt64Bits infinity)))
                doubleProperty
        )

        let singleProperty (pattern : int64, negative : bool) : bool =
            let magnitude = BitConverter.Int32BitsToSingle (int32 pattern)
            let x = if negative then -magnitude else magnitude
            BitConverter.SingleToUInt32Bits (DeterministicMath.acoshSingle x) = 0x7FC00000u

        Check.One (
            propertyConfig,
            Prop.forAll
                (Arb.fromGen (
                    belowOne
                        (int64 (BitConverter.SingleToInt32Bits 1.0f))
                        (int64 (BitConverter.SingleToInt32Bits infinityf))
                ))
                singleProperty
        )

    [<Test>]
    let ``acosh returns every NaN quieted, with its sign and payload, at both widths`` () : unit =
        let doubleProperty (bits : uint64) : bool =
            BitConverter.DoubleToUInt64Bits (DeterministicMath.acosh (BitConverter.UInt64BitsToDouble bits)) = (bits
                                                                                                                ||| 0x0008_0000_0000_0000UL)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genDoubleNaNBits) doubleProperty)

        let singleProperty (bits : uint32) : bool =
            BitConverter.SingleToUInt32Bits (DeterministicMath.acoshSingle (BitConverter.UInt32BitsToSingle bits)) = (bits
                                                                                                                      ||| 0x0040_0000u)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSingleNaNBits) singleProperty)

    [<Test>]
    let ``acosh is correctly rounded next to 1 and at 2 and 4`` () : unit =
        // From MPFR. Not in the special-case tables, which the host is held to as well: glibc 2.40's `acosh` and
        // macOS/Arm's are a ulp out at every one of the doubles, and glibc 2.40's `acoshf` at `1 + 2^-23` and 3/2.
        // `acosh(1 + 2^-51)` rounds to 2^-25 and `acoshSingle(1 + 2^-23)` to 2^-11, each from just below, since
        // `acosh(1 + t)` is `sqrt(2t) (1 - t / 12)` to first order.
        let doubles =
            [
                BitConverter.UInt64BitsToDouble 0x3FF0000000000001UL, 0x3E56A09E667F3BCCUL
                BitConverter.UInt64BitsToDouble 0x3FF0000000000002UL, 0x3E60000000000000UL
                2.0, 0x3FF5124271980435UL
                4.0, 0x400081EB4B421591UL
            ]
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.acosh x)

                if actual = expected then
                    None
                else
                    Some $"acosh(%.17g{x}): expected bits %016x{expected}, got %016x{actual}"
            )

        let singles =
            [
                BitConverter.UInt32BitsToSingle 0x3F800001u, 0x3A000000u
                BitConverter.UInt32BitsToSingle 0x3F800002u, 0x3A3504F3u
                1.5f, 0x3F766165u
            ]
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.acoshSingle x)

                if actual = expected then
                    None
                else
                    Some
                        $"acoshSingle(bits %08x{BitConverter.SingleToUInt32Bits x}): expected bits %08x{expected}, got %08x{actual}"
            )

        doubles @ singles |> reportFailures

    [<Test>]
    let ``acoshSingle is correctly rounded at the float32s whose correctly rounded double acosh is a binary32 midpoint``
        ()
        : unit
        =
        // An exhaustive MPFR search of the finite float32s from 1 up found exactly five arguments where the correctly
        // rounded double acosh is a binary32 midpoint, the same five as for asinh, since the two differ there by about
        // 1 / (2 x^2). At two of them, `0x1.b121a6p+75` and `0x1.6351d8p+94`, the real value is above the midpoint while
        // tying to even goes down, so narrowing that double gives the float32 a ulp below the right one; at the other
        // three, `0x1.bacb4ap+24`, `0x1.c09d7cp+26` and `0x1.5190cp+77`, tying to even happens to go the right way.
        // Rounding straight to binary32 has to decide from the value itself which side it is on, at every one of them.
        [
            0x4BDD65A5u, 0x418F034Au, 0x4031E06950000000UL
            0x655890D3u, 0x4254D1F9u, 0x404A9A3F10000000UL
            0x6EB1A8ECu, 0x42845A89u, 0x40508B5110000000UL
            0x4CE04EBEu, 0x419A352Cu, 0x403346A570000000UL
            0x6628C860u, 0x42595E46u, 0x404B2BC8B0000000UL
        ]
        |> List.collect (fun (xBits, expectedSingle, expectedDouble) ->
            let x = BitConverter.UInt32BitsToSingle xBits
            let single = BitConverter.SingleToUInt32Bits (DeterministicMath.acoshSingle x)
            let double = BitConverter.DoubleToUInt64Bits (DeterministicMath.acosh (float x))

            [
                if single <> expectedSingle then
                    $"acoshSingle(%.9g{x}): expected bits %08x{expectedSingle}, got %08x{single}"
                if double <> expectedDouble then
                    $"acosh(%.9g{x}): expected bits %016x{expectedDouble}, got %016x{double}"
                if
                    not (
                        isCorrectlyRoundedAcoshIn
                            binary32Layout
                            (float x)
                            (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expectedSingle))
                    )
                then
                    $"the oracle rejects acoshSingle(%.9g{x}) = bits %08x{expectedSingle}"
                if
                    not (
                        isCorrectlyRoundedAcoshIn
                            binary64Layout
                            (float x)
                            (doubleSignAndMagnitude (BitConverter.UInt64BitsToDouble expectedDouble))
                    )
                then
                    $"the oracle rejects acosh(%.9g{x}) = bits %016x{expectedDouble}"
            ]
        )
        |> reportFailures

    /// `tanh m` for a strictly positive dyadic `m = n * 2^e` below 1024, as `(value, exponent)` with
    /// `tanh m ≈ value * 2^exponent`, good to under 2^-1368 relative. Evaluated on the test side from
    /// `referenceHyperbolicSeries` below 1 and from `referenceExpAndInverse` above, neither of which shares anything
    /// with `DeterministicMath.atanh`'s logarithm or series.
    ///
    /// Below 1, `tanh m = m S / C` with `S = sinh m / m` and `C = cosh m = 1 + m^2 (cosh m - 1) / m^2`, both series of
    /// `m^2` floored, which moves them by under 2^-1399: `S` is off by under 2^-1390 on a value of at least 1, and `C`,
    /// floored once more, by under 2^-1389 on a value of at least 1. `m S` is formed exactly and the quotient truncated
    /// far below that, so the result is good to under 2^-1388 relative to `tanh m` however small `m` is, subnormal
    /// midpoints included. From 1, `tanh m = (E - 1/E) / (E + 1/E)` with `E = e^m`, each from `referenceExpAndInverse`
    /// good to under 2^-1370 relative: the difference is then good to `coth 1` times that, the sum to that, and the
    /// quotient, at least `tanh 1`, is truncated to `referenceBits` places, so it is good to under 2^-1368 relative.
    let private referenceTanhOfDyadic (n : BigInteger, e : int) : BigInteger * int =
        if n.Sign <= 0 then
            failwith $"referenceTanhOfDyadic: %O{n} * 2^%d{e} is not strictly positive"

        if compareDyadic (n, e) (BigInteger.One, 10) >= 0 then
            failwith $"referenceTanhOfDyadic: %O{n} * 2^%d{e} is not below 1024"

        if compareDyadic (n, e) (BigInteger.One, 0) < 0 then
            // m < 1 with n a positive integer, so e is negative and m^2 S2 * 2^(2e - referenceBits) is brought to
            // `referenceBits` places by a right shift.
            let squared = referenceSquare (n, e)
            let sinhOverM = referenceHyperbolicSeries 1 squared
            let coshMinusOne = (n * n * referenceHyperbolicSeries 2 squared) >>> (-2 * e)
            ((n * sinhOverM) <<< referenceBits) / (referenceScale + coshMinusOne), e - referenceBits
        else
            let up, down, _ = referenceExpAndInverse "referenceTanhOfDyadic" (n, e)
            ((up - down) <<< referenceBits) / (up + down), -referenceBits

    /// The sign of `a - tanh(n * 2^e)`, for a finite double `a` in (0, 1) and a strictly positive dyadic `n * 2^e`,
    /// with `tanh` from `referenceTanhOfDyadic`. From 1024 up, `tanh m > 1 - 2 e^-2048`, above every double below 1,
    /// so the answer there is -1 without evaluating it. Near `a = 1` the two sides agree in their leading bits, `tanh`
    /// being flat there, but `referenceTanhOfDyadic` is good to 2^-1368 absolute on a value under 1, and the
    /// difference to be decided is at least what a midpoint's distance from the answer moves `tanh` by, which is far
    /// larger. Fails rather than guessing when the two are within 2^-1300 of each other relative to `tanh`.
    let private compareWithTanhOf (a : float) (n : BigInteger, e : int) : int =
        if not (Double.IsFinite a) || not (a > 0.0 && a < 1.0) then
            failwith $"compareWithTanhOf: %.17g{a} is not in (0, 1)"

        if n.Sign <= 0 then
            failwith $"compareWithTanhOf: %O{n} * 2^%d{e} is not strictly positive"

        if compareDyadic (n, e) (BigInteger.One, 10) >= 0 then
            -1
        else

        match signAgainstReference (DeterministicMath.decompose a) (referenceTanhOfDyadic (n, e)) with
        | Some sign -> sign
        | None ->
            failwith
                $"compareWithTanhOf: %.17g{a} is within 2^-1300 of tanh(%O{n} * 2^%d{e}); the reference cannot decide"

    /// Whether the value of `layout` with sign `isNegative` and magnitude bit pattern `magnitudeBits` is `atanh x`
    /// rounded to nearest, for a double `x` in (-1, 1). Decided without computing any logarithm or inverse hyperbolic
    /// function. `atanh` is odd, so the answer carries the sign of `x`, a zero's included, as C17 F.10.2.3 asks of
    /// `atanh(±0)`; and it is increasing, so the magnitude is the nearest exactly when `|x|` lies between the
    /// hyperbolic tangents of the midpoints the pattern makes with its neighbours, which `gridValue` and
    /// `midpointDyadic` form exactly and `compareWithTanhOf` places. The bottom of the grid has no lower midpoint; the
    /// top is infinity, which no `x` in (-1, 1) reaches.
    ///
    /// No tie can occur, so the bracketing is strict. A midpoint is a non-zero rational `q`, and `atanh x = q` would
    /// make `tanh q = x` rational, which it is not: `e^(2q)` is transcendental by Lindemann–Weierstrass, and
    /// `tanh q = t` makes it `(1 + t) / (1 - t)`, which is rational for a rational `t`.
    let private isCorrectlyRoundedAtanhIn
        (layout : BinaryLayout)
        (x : float)
        (isNegative : bool, magnitudeBits : BigInteger)
        : bool
        =
        if not (abs x < 1.0) then
            failwith $"isCorrectlyRoundedAtanhIn: %.17g{x} is not in (-1, 1)"

        let top = infinityBits layout

        if
            isNegative <> Double.IsNegative x
            || magnitudeBits.Sign < 0
            || magnitudeBits > top
        then
            false
        elif x = 0.0 then
            magnitudeBits.IsZero
        else

        let a = abs x
        let here = gridValue layout magnitudeBits

        let aboveLowerMidpoint =
            magnitudeBits.IsZero
            || compareWithTanhOf a (midpointDyadic (gridValue layout (magnitudeBits - BigInteger.One)) here) > 0

        let belowUpperMidpoint =
            magnitudeBits = top
            || compareWithTanhOf a (midpointDyadic here (gridValue layout (magnitudeBits + BigInteger.One))) < 0

        aboveLowerMidpoint && belowUpperMidpoint

    /// PawPrint's `atanh x` at `width`, as a sign and a magnitude bit pattern. At `Binary32`, `x` must be a float32
    /// value.
    let private pawPrintAtanh (width : Width) (x : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (DeterministicMath.atanh x)
        | Width.Binary32 -> singleSignAndMagnitude (DeterministicMath.atanhSingle (asSingle x))

    /// The host's `Math.Atanh` or `MathF.Atanh`, as `pawPrintAtanh`.
    let private hostAtanh (width : Width) (x : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (Math.Atanh x)
        | Width.Binary32 -> singleSignAndMagnitude (MathF.Atanh (asSingle x))

    /// Where an `atanh` argument in (-1, 1) lies, for a result of a given width with `p` significand bits, `half` being
    /// `p / 2` rounded down. Only `|x|` matters, `atanh` being odd. `atanh x` is `x` until `x^3 / 3` reaches half an
    /// ulp of it, near `|x| = 2^-half`; and next to 1 it is `ln(2 / (1 - |x|)) / 2` to first order, large and steep.
    [<RequireQualifiedAccess>]
    type private AtanhRegion =
        /// A zero or a subnormal of the width.
        | Subnormal
        /// A normal below 2^-(half + 2): `atanh x - x` is under a sixteenth of an ulp of `x`.
        | ReturnsArgument
        /// `|x|` in [2^-(half + 2), 2^-(half - 3)]: straddles where `atanh x` first rounds to something other than `x`.
        | LeavingArgument
        /// Above that, below 1/8.
        | Small
        /// [1/8, 1/2).
        | Moderate
        /// `1 - |x|` above 128 ulps of the values below 1, up to 1/2.
        | NearOne
        /// The 128 values below 1, where `1 - |x|` is a few ulps and the result is largest.
        | NextToOne

    let private everyAtanhRegion : AtanhRegion list =
        [
            AtanhRegion.Subnormal
            AtanhRegion.ReturnsArgument
            AtanhRegion.LeavingArgument
            AtanhRegion.Small
            AtanhRegion.Moderate
            AtanhRegion.NearOne
            AtanhRegion.NextToOne
        ]

    let private classifyAtanhArgument (width : Width) (x : float) : AtanhRegion =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let half = (layout.FractionBits + 1) / 2
        let a = abs x

        // Exact wherever the last two tests can hold, `a` being in [1/2, 1) there.
        let offset = 1.0 - a

        if a < Math.ScaleB (1.0, 1 - bias) then
            AtanhRegion.Subnormal
        elif a < Math.ScaleB (1.0, -(half + 2)) then
            AtanhRegion.ReturnsArgument
        elif a <= Math.ScaleB (1.0, -(half - 3)) then
            AtanhRegion.LeavingArgument
        elif a < 0.125 then
            AtanhRegion.Small
        elif a < 0.5 then
            AtanhRegion.Moderate
        elif offset > Math.ScaleB (128.0, -(layout.FractionBits + 1)) then
            AtanhRegion.NearOne
        else
            AtanhRegion.NextToOne

    /// Arguments of `atanh` in (-1, 1) that are values of `width`, of either sign, weighted evenly across every
    /// `AtanhRegion`.
    let private genAtanhArgument (width : Width) : Gen<float> =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let half = (layout.FractionBits + 1) / 2
        let onePattern = magnitudePatternOf width 1.0

        let fraction : Gen<float> =
            Gen.choose64 (0L, (1L <<< 52) - 1L)
            |> Gen.map (fun u -> float u / float (1L <<< 52))

        // A magnitude with binary exponent uniform in [lo, hi] and a uniform significand.
        let logUniform (lo : int) (hi : int) : Gen<float> =
            gen {
                let! exponent = Gen.choose (lo, hi)
                let! f = fraction
                return Math.ScaleB (1.0 + f, exponent)
            }

        // Zeros included.
        let subnormal =
            Gen.choose64 (0L, (1L <<< layout.FractionBits) - 1L)
            |> Gen.map (uint64 >> ofMagnitudePattern width)

        // `1 - |x|` from 2^(8 - p), 256 ulps of the values below 1, to 1/2, before rounding to the width; the
        // subtraction is exact for a double.
        let nearOne =
            logUniform (8 - (layout.FractionBits + 1)) -2 |> Gen.map (fun t -> 1.0 - t)

        // The largest value below 1 included.
        let nextToOne =
            Gen.choose (1, 128)
            |> Gen.map (fun steps -> ofMagnitudePattern width (onePattern - uint64 steps))

        let regions =
            [
                subnormal
                logUniform (1 - bias) (-(half + 3))
                logUniform (-(half + 2)) (-(half - 3) - 1)
                logUniform (-(half - 3)) -4
                fraction |> Gen.map (fun f -> 0.125 + 0.375 * f)
                nearOne
                nextToOne
            ]

        gen {
            let! magnitude = Gen.oneof regions
            let! negative = Gen.elements [ false ; true ]
            let x = if negative then -magnitude else magnitude

            return
                match width with
                | Width.Binary64 -> x
                // No region but `nextToOne`, which is drawn at the width, comes within 2^-16 of 1, so narrowing stays
                // below it.
                | Width.Binary32 -> float (float32 x)
        }

    let private checkAtanhIsCorrectlyRounded (width : Width) : unit =
        let layout = layoutOfWidth width

        let property (cover : AtanhRegion -> unit) (x : float) : bool =
            cover (classifyAtanhArgument width x)
            isCorrectlyRoundedAtanhIn layout x (pawPrintAtanh width x)

        let coverage =
            CoverageSample.check propertyConfig (Arb.fromGen (genAtanhArgument width)) property

        requireCoverage coverage (everyAtanhRegion |> List.map (fun region -> region, 25))

    [<Test>]
    let ``atanh is correctly rounded`` () : unit =
        checkAtanhIsCorrectlyRounded Width.Binary64

    [<Test>]
    let ``atanhSingle is correctly rounded`` () : unit =
        checkAtanhIsCorrectlyRounded Width.Binary32

    /// Arguments of `width` in (0, 1) that a random draw is unlikely to produce, each with its negation: in each binade
    /// near where `atanh x` first rounds to something other than `x`, the argument where it does, with four neighbours
    /// either side; four places either side of 1/8, 1/4, 1/2 and 3/4; one place either side of `tanh(j ln 2 / 2)` for
    /// every `j` until it rounds to 1, where `(1 + x) / (1 - x)` is `2^j` and the result crosses a multiple of
    /// `ln 2 / 2`; one place either side of `1 - 2^-k` for every `k` the width can hold, where `1 - x` is a power of
    /// two; every power of two below 1 with its neighbours; the subnormals next to zero and to the smallest normal; and
    /// the sixteen values below 1.
    let private atanhBoundaryArguments (width : Width) : float list =
        let layout = layoutOfWidth width
        let p = layout.FractionBits + 1
        let half = p / 2
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1

        let neighbourhood (radius : int) (x : float) : float list =
            let x = nearestOfWidth width (DeterministicMath.decompose x)
            [ -radius .. radius ] |> List.map (fun steps -> stepPattern width steps x)

        // In the binade [2^k, 2^(k+1)), `atanh x - x ≈ x^3 / 3` first reaches half an ulp, 2^(k - p), at
        // `cbrt(3 * 2^(k - p))`.
        let leavingArgument =
            [ -(half + 3) .. -(half - 3) ]
            |> List.collect (fun k -> neighbourhood 4 (Math.Cbrt (3.0 * Math.ScaleB (1.0, k - p))))

        let landmarks = [ 0.125 ; 0.25 ; 0.5 ; 0.75 ] |> List.collect (neighbourhood 4)

        // tanh(j ln 2 / 2) = (2^j - 1) / (2^j + 1), to 200 places and rounded to the width.
        let multiplesOfHalfLnTwo =
            [ 1 .. p + 2 ]
            |> List.map (fun j ->
                let power = BigInteger.One <<< j
                nearestOfWidth width (((power - BigInteger.One) <<< 200) / (power + BigInteger.One), -200)
            )
            |> List.collect (neighbourhood 1)

        let complementsOfPowersOfTwo =
            [ 2..p ]
            |> List.collect (fun k -> neighbourhood 1 (1.0 - Math.ScaleB (1.0, -k)))

        let powersOfTwo =
            [ 1 - bias - layout.FractionBits .. -1 ]
            |> List.collect (fun k -> neighbourhood 1 (Math.ScaleB (1.0, k)))

        let epsilon, minNormal =
            match width with
            | Width.Binary64 -> Double.Epsilon, Math.ScaleB (1.0, -1022)
            | Width.Binary32 -> float Single.Epsilon, Math.ScaleB (1.0, -126)

        let nextToOne = [ 1..16 ] |> List.map (fun steps -> stepPattern width -steps 1.0)

        leavingArgument
        @ landmarks
        @ multiplesOfHalfLnTwo
        @ complementsOfPowersOfTwo
        @ powersOfTwo
        @ neighbourhood 4 epsilon
        @ neighbourhood 4 minNormal
        @ nextToOne
        |> List.filter (fun x -> x > 0.0 && x < 1.0)
        |> List.collect (fun x -> [ x ; -x ])
        |> List.distinct

    [<Test>]
    let ``atanh is correctly rounded where it leaves its argument, at multiples of ln 2 / 2, powers of two and next to 1``
        ()
        : unit
        =
        [ Width.Binary64 ; Width.Binary32 ]
        |> List.collect (fun width ->
            let layout = layoutOfWidth width

            atanhBoundaryArguments width
            |> List.choose (fun x ->
                let actual = pawPrintAtanh width x

                if isCorrectlyRoundedAtanhIn layout x actual then
                    None
                else
                    Some
                        $"%A{width} atanh(%.17g{x}) gave sign %b{fst actual} and magnitude bits %O{snd actual}, which is not correctly rounded"
            )
        )
        |> reportFailures

    [<Test>]
    let ``the atanh oracle rejects the neighbours of the right answer`` () : unit =
        // `isCorrectlyRoundedAtanhIn` is what every other atanh test leans on, so check it is not vacuous: of a correctly
        // rounded answer, the patterns either side of it in the order of the reals, and its negation, it accepts
        // exactly the answer. Next to a zero the neighbours are the smallest subnormals of either sign.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let layout = layoutOfWidth width

            let property (x : float) : bool =
                let answer = pawPrintAtanh width x
                let below, above = signedNeighbours layout answer

                let wrong =
                    [
                        yield! Option.toList below
                        yield! Option.toList above
                        yield not (fst answer), snd answer
                    ]

                isCorrectlyRoundedAtanhIn layout x answer
                && wrong
                   |> List.forall (fun wrong -> not (isCorrectlyRoundedAtanhIn layout x wrong))

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genAtanhArgument width)) property)

    [<Test>]
    let ``atanh is odd, bit for bit, at both widths`` () : unit =
        // IEEE 754-2019 clause 9.2 requires an operation defined by an odd function to be odd under roundTiesToEven, so
        // the sign is the only bit `-x` may change.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (x : float) : bool =
                let isNegative, magnitudeBits = pawPrintAtanh width x
                pawPrintAtanh width -x = (not isNegative, magnitudeBits)

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genAtanhArgument width)) property)

    [<Test>]
    let ``atanh keeps its argument's sign and moves away from zero, at both widths`` () : unit =
        // `atanh x > x` for every x in (0, 1), and `x` is a value of the format, so rounding cannot take the answer below
        // it.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (x : float) : bool =
                let isNegative, magnitudeBits = pawPrintAtanh width x

                isNegative = Double.IsNegative x
                && magnitudeBits >= BigInteger (magnitudePatternOf width x)

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genAtanhArgument width)) property)

    [<Test>]
    let ``atanh is monotone`` () : unit =
        // Correct rounding of an increasing function gives a non-decreasing one. Adjacent arguments are the pairs most
        // likely to be reordered, so each draw checks one such pair too.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let nextUp (x : float) : float =
                match width with
                | Width.Binary64 -> Math.BitIncrement x
                | Width.Binary32 -> float (MathF.BitIncrement (asSingle x))

            let property (a : float, b : float) : bool =
                let smaller, larger = if a <= b then a, b else b, a
                let above = nextUp a

                orderedPattern (pawPrintAtanh width smaller)
                <= orderedPattern (pawPrintAtanh width larger)
                && (not (above < 1.0)
                    || orderedPattern (pawPrintAtanh width a)
                       <= orderedPattern (pawPrintAtanh width above))

            Check.One (
                propertyConfig,
                Prop.forAll (Arb.fromGen (Gen.zip (genAtanhArgument width) (genAtanhArgument width))) property
            )

    [<Test>]
    let ``atanh agrees with the host libm to within two ulps, at both widths`` () : unit =
        // A sanity check rather than a specification: where the two disagree it is PawPrint that is right, as `atanh is
        // correctly rounded` asserts. Measured against MPFR, on six million doubles in (-1, 1) spread like
        // `genAtanhArgument`'s and on every float32 in (-1, 1): glibc 2.44's `atanh` and `atanhf` on x86-64 were
        // correctly rounded on every one; macOS/Arm's `atanh` was one ulp out on 505 375 of the doubles and two on 114,
        // and its `atanhf` one ulp out on 92 678 of the float32s, never more. The bound is two because a host outside
        // the devshell may have an older glibc: 2.40's `atanh` was one ulp out on 481 145 of the doubles and two on 12,
        // and its `atanhf` one ulp out on 52 056 558 of the float32s and two on 5 790, never more.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (x : float) : bool =
                BigInteger.Abs (orderedPattern (pawPrintAtanh width x) - orderedPattern (hostAtanh width x))
                <= BigInteger 2

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genAtanhArgument width)) property)

    [<Test>]
    let ``atanh is a pure function of its argument`` () : unit =
        let property (x : float) : bool =
            let single = float (float32 x)

            pawPrintAtanh Width.Binary64 x = pawPrintAtanh Width.Binary64 x
            && (not (abs single < 1.0)
                || pawPrintAtanh Width.Binary32 single = pawPrintAtanh Width.Binary32 single)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genAtanhArgument Width.Binary64)) property)

    /// The IEEE 754-2019 / C17 F.10.2.3 `atanh` special cases at binary64, and a few exact answers on which every libm
    /// measured agrees, as (x, expected bits).
    let private atanhSpecialCases : (float * uint64) list =
        let ofBits (bits : uint64) : float = BitConverter.UInt64BitsToDouble bits

        [
            // atanh(±0) is ±0, and atanh(±1) is ±infinity, a pole: the signs are specified.
            0.0, 0x0000000000000000UL
            -0.0, 0x8000000000000000UL
            1.0, 0x7FF0000000000000UL
            -1.0, 0xFFF0000000000000UL
            // The smallest subnormals, the largest subnormal and the smallest normal are their own answers, as is
            // 2^-27, where x^3 / 3 is far under half an ulp.
            Double.Epsilon, 0x0000000000000001UL
            -Double.Epsilon, 0x8000000000000001UL
            ofBits 0x000FFFFFFFFFFFFFUL, 0x000FFFFFFFFFFFFFUL
            Math.ScaleB (1.0, -1022), 0x0010000000000000UL
            Math.ScaleB (1.0, -27), 0x3E40000000000000UL
            // atanh(1/8) = ln(9/7) / 2, correctly rounded.
            0.125, 0x3FC015891C9EAEF7UL
            -0.125, 0xBFC015891C9EAEF7UL
            // Next to 1, where 1 - x is an ulp or two and the result largest.
            ofBits 0x3FEFFFFFFFFFFFFFUL, 0x4032B708872320E2UL
            ofBits 0xBFEFFFFFFFFFFFFFUL, 0xC032B708872320E2UL
            ofBits 0x3FEFFFFFFFFFFFFEUL, 0x40325E4F7B2737FAUL
            // |x| > 1 is a domain error, infinities included, and gives `DeterministicMath.quietNaN`.
            ofBits 0x3FF0000000000001UL, 0x7FF8000000000000UL
            ofBits 0xBFF0000000000001UL, 0x7FF8000000000000UL
            2.0, 0x7FF8000000000000UL
            -2.0, 0x7FF8000000000000UL
            Double.MaxValue, 0x7FF8000000000000UL
            Double.MinValue, 0x7FF8000000000000UL
            infinity, 0x7FF8000000000000UL
            -infinity, 0x7FF8000000000000UL
            // A NaN propagates with its payload and sign intact, quieted if it was signalling. `Double.NaN` is the
            // *negative* quiet NaN.
            nan, 0xFFF8000000000000UL
            ofBits 0x7FF8000000000000UL, 0x7FF8000000000000UL
            ofBits 0x7FF8000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF8000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF0000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000001UL, 0x7FF8000000000001UL
        ]

    /// The same cases at binary32, as (x, expected bits).
    let private atanhSingleSpecialCases : (float32 * uint32) list =
        let ofBits (bits : uint32) : float32 = BitConverter.UInt32BitsToSingle bits

        [
            0.0f, 0x00000000u
            -0.0f, 0x80000000u
            1.0f, 0x7F800000u
            -1.0f, 0xFF800000u
            Single.Epsilon, 0x00000001u
            -Single.Epsilon, 0x80000001u
            ofBits 0x007FFFFFu, 0x007FFFFFu
            MathF.ScaleB (1.0f, -126), 0x00800000u
            0.125f, 0x3E00AC49u
            0.5f, 0x3F0C9F54u
            -0.5f, 0xBF0C9F54u
            ofBits 0x3F7FFFFFu, 0x410AA123u
            ofBits 0xBF7FFFFFu, 0xC10AA123u
            ofBits 0x3F7FFFFEu, 0x41051592u
            ofBits 0x3F800001u, 0x7FC00000u
            ofBits 0xBF800001u, 0x7FC00000u
            2.0f, 0x7FC00000u
            -2.0f, 0x7FC00000u
            Single.MaxValue, 0x7FC00000u
            Single.MinValue, 0x7FC00000u
            infinityf, 0x7FC00000u
            -infinityf, 0x7FC00000u
            nanf, 0xFFC00000u
            ofBits 0x7FC00000u, 0x7FC00000u
            ofBits 0x7FC00123u, 0x7FC00123u
            ofBits 0xFFC00123u, 0xFFC00123u
            ofBits 0x7F800123u, 0x7FC00123u
            ofBits 0xFF800123u, 0xFFC00123u
            ofBits 0x7F800001u, 0x7FC00001u
            ofBits 0x7FBFFFFFu, 0x7FFFFFFFu
        ]

    [<Test>]
    let ``atanh matches the C99 special cases`` () : unit =
        let doubles =
            atanhSpecialCases
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.atanh x)

                if actual = expected then
                    None
                else
                    Some $"atanh(%.17g{x}): expected bits %016x{expected}, got %016x{actual}"
            )

        let singles =
            atanhSingleSpecialCases
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.atanhSingle x)

                if actual = expected then
                    None
                else
                    Some
                        $"atanhSingle(bits %08x{BitConverter.SingleToUInt32Bits x}): expected bits %08x{expected}, got %08x{actual}"
            )

        doubles @ singles |> reportFailures

    [<Test>]
    let ``the atanh special-case tables agree with the oracle wherever the argument is inside the poles`` () : unit =
        // The tables give atanh of 1/8, 1/2 and the values next to 1 as literal bits, from MPFR; check every row with
        // |x| < 1 against `isCorrectlyRoundedAtanhIn` rather than trusting the transcription.
        let doubles =
            atanhSpecialCases
            |> List.filter (fun (x, _) -> abs x < 1.0)
            |> List.choose (fun (x, expected) ->
                if
                    isCorrectlyRoundedAtanhIn
                        binary64Layout
                        x
                        (doubleSignAndMagnitude (BitConverter.UInt64BitsToDouble expected))
                then
                    None
                else
                    Some $"the oracle rejects atanh(%.17g{x}) = bits %016x{expected}"
            )

        let singles =
            atanhSingleSpecialCases
            |> List.filter (fun (x, _) -> abs x < 1.0f)
            |> List.choose (fun (x, expected) ->
                if
                    isCorrectlyRoundedAtanhIn
                        binary32Layout
                        (float x)
                        (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expected))
                then
                    None
                else
                    Some $"the oracle rejects atanhSingle(%.9g{x}) = bits %08x{expected}"
            )

        doubles @ singles |> reportFailures

    /// Where a host libm may answer a row of `atanhSpecialCases` other than as PawPrint does, as (x bits, permitted host
    /// bits): where the argument is beyond 1 in magnitude, the negative quiet NaN, which glibc's `atanh` on x86-64, 2.40
    /// and 2.44 alike, gives at every such argument; macOS/Arm's gives `DeterministicMath.quietNaN`. Measured; every
    /// libm measured agrees with every other row, keeping a NaN argument's sign and payload and quietening it.
    let private atanhHostAlternatives : Map<uint64, uint64> =
        atanhSpecialCases
        |> List.filter (fun (x, _) -> abs x > 1.0)
        |> List.map (fun (x, _) -> BitConverter.DoubleToUInt64Bits x, 0xFFF8000000000000UL)
        |> Map.ofList

    /// `atanhHostAlternatives` for `atanhSingleSpecialCases`: where the argument is beyond 1 in magnitude, the negative
    /// quiet NaN, which glibc's `atanhf` on x86-64, 2.40 and 2.44 alike, gives at every such float32; macOS/Arm's gives
    /// the positive one. Measured; every libm measured agrees with every other row.
    let private atanhSingleHostAlternatives : Map<uint32, uint32> =
        atanhSingleSpecialCases
        |> List.filter (fun (x, _) -> abs x > 1.0f)
        |> List.map (fun (x, _) -> BitConverter.SingleToUInt32Bits x, 0xFFC00000u)
        |> Map.ofList

    [<Test>]
    let ``the host agrees about the atanh special cases`` () : unit =
        let doubles =
            atanhSpecialCases
            |> List.map (fun (x, expected) ->
                BitConverter.DoubleToUInt64Bits x, expected, BitConverter.DoubleToUInt64Bits (Math.Atanh x)
            )
            |> hostSpecialCaseFailures "Math.Atanh" atanhHostAlternatives (sprintf "%016x")

        let singles =
            atanhSingleSpecialCases
            |> List.map (fun (x, expected) ->
                BitConverter.SingleToUInt32Bits x, expected, BitConverter.SingleToUInt32Bits (MathF.Atanh x)
            )
            |> hostSpecialCaseFailures "MathF.Atanh" atanhSingleHostAlternatives (sprintf "%08x")

        doubles @ singles |> reportFailures

    [<Test>]
    let ``atanh of an argument beyond 1 in magnitude is the quiet NaN, at both widths`` () : unit =
        // Patterns above 1's, within sixteen ulps of 1 a third of the time and otherwise anywhere up to and including
        // infinity's, of either sign.
        let beyondOne (onePattern : int64) (infinityPattern : int64) : Gen<int64 * bool> =
            gen {
                let! pattern =
                    Gen.oneof
                        [
                            Gen.choose (1, 16) |> Gen.map (fun steps -> onePattern + int64 steps)
                            Gen.choose64 (onePattern + 1L, infinityPattern)
                            Gen.choose64 (onePattern + 1L, infinityPattern)
                        ]

                let! negative = Gen.elements [ false ; true ]
                return pattern, negative
            }

        let doubleProperty (pattern : int64, negative : bool) : bool =
            let magnitude = BitConverter.Int64BitsToDouble pattern
            let x = if negative then -magnitude else magnitude
            BitConverter.DoubleToUInt64Bits (DeterministicMath.atanh x) = 0x7FF8000000000000UL

        Check.One (
            propertyConfig,
            Prop.forAll
                (Arb.fromGen (beyondOne (BitConverter.DoubleToInt64Bits 1.0) (BitConverter.DoubleToInt64Bits infinity)))
                doubleProperty
        )

        let singleProperty (pattern : int64, negative : bool) : bool =
            let magnitude = BitConverter.Int32BitsToSingle (int32 pattern)
            let x = if negative then -magnitude else magnitude
            BitConverter.SingleToUInt32Bits (DeterministicMath.atanhSingle x) = 0x7FC00000u

        Check.One (
            propertyConfig,
            Prop.forAll
                (Arb.fromGen (
                    beyondOne
                        (int64 (BitConverter.SingleToInt32Bits 1.0f))
                        (int64 (BitConverter.SingleToInt32Bits infinityf))
                ))
                singleProperty
        )

    [<Test>]
    let ``atanh returns every NaN quieted, with its sign and payload, at both widths`` () : unit =
        let doubleProperty (bits : uint64) : bool =
            BitConverter.DoubleToUInt64Bits (DeterministicMath.atanh (BitConverter.UInt64BitsToDouble bits)) = (bits
                                                                                                                ||| 0x0008_0000_0000_0000UL)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genDoubleNaNBits) doubleProperty)

        let singleProperty (bits : uint32) : bool =
            BitConverter.SingleToUInt32Bits (DeterministicMath.atanhSingle (BitConverter.UInt32BitsToSingle bits)) = (bits
                                                                                                                      ||| 0x0040_0000u)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSingleNaNBits) singleProperty)

    /// Answers from MPFR that the special-case tables leave out, because the host is held to those as well, as
    /// (x, expected bits). glibc 2.40's `atanh` is a ulp low at 1/2. The others are arguments at which glibc 2.40's or
    /// macOS/Arm's `atanh` was measured a ulp or two out; `0x1.90d7c4bf661ecp-26` is where `atanh x` has just left `x`.
    let private atanhPinnedAnswers : (float * uint64) list =
        [
            0.5, 0x3FE193EA7AAD030BUL
            BitConverter.UInt64BitsToDouble 0x3F71049C2741A580UL, 0x3F7104A292265D0FUL
            BitConverter.UInt64BitsToDouble 0x3E590D7C4BF661ECUL, 0x3E590D7C4BF661EDUL
            BitConverter.UInt64BitsToDouble 0x3FD7C3D3020EA0BBUL, 0x3FD8F521B242EB4BUL
            BitConverter.UInt64BitsToDouble 0x3FDDDB9A0E2C9196UL, 0x3FE02E11D9A0801FUL
        ]
        |> List.collect (fun (x, bits) -> [ x, bits ; -x, bits ||| 0x8000000000000000UL ])

    /// `atanhPinnedAnswers` at binary32. glibc 2.40's `atanhf` is a ulp high at 2^-12, whose answer is 2^-12 itself,
    /// and misses `x` itself on either side at `0x1.fffffep-24` and `0x1.f7efbp-21`; at `0x1.713744p-12`, where
    /// `atanh x` has just left `x`, macOS/Arm's `atanhf` gives `x`, and at `0x1.43608ep-9` the float32 below the answer.
    let private atanhSinglePinnedAnswers : (float32 * uint32) list =
        [
            MathF.ScaleB (1.0f, -12), 0x39800000u
            BitConverter.UInt32BitsToSingle 0x39B89BA2u, 0x39B89BA3u
            BitConverter.UInt32BitsToSingle 0x3B21B047u, 0x3B21B05Du
            BitConverter.UInt32BitsToSingle 0x33FFFFFFu, 0x33FFFFFFu
            BitConverter.UInt32BitsToSingle 0x357BF7D8u, 0x357BF7D8u
        ]
        |> List.collect (fun (x, bits) -> [ x, bits ; -x, bits ||| 0x80000000u ])

    [<Test>]
    let ``atanh is correctly rounded at 1/2, 2^-12 and where hosts were measured out`` () : unit =
        let doubles =
            atanhPinnedAnswers
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.atanh x)

                if actual = expected then
                    None
                else
                    Some $"atanh(%.17g{x}): expected bits %016x{expected}, got %016x{actual}"
            )

        let singles =
            atanhSinglePinnedAnswers
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.atanhSingle x)

                if actual = expected then
                    None
                else
                    Some
                        $"atanhSingle(bits %08x{BitConverter.SingleToUInt32Bits x}): expected bits %08x{expected}, got %08x{actual}"
            )

        doubles @ singles |> reportFailures

    [<Test>]
    let ``the pinned atanh answers agree with the oracle`` () : unit =
        // Check each transcription from MPFR against `isCorrectlyRoundedAtanhIn` rather than trusting it.
        let doubles =
            atanhPinnedAnswers
            |> List.choose (fun (x, expected) ->
                if
                    isCorrectlyRoundedAtanhIn
                        binary64Layout
                        x
                        (doubleSignAndMagnitude (BitConverter.UInt64BitsToDouble expected))
                then
                    None
                else
                    Some $"the oracle rejects atanh(%.17g{x}) = bits %016x{expected}"
            )

        let singles =
            atanhSinglePinnedAnswers
            |> List.choose (fun (x, expected) ->
                if
                    isCorrectlyRoundedAtanhIn
                        binary32Layout
                        (float x)
                        (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expected))
                then
                    None
                else
                    Some $"the oracle rejects atanhSingle(%.9g{x}) = bits %08x{expected}"
            )

        doubles @ singles |> reportFailures

    [<Test>]
    let ``integerCbrt brackets its argument`` () : unit =
        // The defining property, and the only thing `cbrt` assumes of it.
        let property (n : BigInteger) : bool =
            let r = DeterministicMath.integerCbrt n
            let next = r + BigInteger.One
            r.Sign >= 0 && r * r * r <= n && n < next * next * next

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genWideInteger) property)

    [<Test>]
    let ``integerCbrt is exact on cubes and their neighbours`` () : unit =
        // A cube is where `cbrt`'s sticky bit must come out zero, and one below a cube is where a root one too large
        // would show; a random draw almost never lands on either.
        let property (r : BigInteger) : bool =
            let cube = r * r * r

            DeterministicMath.integerCbrt cube = r
            && DeterministicMath.integerCbrt (cube + BigInteger.One) = (if r.IsZero then BigInteger.One else r)
            && (r.IsZero
                || DeterministicMath.integerCbrt (cube - BigInteger.One) = r - BigInteger.One)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genWideInteger) property)

    [<Test>]
    let ``integerCbrt agrees with counting up to 70 000`` () : unit =
        // Every small value, against the root found by stepping through the cubes one at a time.
        let mutable root = BigInteger.Zero

        [ 0..70000 ]
        |> List.choose (fun n ->
            let n = BigInteger n
            let next = root + BigInteger.One

            if next * next * next <= n then
                root <- next

            let actual = DeterministicMath.integerCbrt n

            if actual = root then
                None
            else
                Some $"integerCbrt %O{n}: expected %O{root}, got %O{actual}"
        )
        |> reportFailures

    /// Whether the value of `layout` with sign `isNegative` and magnitude bit pattern `magnitudeBits` is `cbrt x`
    /// rounded to nearest, for a finite double `x`. Decided without computing any cube root: `cbrt` is odd, so the
    /// answer carries the sign of `x`, a zero's included, as C17 F.10.4.1 asks of `cbrt(±0)`; and cubing is increasing,
    /// so the magnitude is the nearest exactly when `|x|` lies between the cubes of the midpoints the pattern makes with
    /// its neighbours. `gridValue` and `midpointDyadic` form each midpoint exactly, and its cube is compared with `|x|`
    /// in `BigInteger`. The bottom of the grid has no lower midpoint; infinity, at the top, has no upper one, and its
    /// lower one is far above the cube root of every double.
    ///
    /// When the pattern's value `y` is itself the cube root, `|x| = y^3` lies strictly between those cubes, so an exact
    /// result is accepted exactly when it is exact.
    ///
    /// No tie can occur when `x` is a value of `layout`, and this fails rather than guess if one does. A midpoint below
    /// the smallest normal cubes to under 2^-378 at binary32, below every non-zero float32, and to under 2^-3066 at
    /// binary64, below every non-zero double. Any other is `k 2^f` with `k` odd of `p + 1` bits, `p` the format's
    /// precision, so its cube is `k^3 2^(3f)` with `k^3` odd and at least 2^(3p), of at least `3p + 1` bits; but a value
    /// of the format is an odd integer of at most `p` bits times a power of two.
    let private isCorrectlyRoundedCbrtIn
        (layout : BinaryLayout)
        (x : float)
        (isNegative : bool, magnitudeBits : BigInteger)
        : bool
        =
        if not (Double.IsFinite x) then
            failwith $"isCorrectlyRoundedCbrtIn: %.17g{x} is not finite"

        let top = infinityBits layout

        if
            isNegative <> Double.IsNegative x
            || magnitudeBits.Sign < 0
            || magnitudeBits > top
        then
            false
        elif x = 0.0 then
            magnitudeBits.IsZero
        else

        let a = DeterministicMath.decompose (abs x)
        let here = gridValue layout magnitudeBits

        // The sign of `|x| - m^3`, for `m` the midpoint of `here` and the value whose pattern is `neighbour`.
        let compareWithCubeOfMidpoint (neighbour : BigInteger) : int =
            let n, e = midpointDyadic (gridValue layout neighbour) here

            match compareDyadic a (n * n * n, 3 * e) with
            | 0 ->
                failwith
                    $"isCorrectlyRoundedCbrtIn: %.17g{x} is the cube of the midpoint %O{n} * 2^%d{e}, which cannot happen"
            | c -> c

        (magnitudeBits.IsZero
         || compareWithCubeOfMidpoint (magnitudeBits - BigInteger.One) > 0)
        && (magnitudeBits = top
            || compareWithCubeOfMidpoint (magnitudeBits + BigInteger.One) < 0)

    /// PawPrint's `cbrt x` at `width`, as a sign and a magnitude bit pattern. At `Binary32`, `x` must be a float32
    /// value.
    let private pawPrintCbrt (width : Width) (x : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (DeterministicMath.cbrt x)
        | Width.Binary32 -> singleSignAndMagnitude (DeterministicMath.cbrtSingle (asSingle x))

    /// The host's `Math.Cbrt` or `MathF.Cbrt`, as `pawPrintCbrt`.
    let private hostCbrt (width : Width) (x : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (Math.Cbrt x)
        | Width.Binary32 -> singleSignAndMagnitude (MathF.Cbrt (asSingle x))

    /// Which kind of finite `cbrt` argument `genCbrtCase` drew. Only `|x|` matters, `cbrt` being odd; and every
    /// non-zero argument has a normal result at both widths, so the regions are about where the answer lies relative to
    /// the grid rather than about the size of `x`.
    [<RequireQualifiedAccess>]
    type private CbrtRegion =
        /// A zero or a subnormal of the width, with the bit length of its pattern uniform, so that patterns of few
        /// significant bits, whose integer cube roots are the narrowest, are drawn as often as wide ones.
        | Subnormal
        /// A normal, with its binary exponent uniform over the whole normal range.
        | Normal
        /// `y^3` for a value `y` of the width whose odd part's cube has at most the width's significant bits, so that
        /// the cube is a value too: the answer is `y`, exactly.
        | ExactCube
        /// One to four places along the bit patterns from an exact cube: the answer is next to a value of the width,
        /// rounding to it, but is not it.
        | NextToExactCube
        /// Within two places of the value nearest the cube of a midpoint between two values of the width: the answer
        /// lies within about an ulp of that midpoint.
        | NearMidpointCube

    let private everyCbrtRegion : CbrtRegion list =
        [
            CbrtRegion.Subnormal
            CbrtRegion.Normal
            CbrtRegion.ExactCube
            CbrtRegion.NextToExactCube
            CbrtRegion.NearMidpointCube
        ]

    /// An odd integer of exactly `bits` bits, uniform among them.
    let private genOddOfBits (bits : int) : Gen<BigInteger> =
        if bits = 1 then
            Gen.constant BigInteger.One
        else
            genBelowPowerOfTwo (bits - 1)
            |> Gen.map (fun low -> (BigInteger.One <<< (bits - 1)) ||| low ||| BigInteger.One)

    /// An odd `n` with `n^3` below 2^`p`, so that `n^3` times a power of two can be a value of a format of precision
    /// `p`, with its bit length uniform from 1 to the most it can have. That is `ceil(p / 3)`, of which only some
    /// values qualify: 131073, of 18 bits, has a cube of 52.
    let private genCubableOdd (p : int) : Gen<BigInteger> =
        let limit = BigInteger.One <<< p

        gen {
            let! bits = Gen.choose (1, (p + 2) / 3)
            return! genOddOfBits bits
        }
        |> Gen.filter (fun n -> n * n * n < limit)

    /// An argument of `cbrt` that is a value of `width`, of either sign, tagged with the `CbrtRegion` it was drawn
    /// from, each region equally often.
    let private genCbrtCase (width : Width) : Gen<CbrtRegion * float> =
        let layout = layoutOfWidth width
        let p = layout.FractionBits + 1
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let minUlpExponent = 1 - bias - layout.FractionBits

        // Zeros included.
        let subnormal =
            gen {
                let! bits = Gen.choose (0, layout.FractionBits)
                let! pattern = Gen.choose64 (0L, (1L <<< bits) - 1L)
                return ofMagnitudePattern width (uint64 pattern)
            }

        let normal =
            gen {
                let! biased = Gen.choose (1, 2 * bias)
                let! fraction = Gen.choose64 (0L, (1L <<< layout.FractionBits) - 1L)
                return ofMagnitudePattern width ((uint64 biased <<< layout.FractionBits) ||| uint64 fraction)
            }

        // `n^3 2^(3f)` with `n` odd and `n^3` of at most `p` bits; `3f` at least the exponent of
        // the smallest subnormal and the cube below 2^(emax + 1). (Integer division truncates towards zero, which is
        // the ceiling of the negative quotient and the floor of the positive one.)
        let exactCube =
            gen {
                let! n = genCubableOdd p
                let! f = Gen.choose (minUlpExponent / 3, (bias + 1 - p) / 3)
                return nearestOfWidth width (n * n * n, 3 * f)
            }

        let nextToExactCube =
            gen {
                let! cube = exactCube
                let! steps = Gen.choose (1, 4)
                let! down = Gen.elements [ false ; true ]
                return stepPattern width (if down then -steps else steps) cube
            }

        // `m^3 2^(3f)` with `m` odd of p + 1 bits, a midpoint between two values of p bits once scaled, rounded to the
        // width; `f` keeps the cube, of 3p + 1 to 3p + 3 bits, among the normals.
        let nearMidpointCube =
            gen {
                let! m = genOddOfBits (p + 1)
                let! f = Gen.choose ((1 - bias - 3 * p) / 3, (bias - 3 * p - 3) / 3)
                let! steps = Gen.choose (-2, 2)
                return stepPattern width steps (nearestOfWidth width (m * m * m, 3 * f))
            }

        let regions =
            [
                CbrtRegion.Subnormal, subnormal
                CbrtRegion.Normal, normal
                CbrtRegion.ExactCube, exactCube
                CbrtRegion.NextToExactCube, nextToExactCube
                CbrtRegion.NearMidpointCube, nearMidpointCube
            ]

        gen {
            let! region, magnitude =
                Gen.oneof (regions |> List.map (fun (region, g) -> g |> Gen.map (fun x -> region, x)))

            let! negative = Gen.elements [ false ; true ]
            return region, (if negative then -magnitude else magnitude)
        }

    let private checkCbrtIsCorrectlyRounded (width : Width) : unit =
        let layout = layoutOfWidth width

        let property (cover : CbrtRegion -> unit) (region : CbrtRegion, x : float) : bool =
            cover region
            isCorrectlyRoundedCbrtIn layout x (pawPrintCbrt width x)

        let coverage =
            CoverageSample.check propertyConfig (Arb.fromGen (genCbrtCase width)) property

        requireCoverage coverage (everyCbrtRegion |> List.map (fun region -> region, 60))

    [<Test>]
    let ``cbrt is correctly rounded`` () : unit =
        checkCbrtIsCorrectlyRounded Width.Binary64

    [<Test>]
    let ``cbrtSingle is correctly rounded`` () : unit =
        checkCbrtIsCorrectlyRounded Width.Binary32

    [<Test>]
    let ``cbrt is exact on exact cubes, at both widths`` () : unit =
        // `y^3`, for a value `y` whose odd part's cube has at most the width's significant bits, is a value of the width
        // too, and its cube root is `y` itself, not merely the value nearest it; a random draw almost never lands on one.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let layout = layoutOfWidth width
            let p = layout.FractionBits + 1
            let bias = (1 <<< (layout.ExponentBits - 1)) - 1
            let minUlpExponent = 1 - bias - layout.FractionBits

            let gen =
                gen {
                    let! n = genCubableOdd p
                    let! f = Gen.choose (minUlpExponent / 3, (bias + 1 - p) / 3)
                    let! negative = Gen.elements [ false ; true ]
                    return n, f, negative
                }

            let property (n : BigInteger, f : int, negative : bool) : bool =
                let root = nearestOfWidth width (n, f)
                let cube = nearestOfWidth width (n * n * n, 3 * f)
                let sign (v : float) : float = if negative then -v else v
                pawPrintCbrt width (sign cube) = (negative, BigInteger (magnitudePatternOf width root))

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen gen) property)

    /// Arguments of `width` a random draw is unlikely to produce, each with its negation: every power of two the width
    /// holds, whose cube root is exact when the exponent is a multiple of 3, with a neighbour either side; the cubes of
    /// the integers 1 to 64, with two neighbours either side; the subnormals next to zero and to the smallest normal;
    /// and the largest values.
    let private cbrtBoundaryArguments (width : Width) : float list =
        let layout = layoutOfWidth width
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let minUlpExponent = 1 - bias - layout.FractionBits

        let neighbourhood (radius : int) (x : float) : float list =
            [ -radius .. radius ] |> List.map (fun steps -> stepPattern width steps x)

        let powersOfTwo =
            [ minUlpExponent..bias ]
            |> List.collect (fun k -> neighbourhood 1 (nearestOfWidth width (BigInteger.One, k)))

        let integerCubes =
            [ 1..64 ]
            |> List.collect (fun n -> neighbourhood 2 (nearestOfWidth width (BigInteger (n * n * n), 0)))

        let epsilon, minNormal =
            match width with
            | Width.Binary64 -> Double.Epsilon, Math.ScaleB (1.0, -1022)
            | Width.Binary32 -> float Single.Epsilon, Math.ScaleB (1.0, -126)

        let largest = ofMagnitudePattern width (magnitudePatternOf width infinity - 1UL)

        powersOfTwo
        @ integerCubes
        @ neighbourhood 4 epsilon
        @ neighbourhood 4 minNormal
        @ neighbourhood 4 largest
        |> List.filter Double.IsFinite
        |> List.collect (fun x -> [ x ; -x ])
        |> List.distinct

    [<Test>]
    let ``cbrt is correctly rounded at powers of two, integer cubes and the ends of the range`` () : unit =
        [ Width.Binary64 ; Width.Binary32 ]
        |> List.collect (fun width ->
            let layout = layoutOfWidth width

            cbrtBoundaryArguments width
            |> List.choose (fun x ->
                let actual = pawPrintCbrt width x

                if isCorrectlyRoundedCbrtIn layout x actual then
                    None
                else
                    Some
                        $"%A{width} cbrt(%.17g{x}) gave sign %b{fst actual} and magnitude bits %O{snd actual}, which is not correctly rounded"
            )
        )
        |> reportFailures

    [<Test>]
    let ``the cbrt oracle rejects the neighbours of the right answer`` () : unit =
        // `isCorrectlyRoundedCbrtIn` is what every other cbrt test leans on, so check it is not vacuous: of a correctly
        // rounded answer, the patterns either side of it in the order of the reals, and its negation, it accepts
        // exactly the answer. Next to a zero the neighbours are the smallest subnormals of either sign.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let layout = layoutOfWidth width

            let property (_ : CbrtRegion, x : float) : bool =
                let answer = pawPrintCbrt width x
                let below, above = signedNeighbours layout answer

                let wrong =
                    [
                        yield! Option.toList below
                        yield! Option.toList above
                        yield not (fst answer), snd answer
                    ]

                isCorrectlyRoundedCbrtIn layout x answer
                && wrong
                   |> List.forall (fun wrong -> not (isCorrectlyRoundedCbrtIn layout x wrong))

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genCbrtCase width)) property)

    [<Test>]
    let ``cbrt is odd, bit for bit, at both widths`` () : unit =
        // IEEE 754-2019 clause 9.2 requires an operation defined by an odd function to be odd under roundTiesToEven, so
        // the sign is the only bit `-x` may change.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (_ : CbrtRegion, x : float) : bool =
                let isNegative, magnitudeBits = pawPrintCbrt width x
                pawPrintCbrt width -x = (not isNegative, magnitudeBits)

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genCbrtCase width)) property)

    [<Test>]
    let ``cbrt keeps its argument's sign and lies between it and 1, at both widths`` () : unit =
        // `x < cbrt x < 1` for x in (0, 1), and `1 < cbrt x < x` above 1; `x` and 1 are values of the format, so
        // rounding cannot take the answer past either.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let one = BigInteger (magnitudePatternOf width 1.0)

            let property (_ : CbrtRegion, x : float) : bool =
                let isNegative, magnitudeBits = pawPrintCbrt width x
                let own = BigInteger (magnitudePatternOf width x)

                isNegative = Double.IsNegative x
                && magnitudeBits >= BigInteger.Min (own, one)
                && magnitudeBits <= BigInteger.Max (own, one)

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genCbrtCase width)) property)

    [<Test>]
    let ``cbrt is monotone`` () : unit =
        // Correct rounding of an increasing function gives a non-decreasing one. Adjacent arguments are the pairs most
        // likely to be reordered, so each draw checks one such pair too.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let nextUp (x : float) : float =
                match width with
                | Width.Binary64 -> Math.BitIncrement x
                | Width.Binary32 -> float (MathF.BitIncrement (asSingle x))

            let property ((_ : CbrtRegion, a : float), (_ : CbrtRegion, b : float)) : bool =
                let smaller, larger = if a <= b then a, b else b, a
                let above = nextUp a

                orderedPattern (pawPrintCbrt width smaller)
                <= orderedPattern (pawPrintCbrt width larger)
                && (not (Double.IsFinite above)
                    || orderedPattern (pawPrintCbrt width a)
                       <= orderedPattern (pawPrintCbrt width above))

            Check.One (
                propertyConfig,
                Prop.forAll (Arb.fromGen (Gen.zip (genCbrtCase width) (genCbrtCase width))) property
            )

    [<Test>]
    let ``cbrt agrees with the host libm to within three ulps at binary64 and one at binary32`` () : unit =
        // A sanity check rather than a specification: where the two disagree it is PawPrint that is right, as `cbrt is
        // correctly rounded` asserts. Measured against MPFR: glibc's `cbrt` on x86-64, 2.40 and 2.44 alike, was one ulp out
        // on 2 899 366 of six million doubles spread over the same kinds of argument as `genCbrtCase`'s, two on 365 910 and
        // three on 4 664, and 2.44's never more than three on 120 million more; macOS/Arm's was one ulp out on 387 237 of
        // the six million, never more. glibc 2.44's and macOS/Arm's `cbrtf` were correctly rounded on every finite
        // float32, and glibc 2.40's one ulp out on 453 492 162 of the 4.28 billion, never more.
        for width, bound in [ Width.Binary64, 3 ; Width.Binary32, 1 ] do
            let property (_ : CbrtRegion, x : float) : bool =
                BigInteger.Abs (orderedPattern (pawPrintCbrt width x) - orderedPattern (hostCbrt width x))
                <= BigInteger bound

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genCbrtCase width)) property)

    [<Test>]
    let ``cbrt is a pure function of its argument`` () : unit =
        let property (_ : CbrtRegion, x : float) : bool =
            let single = float (float32 x)

            pawPrintCbrt Width.Binary64 x = pawPrintCbrt Width.Binary64 x
            && (not (Double.IsFinite single)
                || pawPrintCbrt Width.Binary32 single = pawPrintCbrt Width.Binary32 single)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genCbrtCase Width.Binary64)) property)

    /// The IEEE 754-2019 / C17 F.10.4.1 `cbrt` special cases at binary64, and a few answers on which every libm
    /// measured agrees with MPFR, as (x, expected bits).
    let private cbrtSpecialCases : (float * uint64) list =
        let ofBits (bits : uint64) : float = BitConverter.UInt64BitsToDouble bits

        [
            // cbrt(±0) is ±0, and cbrt(±infinity) is ±infinity: the signs are specified.
            0.0, 0x0000000000000000UL
            -0.0, 0x8000000000000000UL
            infinity, 0x7FF0000000000000UL
            -infinity, 0xFFF0000000000000UL
            // Exact cubes.
            1.0, 0x3FF0000000000000UL
            -1.0, 0xBFF0000000000000UL
            8.0, 0x4000000000000000UL
            -8.0, 0xC000000000000000UL
            // Irrational answers, correctly rounded: cbrt 3, cbrt(1/2), and at the smallest normal and the largest
            // values.
            3.0, 0x3FF7137449123EF6UL
            0.5, 0x3FE965FEA53D6E3DUL
            Math.ScaleB (1.0, -1022), 0x2AA428A2F98D728BUL
            Double.MaxValue, 0x554428A2F98D728BUL
            Double.MinValue, 0xD54428A2F98D728BUL
            // A NaN propagates with its payload and sign intact, quieted if it was signalling. `Double.NaN` is the
            // *negative* quiet NaN.
            nan, 0xFFF8000000000000UL
            ofBits 0x7FF8000000000000UL, 0x7FF8000000000000UL
            ofBits 0x7FF8000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF8000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000123UL, 0x7FF8000000000123UL
            ofBits 0xFFF0000000000123UL, 0xFFF8000000000123UL
            ofBits 0x7FF0000000000001UL, 0x7FF8000000000001UL
        ]

    /// The same cases at binary32, as (x, expected bits), with the answers at the smallest subnormals, the largest
    /// subnormal and 2, on which every libm measured agrees at this width.
    let private cbrtSingleSpecialCases : (float32 * uint32) list =
        let ofBits (bits : uint32) : float32 = BitConverter.UInt32BitsToSingle bits

        [
            0.0f, 0x00000000u
            -0.0f, 0x80000000u
            infinityf, 0x7F800000u
            -infinityf, 0xFF800000u
            1.0f, 0x3F800000u
            -1.0f, 0xBF800000u
            8.0f, 0x40000000u
            -8.0f, 0xC0000000u
            27.0f, 0x40400000u
            Single.Epsilon, 0x26A14518u
            -Single.Epsilon, 0xA6A14518u
            ofBits 0x00000008u, 0x27214518u
            ofBits 0x007FFFFFu, 0x2A7FFFFFu
            MathF.ScaleB (1.0f, -126), 0x2A800000u
            2.0f, 0x3FA14518u
            3.0f, 0x3FB89BA2u
            0.5f, 0x3F4B2FF5u
            Single.MaxValue, 0x54CB2FF5u
            Single.MinValue, 0xD4CB2FF5u
            nanf, 0xFFC00000u
            ofBits 0x7FC00000u, 0x7FC00000u
            ofBits 0x7FC00123u, 0x7FC00123u
            ofBits 0xFFC00123u, 0xFFC00123u
            ofBits 0x7F800123u, 0x7FC00123u
            ofBits 0xFF800123u, 0xFFC00123u
            ofBits 0x7F800001u, 0x7FC00001u
            ofBits 0x7FBFFFFFu, 0x7FFFFFFFu
        ]

    [<Test>]
    let ``cbrt matches the C99 special cases`` () : unit =
        let doubles =
            cbrtSpecialCases
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.cbrt x)

                if actual = expected then
                    None
                else
                    Some $"cbrt(%.17g{x}): expected bits %016x{expected}, got %016x{actual}"
            )

        let singles =
            cbrtSingleSpecialCases
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.cbrtSingle x)

                if actual = expected then
                    None
                else
                    Some
                        $"cbrtSingle(bits %08x{BitConverter.SingleToUInt32Bits x}): expected bits %08x{expected}, got %08x{actual}"
            )

        doubles @ singles |> reportFailures

    [<Test>]
    let ``the cbrt special-case tables agree with the oracle wherever the argument is finite`` () : unit =
        // The tables give the irrational answers as literal bits, from MPFR; check every finite row against
        // `isCorrectlyRoundedCbrtIn` rather than trusting the transcription.
        let doubles =
            cbrtSpecialCases
            |> List.filter (fun (x, _) -> Double.IsFinite x)
            |> List.choose (fun (x, expected) ->
                if
                    isCorrectlyRoundedCbrtIn
                        binary64Layout
                        x
                        (doubleSignAndMagnitude (BitConverter.UInt64BitsToDouble expected))
                then
                    None
                else
                    Some $"the oracle rejects cbrt(%.17g{x}) = bits %016x{expected}"
            )

        let singles =
            cbrtSingleSpecialCases
            |> List.filter (fun (x, _) -> Single.IsFinite x)
            |> List.choose (fun (x, expected) ->
                if
                    isCorrectlyRoundedCbrtIn
                        binary32Layout
                        (float x)
                        (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expected))
                then
                    None
                else
                    Some $"the oracle rejects cbrtSingle(%.9g{x}) = bits %08x{expected}"
            )

        doubles @ singles |> reportFailures

    /// Where a host libm may answer a row of `cbrtSpecialCases` other than as PawPrint does, as (x bits, permitted host
    /// bits): macOS/Arm's `cbrt` hands a signalling NaN back unquieted. Measured; every libm measured agrees with every
    /// other row.
    let private cbrtHostAlternatives : Map<uint64, uint64> =
        cbrtSpecialCases
        |> List.map (fun (x, _) -> BitConverter.DoubleToUInt64Bits x)
        |> List.filter (fun bits ->
            Double.IsNaN (BitConverter.UInt64BitsToDouble bits)
            && bits &&& 0x0008000000000000UL = 0UL
        )
        |> List.map (fun bits -> bits, bits)
        |> Map.ofList

    [<Test>]
    let ``the host agrees about the cbrt special cases`` () : unit =
        let doubles =
            cbrtSpecialCases
            |> List.map (fun (x, expected) ->
                BitConverter.DoubleToUInt64Bits x, expected, BitConverter.DoubleToUInt64Bits (Math.Cbrt x)
            )
            |> hostSpecialCaseFailures "Math.Cbrt" cbrtHostAlternatives (sprintf "%016x")

        let singles =
            cbrtSingleSpecialCases
            |> List.map (fun (x, expected) ->
                BitConverter.SingleToUInt32Bits x, expected, BitConverter.SingleToUInt32Bits (MathF.Cbrt x)
            )
            |> hostSpecialCaseFailures "MathF.Cbrt" Map.empty (sprintf "%08x")

        doubles @ singles |> reportFailures

    [<Test>]
    let ``cbrt returns every NaN quieted, with its sign and payload, at both widths`` () : unit =
        let doubleProperty (bits : uint64) : bool =
            BitConverter.DoubleToUInt64Bits (DeterministicMath.cbrt (BitConverter.UInt64BitsToDouble bits)) = (bits
                                                                                                               ||| 0x0008_0000_0000_0000UL)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genDoubleNaNBits) doubleProperty)

        let singleProperty (bits : uint32) : bool =
            BitConverter.SingleToUInt32Bits (DeterministicMath.cbrtSingle (BitConverter.UInt32BitsToSingle bits)) = (bits
                                                                                                                     ||| 0x0040_0000u)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSingleNaNBits) singleProperty)

    /// Subnormal doubles `m 2^-1074` whose cube root exceeds a binary64 midpoint by under 2^-64 of itself, found by
    /// searching every `m` up to 2^26 with GMP's integer root, as (x bits, expected bits). The value of the format just
    /// below each midpoint is even, so an answer that took the root for the midpoint itself and broke the tie to even
    /// would round down to it, where the right answer rounds up. A random draw finds none.
    let private cbrtNearMidpointAnswers : (uint64 * uint64) list =
        [
            0x0000000000004E6EUL, 0x29DB2DEE53871E8FUL
            0x00000000000A46F9UL, 0x29F5EA086B581B3DUL
            0x000000000010FCC3UL, 0x29F9E91436015661UL
            0x0000000000129A9FUL, 0x29FAB52732D8B86DUL
            0x000000000018EBE2UL, 0x29FD70FB9EF3DC23UL
            0x00000000001D6079UL, 0x29FF19BF155ECD71UL
            0x00000000001E6CD3UL, 0x29FF77574C02AE0BUL
            0x00000000003FF782UL, 0x2A0427BEADFED51DUL
            0x00000000004D4572UL, 0x2A0577306743B5D5UL
            0x00000000005AE012UL, 0x2A06A8686AF2B413UL
            0x000000000065E9ECUL, 0x2A078A592811A165UL
        ]

    [<Test>]
    let ``cbrt is correctly rounded where its value is within 2^-64 above a midpoint`` () : unit =
        let failures =
            cbrtNearMidpointAnswers
            |> List.collect (fun (xBits, expected) ->
                [
                    xBits, expected
                    xBits ||| 0x8000000000000000UL, expected ||| 0x8000000000000000UL
                ]
            )
            |> List.choose (fun (xBits, expected) ->
                let x = BitConverter.UInt64BitsToDouble xBits
                let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.cbrt x)

                if
                    not (
                        isCorrectlyRoundedCbrtIn
                            binary64Layout
                            x
                            (doubleSignAndMagnitude (BitConverter.UInt64BitsToDouble expected))
                    )
                then
                    Some $"the oracle rejects cbrt(bits %016x{xBits}) = bits %016x{expected}"
                elif actual <> expected then
                    Some $"cbrt(bits %016x{xBits}): expected bits %016x{expected}, got %016x{actual}"
                else
                    None
            )

        failures |> reportFailures

    /// Answers from MPFR that the special-case tables leave out, because the host is held to those as well, as
    /// (x, expected bits). glibc's `cbrt`, 2.40 and 2.44 alike, misses each of these by one to three ulps: exact cubes
    /// (27, the smallest subnormal, `0x1.bp+481`, `-0x1p-804` and `-0x1.5be76fa620001p-637`), the largest subnormal,
    /// 2, and two arguments at which it was measured three ulps out; macOS/Arm's is a ulp out at `0x1.4194f461e6ec3p+684`.
    /// The cube of 131073 is here too: an exact cube root of 18 bits, more than a third of a double's 53.
    let private cbrtPinnedAnswers : (float * uint64) list =
        let ofBits (bits : uint64) : float = BitConverter.UInt64BitsToDouble bits

        [
            27.0, 0x4008000000000000UL
            Double.Epsilon, 0x2990000000000000UL
            ofBits 0x0000000000000008UL, 0x29A0000000000000UL
            ofBits 0x5E0B000000000000UL, 0x49F8000000000000UL
            ofBits 0x0DB0000000000000UL, 0x2F30000000000000UL
            ofBits 0x1825BE76FA620001UL, 0x32AC220000000000UL
            ofBits 0x000FFFFFFFFFFFFFUL, 0x2AA428A2F98D728AUL
            2.0, 0x3FF428A2F98D728BUL
            ofBits 0x00064D3836C11E1DUL, 0x2A9D8D9E6942ADF6UL
            ofBits 0x6AB4194F461E6EC3UL, 0x4E31438A6B573896UL
            2251851353686017.0, 0x4100000800000000UL
        ]
        |> List.collect (fun (x, bits) -> [ x, bits ; -x, bits ||| 0x8000000000000000UL ])

    /// `cbrtPinnedAnswers` at binary32: glibc 2.40's `cbrtf` is a ulp out at the subnormals `0x1.58p-141` and
    /// `0x1.04p-140`.
    let private cbrtSinglePinnedAnswers : (float32 * uint32) list =
        [
            BitConverter.UInt32BitsToSingle 0x00000158u, 0x280D3F87u
            BitConverter.UInt32BitsToSingle 0x00000208u, 0x28221B02u
        ]
        |> List.collect (fun (x, bits) -> [ x, bits ; -x, bits ||| 0x80000000u ])

    [<Test>]
    let ``cbrt is correctly rounded at exact cubes and where hosts were measured out`` () : unit =
        let doubles =
            cbrtPinnedAnswers
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.DoubleToUInt64Bits (DeterministicMath.cbrt x)

                if actual = expected then
                    None
                else
                    Some $"cbrt(%.17g{x}): expected bits %016x{expected}, got %016x{actual}"
            )

        let singles =
            cbrtSinglePinnedAnswers
            |> List.choose (fun (x, expected) ->
                let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.cbrtSingle x)

                if actual = expected then
                    None
                else
                    Some
                        $"cbrtSingle(bits %08x{BitConverter.SingleToUInt32Bits x}): expected bits %08x{expected}, got %08x{actual}"
            )

        doubles @ singles |> reportFailures

    [<Test>]
    let ``the pinned cbrt answers agree with the oracle`` () : unit =
        // Check each transcription from MPFR against `isCorrectlyRoundedCbrtIn` rather than trusting it.
        let doubles =
            cbrtPinnedAnswers
            |> List.choose (fun (x, expected) ->
                if
                    isCorrectlyRoundedCbrtIn
                        binary64Layout
                        x
                        (doubleSignAndMagnitude (BitConverter.UInt64BitsToDouble expected))
                then
                    None
                else
                    Some $"the oracle rejects cbrt(%.17g{x}) = bits %016x{expected}"
            )

        let singles =
            cbrtSinglePinnedAnswers
            |> List.choose (fun (x, expected) ->
                if
                    isCorrectlyRoundedCbrtIn
                        binary32Layout
                        (float x)
                        (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expected))
                then
                    None
                else
                    Some $"the oracle rejects cbrtSingle(%.9g{x}) = bits %08x{expected}"
            )

        doubles @ singles |> reportFailures

    /// The exact value of `x`, a finite value of `width`, as `(mantissa, exponent)` with the sign on the mantissa. Read
    /// from `x`'s bit pattern at that width by `gridValue`, so that it shares nothing with `DeterministicMath.decompose`.
    let private exactOfWidth (width : Width) (x : float) : BigInteger * int =
        let n, e = gridValue (layoutOfWidth width) (BigInteger (magnitudePatternOf width x))
        (if Double.IsNegative x then -n else n), e

    /// `x * y + z` exactly, for finite values `x`, `y` and `z` of `width`, as `(mantissa, exponent)`.
    let private exactFma (width : Width) (x : float, y : float, z : float) : BigInteger * int =
        let mx, ex = exactOfWidth width x
        let my, ey = exactOfWidth width y
        let mz, ez = exactOfWidth width z
        let productExponent = ex + ey
        let common = min productExponent ez
        ((mx * my) <<< (productExponent - common)) + (mz <<< (ez - common)), common

    /// Whether the value of `width` with sign `isNegative` and magnitude bit pattern `magnitudeBits` is `x * y + z`
    /// rounded once, to nearest with ties to even, for finite values `x`, `y` and `z` of `width`. `exactFma` forms the
    /// sum exactly, and `isCorrectlyRoundedIn` compares it with the midpoints the claimed value makes with its
    /// neighbours, so nothing here computes a rounded value. A non-zero sum keeps its sign through the rounding, even
    /// where it rounds to a zero. An exact zero sum has its sign fixed by IEEE 754-2019 §6.3 under roundTiesToEven: it
    /// is `-0` only when `x * y` and `z` are both zeros of negative sign, and `+0` otherwise, a product that cancels `z`
    /// exactly included.
    let private isCorrectlyRoundedFmaIn
        (width : Width)
        (x : float, y : float, z : float)
        (isNegative : bool, magnitudeBits : BigInteger)
        : bool
        =
        if not (Double.IsFinite x && Double.IsFinite y && Double.IsFinite z) then
            failwith $"isCorrectlyRoundedFmaIn: (%.17g{x}, %.17g{y}, %.17g{z}) is not finite"

        let sum = exactFma width (x, y, z)

        if (fst sum).IsZero then
            let productIsNegativeZero =
                (x = 0.0 || y = 0.0) && (Double.IsNegative x <> Double.IsNegative y)

            magnitudeBits.IsZero
            && isNegative = (productIsNegativeZero && Double.IsNegative z)
        else
            isCorrectlyRoundedIn (layoutOfWidth width) sum (isNegative, magnitudeBits)

    /// PawPrint's `x * y + z` at `width`, as a sign and a magnitude bit pattern. At `Binary32`, `x`, `y` and `z` must be
    /// float32 values.
    let private pawPrintFma (width : Width) (x : float, y : float, z : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (DeterministicMath.fusedMultiplyAdd x y z)
        | Width.Binary32 ->
            singleSignAndMagnitude (DeterministicMath.fusedMultiplyAddSingle (asSingle x) (asSingle y) (asSingle z))

    /// The host's `Math.FusedMultiplyAdd` or `MathF.FusedMultiplyAdd`, as `pawPrintFma`.
    let private hostFma (width : Width) (x : float, y : float, z : float) : bool * BigInteger =
        match width with
        | Width.Binary64 -> doubleSignAndMagnitude (Math.FusedMultiplyAdd (x, y, z))
        | Width.Binary32 -> singleSignAndMagnitude (MathF.FusedMultiplyAdd (asSingle x, asSingle y, asSingle z))

    /// Which kind of finite triple `genFmaCase` drew.
    [<RequireQualifiedAccess>]
    type private FmaRegion =
        /// Each operand any value of the width: its biased exponent uniform, subnormals included, and then the bit length
        /// of its significand uniform, so that short significands, whose products are exact, are drawn as often as long
        /// ones.
        | AnyValues
        /// `z` within three places along the bit patterns of `-(x * y)` rounded to the width, so that the sum cancels down
        /// to the product's rounding error or a few ulps of it.
        | Cancellation
        /// `x * y` from a few binades above the subnormal range down to the smallest product of two values of the width,
        /// and `z` a zero, a subnormal, or a value cancelling the product, such that the exact result is subnormal or zero:
        /// only the final rounding makes it so.
        | TinyResult
        /// `x * y` within a binade of the overflow threshold, and `z` within a few binades of the largest finite value, of
        /// either sign.
        | Overflow
        /// `x` and `y` with odd significands whose product has one or two bits more than the width holds, so that `x * y`
        /// is a midpoint or a quarter of an ulp from one; and `z` a zero, for an exact tie, or a value far below half an
        /// ulp of the product, which decides it.
        | NearTie
        /// `x * y` below half an ulp of `z`, from just under it down to the smallest product: only a sticky bit separates
        /// the sum from `z`, or from a midpoint next to it.
        | StickyProduct
        /// `z` of the opposite sign to `x * y` and between half and all of its magnitude, so that leading bits cancel.
        | PartialCancellation

    let private everyFmaRegion : FmaRegion list =
        [
            FmaRegion.AnyValues
            FmaRegion.Cancellation
            FmaRegion.TinyResult
            FmaRegion.Overflow
            FmaRegion.NearTie
            FmaRegion.StickyProduct
            FmaRegion.PartialCancellation
        ]

    /// A non-negative value of `width` whose significand has `bits` bits, the top one set and the rest uniform, scaled so
    /// that its top bit is 2^`topExponent`, and rounded to the width: so a subnormal, a zero or an infinity when the scale
    /// is out of the normal range.
    let private genScaledOfWidth (width : Width) (bits : int) (topExponent : int) : Gen<float> =
        gen {
            let! low = genBelowPowerOfTwo (bits - 1)
            return nearestOfWidth width ((BigInteger.One <<< (bits - 1)) ||| low, topExponent - (bits - 1))
        }

    /// A non-negative value of `width`, its biased exponent uniform with subnormals included, and then the number of
    /// fraction bits it uses uniform: at a normal exponent they lead the fraction, and among the subnormals they are the
    /// whole of it, so that every bit length is drawn as often.
    let private genUniformMagnitudeOfWidth (width : Width) : Gen<float> =
        let layout = layoutOfWidth width

        gen {
            let! biased = Gen.choose (0, (1 <<< layout.ExponentBits) - 2)
            let! bits = Gen.choose (0, layout.FractionBits)
            let! fraction = genBelowPowerOfTwo bits

            let fraction =
                if biased = 0 then
                    fraction
                else
                    fraction <<< (layout.FractionBits - bits)

            return ofMagnitudePattern width ((uint64 biased <<< layout.FractionBits) ||| uint64 fraction)
        }

    /// A finite triple of values of `width`, tagged with the `FmaRegion` it was drawn from, each region equally often.
    /// Each region draws magnitudes and the sign of `z` relative to `x * y`; then `x` and `y` take random signs, and `z`
    /// follows the product's, which keeps that relation.
    let private genFmaCase (width : Width) : Gen<FmaRegion * (float * float * float)> =
        let layout = layoutOfWidth width
        let p = layout.FractionBits + 1
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let emin = 1 - bias
        let minUlpExponent = emin - layout.FractionBits
        let largest = ofMagnitudePattern width (magnitudePatternOf width infinity - 1UL)

        let withSign (negative : bool) (v : float) : float = if negative then -v else v

        /// `x * y` rounded to the width, for non-negative values `x` and `y`.
        let roundedProduct (x : float) (y : float) : float =
            let mx, ex = exactOfWidth width x
            let my, ey = exactOfWidth width y
            nearestOfWidth width (mx * my, ex + ey)

        /// A top exponent for `x` and one for `y` summing to `t`, `x`'s uniform among those that leave both in
        /// [minUlpExponent, emax], for `t` at least `emin + minUlpExponent`.
        let splitExponent (t : int) : Gen<int * int> =
            gen {
                let! ex = Gen.choose (max emin (t - bias), min bias (t - minUlpExponent))
                return ex, t - ex
            }

        let anyValues =
            gen {
                let! x = genUniformMagnitudeOfWidth width
                let! y = genUniformMagnitudeOfWidth width
                let! z = genUniformMagnitudeOfWidth width
                let! zNegative = Gen.elements [ false ; true ]
                return x, y, withSign zNegative z
            }

        let cancellation =
            gen {
                let! ex = Gen.choose (-bias / 2, bias / 2)
                let! ey = Gen.choose (-bias / 2, bias / 2)
                let! x = genScaledOfWidth width p ex
                let! y = genScaledOfWidth width p ey
                let! steps = Gen.choose (-3, 3)
                return x, y, -(stepPattern width steps (roundedProduct x y))
            }

        let tinyResult =
            gen {
                let! t =
                    Gen.oneof
                        [
                            Gen.choose (minUlpExponent - p - 2, emin + 2)
                            Gen.choose (emin + minUlpExponent, emin + 2)
                        ]

                let! ex, ey = splitExponent t
                let! x = genScaledOfWidth width p ex
                let! bitsY = Gen.choose (1, p)
                let! y = genScaledOfWidth width bitsY ey
                let! steps = Gen.choose (-2, 2)
                let! subnormalBits = Gen.choose (0, layout.FractionBits)
                let! subnormal = genBelowPowerOfTwo subnormalBits
                let! zNegative = Gen.elements [ false ; true ]

                let! z =
                    Gen.elements
                        [
                            withSign zNegative 0.0
                            withSign zNegative (ofMagnitudePattern width (uint64 subnormal))
                            -(stepPattern width steps (roundedProduct x y))
                        ]

                return x, y, z
            }

        let overflow =
            gen {
                let! t = Gen.choose (bias - 1, bias + 1)
                let! ex = Gen.choose (t - bias, bias)
                let! x = genScaledOfWidth width p ex
                let! y = genScaledOfWidth width p (t - ex)
                let! steps = Gen.choose (0, 3)
                let! below = Gen.choose (0, p)
                let! scaled = genScaledOfWidth width p (bias - below)
                let! zNegative = Gen.elements [ false ; true ]
                let! z = Gen.elements [ stepPattern width -steps largest ; scaled ]
                return x, y, withSign zNegative z
            }

        let nearTie =
            gen {
                let! bx = Gen.choose (2, p)
                let by = p + 2 - bx
                let! a = genOddOfBits bx
                let! b = genOddOfBits by
                let! ex = Gen.choose (-bias / 2, bias / 2)
                let! ey = Gen.choose (-bias / 2, bias / 2)
                let x = nearestOfWidth width (a, ex - (bx - 1))
                let y = nearestOfWidth width (b, ey - (by - 1))
                // The product's top bit is 2^(ex + ey) or 2^(ex + ey + 1), so half an ulp of it is at least
                // 2^(ex + ey - p); the nudge is at most a quarter of that.
                let! below = Gen.choose (2, 3 * p)
                let! zNegative = Gen.elements [ false ; true ]

                let! z =
                    Gen.frequency
                        [
                            2, Gen.constant 0.0
                            3,
                            Gen.constant (
                                withSign zNegative (nearestOfWidth width (BigInteger.One, ex + ey - p - below))
                            )
                        ]

                return x, y, z
            }

        let stickyProduct =
            gen {
                let! ez = Gen.choose (emin + 2 * p, bias)
                let! z = genScaledOfWidth width p ez
                // Half an ulp of `z` is 2^(ez - p); the product's top bit is `gap` binades below that, and never below the
                // smallest product.
                let! gap = Gen.oneof [ Gen.choose (1, 3 * p) ; Gen.choose (1, ez - p - (emin + minUlpExponent)) ]

                let! ex, ey = splitExponent (ez - p - gap)
                let! x = genScaledOfWidth width p ex
                let! bitsY = Gen.choose (1, p)
                let! y = genScaledOfWidth width bitsY ey
                let! zNegative = Gen.elements [ false ; true ]
                return x, y, withSign zNegative z
            }

        let partialCancellation =
            gen {
                let! ex = Gen.choose (-bias / 2, bias / 2)
                let! ey = Gen.choose (-bias / 2, bias / 2)
                let! x = genScaledOfWidth width p ex
                let! y = genScaledOfWidth width p ey
                // At most one binade's worth of patterns below the product: between half of it and all of it.
                let! steps = Gen.choose64 (1L, 1L <<< layout.FractionBits)
                let pattern = magnitudePatternOf width (roundedProduct x y)
                return x, y, -(ofMagnitudePattern width (pattern - uint64 steps))
            }

        let regions =
            [
                FmaRegion.AnyValues, anyValues
                FmaRegion.Cancellation, cancellation
                FmaRegion.TinyResult, tinyResult
                FmaRegion.Overflow, overflow
                FmaRegion.NearTie, nearTie
                FmaRegion.StickyProduct, stickyProduct
                FmaRegion.PartialCancellation, partialCancellation
            ]

        gen {
            let! region, (x, y, z) =
                Gen.oneof (
                    regions
                    |> List.map (fun (region, g) -> g |> Gen.map (fun triple -> region, triple))
                )

            let! xNegative = Gen.elements [ false ; true ]
            let! yNegative = Gen.elements [ false ; true ]
            return region, (withSign xNegative x, withSign yNegative y, withSign (xNegative <> yNegative) z)
        }
        |> Gen.filter (fun (_, (x, y, z)) -> Double.IsFinite x && Double.IsFinite y && Double.IsFinite z)

    /// Whether the finite triple `(x, y, z)` of `width` satisfies `region`'s description, judged from the values
    /// themselves rather than from how `genFmaCase` drew them.
    let private fmaRegionHolds (width : Width) (region : FmaRegion) (x : float, y : float, z : float) : bool =
        let layout = layoutOfWidth width
        let p = layout.FractionBits + 1
        let bias = (1 <<< (layout.ExponentBits - 1)) - 1
        let emin = 1 - bias
        let mx, ex = exactOfWidth width x
        let my, ey = exactOfWidth width y
        let mz, ez = exactOfWidth width z
        let product = BigInteger.Abs (mx * my), ex + ey
        let zMagnitude = BigInteger.Abs mz, ez
        let productIsZero = (fst product).IsZero
        let zIsZero = mz.IsZero

        let oppositeSigns =
            zIsZero
            || productIsZero
            || (Double.IsNegative z <> (Double.IsNegative x <> Double.IsNegative y))

        /// The exponent of the top bit of a non-zero magnitude.
        let topExponent (m : BigInteger, e : int) : int = int (m.GetBitLength ()) - 1 + e

        match region with
        | FmaRegion.AnyValues -> true
        | FmaRegion.Cancellation ->
            let rounded = nearestOfWidth width product

            let distance =
                abs (int64 (magnitudePatternOf width z) - int64 (magnitudePatternOf width rounded))

            oppositeSigns && distance <= 3L
        | FmaRegion.TinyResult ->
            let sum = exactFma width (x, y, z)

            not productIsZero
            && topExponent product <= emin + 3
            && ((fst sum).IsZero || topExponent (BigInteger.Abs (fst sum), snd sum) < emin)
        | FmaRegion.Overflow ->
            not productIsZero
            && not zIsZero
            && topExponent product >= bias - 1
            && topExponent zMagnitude >= bias - p
        | FmaRegion.NearTie ->
            let rec stripTrailingZeros (m : BigInteger) : BigInteger =
                if m.IsEven then stripTrailingZeros (m >>> 1) else m

            not productIsZero
            && topExponent product >= emin
            && (let bits = int ((stripTrailingZeros (fst product)).GetBitLength ()) in bits = p + 1 || bits = p + 2)
            && (zIsZero || topExponent zMagnitude < topExponent product - p - 1)
        | FmaRegion.StickyProduct ->
            // Half an ulp of a normal `z` is 2^(top exponent - p).
            not productIsZero
            && not zIsZero
            && topExponent zMagnitude >= emin
            && compareDyadic product (BigInteger.One, topExponent zMagnitude - p) < 0
        | FmaRegion.PartialCancellation ->
            not productIsZero
            && not zIsZero
            && oppositeSigns
            && compareDyadic (fst zMagnitude, snd zMagnitude + 1) product >= 0
            && compareDyadic zMagnitude product <= 0

    let private checkFmaIsCorrectlyRounded (width : Width) : unit =
        let property (cover : FmaRegion -> unit) (region : FmaRegion, triple : float * float * float) : bool =
            // A triple counts towards its region's floor only if it satisfies the region's description.
            if fmaRegionHolds width region triple then
                cover region

            isCorrectlyRoundedFmaIn width triple (pawPrintFma width triple)

        let coverage =
            CoverageSample.check propertyConfig (Arb.fromGen (genFmaCase width)) property

        requireCoverage coverage (everyFmaRegion |> List.map (fun region -> region, 40))

    [<Test>]
    let ``fusedMultiplyAdd is correctly rounded`` () : unit =
        checkFmaIsCorrectlyRounded Width.Binary64

    [<Test>]
    let ``fusedMultiplyAddSingle is correctly rounded`` () : unit =
        checkFmaIsCorrectlyRounded Width.Binary32

    [<Test>]
    let ``the fma oracle rejects the neighbours of the right answer`` () : unit =
        // `isCorrectlyRoundedFmaIn` is what every other fma test leans on, so check it is not vacuous: of a correctly
        // rounded answer, the patterns either side of it in the order of the reals, and its negation, it accepts exactly
        // the answer. Next to a zero the neighbours are the smallest subnormals of either sign, and the negation of a zero
        // is the zero of the other sign, whose sign §6.3 fixes.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let layout = layoutOfWidth width

            let property (_ : FmaRegion, triple : float * float * float) : bool =
                let answer = pawPrintFma width triple
                let below, above = signedNeighbours layout answer

                let wrong =
                    [
                        yield! Option.toList below
                        yield! Option.toList above
                        yield not (fst answer), snd answer
                    ]

                isCorrectlyRoundedFmaIn width triple answer
                && wrong
                   |> List.forall (fun wrong -> not (isCorrectlyRoundedFmaIn width triple wrong))

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genFmaCase width)) property)

    [<Test>]
    let ``fusedMultiplyAdd commutes in its multiplicands, at both widths`` () : unit =
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (_ : FmaRegion, (x : float, y : float, z : float)) : bool =
                pawPrintFma width (x, y, z) = pawPrintFma width (y, x, z)

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genFmaCase width)) property)

    [<Test>]
    let ``fusedMultiplyAdd with a zero multiplicand is correctly rounded and agrees with the host, at both widths``
        ()
        : unit
        =
        // `genFmaCase` draws no zeros. Here either multiplicand is a zero and the other any finite value, and `z` is a
        // zero half the time, all of random sign, so that every sign of an exact zero sum (§6.3) is reached with the zero
        // in either position.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let genCase : Gen<float * float * float> =
                gen {
                    let! other = genUniformMagnitudeOfWidth width
                    let! z = Gen.oneof [ genUniformMagnitudeOfWidth width ; Gen.constant 0.0 ]
                    let! zeroFirst = Gen.elements [ true ; false ]
                    let! zeroNegative = Gen.elements [ true ; false ]
                    let! otherNegative = Gen.elements [ true ; false ]
                    let! zNegative = Gen.elements [ true ; false ]
                    let zero = if zeroNegative then -0.0 else 0.0
                    let other = if otherNegative then -other else other
                    let z = if zNegative then -z else z
                    return if zeroFirst then (zero, other, z) else (other, zero, z)
                }

            let property (triple : float * float * float) : bool =
                let answer = pawPrintFma width triple
                isCorrectlyRoundedFmaIn width triple answer && answer = hostFma width triple

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen genCase) property)

    [<Test>]
    let ``negating a multiplicand and the addend negates a non-zero fusedMultiplyAdd, at both widths`` () : unit =
        // Rounding to nearest is symmetric, so the magnitude is unchanged and a non-zero result changes sign, an underflow
        // to zero included. An exact zero sum is the exception: §6.3 makes it +0 both ways unless both terms are zeros of
        // negative sign, so only its magnitude is compared.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (_ : FmaRegion, (x : float, y : float, z : float)) : bool =
                let isNegative, magnitudeBits = pawPrintFma width (x, y, z)
                let negatedSign, negatedMagnitude = pawPrintFma width (-x, y, -z)

                let exactIsZero = (fst (exactFma width (x, y, z))).IsZero

                negatedMagnitude = magnitudeBits
                && (exactIsZero || negatedSign = not isNegative)

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genFmaCase width)) property)

    [<Test>]
    let ``fusedMultiplyAdd is monotone in its addend`` () : unit =
        // Correct rounding of a function increasing in `z` gives a non-decreasing one; the next value up from `z` is the
        // likeliest to be reordered.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let nextUp (z : float) : float =
                match width with
                | Width.Binary64 -> Math.BitIncrement z
                | Width.Binary32 -> float (MathF.BitIncrement (asSingle z))

            let property (_ : FmaRegion, (x : float, y : float, z : float)) : bool =
                let above = nextUp z

                not (Double.IsFinite above)
                || orderedPattern (pawPrintFma width (x, y, z))
                   <= orderedPattern (pawPrintFma width (x, y, above))

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genFmaCase width)) property)

    [<Test>]
    let ``fusedMultiplyAdd agrees with the host bit for bit on every finite triple`` () : unit =
        // IEEE 754-2019 §5.4.1 requires fusedMultiplyAdd to be correctly rounded, and every route real .NET takes is: the
        // JIT expands the call to Arm's `fmadd` or, with AVX2, x86's `vfmadd`, and otherwise reaches the C library's
        // `fma`. Measured against MPFR over the same regions as `genFmaCase`: macOS/Arm's `fma` and `fmaf`, and glibc's on
        // x86-64, 2.40 and 2.44, with the hardware instruction and with its software fallback forced, agreed on every one
        // of four million double triples and twenty million float32 triples, zeros' signs included.
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (_ : FmaRegion, triple : float * float * float) : bool =
                pawPrintFma width triple = hostFma width triple

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genFmaCase width)) property)

    [<Test>]
    let ``fusedMultiplyAdd is a pure function of its arguments`` () : unit =
        for width in [ Width.Binary64 ; Width.Binary32 ] do
            let property (_ : FmaRegion, triple : float * float * float) : bool =
                pawPrintFma width triple = pawPrintFma width triple

            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genFmaCase width)) property)

    /// IEEE 754-2019 / C17 F.10.10.1 `fma` cases at binary64, as (x, y, z, expected bits): the signs of exact zero sums
    /// (§6.3), products that underflow only at the final rounding, overflow and its edge, exact ties and the sticky bits
    /// that decide near-ties, and the invalid products. A NaN operand is refused, so none appears.
    let private fmaSpecialCases : (float * float * float * uint64) list =
        let ofBits (bits : uint64) : float = BitConverter.UInt64BitsToDouble bits
        let pow2 (k : int) : float = Math.ScaleB (1.0, k)

        [
            // An exact zero sum is +0 unless both terms are zeros of negative sign; a product that cancels `z` exactly
            // gives +0 whatever the signs.
            0.0, 1.0, 0.0, 0x0000000000000000UL
            -0.0, 1.0, -0.0, 0x8000000000000000UL
            0.0, -1.0, -0.0, 0x8000000000000000UL
            -0.0, -1.0, -0.0, 0x0000000000000000UL
            0.0, 1.0, -0.0, 0x0000000000000000UL
            -0.0, 1.0, 0.0, 0x0000000000000000UL
            1.0, -0.0, -0.0, 0x8000000000000000UL
            -Double.MaxValue, 0.0, -0.0, 0x8000000000000000UL
            -1.0, -0.0, -0.0, 0x0000000000000000UL
            1.0, 1.0, -1.0, 0x0000000000000000UL
            -1.0, 1.0, 1.0, 0x0000000000000000UL
            -3.0, -5.0, -15.0, 0x0000000000000000UL
            // A zero product leaves `z` exactly, whatever its size.
            0.0, Double.MaxValue, Double.Epsilon, 0x0000000000000001UL
            -0.0, 1.0, -Double.Epsilon, 0x8000000000000001UL
            // A tiny product underflows only at the final rounding, keeping its own sign: 2^-1200 rounds to +0, and
            // `-2^-1200 + 0` to -0; added to the smallest subnormal it leaves it.
            pow2 -600, pow2 -600, -0.0, 0x0000000000000000UL
            -(pow2 -600), pow2 -600, 0.0, 0x8000000000000000UL
            pow2 -600, pow2 -600, -Double.Epsilon, 0x8000000000000001UL
            pow2 -600, -(pow2 -600), Double.Epsilon, 0x0000000000000001UL
            // 2^-1075 is half the smallest subnormal: a tie, which goes to the even zero; a little more goes up.
            pow2 -538, pow2 -537, 0.0, 0x0000000000000000UL
            -(pow2 -538), pow2 -537, 0.0, 0x8000000000000000UL
            1.5 * pow2 -538, pow2 -537, 0.0, 0x0000000000000001UL
            // The product's rounding error, which `x * y + z` in two roundings loses: 0.1 * 10 is 1 + 2^-54 exactly.
            0.1, 10.0, -1.0, 0x3C90000000000000UL
            // (1 + 2^-26)(1 + 2^-27) is 1 + 2^-26 + 2^-27 + 2^-53, a midpoint whose lower neighbour is even; a sticky bit of
            // 2^-200 either way decides it. (1 + 3 * 2^-27)(1 + 2^-26) is 1 + 5 * 2^-27 + 2^-52 + 2^-53, a midpoint whose
            // lower neighbour is odd.
            ofBits 0x3FF0000004000000UL, ofBits 0x3FF0000002000000UL, 0.0, 0x3FF0000006000000UL
            ofBits 0x3FF0000004000000UL, ofBits 0x3FF0000002000000UL, pow2 -200, 0x3FF0000006000001UL
            ofBits 0x3FF0000004000000UL, ofBits 0x3FF0000002000000UL, -(pow2 -200), 0x3FF0000006000000UL
            ofBits 0x3FF0000004000000UL, ofBits 0x3FF0000002000000UL, Double.Epsilon, 0x3FF0000006000001UL
            ofBits 0x3FF0000006000000UL, ofBits 0x3FF0000004000000UL, 0.0, 0x3FF000000A000002UL
            ofBits 0x3FF0000006000000UL, ofBits 0x3FF0000004000000UL, -Double.Epsilon, 0x3FF000000A000001UL
            // Overflow: the largest finite value plus half an ulp of it (2^970) is a midpoint whose upper neighbour is
            // 2^1024, which rounds to infinity; a little less stays finite.
            Double.MaxValue, 2.0, -Double.MaxValue, 0x7FEFFFFFFFFFFFFFUL
            Double.MaxValue, 2.0, 0.0, 0x7FF0000000000000UL
            Double.MaxValue, 1.0, pow2 970, 0x7FF0000000000000UL
            Double.MaxValue, 1.0, ofBits 0x7C8FFFFFFFFFFFFFUL, 0x7FEFFFFFFFFFFFFFUL
            -Double.MaxValue, 1.0, -(pow2 970), 0xFFF0000000000000UL
            // Infinities.
            infinity, 1.0, 1.0, 0x7FF0000000000000UL
            -infinity, -2.0, 5.0, 0x7FF0000000000000UL
            1.0, 1.0, -infinity, 0xFFF0000000000000UL
            infinity, 1.0, infinity, 0x7FF0000000000000UL
            infinity, -1.0, -infinity, 0xFFF0000000000000UL
            Double.MaxValue, Double.MaxValue, -infinity, 0xFFF0000000000000UL
            // F.10.10.1: an infinite times a zero, or an exact infinity plus the opposite infinity, is invalid. The NaN is
            // generated, and PawPrint's is the positive quiet one, as everywhere else.
            0.0, infinity, 1.0, 0x7FF8000000000000UL
            infinity, -0.0, 1.0, 0x7FF8000000000000UL
            infinity, 0.0, infinity, 0x7FF8000000000000UL
            infinity, 1.0, -infinity, 0x7FF8000000000000UL
            -infinity, 1.0, infinity, 0x7FF8000000000000UL
            -infinity, -1.0, -infinity, 0x7FF8000000000000UL
        ]

    /// `fmaSpecialCases` at binary32.
    let private fmaSingleSpecialCases : (float32 * float32 * float32 * uint32) list =
        let ofBits (bits : uint32) : float32 = BitConverter.UInt32BitsToSingle bits
        let pow2 (k : int) : float32 = MathF.ScaleB (1.0f, k)

        [
            0.0f, 1.0f, 0.0f, 0x00000000u
            -0.0f, 1.0f, -0.0f, 0x80000000u
            0.0f, -1.0f, -0.0f, 0x80000000u
            -0.0f, -1.0f, -0.0f, 0x00000000u
            0.0f, 1.0f, -0.0f, 0x00000000u
            -0.0f, 1.0f, 0.0f, 0x00000000u
            1.0f, -0.0f, -0.0f, 0x80000000u
            -Single.MaxValue, 0.0f, -0.0f, 0x80000000u
            -1.0f, -0.0f, -0.0f, 0x00000000u
            1.0f, 1.0f, -1.0f, 0x00000000u
            -3.0f, -5.0f, -15.0f, 0x00000000u
            0.0f, Single.MaxValue, Single.Epsilon, 0x00000001u
            pow2 -80, pow2 -80, -0.0f, 0x00000000u
            -(pow2 -80), pow2 -80, 0.0f, 0x80000000u
            pow2 -80, pow2 -80, -Single.Epsilon, 0x80000001u
            pow2 -75, pow2 -75, 0.0f, 0x00000000u
            -(pow2 -75), pow2 -75, 0.0f, 0x80000000u
            1.5f * pow2 -75, pow2 -75, 0.0f, 0x00000001u
            // 0.1f * 10 is 1 + 2^-26 exactly.
            0.1f, 10.0f, -1.0f, 0x32800000u
            // (1 + 2^-12)(1 + 2^-12) is 1 + 2^-11 + 2^-24, a midpoint whose lower neighbour is even.
            ofBits 0x3F800800u, ofBits 0x3F800800u, 0.0f, 0x3F801000u
            ofBits 0x3F800800u, ofBits 0x3F800800u, pow2 -100, 0x3F801001u
            ofBits 0x3F800800u, ofBits 0x3F800800u, -(pow2 -100), 0x3F801000u
            Single.MaxValue, 2.0f, -Single.MaxValue, 0x7F7FFFFFu
            Single.MaxValue, 2.0f, 0.0f, 0x7F800000u
            Single.MaxValue, 1.0f, pow2 103, 0x7F800000u
            Single.MaxValue, 1.0f, ofBits 0x72FFFFFFu, 0x7F7FFFFFu
            infinityf, 1.0f, 1.0f, 0x7F800000u
            1.0f, 1.0f, -infinityf, 0xFF800000u
            infinityf, -1.0f, -infinityf, 0xFF800000u
            Single.MaxValue, Single.MaxValue, -infinityf, 0xFF800000u
            0.0f, infinityf, 1.0f, 0x7FC00000u
            infinityf, -0.0f, 1.0f, 0x7FC00000u
            infinityf, 1.0f, -infinityf, 0x7FC00000u
            -infinityf, -1.0f, -infinityf, 0x7FC00000u
        ]

    [<Test>]
    let ``fusedMultiplyAdd matches the IEEE 754 and C17 special cases`` () : unit =
        let doubles =
            fmaSpecialCases
            |> List.choose (fun (x, y, z, expected) ->
                let actual =
                    BitConverter.DoubleToUInt64Bits (DeterministicMath.fusedMultiplyAdd x y z)

                if actual = expected then
                    None
                else
                    Some
                        $"fusedMultiplyAdd(%.17g{x}, %.17g{y}, %.17g{z}): expected bits %016x{expected}, got %016x{actual}"
            )

        let singles =
            fmaSingleSpecialCases
            |> List.choose (fun (x, y, z, expected) ->
                let actual =
                    BitConverter.SingleToUInt32Bits (DeterministicMath.fusedMultiplyAddSingle x y z)

                if actual = expected then
                    None
                else
                    let bits (v : float32) : uint32 = BitConverter.SingleToUInt32Bits v

                    Some
                        $"fusedMultiplyAddSingle(bits %08x{bits x}, %08x{bits y}, %08x{bits z}): expected bits %08x{expected}, got %08x{actual}"
            )

        doubles @ singles |> reportFailures

    [<Test>]
    let ``the fma special-case tables agree with the oracle wherever the operands are finite`` () : unit =
        let doubles =
            fmaSpecialCases
            |> List.filter (fun (x, y, z, _) -> Double.IsFinite x && Double.IsFinite y && Double.IsFinite z)
            |> List.choose (fun (x, y, z, expected) ->
                if
                    isCorrectlyRoundedFmaIn
                        Width.Binary64
                        (x, y, z)
                        (doubleSignAndMagnitude (BitConverter.UInt64BitsToDouble expected))
                then
                    None
                else
                    Some $"the oracle rejects fusedMultiplyAdd(%.17g{x}, %.17g{y}, %.17g{z}) = bits %016x{expected}"
            )

        let singles =
            fmaSingleSpecialCases
            |> List.filter (fun (x, y, z, _) -> Single.IsFinite x && Single.IsFinite y && Single.IsFinite z)
            |> List.choose (fun (x, y, z, expected) ->
                if
                    isCorrectlyRoundedFmaIn
                        Width.Binary32
                        (float x, float y, float z)
                        (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expected))
                then
                    None
                else
                    Some $"the oracle rejects fusedMultiplyAddSingle(%.9g{x}, %.9g{y}, %.9g{z}) = bits %08x{expected}"
            )

        doubles @ singles |> reportFailures

    [<Test>]
    let ``the host agrees about the fma special cases`` () : unit =
        // The tables' only NaNs are generated ones, from an invalid product with no NaN operand. A host may give the
        // negative quiet NaN there instead of PawPrint's positive one: x86-64 does, from `vfmadd` and from glibc's `fma`
        // and `fmaf`, 2.40 and 2.44, with and without the FMA instruction; Arm gives the positive one. Every route on one
        // host agrees, folded negations of the operands included.
        let doubleBits (v : float) : uint64 = BitConverter.DoubleToUInt64Bits v

        let doubles =
            fmaSpecialCases
            |> List.choose (fun (x, y, z, expected) ->
                let host = doubleBits (Math.FusedMultiplyAdd (x, y, z))

                let permitted =
                    if Double.IsNaN (BitConverter.UInt64BitsToDouble expected) then
                        [ expected ; 0xFFF8_0000_0000_0000UL ]
                    else
                        [ expected ]

                if List.contains host permitted then
                    None
                else
                    let permitted = permitted |> List.map (sprintf "%016x") |> String.concat " or "

                    Some
                        $"host Math.FusedMultiplyAdd(bits %016x{doubleBits x}, %016x{doubleBits y}, %016x{doubleBits z}): expected bits %s{permitted}, got %016x{host}"
            )

        let singleBits (v : float32) : uint32 = BitConverter.SingleToUInt32Bits v

        let singles =
            fmaSingleSpecialCases
            |> List.choose (fun (x, y, z, expected) ->
                let host = singleBits (MathF.FusedMultiplyAdd (x, y, z))

                let permitted =
                    if Single.IsNaN (BitConverter.UInt32BitsToSingle expected) then
                        [ expected ; 0xFFC0_0000u ]
                    else
                        [ expected ]

                if List.contains host permitted then
                    None
                else
                    let permitted = permitted |> List.map (sprintf "%08x") |> String.concat " or "

                    Some
                        $"host MathF.FusedMultiplyAdd(bits %08x{singleBits x}, %08x{singleBits y}, %08x{singleBits z}): expected bits %s{permitted}, got %08x{host}"
            )

        doubles @ singles |> reportFailures

    /// The float32 with exactly these bits, a signalling NaN included.
    [<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
    let private singleOfBitsBehindCall (bits : uint32) : float32 =
        // Called with a constant, `UInt32BitsToSingle` is folded by the JIT in an optimised build, which quietens a
        // signalling NaN; behind a call it cannot inline, it is only a register move.
        BitConverter.UInt32BitsToSingle bits

    /// The NaN `fusedMultiplyAdd` must return for operands with these bit patterns, at a format whose exponent field is
    /// `exponentMask` and whose quiet bit is `quietBit`, or `None` if no operand is a NaN: of the NaN operands, the
    /// signalling ones come first and then the earlier position, and the one that comes first is returned quieted.
    let private propagatedFmaNaN (exponentMask : uint64) (quietBit : uint64) (operands : uint64 list) : uint64 option =
        let fractionMask = quietBit ||| (quietBit - 1UL)

        let isNaN (bits : uint64) =
            bits &&& exponentMask = exponentMask && bits &&& fractionMask <> 0UL

        operands
        |> List.indexed
        |> List.filter (fun (_, bits) -> isNaN bits)
        |> List.sortBy (fun (position, bits) -> bits &&& quietBit <> 0UL, position)
        |> List.tryHead
        |> Option.map (fun (_, bits) -> bits ||| quietBit)

    /// A failure message if `fusedMultiplyAdd` at the double operands with these bits does not return
    /// `propagatedFmaNaN`'s NaN.
    let private fmaNaNDisagreement (operands : uint64 list) : string option =
        let expected =
            match propagatedFmaNaN 0x7FF0_0000_0000_0000UL 0x0008_0000_0000_0000UL operands with
            | Some expected -> expected
            | None -> failwith $"fmaNaNDisagreement: no NaN among the operands %A{operands}"

        let actual =
            match operands |> List.map BitConverter.UInt64BitsToDouble with
            | [ x ; y ; z ] -> BitConverter.DoubleToUInt64Bits (DeterministicMath.fusedMultiplyAdd x y z)
            | _ -> failwith $"fmaNaNDisagreement: expected three operands, got %A{operands}"

        if actual = expected then
            None
        else
            let names = operands |> List.map (sprintf "%016x") |> String.concat ", "
            Some $"fusedMultiplyAdd(bits %s{names}): expected bits %016x{expected}, got %016x{actual}"

    /// `fmaNaNDisagreement` at binary32.
    let private fmaSingleNaNDisagreement (operands : uint32 list) : string option =
        let expected =
            match propagatedFmaNaN 0x7F80_0000UL 0x0040_0000UL (operands |> List.map uint64) with
            | Some expected -> uint32 expected
            | None -> failwith $"fmaSingleNaNDisagreement: no NaN among the operands %A{operands}"

        let actual =
            match operands |> List.map singleOfBitsBehindCall with
            | [ x ; y ; z ] -> BitConverter.SingleToUInt32Bits (DeterministicMath.fusedMultiplyAddSingle x y z)
            | _ -> failwith $"fmaSingleNaNDisagreement: expected three operands, got %A{operands}"

        if actual = expected then
            None
        else
            let names = operands |> List.map (sprintf "%08x") |> String.concat ", "
            Some $"fusedMultiplyAddSingle(bits %s{names}): expected bits %08x{expected}, got %08x{actual}"

    /// An operand of `fusedMultiplyAdd` in the enumeration of NaN placements: a NaN of the given kind, or a number.
    [<RequireQualifiedAccess>]
    type private FmaNaNCaseOperand =
        | NaN of signalling : bool * negative : bool
        | Number of float

    [<Test>]
    let ``fusedMultiplyAdd propagates the first signalling NaN, else the first NaN, quieted, at both widths``
        ()
        : unit
        =
        // Every non-empty set of NaN positions, with each NaN quiet or signalling and of either sign, and a payload
        // that names its position, so that the answer shows which operand came back. The other operands include an
        // infinite times a zero and infinities of opposite signs, where the result would otherwise be a generated NaN.
        let operands : FmaNaNCaseOperand list =
            [
                for signalling in [ false ; true ] do
                    for negative in [ false ; true ] do
                        yield FmaNaNCaseOperand.NaN (signalling, negative)
                for number in [ 1.0 ; 0.0 ; -0.0 ; infinity ; -infinity ] do
                    yield FmaNaNCaseOperand.Number number
            ]

        let isNaN (operand : FmaNaNCaseOperand) : bool =
            match operand with
            | FmaNaNCaseOperand.NaN _ -> true
            | FmaNaNCaseOperand.Number _ -> false

        let triples : FmaNaNCaseOperand list list =
            [
                for x in operands do
                    for y in operands do
                        for z in operands do
                            yield [ x ; y ; z ]
            ]
            |> List.filter (List.exists isNaN)

        let doubleBits (position : int) (operand : FmaNaNCaseOperand) : uint64 =
            match operand with
            | FmaNaNCaseOperand.NaN (signalling, negative) ->
                (if negative then 0x8000_0000_0000_0000UL else 0UL)
                ||| (if signalling then
                         0x7FF0_0000_0000_0000UL
                     else
                         0x7FF8_0000_0000_0000UL)
                ||| (0x100UL <<< position)
            | FmaNaNCaseOperand.Number number -> BitConverter.DoubleToUInt64Bits number

        let singleBits (position : int) (operand : FmaNaNCaseOperand) : uint32 =
            match operand with
            | FmaNaNCaseOperand.NaN (signalling, negative) ->
                (if negative then 0x8000_0000u else 0u)
                ||| (if signalling then 0x7F80_0000u else 0x7FC0_0000u)
                ||| (0x100u <<< position)
            | FmaNaNCaseOperand.Number number -> BitConverter.SingleToUInt32Bits (float32 number)

        triples
        |> List.collect (fun triple ->
            [
                fmaNaNDisagreement (triple |> List.mapi doubleBits)
                fmaSingleNaNDisagreement (triple |> List.mapi singleBits)
            ]
        )
        |> List.choose id
        |> reportFailures

    [<Test>]
    let ``fusedMultiplyAdd propagates the first signalling NaN, else the first NaN, quieted, for any NaN operands, at both widths``
        ()
        : unit
        =
        // One, two or three operands are NaNs, each any NaN bit pattern, and the rest any other bit pattern or a zero, a
        // one or an infinity.
        let failOnDisagreement (disagreement : string option) : bool =
            match disagreement with
            | None -> true
            | Some message -> failwith message

        let notNaNDoubleBits =
            Gen.two (Gen.choose (Int32.MinValue, Int32.MaxValue))
            |> Gen.map (fun (high, low) -> (uint64 (uint32 high) <<< 32) ||| uint64 (uint32 low))
            |> Gen.filter (fun bits -> not (Double.IsNaN (BitConverter.UInt64BitsToDouble bits)))

        let specialDoubleBits =
            [ 0.0 ; -0.0 ; infinity ; -infinity ; 1.0 ]
            |> List.map BitConverter.DoubleToUInt64Bits
            |> Gen.elements

        let doubleGen : Gen<uint64 list> =
            gen {
                let! isNaN =
                    Gen.listOfLength 3 (Gen.elements [ false ; true ])
                    |> Gen.filter (List.exists id)

                let! nans = Gen.listOfLength 3 genDoubleNaNBits
                let! others = Gen.listOfLength 3 (Gen.oneof [ notNaNDoubleBits ; specialDoubleBits ])
                return List.init 3 (fun i -> if isNaN.[i] then nans.[i] else others.[i])
            }

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen doubleGen) (fmaNaNDisagreement >> failOnDisagreement))

        let notNaNSingleBits =
            Gen.choose (Int32.MinValue, Int32.MaxValue)
            |> Gen.map uint32
            |> Gen.filter (fun bits -> not (Single.IsNaN (BitConverter.UInt32BitsToSingle bits)))

        let specialSingleBits =
            [ 0.0f ; -0.0f ; infinityf ; -infinityf ; 1.0f ]
            |> List.map BitConverter.SingleToUInt32Bits
            |> Gen.elements

        let singleGen : Gen<uint32 list> =
            gen {
                let! isNaN =
                    Gen.listOfLength 3 (Gen.elements [ false ; true ])
                    |> Gen.filter (List.exists id)

                let! nans = Gen.listOfLength 3 genSingleNaNBits
                let! others = Gen.listOfLength 3 (Gen.oneof [ notNaNSingleBits ; specialSingleBits ])
                return List.init 3 (fun i -> if isNaN.[i] then nans.[i] else others.[i])
            }

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen singleGen) (fmaSingleNaNDisagreement >> failOnDisagreement))

    /// Triples of float32s, as bit patterns, at which narrowing the correctly rounded double `x * y + z` to float32
    /// rounds twice and lands a ulp from the correctly rounded float32, with that float32. In each the exact value lies
    /// within half a double ulp of a float32 midpoint, so the double is that midpoint and narrowing it breaks the tie to
    /// even, the wrong way. `(1 + 2^-12)^2 + 2^-80` is the first; the rest include products one or two bits wider than a
    /// float32 with a power-of-two addend, and addends that are not powers of two.
    let private fmaSingleDoubleRoundingWitnesses : (uint32 * uint32 * uint32 * uint32) list =
        // All but the first come from searching fifty million triples drawn as `genFmaCase` draws them against MPFR, which
        // found 451 801 such triples.
        [
            0x3F800800u, 0x3F800800u, 0x17800000u, 0x3F801001u
            0xBAEB9CE6u, 0x3AC00000u, 0x8A000000u, 0xB630B5ADu
            0x4D0AF000u, 0x439F5400u, 0xA6800000u, 0x512CF14Du
            0x2F8A4800u, 0x3A9C2800u, 0x02000000u, 0x2AA8B2F7u
            0x3C828000u, 0x453C3980u, 0x8D800000u, 0x423FE69Fu
            0xA9600000u, 0x7466CA34u, 0x303C73F9u, 0xDE49F0EDu
            0xF186CBD2u, 0xBE600000u, 0xB5000000u, 0x706BE4AFu
            // A subnormal addend.
            0xB820C500u, 0xBB628000u, 0x00200000u, 0x340E3E4Du
            0xB40FB93Du, 0x30400000u, 0x00040000u, 0xA4D795DBu
        ]

    /// Each witness at the four sign patterns that keep `x * y` and `z` in the same relation, with its answer's sign.
    let private fmaSingleDoubleRoundingCases : (float32 * float32 * float32 * uint32) list =
        fmaSingleDoubleRoundingWitnesses
        |> List.collect (fun (x, y, z, expected) ->
            let x = BitConverter.UInt32BitsToSingle x
            let y = BitConverter.UInt32BitsToSingle y
            let z = BitConverter.UInt32BitsToSingle z

            [
                x, y, z, expected
                -x, y, -z, expected ^^^ 0x8000_0000u
                x, -y, -z, expected ^^^ 0x8000_0000u
                -x, -y, z, expected
            ]
        )

    [<Test>]
    let ``fusedMultiplyAddSingle rounds once where narrowing the double would round twice`` () : unit =
        fmaSingleDoubleRoundingCases
        |> List.choose (fun (x, y, z, expected) ->
            let bits (v : float32) : uint32 = BitConverter.SingleToUInt32Bits v
            let triple = float x, float y, float z
            let actual = bits (DeterministicMath.fusedMultiplyAddSingle x y z)
            let expectedValue = BitConverter.UInt32BitsToSingle expected
            // The double nearest `x * y + z`, which the oracle confirms, narrows to something else.
            let narrowed = bits (float32 (Math.FusedMultiplyAdd (float x, float y, float z)))

            if not (isCorrectlyRoundedFmaIn Width.Binary32 triple (singleSignAndMagnitude expectedValue)) then
                Some
                    $"the oracle rejects fusedMultiplyAddSingle(bits %08x{bits x}, %08x{bits y}, %08x{bits z}) = bits %08x{expected}"
            elif
                not (
                    isCorrectlyRoundedFmaIn
                        Width.Binary64
                        triple
                        (doubleSignAndMagnitude (Math.FusedMultiplyAdd (float x, float y, float z)))
                )
            then
                Some $"the host's double fma at bits %08x{bits x}, %08x{bits y}, %08x{bits z} is not correctly rounded"
            elif narrowed = expected then
                Some $"bits %08x{bits x}, %08x{bits y}, %08x{bits z} is not a double-rounding witness"
            elif actual <> expected then
                Some
                    $"fusedMultiplyAddSingle(bits %08x{bits x}, %08x{bits y}, %08x{bits z}): expected bits %08x{expected}, got %08x{actual}"
            else
                None
        )
        |> reportFailures

    /// Every double bit pattern, so NaNs of both signs, signalling and quiet, with payloads,
    /// arrive as operands at about the rate of any other exponent.
    let private genAnyDouble : Gen<float> =
        Gen.two (Gen.choose (Int32.MinValue, Int32.MaxValue))
        |> Gen.map (fun (hi, lo) -> BitConverter.Int64BitsToDouble ((int64 hi <<< 32) ||| int64 (uint32 lo)))

    /// Operands that make the host generate a NaN: infinities and zeros, mixed with NaNs.
    let private genNaNMaker : Gen<float> =
        Gen.elements
            [
                0.0
                -0.0
                Double.PositiveInfinity
                Double.NegativeInfinity
                1.0
                Double.NaN
                BitConverter.Int64BitsToDouble 0x7FF8000000001234L
                BitConverter.Int64BitsToDouble 0x7FF0000000001234L
            ]

    let private binaryOps : (string * (float -> float -> float)) list =
        [
            "add", (fun a b -> a + b)
            "sub", (fun a b -> a - b)
            "mul", (fun a b -> a * b)
            "div", (fun a b -> a / b)
            "rem", (fun a b -> a % b)
        ]

    [<Test>]
    let ``binaryOpcodeNaN leaves a non-NaN result alone and fixes every NaN result`` () : unit =
        let property (a : float, b : float) : unit =
            for name, op in binaryOps do
                let hostResult = op a b
                let actual = DeterministicMath.binaryOpcodeNaN a b hostResult
                let actualBits = BitConverter.DoubleToInt64Bits actual

                let expectedBits =
                    if not (Double.IsNaN hostResult) then
                        BitConverter.DoubleToInt64Bits hostResult
                    elif Double.IsNaN a then
                        BitConverter.DoubleToInt64Bits a ||| 0x0008000000000000L
                    elif Double.IsNaN b then
                        BitConverter.DoubleToInt64Bits b ||| 0x0008000000000000L
                    else
                        0x7FF8000000000000L

                if actualBits <> expectedBits then
                    failwith
                        $"%s{name} %016x{BitConverter.DoubleToInt64Bits a} %016x{BitConverter.DoubleToInt64Bits b}: got %016x{actualBits}, expected %016x{expectedBits}"

                // The rule never turns a NaN result into a number or a number into a NaN.
                Double.IsNaN actual |> shouldEqual (Double.IsNaN hostResult)

        Check.One (
            propertyConfig,
            Prop.forAll
                (Arb.fromGen (
                    Gen.zip
                        (Gen.frequency [ 1, genAnyDouble ; 1, genNaNMaker ])
                        (Gen.frequency [ 1, genAnyDouble ; 1, genNaNMaker ])
                ))
                property
        )

    [<Test>]
    let ``a NaN generated from non-NaN operands is the positive quiet NaN`` () : unit =
        let canonical = 0x7FF8000000000000L
        let inf = Double.PositiveInfinity

        for a, b, result in
            [
                0.0, 0.0, 0.0 / 0.0
                inf, inf, inf - inf
                0.0, inf, 0.0 * inf
                1.0, 0.0, 1.0 % 0.0
                inf, 1.0, inf % 1.0
            ] do
            BitConverter.DoubleToInt64Bits (DeterministicMath.binaryOpcodeNaN a b result)
            |> shouldEqual canonical

    [<Test>]
    let ``the first NaN operand wins, quieted`` () : unit =
        let first = BitConverter.Int64BitsToDouble 0xFFF0000000000AAAL
        let second = BitConverter.Int64BitsToDouble 0x7FF8000000000BBBL

        BitConverter.DoubleToInt64Bits (DeterministicMath.binaryOpcodeNaN first second (first + second))
        |> shouldEqual 0xFFF8000000000AAAL

        BitConverter.DoubleToInt64Bits (DeterministicMath.binaryOpcodeNaN second first (second + first))
        |> shouldEqual 0x7FF8000000000BBBL

    /// Every float32 bit pattern, so NaNs of both signs, signalling and quiet, with payloads,
    /// arrive as operands at about the rate of any other exponent.
    let private genAnySingle : Gen<float32> =
        Gen.choose (Int32.MinValue, Int32.MaxValue)
        |> Gen.map BitConverter.Int32BitsToSingle

    /// Operands that make the host generate a float32 NaN: infinities and zeros, mixed with NaNs.
    let private genNaNMaker32 : Gen<float32> =
        Gen.elements
            [
                0.0f
                -0.0f
                Single.PositiveInfinity
                Single.NegativeInfinity
                1.0f
                Single.NaN
                BitConverter.Int32BitsToSingle 0x7FC01234
                BitConverter.Int32BitsToSingle 0x7F801234
            ]

    let private binaryOps32 : (string * (float32 -> float32 -> float32)) list =
        [
            "add", (fun a b -> a + b)
            "sub", (fun a b -> a - b)
            "mul", (fun a b -> a * b)
            "div", (fun a b -> a / b)
            "rem", (fun a b -> a % b)
        ]

    [<Test>]
    let ``binaryOpcodeNaN32 leaves a non-NaN result alone and fixes every NaN result`` () : unit =
        let property (a : float32, b : float32) : unit =
            for name, op in binaryOps32 do
                let hostResult = op a b
                let actual = DeterministicMath.binaryOpcodeNaN32 a b hostResult
                let actualBits = BitConverter.SingleToInt32Bits actual

                let expectedBits =
                    if not (Single.IsNaN hostResult) then
                        BitConverter.SingleToInt32Bits hostResult
                    elif Single.IsNaN a then
                        BitConverter.SingleToInt32Bits a ||| 0x00400000
                    elif Single.IsNaN b then
                        BitConverter.SingleToInt32Bits b ||| 0x00400000
                    else
                        0x7FC00000

                if actualBits <> expectedBits then
                    failwith
                        $"%s{name} %08x{BitConverter.SingleToInt32Bits a} %08x{BitConverter.SingleToInt32Bits b}: got %08x{actualBits}, expected %08x{expectedBits}"

                // The rule never turns a NaN result into a number or a number into a NaN.
                Single.IsNaN actual |> shouldEqual (Single.IsNaN hostResult)

        Check.One (
            propertyConfig,
            Prop.forAll
                (Arb.fromGen (
                    Gen.zip
                        (Gen.frequency [ 1, genAnySingle ; 1, genNaNMaker32 ])
                        (Gen.frequency [ 1, genAnySingle ; 1, genNaNMaker32 ])
                ))
                property
        )

    [<Test>]
    let ``a float32 NaN generated from non-NaN operands is the positive quiet NaN`` () : unit =
        let inf = Single.PositiveInfinity

        for a, b, result in
            [
                0.0f, 0.0f, 0.0f / 0.0f
                inf, inf, inf - inf
                0.0f, inf, 0.0f * inf
                1.0f, 0.0f, 1.0f % 0.0f
                inf, 1.0f, inf % 1.0f
            ] do
            BitConverter.SingleToInt32Bits (DeterministicMath.binaryOpcodeNaN32 a b result)
            |> shouldEqual 0x7FC00000

    [<Test>]
    let ``the first float32 NaN operand wins, quieted`` () : unit =
        let first = BitConverter.Int32BitsToSingle (int 0xFF800AAAu)
        let second = BitConverter.Int32BitsToSingle 0x7FC00BBB

        BitConverter.SingleToInt32Bits (DeterministicMath.binaryOpcodeNaN32 first second (first + second))
        |> shouldEqual (int 0xFFC00AAAu)

        BitConverter.SingleToInt32Bits (DeterministicMath.binaryOpcodeNaN32 second first (second + first))
        |> shouldEqual 0x7FC00BBB

    /// Whether `r` is the float32 nearest the exact square root of the positive finite float32 `x`, decided as
    /// `isCorrectlyRoundedSqrt` decides it for doubles and without reference to any square-root implementation: `x`
    /// lies between the squares of the midpoints between `r` and its float32 neighbours.
    ///
    /// The comparisons are non-strict at both ends, which would admit either neighbour at a tie, but no tie exists to
    /// admit: a binary32 midpoint is an odd integer of 25 bits times a power of two, whose square has an odd part of 49
    /// or 50 bits and so is not a float32.
    let private isCorrectlyRoundedSqrtSingle (x : float32) (r : float32) : bool =
        if not (Single.IsFinite r) || r <= 0.0f then
            false
        else

        // A float32 is an integer count of 2^-149, so each midpoint is one of 2^-150; this leaves room below both.
        let fixedPoint = -160
        let asFixed (v : float32) : BigInteger = atExponent fixedPoint (float v)

        // Twice each midpoint, which keeps the arithmetic in integers with no division.
        let twiceLower = asFixed r + asFixed (MathF.BitDecrement r)
        let twiceUpper = asFixed r + asFixed (MathF.BitIncrement r)

        // `twiceLower^2 <= 4x <= twiceUpper^2`, with `4x` carried at the squared scale.
        let fourX = asFixed x <<< (2 - fixedPoint)

        twiceLower * twiceLower <= fourX && fourX <= twiceUpper * twiceUpper

    /// Where a positive finite float32 argument of `sqrtSingle` was drawn from.
    [<RequireQualifiedAccess>]
    type private SqrtSingleRegion =
        /// A subnormal, its bit length drawn uniformly, so that short mantissas, whose roots `sqrtSingle` widens most,
        /// are as common as long ones.
        | Subnormal
        /// A normal, uniform over the bit patterns.
        | Normal
        /// The square of a float32 whose odd part has at most 12 bits, so that the square is a float32 too and the
        /// root is exact.
        | ExactSquare
        /// Up to four float32s either side of an `ExactSquare`.
        | NextToExactSquare
        /// The float32 nearest the square of a binary32 midpoint, or up to two float32s either side of it: the root is
        /// within a fraction of an ulp of the midpoint, where the rounding is decided by the bits furthest down.
        | NearMidpointSquare

    let private everySqrtSingleRegion : SqrtSingleRegion list =
        [
            SqrtSingleRegion.Subnormal
            SqrtSingleRegion.Normal
            SqrtSingleRegion.ExactSquare
            SqrtSingleRegion.NextToExactSquare
            SqrtSingleRegion.NearMidpointSquare
        ]

    /// A positive finite float32 tagged with the `SqrtSingleRegion` it was drawn from, each region equally often.
    let private genSqrtSingleCase : Gen<SqrtSingleRegion * float32> =
        let ofPattern (bits : uint32) : float32 = BitConverter.UInt32BitsToSingle bits

        let step (steps : int) (x : float32) : float32 =
            ofPattern (uint32 (max 1L (int64 (BitConverter.SingleToUInt32Bits x) + int64 steps)))

        let subnormal =
            gen {
                let! bits = Gen.choose (1, 23)
                let! low = Gen.choose (0, (1 <<< (bits - 1)) - 1)
                return ofPattern ((1u <<< (bits - 1)) ||| uint32 low)
            }

        let normal =
            gen {
                let! biased = Gen.choose (1, 254)
                let! fraction = Gen.choose (0, 0x7F_FFFF)
                return ofPattern ((uint32 biased <<< 23) ||| uint32 fraction)
            }

        // `n^2 2^(2f)`, with `n` odd of up to 12 bits, so `n^2` has at most 24; `2f` from -148 keeps the square at or
        // above the smallest subnormal's exponent, and to 104 keeps it below 2^128.
        let exactSquare =
            gen {
                let! bits = Gen.choose (1, 12)
                let! n = genOddOfBits bits
                let! f = Gen.choose (-74, 52)
                return DeterministicMath.roundToSingle (n * n) (2 * f)
            }

        let nextToExactSquare =
            gen {
                let! square = exactSquare
                let! steps = Gen.choose (1, 4)
                let! down = Gen.elements [ false ; true ]
                return step (if down then -steps else steps) square
            }

        // `m^2 2^(2f)` with `m` odd of 25 bits, a binary32 midpoint once scaled, rounded to float32; the square has 49
        // or 50 bits, and `f` keeps it among the normals.
        let nearMidpointSquare =
            gen {
                let! m = genOddOfBits 25
                let! f = Gen.choose (-87, 38)
                let! steps = Gen.choose (-2, 2)
                return step steps (DeterministicMath.roundToSingle (m * m) (2 * f))
            }

        [
            SqrtSingleRegion.Subnormal, subnormal
            SqrtSingleRegion.Normal, normal
            SqrtSingleRegion.ExactSquare, exactSquare
            SqrtSingleRegion.NextToExactSquare, nextToExactSquare
            SqrtSingleRegion.NearMidpointSquare, nearMidpointSquare
        ]
        |> List.map (fun (region, g) -> g |> Gen.map (fun x -> region, x))
        |> Gen.oneof

    [<Test>]
    let ``sqrtSingle is correctly rounded`` () : unit =
        let property (cover : SqrtSingleRegion -> unit) (region : SqrtSingleRegion, x : float32) : bool =
            cover region
            isCorrectlyRoundedSqrtSingle x (DeterministicMath.sqrtSingle x)

        let coverage =
            CoverageSample.check propertyConfig (Arb.fromGen genSqrtSingleCase) property

        requireCoverage coverage (everySqrtSingleRegion |> List.map (fun region -> region, 60))

    [<Test>]
    let ``the sqrtSingle oracle rejects the neighbours of the right answer`` () : unit =
        // Keeps `isCorrectlyRoundedSqrtSingle` honest independently of `sqrtSingle`. The host's square root is an
        // exact-by-specification hardware instruction, so it serves as the right answer here.
        let property (_ : SqrtSingleRegion, x : float32) : bool =
            let right = MathF.Sqrt x

            isCorrectlyRoundedSqrtSingle x right
            && not (isCorrectlyRoundedSqrtSingle x (MathF.BitIncrement right))
            && not (isCorrectlyRoundedSqrtSingle x (MathF.BitDecrement right))

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSqrtSingleCase) property)

    [<Test>]
    let ``sqrtSingle is exact on squares of float32s`` () : unit =
        // A float32 whose odd part has at most 12 bits has a square that is a float32 too, so the root is recoverable
        // exactly.
        let property (bits : int, f : int) : bool =
            let y = DeterministicMath.roundToSingle (BigInteger bits) f
            BitConverter.SingleToUInt32Bits (DeterministicMath.sqrtSingle (y * y)) = BitConverter.SingleToUInt32Bits y

        Check.One (
            propertyConfig,
            Prop.forAll (Arb.fromGen (Gen.zip (Gen.choose (1, (1 <<< 12) - 1)) (Gen.choose (-74, 52)))) property
        )

    [<Test>]
    let ``sqrtSingle agrees with the host bit-for-bit wherever IEEE 754 fixes the answer`` () : unit =
        // squareRoot is a clause 5.4.1 operation, correctly rounded on every platform, and its NaN operand propagates
        // with its sign and payload, quietened, so on every bit pattern but one class the host is an exact oracle. The
        // exception is the NaN generated for a negative non-zero argument, which is the hardware's own: x86's `sqrtss`
        // gives the negative quiet NaN and Arm's `fsqrt` the positive one, which is PawPrint's.
        let property (x : float32) : bool =
            let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.sqrtSingle x)
            let host = BitConverter.SingleToUInt32Bits (MathF.Sqrt x)

            if x < 0.0f then
                actual = 0x7FC0_0000u && (host = 0x7FC0_0000u || host = 0xFFC0_0000u)
            else
                actual = host

        Check.One (
            propertyConfig,
            Prop.forAll
                (Arb.fromGen (Gen.oneof [ genAnySingle ; genSingleNaNBits |> Gen.map BitConverter.UInt32BitsToSingle ]))
                property
        )

    [<Test>]
    let ``sqrtSingle of every negative non-zero argument is the positive quiet NaN`` () : unit =
        // -infinity included; -0 is not a domain error, and is in the special-case table.
        let property (bits : uint32) : bool =
            let x = BitConverter.UInt32BitsToSingle (0x8000_0000u ||| bits)
            BitConverter.SingleToUInt32Bits (DeterministicMath.sqrtSingle x) = 0x7FC0_0000u

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (Gen.choose (1, 0x7F80_0000) |> Gen.map uint32)) property)

    [<Test>]
    let ``sqrtSingle returns every NaN quieted, with its sign and payload`` () : unit =
        let property (bits : uint32) : bool =
            BitConverter.SingleToUInt32Bits (DeterministicMath.sqrtSingle (BitConverter.UInt32BitsToSingle bits)) = (bits
                                                                                                                     ||| 0x0040_0000u)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSingleNaNBits) property)

    [<Test>]
    let ``sqrtSingle is the correctly rounded double square root, narrowed`` () : unit =
        // A cross-check rather than the specification. Rounding the square root of a float32 first to binary64 and
        // then to binary32 cannot go wrong, because 53 >= 2 * 24 + 2: a binary64 value can be a binary32 midpoint only
        // if the root is within 2^-53 relative of one, and the root of a float32 is never that close to one without
        // being a float32 itself. Any disagreement would mean one of the two roundings is wrong.
        let property (x : float32) : bool =
            let narrowed =
                DeterministicMath.narrowDouble (DeterministicMath.sqrt (DeterministicMath.widenSingle x))

            BitConverter.SingleToUInt32Bits (DeterministicMath.sqrtSingle x) = BitConverter.SingleToUInt32Bits narrowed

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (genSqrtSingleCase |> Gen.map snd)) property)
        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genAnySingle) property)

    [<Test>]
    let ``sqrtSingle is monotone`` () : unit =
        // The correct rounding of a monotone function is monotone, so this holds exactly.
        let property (a : float32, b : float32) : bool =
            let smaller, larger = if a <= b then a, b else b, a
            DeterministicMath.sqrtSingle smaller <= DeterministicMath.sqrtSingle larger

        let positive = genSqrtSingleCase |> Gen.map snd
        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (Gen.zip positive positive)) property)

    /// `(argument, expected bits)` for `sqrtSingle`. Stated in bits so that the sign of a zero and the payload of a NaN
    /// are pinned. The finite rows are not transcribed on trust: a test re-derives each against the oracle.
    let private sqrtSingleSpecialCases : (float32 * uint32) list =
        let ofBits (b : uint32) : float32 = BitConverter.UInt32BitsToSingle b
        let positiveNaN = 0x7FC0_0000u

        [
            // Clause 5.4.1: squareRoot(±0) is that same zero, and squareRoot(+infinity) is +infinity.
            0.0f, 0x0000_0000u
            -0.0f, 0x8000_0000u
            infinityf, 0x7F80_0000u

            // Every other negative argument is outside the domain.
            -1.0f, positiveNaN
            -0.5f, positiveNaN
            -Single.Epsilon, positiveNaN
            -infinityf, positiveNaN
            Single.MinValue, positiveNaN

            // Roots that are themselves float32s.
            1.0f, 0x3F80_0000u
            4.0f, 0x4000_0000u
            9.0f, 0x4040_0000u
            2.25f, 0x3FC0_0000u
            0.25f, 0x3F00_0000u
            16777216.0f, 0x4580_0000u
            // The smallest normal, 2^-126, whose root is 2^-63.
            ofBits 0x0080_0000u, 0x2000_0000u

            // Irrational roots, correctly rounded, including both ends of the range and the largest subnormal.
            2.0f, 0x3FB5_04F3u
            3.0f, 0x3FDD_B3D7u
            10.0f, 0x404A_62C2u
            0.5f, 0x3F35_04F3u
            16777215.0f, 0x457F_FFFFu
            ofBits 0x3F80_0001u, 0x3F80_0000u
            ofBits 0x3F7F_FFFFu, 0x3F7F_FFFFu
            Single.Epsilon, 0x1A35_04F3u
            ofBits 0x007F_FFFFu, 0x1FFF_FFFFu
            Single.MaxValue, 0x5F7F_FFFFu

            // A NaN argument comes back with its sign and payload, quietened if it was signalling.
            ofBits 0x7FC0_0000u, 0x7FC0_0000u
            ofBits 0xFFC0_0000u, 0xFFC0_0000u
            ofBits 0x7FC0_0123u, 0x7FC0_0123u
            ofBits 0xFFC0_0123u, 0xFFC0_0123u
            ofBits 0x7F80_0123u, 0x7FC0_0123u
            ofBits 0xFF80_0123u, 0xFFC0_0123u
            ofBits 0x7F80_0001u, 0x7FC0_0001u
            ofBits 0x7FBF_FFFFu, 0x7FFF_FFFFu
        ]

    [<Test>]
    let ``the sqrtSingle special cases are correctly rounded`` () : unit =
        sqrtSingleSpecialCases
        |> List.choose (fun (x, expected) ->
            let result = BitConverter.UInt32BitsToSingle expected

            if not (Single.IsFinite x) || x <= 0.0f then
                None
            elif isCorrectlyRoundedSqrtSingle x result then
                None
            else
                Some
                    $"the table's sqrtSingle(bits %08x{BitConverter.SingleToUInt32Bits x}) = %08x{expected} is not the correctly rounded root"
        )
        |> reportFailures

    [<Test>]
    let ``sqrtSingle matches the IEEE 754 special cases`` () : unit =
        sqrtSingleSpecialCases
        |> List.choose (fun (x, expected) ->
            let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.sqrtSingle x)

            if actual = expected then
                None
            else
                Some
                    $"sqrtSingle(bits %08x{BitConverter.SingleToUInt32Bits x}): expected bits %08x{expected}, got %08x{actual}"
        )
        |> reportFailures

    /// The rows of `sqrtSingleSpecialCases` on which the host may disagree, with the one other answer it may give: the
    /// NaN generated for a negative argument, which is x86's negative quiet NaN where Arm's is the positive one.
    let private sqrtSingleHostAlternatives : Map<uint32, uint32> =
        [ -1.0f ; -0.5f ; -Single.Epsilon ; -infinityf ; Single.MinValue ]
        |> List.map (fun x -> BitConverter.SingleToUInt32Bits x, 0xFFC0_0000u)
        |> Map.ofList

    [<Test>]
    let ``the host agrees about the sqrtSingle special cases`` () : unit =
        sqrtSingleSpecialCases
        |> List.map (fun (x, expected) ->
            BitConverter.SingleToUInt32Bits x, expected, BitConverter.SingleToUInt32Bits (MathF.Sqrt x)
        )
        |> hostSpecialCaseFailures "MathF.Sqrt" sqrtSingleHostAlternatives (sprintf "%08x")
        |> reportFailures

    /// The exact `roundToIntegral` operations of IEEE 754 clause 5.9 that PawPrint computes at binary32.
    [<RequireQualifiedAccess>]
    type private IntegralRounding =
        | Ceiling
        | Floor
        | Truncate

    /// The name of `op`'s PawPrint function at binary32, for messages.
    let private integralSingleName (op : IntegralRounding) : string =
        match op with
        | IntegralRounding.Ceiling -> "ceilingSingle"
        | IntegralRounding.Truncate -> "truncateSingle"
        | IntegralRounding.Floor -> "floorSingle"

    let private pawPrintIntegralSingle (op : IntegralRounding) (x : float32) : float32 =
        match op with
        | IntegralRounding.Ceiling -> DeterministicMath.ceilingSingle x
        | IntegralRounding.Truncate -> DeterministicMath.truncateSingle x
        | IntegralRounding.Floor -> DeterministicMath.floorSingle x

    let private hostIntegralSingle (op : IntegralRounding) (x : float32) : float32 =
        match op with
        | IntegralRounding.Ceiling -> MathF.Ceiling x
        | IntegralRounding.Truncate -> MathF.Truncate x
        | IntegralRounding.Floor -> MathF.Floor x

    /// The answer, other than the exact one, that the host may give `op` at the argument with bits `x`: for
    /// `Truncate` given a signalling NaN, that NaN unquietened.
    let private hostIntegralSingleAlternative (op : IntegralRounding) (x : uint32) : uint32 option =
        // Real .NET implements `MathF.Truncate` twice, as it does `Math.Truncate`. The JIT expands the call to
        // `frintz`/`roundss`, which quietens a signalling NaN; but at tier 0 and under MinOpts the managed body
        // `ModF(x, &x); return x;` runs instead, reaching the C library's `modff`, and Apple's `modff` hands a
        // signalling NaN back unquietened. Over every float32, Apple's `modff` and the exact answer differ on the
        // signalling NaNs and on nothing else, so that is all this admits. `MathF.Ceiling` and `MathF.Floor` have no
        // such second route: un-expanded, they are FCalls to `ceilf` and `floorf`, which quieten.
        match op with
        | IntegralRounding.Truncate when
            (x &&& 0x7F80_0000u) = 0x7F80_0000u
            && (x &&& 0x007F_FFFFu) <> 0u
            && (x &&& 0x0040_0000u) = 0u
            ->
            Some x
        | IntegralRounding.Truncate
        | IntegralRounding.Ceiling
        | IntegralRounding.Floor -> None

    let private pawPrintIntegralDouble (op : IntegralRounding) (x : float) : float =
        match op with
        | IntegralRounding.Ceiling -> DeterministicMath.ceiling x
        | IntegralRounding.Truncate -> DeterministicMath.truncate x
        | IntegralRounding.Floor -> DeterministicMath.floor x

    /// Whether `r` is `op` of the finite `x` by its exact definition, from `isCeilingOf` and its siblings, which read
    /// their arguments as doubles: every float32 is one.
    let private isIntegralRoundingOf (op : IntegralRounding) (x : float32) (r : float32) : bool =
        Single.IsFinite r
        && match op with
           | IntegralRounding.Ceiling -> isCeilingOf (float x) (float r)
           | IntegralRounding.Truncate -> isTruncationOf (float x) (float r)
           | IntegralRounding.Floor -> isFloorOf (float x) (float r)

    /// A float32 of either sign with magnitude in [1, 2^23), the only range where a float32 has both an integer part
    /// and a fractional one.
    let private genFractionalSingle : Gen<float32> =
        gen {
            let! sign = Gen.elements [ 0u ; 0x8000_0000u ]
            // 127 is the binade [1, 2); 149 is [2^22, 2^23), the last whose ulp is below 1.
            let! biased = Gen.choose (127, 149)
            let! fraction = Gen.choose (0, 0x7F_FFFF)
            return BitConverter.UInt32BitsToSingle (sign ||| (uint32 biased <<< 23) ||| uint32 fraction)
        }

    /// An integer of magnitude below 2^24 and either sign, or the float32 either side of one: where the answer turns
    /// on whether the lowest bit is set.
    let private genNearIntegerSingle : Gen<float32> =
        gen {
            let! magnitude = Gen.choose (0, (1 <<< 24) - 1)
            let! negative = Gen.elements [ false ; true ]
            let! offset = Gen.elements [ -1 ; 0 ; 1 ]
            let integral = if negative then -(float32 magnitude) else float32 magnitude

            return
                match offset with
                | -1 -> MathF.BitDecrement integral
                | 1 -> MathF.BitIncrement integral
                | _ -> integral
        }

    /// A float32 of either sign with magnitude below 1, the subnormals among them with their bit length drawn
    /// uniformly: where the answer is a zero or a one, and the sign of a zero is part of it.
    let private genBelowOneSingle : Gen<float32> =
        let subnormal =
            gen {
                let! bits = Gen.choose (1, 23)
                let! low = Gen.choose (0, (1 <<< (bits - 1)) - 1)
                return (1u <<< (bits - 1)) ||| uint32 low
            }

        let normal =
            gen {
                let! biased = Gen.choose (1, 126)
                let! fraction = Gen.choose (0, 0x7F_FFFF)
                return (uint32 biased <<< 23) ||| uint32 fraction
            }

        gen {
            let! magnitude = Gen.oneof [ subnormal ; normal ]
            let! sign = Gen.elements [ 0u ; 0x8000_0000u ]
            return BitConverter.UInt32BitsToSingle (sign ||| magnitude)
        }

    let private genFiniteSingle : Gen<float32> =
        genAnySingle |> Gen.filter Single.IsFinite

    let private integralSingleGenerators : Gen<float32> list =
        [
            genFractionalSingle
            genNearIntegerSingle
            genBelowOneSingle
            genFiniteSingle
        ]

    let private checkIntegralSingleDefinition (op : IntegralRounding) : unit =
        // The operation is exact, so there is a single right answer, checked against the definition itself.
        let property (x : float32) : bool =
            isIntegralRoundingOf op x (pawPrintIntegralSingle op x)

        for generator in integralSingleGenerators do
            Check.One (propertyConfig, Prop.forAll (Arb.fromGen generator) property)

    let private checkIntegralSingleAgreesWithHost (op : IntegralRounding) : unit =
        // The host is an exact oracle here, signs of zeros and NaN payloads included: the operation is exact, generates
        // no NaN of its own, and quietens a NaN operand keeping its sign and payload on x86's `roundss` and Arm's
        // `frint*` alike. `hostIntegralSingleAlternative` names the one answer a host's other route may give instead.
        let property (x : float32) : bool =
            let ours = BitConverter.SingleToUInt32Bits (pawPrintIntegralSingle op x)
            let host = BitConverter.SingleToUInt32Bits (hostIntegralSingle op x)

            ours = host
            || hostIntegralSingleAlternative op (BitConverter.SingleToUInt32Bits x) = Some host

        let nans = genSingleNaNBits |> Gen.map BitConverter.UInt32BitsToSingle

        for generator in integralSingleGenerators @ [ genAnySingle ; nans ] do
            Check.One (propertyConfig, Prop.forAll (Arb.fromGen generator) property)

    let private checkIntegralSingleIsTheDoubleOperation (op : IntegralRounding) : unit =
        // The operation at binary32 is the binary64 one on the widened argument, narrowed: its answer is a float32, so
        // the narrowing is exact, and a NaN comes back with the payload `widenSingle` kept.
        let property (x : float32) : bool =
            let viaDouble =
                DeterministicMath.narrowDouble (pawPrintIntegralDouble op (DeterministicMath.widenSingle x))

            BitConverter.SingleToUInt32Bits (pawPrintIntegralSingle op x) = BitConverter.SingleToUInt32Bits viaDouble

        for generator in integralSingleGenerators @ [ genAnySingle ] do
            Check.One (propertyConfig, Prop.forAll (Arb.fromGen generator) property)

    let private checkIntegralSingleQuietensNaNs (op : IntegralRounding) : unit =
        let property (bits : uint32) : bool =
            BitConverter.SingleToUInt32Bits (pawPrintIntegralSingle op (BitConverter.UInt32BitsToSingle bits)) = (bits
                                                                                                                  ||| 0x0040_0000u)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSingleNaNBits) property)

    let private checkIntegralSingleIsIdempotentAndMonotone (op : IntegralRounding) : unit =
        // The result is integral, so a second application changes nothing, not even the sign of a zero.
        let idempotent (x : float32) : bool =
            let once = pawPrintIntegralSingle op x
            BitConverter.SingleToUInt32Bits (pawPrintIntegralSingle op once) = BitConverter.SingleToUInt32Bits once

        for generator in integralSingleGenerators do
            Check.One (propertyConfig, Prop.forAll (Arb.fromGen generator) idempotent)

        let monotone (a : float32, b : float32) : bool =
            let smaller, larger = if a <= b then a, b else b, a
            pawPrintIntegralSingle op smaller <= pawPrintIntegralSingle op larger

        for generator in integralSingleGenerators do
            Check.One (propertyConfig, Prop.forAll (Arb.fromGen (Gen.zip generator generator)) monotone)

    let private checkIntegralSingleDenseSweep (op : IntegralRounding) : unit =
        // Quarter-integers either side of zero, and every float32 within 64 bit patterns of each place where the answer
        // changes character: the zeros, the halves and ones, and 2^23 and 2^24, the first float32s whose ulp is 1 and 2.
        let quarters =
            [ -2000 .. 2000 ]
            |> List.collect (fun n -> [ 0.0f ; 0.25f ; 0.5f ; 0.75f ] |> List.map (fun f -> float32 n + f))

        let landmarks =
            [ 0.0f ; 0.5f ; 1.0f ; 1.5f ; 8388608.0f ; 16777216.0f ]
            |> List.collect (fun v ->
                [ v ; -v ]
                |> List.collect (fun v ->
                    let bits = int64 (BitConverter.SingleToUInt32Bits v)

                    [ -64L .. 64L ]
                    |> List.map (fun d ->
                        let b = bits + d
                        // Stepping below a zero's pattern crosses to the zero of the other sign.
                        if b < 0L then
                            BitConverter.UInt32BitsToSingle (0x8000_0000u ||| uint32 -b)
                        else
                            BitConverter.UInt32BitsToSingle (uint32 b)
                    )
                )
            )

        quarters @ landmarks
        |> List.filter Single.IsFinite
        |> List.choose (fun x ->
            let actual = pawPrintIntegralSingle op x
            let host = hostIntegralSingle op x

            if
                BitConverter.SingleToUInt32Bits actual = BitConverter.SingleToUInt32Bits host
                && isIntegralRoundingOf op x actual
            then
                None
            else
                Some
                    $"%s{integralSingleName op}(bits %08x{BitConverter.SingleToUInt32Bits x}): got %08x{BitConverter.SingleToUInt32Bits actual}, host %08x{BitConverter.SingleToUInt32Bits host}"
        )
        |> reportFailures

    /// NaN rows shared by every `IntegralRounding` table: a NaN comes back with its sign and payload, quietened if it was
    /// signalling.
    let private integralSingleNaNRows : (float32 * uint32) list =
        [
            0x7FC0_0000u, 0x7FC0_0000u
            0xFFC0_0000u, 0xFFC0_0000u
            0x7FC0_0123u, 0x7FC0_0123u
            0xFFC0_0123u, 0xFFC0_0123u
            0x7F80_0123u, 0x7FC0_0123u
            0xFF80_0123u, 0xFFC0_0123u
            0x7F80_0001u, 0x7FC0_0001u
            0x7FBF_FFFFu, 0x7FFF_FFFFu
        ]
        |> List.map (fun (x, expected) -> BitConverter.UInt32BitsToSingle x, expected)

    /// `(argument, expected bits)` for `op` at binary32: a spread of shapes, since the operation fixes every answer.
    /// Stated in bits so that the sign of a zero and the payload of a NaN are pinned.
    let private integralSingleSpecialCases (op : IntegralRounding) : (float32 * uint32) list =
        let bits (v : float32) : uint32 = BitConverter.SingleToUInt32Bits v
        // Half a unit below 2^23: the largest non-integral float32 there is, in the last binade whose ulp is 1/2.
        let justBelowTwoToThe23 = 8388607.5f

        let rows =
            match op with
            | IntegralRounding.Ceiling ->
                [
                    0.0f, bits 0.0f
                    -0.0f, bits -0.0f
                    infinityf, bits infinityf
                    -infinityf, bits -infinityf
                    // Anything in (0, 1) rounds up to 1, and anything in (-1, 0) up to *negative* zero.
                    Single.Epsilon, bits 1.0f
                    1e-40f, bits 1.0f
                    0.25f, bits 1.0f
                    0.5f, bits 1.0f
                    0.75f, bits 1.0f
                    -Single.Epsilon, bits -0.0f
                    -1e-40f, bits -0.0f
                    -0.25f, bits -0.0f
                    -0.5f, bits -0.0f
                    -0.75f, bits -0.0f
                    1.0f, bits 1.0f
                    -1.0f, bits -1.0f
                    1.5f, bits 2.0f
                    -1.5f, bits -1.0f
                    2.5f, bits 3.0f
                    -2.5f, bits -2.0f
                    123.456f, bits 124.0f
                    -123.456f, bits -123.0f
                    justBelowTwoToThe23, bits 8388608.0f
                    -justBelowTwoToThe23, bits -8388607.0f
                    8388608.0f, bits 8388608.0f
                    -8388608.0f, bits -8388608.0f
                    1e30f, bits 1e30f
                    -1e30f, bits -1e30f
                    Single.MaxValue, bits Single.MaxValue
                    Single.MinValue, bits Single.MinValue
                ]
            | IntegralRounding.Floor ->
                [
                    0.0f, bits 0.0f
                    -0.0f, bits -0.0f
                    infinityf, bits infinityf
                    -infinityf, bits -infinityf
                    // Anything in (0, 1) rounds down to *positive* zero, and anything in (-1, 0) down to -1.
                    Single.Epsilon, bits 0.0f
                    1e-40f, bits 0.0f
                    0.25f, bits 0.0f
                    0.5f, bits 0.0f
                    0.75f, bits 0.0f
                    -Single.Epsilon, bits -1.0f
                    -1e-40f, bits -1.0f
                    -0.25f, bits -1.0f
                    -0.5f, bits -1.0f
                    -0.75f, bits -1.0f
                    1.0f, bits 1.0f
                    -1.0f, bits -1.0f
                    1.5f, bits 1.0f
                    -1.5f, bits -2.0f
                    2.5f, bits 2.0f
                    -2.5f, bits -3.0f
                    123.456f, bits 123.0f
                    -123.456f, bits -124.0f
                    justBelowTwoToThe23, bits 8388607.0f
                    -justBelowTwoToThe23, bits -8388608.0f
                    8388608.0f, bits 8388608.0f
                    -8388608.0f, bits -8388608.0f
                    1e30f, bits 1e30f
                    -1e30f, bits -1e30f
                    Single.MaxValue, bits Single.MaxValue
                    Single.MinValue, bits Single.MinValue
                ]
            | IntegralRounding.Truncate ->
                [
                    0.0f, bits 0.0f
                    -0.0f, bits -0.0f
                    infinityf, bits infinityf
                    -infinityf, bits -infinityf
                    // Anything in (-1, 1) truncates to the zero of its own sign: both signs are reachable.
                    Single.Epsilon, bits 0.0f
                    1e-40f, bits 0.0f
                    0.25f, bits 0.0f
                    0.5f, bits 0.0f
                    0.75f, bits 0.0f
                    -Single.Epsilon, bits -0.0f
                    -1e-40f, bits -0.0f
                    -0.25f, bits -0.0f
                    -0.5f, bits -0.0f
                    -0.75f, bits -0.0f
                    1.0f, bits 1.0f
                    -1.0f, bits -1.0f
                    1.5f, bits 1.0f
                    -1.5f, bits -1.0f
                    2.5f, bits 2.0f
                    -2.5f, bits -2.0f
                    123.456f, bits 123.0f
                    -123.456f, bits -123.0f
                    justBelowTwoToThe23, bits 8388607.0f
                    -justBelowTwoToThe23, bits -8388607.0f
                    8388608.0f, bits 8388608.0f
                    -8388608.0f, bits -8388608.0f
                    1e30f, bits 1e30f
                    -1e30f, bits -1e30f
                    Single.MaxValue, bits Single.MaxValue
                    Single.MinValue, bits Single.MinValue
                ]

        rows @ integralSingleNaNRows

    let private checkIntegralSingleSpecialCases (op : IntegralRounding) : unit =
        let cases = integralSingleSpecialCases op
        let name = integralSingleName op

        // The table against the definition, so that a mistyped constant fails whatever the implementation does.
        cases
        |> List.choose (fun (x, expected) ->
            if not (Single.IsFinite x) then
                None
            elif isIntegralRoundingOf op x (BitConverter.UInt32BitsToSingle expected) then
                None
            else
                Some $"the table's %s{name}(bits %08x{BitConverter.SingleToUInt32Bits x}) = %08x{expected} is wrong"
        )
        |> reportFailures

        cases
        |> List.choose (fun (x, expected) ->
            let actual = BitConverter.SingleToUInt32Bits (pawPrintIntegralSingle op x)

            if actual = expected then
                None
            else
                Some
                    $"%s{name}(bits %08x{BitConverter.SingleToUInt32Bits x}): expected bits %08x{expected}, got %08x{actual}"
        )
        |> reportFailures

        // The operation is exact and generates no NaN, so every host must give every row, but for the answer
        // `hostIntegralSingleAlternative` names.
        let alternatives =
            cases
            |> List.choose (fun (x, _) ->
                let x = BitConverter.SingleToUInt32Bits x

                hostIntegralSingleAlternative op x
                |> Option.map (fun alternative -> x, alternative)
            )
            |> Map.ofList

        cases
        |> List.map (fun (x, expected) ->
            BitConverter.SingleToUInt32Bits x, expected, BitConverter.SingleToUInt32Bits (hostIntegralSingle op x)
        )
        |> hostSpecialCaseFailures name alternatives (sprintf "%08x")
        |> reportFailures

    [<Test>]
    let ``ceilingSingle matches its exact definition`` () : unit =
        checkIntegralSingleDefinition IntegralRounding.Ceiling

    [<Test>]
    let ``ceilingSingle agrees with the host bit-for-bit`` () : unit =
        checkIntegralSingleAgreesWithHost IntegralRounding.Ceiling

    [<Test>]
    let ``ceilingSingle is ceiling on the widened argument, narrowed`` () : unit =
        checkIntegralSingleIsTheDoubleOperation IntegralRounding.Ceiling

    [<Test>]
    let ``ceilingSingle returns every NaN quieted, with its sign and payload`` () : unit =
        checkIntegralSingleQuietensNaNs IntegralRounding.Ceiling

    [<Test>]
    let ``ceilingSingle is idempotent and monotone`` () : unit =
        checkIntegralSingleIsIdempotentAndMonotone IntegralRounding.Ceiling

    [<Test>]
    let ``ceilingSingle agrees with the host and the definition on a dense sweep`` () : unit =
        checkIntegralSingleDenseSweep IntegralRounding.Ceiling

    [<Test>]
    let ``ceilingSingle matches its special cases, as does the host`` () : unit =
        checkIntegralSingleSpecialCases IntegralRounding.Ceiling

    [<Test>]
    let ``floorSingle matches its exact definition`` () : unit =
        checkIntegralSingleDefinition IntegralRounding.Floor

    [<Test>]
    let ``floorSingle agrees with the host bit-for-bit`` () : unit =
        checkIntegralSingleAgreesWithHost IntegralRounding.Floor

    [<Test>]
    let ``floorSingle is floor on the widened argument, narrowed`` () : unit =
        checkIntegralSingleIsTheDoubleOperation IntegralRounding.Floor

    [<Test>]
    let ``floorSingle returns every NaN quieted, with its sign and payload`` () : unit =
        checkIntegralSingleQuietensNaNs IntegralRounding.Floor

    [<Test>]
    let ``floorSingle is idempotent and monotone`` () : unit =
        checkIntegralSingleIsIdempotentAndMonotone IntegralRounding.Floor

    [<Test>]
    let ``floorSingle agrees with the host and the definition on a dense sweep`` () : unit =
        checkIntegralSingleDenseSweep IntegralRounding.Floor

    [<Test>]
    let ``floorSingle matches its special cases, as does the host`` () : unit =
        checkIntegralSingleSpecialCases IntegralRounding.Floor

    [<Test>]
    let ``truncateSingle matches its exact definition`` () : unit =
        checkIntegralSingleDefinition IntegralRounding.Truncate

    [<Test>]
    let ``truncateSingle agrees with the host bit-for-bit`` () : unit =
        checkIntegralSingleAgreesWithHost IntegralRounding.Truncate

    [<Test>]
    let ``truncateSingle is truncate on the widened argument, narrowed`` () : unit =
        checkIntegralSingleIsTheDoubleOperation IntegralRounding.Truncate

    [<Test>]
    let ``truncateSingle returns every NaN quieted, with its sign and payload`` () : unit =
        checkIntegralSingleQuietensNaNs IntegralRounding.Truncate

    [<Test>]
    let ``truncateSingle is idempotent and monotone`` () : unit =
        checkIntegralSingleIsIdempotentAndMonotone IntegralRounding.Truncate

    [<Test>]
    let ``truncateSingle agrees with the host and the definition on a dense sweep`` () : unit =
        checkIntegralSingleDenseSweep IntegralRounding.Truncate

    [<Test>]
    let ``truncateSingle matches its special cases, as does the host`` () : unit =
        checkIntegralSingleSpecialCases IntegralRounding.Truncate

    /// A finite double `v` other than zero as `(n, e)` with `|v| = n * 2^e` and `n` odd, read from its bits by
    /// `gridValue`, so that it shares nothing with `DeterministicMath.decompose`.
    let private oddPartOfBits (v : float) : BigInteger * int =
        let n, e = gridValue binary64Layout (snd (doubleSignAndMagnitude v))
        let zeros = int (BigInteger.TrailingZeroCount n)
        n >>> zeros, e + zeros

    /// The sign of `|x|^y - m`, for a finite non-zero double `x`, a finite non-zero double `y`, and a strictly positive
    /// dyadic `m = n * 2^e`, decided without `DeterministicMath`'s logarithm, exponential, root or decomposition. A
    /// float32 argument comes widened, which is exact.
    ///
    /// Wherever `|x|^y` is a dyadic rational that could equal a midpoint of binary64 or binary32, the comparison is exact,
    /// in integers. Where `|x| = 2^a` and `a y` is an integer, `|x|^y` is `2^(a y)`. Where `y = p / 2^k` with
    /// `0 <= k <= 4` and `|p| <= 512`, `|x|^y` and `m` compare as `|x|^p` and `m^(2^k)` do, both raised to the positive
    /// `2^k`. That covers every exact midpoint of either width. With `|x| = X 2^a` and `X` odd, `|x|^(p / 2^k)` is dyadic
    /// only when `X` is a `2^k`-th power `r^(2^k)` and, for `r >= 3`, `p > 0`; its odd part is then `r^p`. At binary64 a
    /// midpoint's odd part has at most 54 bits and `X` at most 53, so `r^p < 2^54` forces `p <= 33`, and `r^(2^k) < 2^53`
    /// forces `k <= 5`, where `k = 5` leaves only `r = 3`, no odd power of which has 54 bits (`3^33 < 2^53` and
    /// `3^35 > 2^55`). At binary32 the widths are 25 and 24 bits, forcing `p <= 15` and `k <= 3`. For `r = 1`, `|x|` is a
    /// power of two.
    ///
    /// Otherwise by logarithms: `y ln|x|` against `ln m`, both from `referenceLnOfDyadic`, which is off by under 2^-1370
    /// for these arguments, so that their difference is off by under `(|y| + 1) 2^-1370`. Fails rather than guessing when
    /// the two are within 2^-1100 of each other, or within `2^-1228 |y|` for `|y|` past 2^128, which by the above would
    /// take an `|x|^y` that is not a midpoint coming that near one.
    let private comparePowWith (x : float) (y : float) (n : BigInteger, e : int) : int =
        if
            not (Double.IsFinite x)
            || x = 0.0
            || not (Double.IsFinite y)
            || y = 0.0
            || n.Sign <= 0
        then
            failwith
                $"comparePowWith: x = %.17g{x} (bits %016x{BitConverter.DoubleToUInt64Bits x}), y = %.17g{y} (bits %016x{BitConverter.DoubleToUInt64Bits y}), m = %O{n} * 2^%d{e} is out of its domain"

        let xOdd, xBinaryExponent = oddPartOfBits x

        // y = p / 2^k, p odd, k possibly negative for an even integer; |y| < 2^yMagnitude.
        let yOdd, yBinaryExponent = oddPartOfBits y
        let p = if y < 0.0 then -yOdd else yOdd
        let k = -yBinaryExponent
        let yMagnitude = int (yOdd.GetBitLength ()) + yBinaryExponent

        let powerOfTwoProduct =
            // a y = a p / 2^k, an integer when 2^k divides a (k <= 0 always does).
            if xOdd.IsOne && (k <= 0 || xBinaryExponent % (1 <<< min k 30) = 0) then
                let product = BigInteger xBinaryExponent * p

                Some (
                    if k <= 0 then
                        product <<< -k
                    else
                        product / (BigInteger.One <<< k)
                )
            else
                None

        match powerOfTwoProduct with
        | Some exponent when BigInteger.Abs exponent < BigInteger 100_000 ->
            compareDyadic (BigInteger.One, int exponent) (n, e)
        | Some exponent -> if exponent.Sign > 0 then 1 else -1
        | None ->

        // An even integer y has k < 0; as p / 2^k it is the integer p 2^-k with k = 0.
        let p, k = if k < 0 then p <<< -k, 0 else p, k

        if k <= 4 && BigInteger.Abs p <= BigInteger 512 then
            let twoK = 1 <<< k
            let mToTheTwoK = BigInteger.Pow (n, twoK), e * twoK

            let xToTheAbsP =
                BigInteger.Pow (xOdd, int (BigInteger.Abs p)), xBinaryExponent * int (BigInteger.Abs p)

            if p.Sign > 0 then
                compareDyadic xToTheAbsP mToTheTwoK
            else
                // x^p < m^(2^k) exactly when 1 < x^|p| m^(2^k).
                let product = fst xToTheAbsP * fst mToTheTwoK, snd xToTheAbsP + snd mToTheTwoK
                compareDyadic (BigInteger.One, 0) product
        else

        let lnOf (n : BigInteger, e : int) : BigInteger =
            referenceLnCache.GetOrAdd (struct (n, e), (fun (struct (n, e)) -> referenceLnOfDyadic (n, e)))

        let lnX = lnOf (xOdd, xBinaryExponent)
        let lnM = lnOf (n, e)
        // y ln|x| - ln m, scaled by 2^(referenceBits + k), with k >= 0 here, so that it is an integer.
        let difference = p * lnX - (lnM <<< k)

        let threshold =
            BigInteger.One <<< (referenceBits + k - 1100 + max 0 (yMagnitude - 128))

        if BigInteger.Abs difference <= threshold then
            failwith
                $"comparePowWith: x = %.17g{x} (bits %016x{BitConverter.DoubleToUInt64Bits x}), y = %.17g{y} (bits %016x{BitConverter.DoubleToUInt64Bits y}): x^y is within the reference's threshold of %O{n} * 2^%d{e}; the reference cannot decide"

        difference.Sign

    /// Whether `y` is an integer, and whether an odd one, for a finite double `y`.
    let private integerParity (y : float) : bool * bool =
        let mantissa, exponent = gridValue binary64Layout (snd (doubleSignAndMagnitude y))

        if exponent >= 1 then
            true, false
        else
            let shift = -exponent
            let isInteger = (mantissa &&& ((BigInteger.One <<< shift) - BigInteger.One)).IsZero
            isInteger, isInteger && not (mantissa >>> shift).IsEven

    /// `integerParity` of a finite float32 `y`.
    let private singleIntegerParity (y : float32) : bool * bool = integerParity (float y)

    /// Whether the value of `layout` with sign `isNegative` and magnitude bit pattern `magnitudeBits` is `x^y` rounded to
    /// nearest, ties to even, for finite non-zero doubles `x` and `y` (or float32s, widened) with `y` an integer if `x` is
    /// negative. The sign must be negative exactly when `x` is and `y` is odd, which is IEEE 754's rule for zeros as well.
    /// The magnitude is the nearest exactly when `|x|^y` lies between the midpoints the pattern makes with its neighbours,
    /// and on one of them only if the pattern is even, which `comparePowWith` decides.
    let private isCorrectlyRoundedPow
        (layout : BinaryLayout)
        (x : float)
        (y : float)
        (isNegative : bool, magnitudeBits : BigInteger)
        : bool
        =
        let isInteger, isOdd = integerParity y

        if x < 0.0 && not isInteger then
            failwith
                $"isCorrectlyRoundedPow: x = %.17g{x} (bits %016x{BitConverter.DoubleToUInt64Bits x}), y = %.17g{y} (bits %016x{BitConverter.DoubleToUInt64Bits y}) is a domain error"

        let top = infinityBits layout

        if
            isNegative <> (x < 0.0 && isOdd)
            || magnitudeBits.Sign < 0
            || magnitudeBits > top
        then
            false
        else

        let here = gridValue layout magnitudeBits

        let aboveLowerMidpoint =
            magnitudeBits.IsZero
            || (let c =
                    comparePowWith x y (midpointDyadic (gridValue layout (magnitudeBits - BigInteger.One)) here)

                c > 0 || (c = 0 && magnitudeBits.IsEven))

        let belowUpperMidpoint =
            magnitudeBits = top
            || (let c =
                    comparePowWith x y (midpointDyadic here (gridValue layout (magnitudeBits + BigInteger.One)))

                c < 0 || (c = 0 && magnitudeBits.IsEven))

        aboveLowerMidpoint && belowUpperMidpoint

    /// `isCorrectlyRoundedPow` at binary32, for float32 arguments.
    let private isCorrectlyRoundedPowSingle (x : float32) (y : float32) (answer : bool * BigInteger) : bool =
        isCorrectlyRoundedPow binary32Layout (float x) (float y) answer

    /// A uniform draw from the integers of exactly `bits` bits, for `bits` at least 1.
    let private genOfBitLength (bits : int) : Gen<int64> =
        Gen.choose64 (1L <<< (bits - 1), (1L <<< bits) - 1L)

    /// PawPrint's `pow x y`, as a sign and a magnitude bit pattern.
    let private pawPrintPow (x : float) (y : float) : bool * BigInteger =
        doubleSignAndMagnitude (DeterministicMath.pow x y)

    /// `referenceLnOfDyadic`, through `referenceLnCache`.
    let private cachedReferenceLn (n : BigInteger, e : int) : BigInteger =
        referenceLnCache.GetOrAdd (struct (n, e), (fun (struct (n, e)) -> referenceLnOfDyadic (n, e)))

    /// About log2 of the distance from `|x|^y` to the nearer of the midpoints the pattern `magnitudeBits` of `layout`
    /// makes with its neighbours, in ulps of the lower of the two values around that midpoint: within a few units of the
    /// truth, from the reference logarithms, and minus infinity on a midpoint `comparePowWith` decides exactly. It only
    /// classifies cases, and never judges an answer.
    let private log2UlpsFromMidpoint
        (layout : BinaryLayout)
        (x : float)
        (y : float)
        (magnitudeBits : BigInteger)
        : float
        =
        let top = infinityBits layout

        let lowerAndUpper =
            [
                if not magnitudeBits.IsZero then
                    magnitudeBits - BigInteger.One, magnitudeBits
                if magnitudeBits <> top then
                    magnitudeBits, magnitudeBits + BigInteger.One
            ]

        let lnX = cachedReferenceLn (oddPartOfBits x)
        let yOdd, yExponent = oddPartOfBits y
        let p = if y < 0.0 then -yOdd else yOdd

        lowerAndUpper
        |> List.map (fun (lower, upper) ->
            let n, e = midpointDyadic (gridValue layout lower) (gridValue layout upper)

            if comparePowWith x y (n, e) = 0 then
                -infinity
            else
                let lnM = cachedReferenceLn (n, e)

                // y ln|x| - ln m, which is about the relative distance from m, scaled by 2^scaleBits.
                let difference, scaleBits =
                    if yExponent >= 0 then
                        ((p * lnX) <<< yExponent) - lnM, referenceBits
                    else
                        p * lnX - (lnM <<< -yExponent), referenceBits - yExponent

                let log2Relative =
                    float (BigInteger.Abs(difference).GetBitLength ()) - float scaleBits

                let log2M = float (n.GetBitLength ()) + float e
                log2Relative + log2M - float (snd (gridValue layout lower))
        )
        |> List.min

    /// Strictly positive finite bases: uniform over the bit patterns; powers of two, where the logarithm is an integer;
    /// within 2^-8 of 1, by a bit length drawn uniformly, where a huge exponent stays in range; subnormals, by bit length;
    /// and short odd significands, which have exact powers.
    let private genPowBase : Gen<float> =
        let ofBits (bits : int64) : float = BitConverter.Int64BitsToDouble bits

        Gen.frequency
            [
                3, Gen.choose64 (1L, 0x7FEF_FFFF_FFFF_FFFFL) |> Gen.map ofBits
                2, Gen.choose (-1074, 1023) |> Gen.map (fun a -> Math.ScaleB (1.0, a))
                2,
                gen {
                    let! bits = Gen.choose (1, 44)
                    let! k = genOfBitLength bits
                    let! up = Gen.elements [ true ; false ]
                    return ofBits (0x3FF0_0000_0000_0000L + (if up then k else -k))
                }
                1, Gen.choose (1, 52) |> Gen.bind genOfBitLength |> Gen.map ofBits
                2,
                gen {
                    let! bits = Gen.choose (1, 53)
                    let! m = genOfBitLength bits
                    let! e = Gen.choose (-1074, 1024 - bits)
                    // At most 53 bits, its lowest no finer than 2^-1074 and its highest under 2^1024: exact.
                    return Math.ScaleB (float (m ||| 1L), e)
                }
            ]

    /// Finite non-zero exponents for the base `x`: mostly one that puts `x^y` near a binary exponent drawn uniformly from
    /// far below binary64's subnormals to far above its overflow, with its low bits scrambled so that it has a full
    /// significand; small integers, which `pow` computes exactly; integers past 1024, which it does not; `p / 2^k` for
    /// small `p` and `k`, where `exactPowerOfRoot` looks; and uniform bit patterns.
    let private genPowExponent (x : float) : Gen<float> =
        let inRange =
            gen {
                let! t = Gen.choose (-120000, 110000) |> Gen.map (fun i -> float i / 100.0)
                let! scramble = Gen.choose (0, 0xFFFF)
                let log2X = Math.Log2 x
                let y = if log2X = 0.0 then t else t / log2X
                return BitConverter.UInt64BitsToDouble (BitConverter.DoubleToUInt64Bits y ^^^ uint64 scramble)
            }

        Gen.frequency
            [
                4, inRange
                2, Gen.choose (-40, 40) |> Gen.map float
                1,
                gen {
                    let! magnitude = Gen.choose64 (1025L, 1L <<< 53)
                    let! negative = Gen.elements [ true ; false ]
                    return float (if negative then -magnitude else magnitude)
                }
                2,
                gen {
                    let! k = Gen.choose (1, 6)
                    let! p = Gen.choose (-32, 31) |> Gen.map (fun i -> 2 * i + 1)
                    return float p / float (1 <<< k)
                }
                1,
                Gen.choose64 (Int64.MinValue, Int64.MaxValue)
                |> Gen.map BitConverter.Int64BitsToDouble
            ]
        |> Gen.filter (fun y -> Double.IsFinite y && y <> 0.0)

    /// `(x, y)` with `x^y` near a binary64 midpoint `m`: one near 1, between two subnormals, or anywhere, the overflow
    /// threshold included. `y` comes first, a full significand at a magnitude that keeps `m^(1/y)` in range, and `x` is
    /// `m^(1/y)` from the reference exponential, rounded to a double. Rounding `x` moves `x^y` by a relative `|y| 2^-53`
    /// at most, so where `m` is near 1, letting `|y|` be tiny, or subnormal, where an ulp is a large relative step, this
    /// lands far nearer `m` than a uniform draw would; which side of it is left to chance.
    let private genNearMidpointPowArgument : Gen<float * float> =
        gen {
            let! lowerBits =
                Gen.frequency
                    [
                        2,
                        gen {
                            let! bits = Gen.choose (1, 44)
                            let! k = genOfBitLength bits
                            let! up = Gen.elements [ true ; false ]
                            return 0x3FF0_0000_0000_0000L + (if up then k else -k)
                        }
                        1, Gen.choose (1, 52) |> Gen.bind genOfBitLength |> Gen.map (fun bits -> bits - 1L)
                        1, Gen.choose64 (0L, 0x7FEF_FFFF_FFFF_FFFFL)
                    ]

            let n, e =
                midpointDyadic
                    (gridValue binary64Layout (BigInteger lowerBits))
                    (gridValue binary64Layout (BigInteger (lowerBits + 1L)))

            // |log2 x| = |log2 m| / |y|, which keeps under 1000 for |y| from 2^lowest up.
            let log2M = Math.Log2 (float n) + float e
            // The estimate can come out as zero next to 1, whose logarithm `int` would not convert.
            let lowest = max -70 (int (ceil (Math.Log2 (max (abs log2M) 1e-300 / 1000.0))))
            // Half the time within ten binades of the smallest magnitude allowed, where `x^y` lands nearest `m`.
            let! magnitude =
                Gen.frequency [ 1, Gen.choose (lowest, max lowest 4) ; 1, Gen.choose (lowest, lowest + 10) ]

            let! significand = Gen.choose64 (1L <<< 52, (1L <<< 53) - 1L)
            let! negative = Gen.elements [ true ; false ]
            let signedSignificand = if negative then -significand else significand
            // Exact: a 53-bit significand at a binary exponent from -122 to 4.
            let y = Math.ScaleB (float signedSignificand, magnitude - 52)

            // ln m / y in fixed point: y = significand 2^(magnitude - 52), with magnitude - 52 negative.
            let t =
                (cachedReferenceLn (n, e) <<< (52 - magnitude)) / BigInteger signedSignificand

            let expR, k = referenceExpOfFixed t
            return DeterministicMath.roundToDouble expR (k - referenceBits), y
        }
        |> Gen.filter (fun (x, _) -> Double.IsFinite x && x > 0.0)

    /// `(x, y)`, both finite and non-zero, with `x` negative only for an integer `y`.
    let private genPowArgument : Gen<float * float> =
        let general =
            gen {
                let! x = genPowBase
                let! y = genPowExponent x
                let! negate = Gen.frequency [ 3, Gen.constant false ; 1, Gen.constant true ]
                let isInteger, _ = integerParity y
                return (if negate && isInteger then -x else x), y
            }

        Gen.frequency [ 3, general ; 1, genNearMidpointPowArgument ]

    [<RequireQualifiedAccess>]
    type private PowRegion =
        | SmallIntegerExponent
        | NegativeIntegerExponent
        | LargeIntegerExponent
        | RootExponent
        | OtherExponent
        | PowerOfTwoBase
        | NearOneBase
        | SubnormalBase
        | NegativeBase
        | NormalResult
        | SubnormalResult
        | Overflow
        | Underflow
        /// Within 2^-20 ulp of a midpoint, or on one.
        | NearMidpoint
        /// Within 2^-40 ulp of a midpoint, or on one.
        | VeryNearMidpoint

    /// The regions of an argument of `genPowArgument` and of `answer`, the pattern `pow` gave for it. The result's region
    /// is from the host's `pow`, and nearness from `log2UlpsFromMidpoint`: both only classify, and never judge an answer.
    let private classifyPowArgument (x : float, y : float) (answer : BigInteger) : PowRegion list =
        let isInteger, _ = integerParity y
        let magnitude = abs x
        let result = abs (Math.Pow (magnitude, y))
        let magnitudeBits = BitConverter.DoubleToUInt64Bits magnitude

        [
            if isInteger && y > 0.0 && y <= 1024.0 then
                PowRegion.SmallIntegerExponent
            elif isInteger && y < 0.0 then
                PowRegion.NegativeIntegerExponent
            elif isInteger then
                PowRegion.LargeIntegerExponent
            elif Math.Round (y * 64.0) = y * 64.0 && abs y <= 64.0 then
                PowRegion.RootExponent
            else
                PowRegion.OtherExponent

            if
                magnitudeBits &&& 0x000F_FFFF_FFFF_FFFFUL = 0UL
                && magnitudeBits >= 0x0010_0000_0000_0000UL
            then
                PowRegion.PowerOfTwoBase
            if abs (magnitude - 1.0) <= 1.0 / 256.0 then
                PowRegion.NearOneBase
            if magnitudeBits < 0x0010_0000_0000_0000UL then
                PowRegion.SubnormalBase
            if x < 0.0 then
                PowRegion.NegativeBase

            if result = infinity then
                PowRegion.Overflow
            elif result < Math.ScaleB (1.0, -1074) then
                PowRegion.Underflow
            elif result < Math.ScaleB (1.0, -1022) then
                PowRegion.SubnormalResult
            else
                PowRegion.NormalResult

            let nearness = log2UlpsFromMidpoint binary64Layout x y answer

            if nearness < -20.0 then
                PowRegion.NearMidpoint

            if nearness < -40.0 then
                PowRegion.VeryNearMidpoint
        ]

    [<Test>]
    let ``pow is correctly rounded`` () : unit =
        let property (cover : PowRegion -> unit) (x : float, y : float) : bool =
            let answer = pawPrintPow x y
            classifyPowArgument (x, y) (snd answer) |> List.iter cover
            isCorrectlyRoundedPow binary64Layout x y answer

        let coverage =
            CoverageSample.check roundingConfig (Arb.fromGen genPowArgument) property

        requireCoverage
            coverage
            [
                PowRegion.SmallIntegerExponent, 100
                PowRegion.NegativeIntegerExponent, 100
                PowRegion.LargeIntegerExponent, 50
                PowRegion.RootExponent, 100
                PowRegion.OtherExponent, 300
                PowRegion.PowerOfTwoBase, 100
                PowRegion.NearOneBase, 100
                PowRegion.SubnormalBase, 50
                PowRegion.NegativeBase, 100
                PowRegion.NormalResult, 300
                PowRegion.SubnormalResult, 40
                PowRegion.Overflow, 100
                PowRegion.Underflow, 100
                PowRegion.NearMidpoint, 100
                PowRegion.VeryNearMidpoint, 40
            ]

    [<Test>]
    let ``the pow oracle rejects the neighbours of the right answer`` () : unit =
        // `isCorrectlyRoundedPow` is what `pow is correctly rounded` leans on, so check it is not vacuous at binary64: of
        // a correctly rounded answer, the patterns either side of it in the order of the reals, and its negation, it
        // accepts exactly the answer.
        let property (x : float, y : float) : bool =
            let answer = pawPrintPow x y
            let below, above = signedNeighbours binary64Layout answer

            let wrong =
                [
                    yield! Option.toList below
                    yield! Option.toList above
                    yield not (fst answer), snd answer
                ]

            isCorrectlyRoundedPow binary64Layout x y answer
            && wrong
               |> List.forall (fun wrong -> not (isCorrectlyRoundedPow binary64Layout x y wrong))

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genPowArgument) property)

    [<Test>]
    let ``the pow oracle agrees with the exact value at every exact binary64 midpoint`` () : unit =
        // The oracle decides ties exactly, in integers, wherever one can arise; check that it does so at every binary64
        // tie `pow` has, answering the even neighbour and rejecting the odd one.
        let cases =
            [
                for case in binary64ExactMidpoints.Force () do
                    yield exactPowerBase case, exactPowerExponent case, exactPowerValue case
                yield! binary64PowerOfTwoMidpoints
            ]

        cases
        |> List.choose (fun (x, y, (mantissa, exponent)) ->
            let isNegative = mantissa.Sign < 0
            let n = BigInteger.Abs mantissa
            // The neighbours of the midpoint `n 2^exponent`, as patterns: the even one is the answer.
            let lower =
                snd (doubleSignAndMagnitude (abs (DeterministicMath.roundToDouble (n - BigInteger.One) exponent)))

            let upper =
                snd (doubleSignAndMagnitude (abs (DeterministicMath.roundToDouble (n + BigInteger.One) exponent)))

            let even, odd = if lower.IsEven then lower, upper else upper, lower

            if
                upper - lower = BigInteger.One
                && isCorrectlyRoundedPow binary64Layout x y (isNegative, even)
                && not (isCorrectlyRoundedPow binary64Layout x y (isNegative, odd))
            then
                None
            else
                Some
                    $"the oracle misjudges pow(%.17g{x}, %.17g{y}), whose exact value is %O{mantissa} * 2^%d{exponent}"
        )
        |> reportSomeFailures cases.Length

    [<Test>]
    let ``the pow oracle's logarithm branch agrees with exact arithmetic`` () : unit =
        // An integer exponent past 512 is out of the oracle's exact branches unless the base is a power of two, so it
        // decides by logarithms there; but `x^n` is a dyadic rational that `isCorrectlyRoundedIn` can place exactly. So
        // on the answer `pow` gives, and on each of its neighbours, the two must agree, wherever `x^n` lands.
        let genCase =
            gen {
                let! n = Gen.choose (513, 4000)
                let! target = Gen.choose (-1150, 1100)
                let! scramble = Gen.choose (0, 0xFFFF)
                let x = Math.Pow (2.0, float target / float n)
                return BitConverter.UInt64BitsToDouble (BitConverter.DoubleToUInt64Bits x ^^^ uint64 scramble), n
            }

        let property (x : float, n : int) : bool =
            let mantissa, exponent = gridValue binary64Layout (snd (doubleSignAndMagnitude x))
            let exact = BigInteger.Pow (mantissa, n), exponent * n
            let answer = pawPrintPow x (float n)
            let below, above = signedNeighbours binary64Layout answer

            [ yield answer ; yield! Option.toList below ; yield! Option.toList above ]
            |> List.forall (fun candidate ->
                isCorrectlyRoundedPow binary64Layout x (float n) candidate = isCorrectlyRoundedIn
                    binary64Layout
                    exact
                    candidate
            )

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genCase) property)

    /// PawPrint's `powSingle x y`, as a sign and a magnitude bit pattern.
    let private pawPrintPowSingle (x : float32) (y : float32) : bool * BigInteger =
        singleSignAndMagnitude (DeterministicMath.powSingle x y)

    let private singleOfBits (bits : int64) : float32 =
        BitConverter.UInt32BitsToSingle (uint32 bits)

    /// Strictly positive finite float32 bases: uniform over the bit patterns; powers of two, where the logarithm is an
    /// integer; within 2^-7 of 1, by a bit length drawn uniformly, where a huge exponent stays in range; subnormals, by
    /// bit length; and short odd significands, which have exact powers.
    let private genPowSingleBase : Gen<float32> =
        Gen.frequency
            [
                3, Gen.choose64 (1L, 0x7F7F_FFFFL) |> Gen.map singleOfBits
                2, Gen.choose (-149, 127) |> Gen.map (fun a -> asSingle (Math.ScaleB (1.0, a)))
                2,
                gen {
                    let! bits = Gen.choose (1, 16)
                    let! k = genOfBitLength bits
                    let! up = Gen.elements [ true ; false ]
                    return singleOfBits (0x3F80_0000L + (if up then k else -k))
                }
                1, Gen.choose (1, 23) |> Gen.bind genOfBitLength |> Gen.map singleOfBits
                2,
                gen {
                    let! bits = Gen.choose (1, 24)
                    let! m = genOfBitLength bits
                    let! e = Gen.choose (-149, 128 - bits)
                    return asSingle (Math.ScaleB (float (m ||| 1L), e))
                }
            ]

    /// Finite non-zero float32 exponents for the base `x`: mostly one that puts `x^y` near a binary exponent drawn
    /// uniformly from far below binary32's subnormals to far above its overflow, with its low bits scrambled; small
    /// integers, which `pow` computes exactly; integers past 1024, which it does not; `p / 2^k` for small `p` and `k`,
    /// where `exactPowerOfRoot` looks; and uniform bit patterns.
    let private genPowSingleExponent (x : float32) : Gen<float32> =
        let inRange =
            gen {
                let! t = Gen.choose (-20000, 17000) |> Gen.map (fun i -> float i / 100.0)
                let! scramble = Gen.choose (0, 255)
                let log2X = Math.Log2 (float x)
                let y = if log2X = 0.0 then float32 t else float32 (t / log2X)
                return BitConverter.UInt32BitsToSingle (BitConverter.SingleToUInt32Bits y ^^^ uint32 scramble)
            }

        Gen.frequency
            [
                4, inRange
                2, Gen.choose (-20, 20) |> Gen.map float32
                1,
                gen {
                    let! magnitude = Gen.choose (1025, 1 <<< 24)
                    let! negative = Gen.elements [ true ; false ]
                    return float32 (if negative then -magnitude else magnitude)
                }
                2,
                gen {
                    let! k = Gen.choose (1, 6)
                    let! p = Gen.choose (-32, 31) |> Gen.map (fun i -> 2 * i + 1)
                    return float32 p / float32 (1 <<< k)
                }
                1, Gen.choose64 (0L, 0xFFFF_FFFFL) |> Gen.map singleOfBits
            ]
        |> Gen.filter (fun y -> Single.IsFinite y && y <> 0.0f)

    /// `(x, y)` with `x` finite and non-zero and `y` finite and non-zero, and `x` negative only for an integer `y`.
    let private genPowSingleArgument : Gen<float32 * float32> =
        gen {
            let! x = genPowSingleBase
            let! y = genPowSingleExponent x
            let! negate = Gen.frequency [ 3, Gen.constant false ; 1, Gen.constant true ]
            let isInteger, _ = singleIntegerParity y
            return (if negate && isInteger then -x else x), y
        }

    [<RequireQualifiedAccess>]
    type private PowSingleRegion =
        | SmallIntegerExponent
        | NegativeIntegerExponent
        | LargeIntegerExponent
        | RootExponent
        | OtherExponent
        | PowerOfTwoBase
        | NearOneBase
        | SubnormalBase
        | NegativeBase
        | NormalResult
        | SubnormalResult
        | Overflow
        | Underflow

    /// The regions of an argument of `genPowSingleArgument`. The result's region is from the host's double `pow`: it
    /// only classifies, and never judges an answer.
    let private classifyPowSingleArgument (x : float32, y : float32) : PowSingleRegion list =
        let isInteger, _ = singleIntegerParity y
        let magnitude = abs x
        let result = abs (Math.Pow (float magnitude, float y))

        [
            if isInteger && y > 0.0f && y <= 1024.0f then
                PowSingleRegion.SmallIntegerExponent
            elif isInteger && y < 0.0f then
                PowSingleRegion.NegativeIntegerExponent
            elif isInteger then
                PowSingleRegion.LargeIntegerExponent
            elif float32 (round (float y * 64.0)) = y * 64.0f && abs y <= 64.0f then
                PowSingleRegion.RootExponent
            else
                PowSingleRegion.OtherExponent

            if
                BitConverter.SingleToUInt32Bits magnitude &&& 0x007F_FFFFu = 0u
                && BitConverter.SingleToUInt32Bits magnitude >= 0x0080_0000u
            then
                PowSingleRegion.PowerOfTwoBase
            if abs (float magnitude - 1.0) <= 1.0 / 128.0 then
                PowSingleRegion.NearOneBase
            if BitConverter.SingleToUInt32Bits magnitude < 0x0080_0000u then
                PowSingleRegion.SubnormalBase
            if x < 0.0f then
                PowSingleRegion.NegativeBase

            if result >= Math.ScaleB (1.0, 128) then
                PowSingleRegion.Overflow
            elif result < Math.ScaleB (1.0, -150) then
                PowSingleRegion.Underflow
            elif result < Math.ScaleB (1.0, -126) then
                PowSingleRegion.SubnormalResult
            else
                PowSingleRegion.NormalResult
        ]

    [<Test>]
    let ``powSingle is correctly rounded`` () : unit =
        let property (cover : PowSingleRegion -> unit) (x : float32, y : float32) : bool =
            classifyPowSingleArgument (x, y) |> List.iter cover
            isCorrectlyRoundedPowSingle x y (pawPrintPowSingle x y)

        let coverage =
            CoverageSample.check roundingConfig (Arb.fromGen genPowSingleArgument) property

        requireCoverage
            coverage
            [
                PowSingleRegion.SmallIntegerExponent, 100
                PowSingleRegion.NegativeIntegerExponent, 100
                PowSingleRegion.LargeIntegerExponent, 50
                PowSingleRegion.RootExponent, 100
                PowSingleRegion.OtherExponent, 300
                PowSingleRegion.PowerOfTwoBase, 100
                PowSingleRegion.NearOneBase, 100
                PowSingleRegion.SubnormalBase, 50
                PowSingleRegion.NegativeBase, 100
                PowSingleRegion.NormalResult, 300
                PowSingleRegion.SubnormalResult, 40
                PowSingleRegion.Overflow, 100
                PowSingleRegion.Underflow, 100
            ]

    [<Test>]
    let ``the powSingle oracle rejects the neighbours of the right answer`` () : unit =
        // `isCorrectlyRoundedPowSingle` is what every other powSingle test leans on, so check it is not vacuous: of a
        // correctly rounded answer, the patterns either side of it in the order of the reals, and its negation, it
        // accepts exactly the answer.
        let property (x : float32, y : float32) : bool =
            let answer = pawPrintPowSingle x y
            let below, above = signedNeighbours binary32Layout answer

            let wrong =
                [
                    yield! Option.toList below
                    yield! Option.toList above
                    yield not (fst answer), snd answer
                ]

            isCorrectlyRoundedPowSingle x y answer
            && wrong |> List.forall (fun wrong -> not (isCorrectlyRoundedPowSingle x y wrong))

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genPowSingleArgument) property)

    [<Test>]
    let ``powSingle differs from pow narrowed only where pow's double is a binary32 midpoint`` () : unit =
        // `pow` is correctly rounded to binary64, so narrowing its answer rounds twice, and that differs from rounding
        // once only where the double is exactly a binary32 midpoint, and there by one ulp.
        let property (x : float32, y : float32) : bool =
            let single = pawPrintPowSingle x y
            let double = DeterministicMath.pow (float x) (float y)
            let narrowed = singleSignAndMagnitude (DeterministicMath.narrowDouble double)

            if single = narrowed then
                true
            else
                let magnitude = abs double
                let mantissa, exponent = DeterministicMath.decompose magnitude
                // A binary32 midpoint is a 25-bit odd significand at a normal scale, or an odd multiple of 2^-150.
                let zeros = int (BigInteger.TrailingZeroCount mantissa)
                let odd, oddExponent = mantissa >>> zeros, exponent + zeros
                let bits = int (odd.GetBitLength ())

                let isMidpoint =
                    (bits = 25 && oddExponent + 24 >= -126) || (oddExponent = -150 && bits <= 24)

                isMidpoint
                && BigInteger.Abs (orderedPattern single - orderedPattern narrowed) = BigInteger.One

        Check.One (roundingConfig, Prop.forAll (Arb.fromGen genPowSingleArgument) property)

    /// Pairs, as (x bits, y bits, the bits of `x^y` correctly rounded to binary32), at which narrowing `pow`'s correctly
    /// rounded double rounds the wrong way: that double is exactly a binary32 midpoint, which narrowing rounds to its
    /// even neighbour, and `x^y`, not on it, is on the side of the odd one.
    let private powSingleDoubleRoundingWitnesses : (uint32 * uint32 * uint32) list =
        // Every such pair found by the searches recorded in `DeterministicMath.powSingle`, with MPFR's answer.
        [
            0x0000_0010u, 0x330F_E95Cu, 0x3F7F_FFC7u
            0x0000_0010u, 0xB817_2FB8u, 0x3F80_76EDu
            0x0000_0040u, 0x3CDC_DC51u, 0x3D8D_7FABu
            0x0000_0400u, 0xB79E_B11Eu, 0x3F80_3BC7u
            0x0000_4000u, 0xB61C_BBFFu, 0x3F80_0729u
            0x0001_0000u, 0xB842_43B2u, 0x3F80_8C37u
            0x0004_0000u, 0x3CF1_1795u, 0x3D8D_7FABu
            0x0040_0000u, 0xB7AD_AFB6u, 0x3F80_3BC7u
            0x0300_0000u, 0x3C89_6B2Fu, 0x3E7A_C6B1u
            0x036B_7BA5u, 0x3F2A_7E97u, 0x1780_0A03u
            0x0394_AB5Cu, 0x3F04_E928u, 0x2060_714Fu
            0x0400_0000u, 0xB114_F931u, 0x3F80_0001u
            0x04A8_3545u, 0x3DE9_59F3u, 0x38C1_FE05u
            0x0652_11D0u, 0x3ED6_A3DBu, 0x2788_3021u
            0x0700_0000u, 0xBC25_F6A2u, 0x400D_7FABu
            0x0C00_0000u, 0xB21D_C59Fu, 0x3F80_0005u
            0x0E00_0000u, 0x31FD_AE65u, 0x3F7F_FFF7u
            0x0E00_0000u, 0xB5C4_A9B8u, 0x3F80_034Bu
            0x0F00_0000u, 0xB198_4D0Du, 0x3F80_0003u
            0x0F2E_3C25u, 0x3DA2_E5FAu, 0x3B9F_C8E9u
            0x0FD2_4D74u, 0xBE9C_4240u, 0x4E07_4A1Fu
            0x1000_0000u, 0xB7E8_30F6u, 0x3F80_3BC7u
            0x1100_0000u, 0x2FFE_299Cu, 0x3F7F_FFFFu
            0x1100_0000u, 0x3CA3_6E4Bu, 0x3E8D_7FABu
            0x1300_0000u, 0xB278_FC82u, 0x3F80_0007u
            0x1300_0000u, 0xB66D_7BDCu, 0x3F80_0727u
            0x1400_0000u, 0x336F_DA44u, 0x3F7F_FFC7u
            0x1500_0000u, 0xBADF_0BD0u, 0x3F8D_7FABu
            0x1600_0000u, 0xB399_842Fu, 0x3F80_0023u
            0x16C1_D7DDu, 0x3CC8_4463u, 0x3E80_E427u
            0x1700_0000u, 0x3CBB_A48Fu, 0x3E8D_7FABu
            0x1700_0000u, 0xB5F0_5DA8u, 0x3F80_034Bu
            0x1786_5F4Fu, 0x3F84_E66Eu, 0x1600_E88Fu
            0x186B_7B44u, 0xBFA9_DC0Cu, 0x734B_6433u
            0x1900_0000u, 0x3CD7_F193u, 0x3E7A_C6B1u
            0x1E24_85E3u, 0xBF9E_41B9u, 0x68A7_B3BDu
            0x1E4D_0F5Au, 0xBFC4_2656u, 0x7246_1F05u
            0x1F00_0000u, 0xB92A_4EF0u, 0x3F80_F0ABu
            0x2000_0000u, 0x37E6_F0FCu, 0x3F7F_B143u
            0x2100_0000u, 0xBB1B_66A8u, 0x3F8D_7FABu
            0x253F_5BEEu, 0x3F35_3B15u, 0x2CED_3FEBu
            0x2657_4058u, 0x3DF4_8943u, 0x3C80_004Du
            0x28B0_350Au, 0xC026_912Du, 0x7AB7_8A81u
            0x2900_0000u, 0x33E7_DB86u, 0x3F7F_FFC7u
            0x2B00_0000u, 0x3B0F_45D1u, 0x3F70_943Bu
            0x2BC0_7440u, 0xBFD0_15DAu, 0x5F86_6167u
            0x2C00_0000u, 0x3097_851Du, 0x3F7F_FFFFu
            0x2D00_0000u, 0xB11F_B5D2u, 0x3F80_0001u
            0x2D5B_397Au, 0xBFCA_AFF1u, 0x5C24_498Fu
            0x2F00_0000u, 0xB693_7F4Au, 0x3F80_034Bu
            0x2F2C_DA28u, 0xBF56_99D1u, 0x4D1D_986Fu
            0x3000_0000u, 0x30BE_9F35u, 0x3F7F_FFFFu
            0x30C6_D1D0u, 0x3FC2_FAD5u, 0x291A_46ADu
            0x3100_0000u, 0x3433_E3B3u, 0x3F7F_FFC7u
            0x3100_0000u, 0xB93C_FBA6u, 0x3F80_76EDu
            0x3200_0000u, 0xB6B4_463Eu, 0x3F80_034Bu
            0x3500_0000u, 0x38AD_34BDu, 0x3F7F_B143u
            0x3700_0000u, 0xBC0B_6762u, 0x3F8D_7FABu
            0x385C_9CE8u, 0x40B5_9A9Au, 0x1720_ED23u
            0x3900_0000u, 0xBA54_E2ACu, 0x3F80_F0ABu
            0x3A00_0000u, 0xB75D_3EEFu, 0x3F80_034Bu
            0x3C00_0000u, 0xB9DE_6A88u, 0x3F80_4385u
            0x3D00_0000u, 0xBB0A_6023u, 0x3F80_F0ABu
            0x3D00_0000u, 0xBCEC_FC8Du, 0x3F8D_7FABu
            0x3EB8_888Du, 0xC297_FB77u, 0x776B_61B9u
            0x3F00_0000u, 0x3CF3_A937u, 0x3F7A_C6B1u
            0x3F00_0000u, 0xBB42_9D37u, 0x3F80_4385u
            0x3F7F_F951u, 0xC90F_1375u, 0x6A96_05E1u
            0x3F7F_FEAAu, 0x4A43_AA27u, 0x1052_E7B1u
            0x3F80_022Du, 0xC895_0BCDu, 0x30D8_C7E9u
            0x3F80_039Cu, 0xC85C_DFC2u, 0x2D85_70EFu
            0x3F80_0453u, 0xC8C8_E85Eu, 0x184B_9B61u
            0x4016_BAE9u, 0xC26A_4558u, 0x1B44_CDBFu
            0x423F_21D3u, 0xC196_6423u, 0x0B0C_3D43u
            0x4513_D409u, 0x408D_8F99u, 0x583F_7029u
            0x45E2_6327u, 0xBF2F_4ACCu, 0x3B15_12E1u
            0x4833_8F53u, 0x40D1_4A11u, 0x78A6_6C63u
            0x4B54_1D80u, 0xC04F_16A2u, 0x1915_0DDDu
            0x4BDA_7EA0u, 0xBEEE_5057u, 0x39B1_4A09u
            0x4D99_316Cu, 0x4081_908Cu, 0x78AB_1571u
            0x4E9C_1568u, 0xBE3D_ADF0u, 0x3CA7_BA3Fu
            0x583F_11AAu, 0x3EDA_8521u, 0x4A0E_FC19u
            0x602B_BE59u, 0x3EB0_A1E2u, 0x4ABE_1065u
            0x61ED_3ED2u, 0x3F84_8D99u, 0x6322_19C3u
            0x6595_1427u, 0xBF9D_2B8Du, 0x10AA_181Fu
            0x66C7_2ABCu, 0x3E7D_67BEu, 0x4930_17D7u
            0x6CE8_ADA4u, 0xBF8C_6499u, 0x0DA2_138Du
            0x6FA2_38E6u, 0x3ECF_E616u, 0x530B_15AFu
            0x7094_1255u, 0x3DD7_697Bu, 0x44A0_E325u
            0x7283_3E50u, 0x3F97_992Eu, 0x7BE6_5A33u
            0x73D0_2DAAu, 0xBF43_C6BCu, 0x1773_C067u
            0x77DB_3E86u, 0xBE01_9274u, 0x3854_4735u
        ]

    [<Test>]
    let ``powSingle is correctly rounded where narrowing pow's double is not`` () : unit =
        powSingleDoubleRoundingWitnesses
        |> List.iter (fun (xBits, yBits, expected) ->
            let x = BitConverter.UInt32BitsToSingle xBits
            let y = BitConverter.UInt32BitsToSingle yBits
            let context = $"x bits %08x{xBits}, y bits %08x{yBits}"

            let narrowed =
                BitConverter.SingleToUInt32Bits (
                    DeterministicMath.narrowDouble (DeterministicMath.pow (float x) (float y))
                )

            if narrowed = expected then
                failwith $"%s{context}: narrowing pow's double gives the right answer, so the row pins nothing"

            if
                not (
                    isCorrectlyRoundedPowSingle x y (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expected))
                )
            then
                failwith $"%s{context}: the oracle rejects the tabulated %08x{expected}"

            BitConverter.SingleToUInt32Bits (DeterministicMath.powSingle x y)
            |> shouldEqual expected
        )

    /// The pairs, as (x bits, y bits, the bits of `x^y` correctly rounded to binary32), at which the searches recorded in
    /// `DeterministicMath.powSingle` found `x^y` nearest a binary32 midpoint without being on one.
    let private powSingleNearestMisses : (uint32 * uint32 * uint32) list =
        // MPFR's answers; each `x^y` is within 2^-32 binary32 ulp of a midpoint, the first within 2^-37.35.
        [
            0x6CE8_ADA4u, 0xBF8C_6499u, 0x0DA2_138Du
            0x0E82_4760u, 0xBF8C_B442u, 0x754F_BCB8u
            0x2086_A88Cu, 0x3F03_3589u, 0x2F99_4ED2u
            0x3F00_0000u, 0x352D_1F9Au, 0x3F7F_FFF8u
            0x3A00_0000u, 0x337B_D0E0u, 0x3F7F_FFF8u
            0x2200_0000u, 0x323B_CB80u, 0x3F7F_FFF8u
            0x0F2E_3C25u, 0x3DA2_E5FAu, 0x3B9F_C8E9u
            0x2BC0_7440u, 0xBFD0_15DAu, 0x5F86_6167u
            0x77DB_3E86u, 0xBE01_9274u, 0x3854_4735u
            0x186B_7B44u, 0xBFA9_DC0Cu, 0x734B_6433u
            0x1000_0000u, 0xB7E8_30F6u, 0x3F80_3BC7u
            0x0040_0000u, 0xB7AD_AFB6u, 0x3F80_3BC7u
            0x0000_0400u, 0xB79E_B11Eu, 0x3F80_3BC7u
            0x3000_0000u, 0x30BE_9F35u, 0x3F7F_FFFFu
            0x2C00_0000u, 0x3097_851Du, 0x3F7F_FFFFu
            0x1100_0000u, 0x2FFE_299Cu, 0x3F7F_FFFFu
            0x665E_6B09u, 0xBF96_B1FFu, 0x11A9_F0FCu
            0x2F2C_DA28u, 0xBF56_99D1u, 0x4D1D_986Fu
            0x7283_3E50u, 0x3F97_992Eu, 0x7BE6_5A33u
            0x2D5B_397Au, 0xBFCA_AFF1u, 0x5C24_498Fu
            0x7BA8_BC43u, 0xBF18_07AEu, 0x1BB4_EBA0u
            0x3F80_0ED7u, 0xC855_7CF3u, 0x0000_0049u
            0x3F80_0453u, 0xC8C8_E85Eu, 0x184B_9B61u
            0x3F00_0000u, 0x3CF3_A937u, 0x3F7A_C6B1u
            0x1900_0000u, 0x3CD7_F193u, 0x3E7A_C6B1u
            0x0300_0000u, 0x3C89_6B2Fu, 0x3E7A_C6B1u
            0x0300_0000u, 0xB7DB_2FB9u, 0x3F80_47E4u
            0x3100_0000u, 0xB93C_FBA6u, 0x3F80_76EDu
            0x0000_0010u, 0xB817_2FB8u, 0x3F80_76EDu
            0x4E9C_1568u, 0xBE3D_ADF0u, 0x3CA7_BA3Fu
            0x0001_0000u, 0xB842_43B2u, 0x3F80_8C37u
            0x1600_0000u, 0x3131_FD87u, 0x3F7F_FFFEu
            0x6DF8_D9FDu, 0xBFC0_0000u, 0x0000_02F4u
            0x7692_3B48u, 0xBE0E_A555u, 0x37C8_D8F0u
            0x1296_BC86u, 0x3EB6_3CEEu, 0x2F84_8206u
            0x0FD2_4D74u, 0xBE9C_4240u, 0x4E07_4A1Fu
            0x2B00_0000u, 0xB68E_EC79u, 0x3F80_03F8u
            0x3A24_2CA5u, 0x40D6_2594u, 0x1BDD_551Cu
            0x0000_0040u, 0x39A4_71CFu, 0x3F78_29E0u
            0x4E22_42ECu, 0x406A_A65Bu, 0x753F_5FFEu
            0x7AC2_DD27u, 0xBF50_D30Eu, 0x0F18_42B2u
        ]

    [<Test>]
    let ``powSingle is correctly rounded at the nearest misses of a binary32 midpoint found`` () : unit =
        powSingleNearestMisses
        |> List.iter (fun (xBits, yBits, expected) ->
            let x = BitConverter.UInt32BitsToSingle xBits
            let y = BitConverter.UInt32BitsToSingle yBits

            if
                not (
                    isCorrectlyRoundedPowSingle x y (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expected))
                )
            then
                failwith $"x bits %08x{xBits}, y bits %08x{yBits}: the oracle rejects the tabulated %08x{expected}"

            BitConverter.SingleToUInt32Bits (DeterministicMath.powSingle x y)
            |> shouldEqual expected
        )

    [<Test>]
    let ``powSingle is monotone in each argument`` () : unit =
        // Correct rounding of a monotone function is monotone: for a positive base above 1 `x^y` increases in `y`, and
        // below 1 decreases; for a positive exponent it increases in a positive base, and for a negative one decreases.
        let property (x : float32, y : float32) : bool =
            let x = abs x
            let at (x : float32) (y : float32) = orderedPattern (pawPrintPowSingle x y)
            let nextY = MathF.BitIncrement y
            let nextX = MathF.BitIncrement x

            let inY =
                not (Single.IsFinite nextY)
                || nextY = 0.0f
                || (if x > 1.0f then at x y <= at x nextY
                    elif x < 1.0f then at x y >= at x nextY
                    else at x y = at x nextY)

            let inX =
                not (Single.IsFinite nextX)
                || (if y > 0.0f then
                        at x y <= at nextX y
                    else
                        at x y >= at nextX y)

            inY && inX

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genPowSingleArgument) property)

    [<RequireQualifiedAccess>]
    type private SingleMidpointClass =
        /// `y = p / 2^k` not an integer, `x = r^(2^k) 2^(2^k e)` with `r` odd and at least 3, and `r^p 2^(p e)` an odd
        /// 25-bit significand at a normal scale.
        | NonIntegerNormal
        /// As `NonIntegerNormal`, but `r^p 2^(p e)` an odd multiple of 2^-150.
        | NonIntegerSubnormal
        /// `y = n >= 2` an integer, `x = X 2^e` with `X` odd and at least 3, and `X^n 2^(n e)` an odd 25-bit significand
        /// at a normal scale.
        | IntegerNormal
        /// As `IntegerNormal`, but `X^n 2^(n e)` an odd multiple of 2^-150.
        | IntegerSubnormal
        /// `x = 2^a` and `a y = -150`, so that `x^y` is 2^-150, half the smallest subnormal.
        | PowerOfTwo
        /// A negative base with an odd integer exponent, from `IntegerNormal`, `IntegerSubnormal` or `PowerOfTwo`.
        | NegativeOddInteger
        /// A negative base with an even integer exponent, from `IntegerNormal`, `IntegerSubnormal` or `PowerOfTwo`.
        | NegativeEvenInteger

    /// A float32 pair whose exact power `x^y` is the signed dyadic `Value`.
    type private ExactSinglePower =
        {
            X : float32
            Y : float32
            Value : BigInteger * int
            Class : SingleMidpointClass
        }

    /// Whether `m * 2^e`, for a positive odd `m`, is a float32.
    let private isSingleValue (m : BigInteger) (e : int) : bool =
        let bits = int (m.GetBitLength ())
        bits <= 24 && e >= -149 && bits + e <= 128

    /// Whether `c * 2^ce`, for a positive odd `c`, is exactly a binary32 midpoint: an odd 25-bit significand at a
    /// normal scale, or an odd multiple of 2^-150, half the subnormals' ulp. Which of the two, if either.
    let private singleMidpointKind (c : BigInteger) (ce : int) : bool option =
        let bits = int (c.GetBitLength ())

        if bits = 25 && ce + 24 >= -126 && ce + 24 <= 127 then
            Some true
        elif ce = -150 && bits <= 24 then
            Some false
        else
            None

    /// Every float32 pair whose exact `x^y` is a binary32 midpoint, at every scale. With `x = X 2^a` and `X` odd, `x^y`
    /// for `y = p / 2^k` in lowest terms is a dyadic rational only when `X = r^(2^k)` and, for `r >= 3`, `p > 0`; its
    /// odd part is then `r^p`, which a midpoint keeps to 25 bits. So for `r >= 3` the enumeration needs only `k` with
    /// `3^(2^k) < 2^24`, which is `k <= 3`, and `p` with `r^p < 2^25`, which is `p <= 15`; and for `r = 1`, `x` is a
    /// power of two and `x^y` one too, a midpoint only at 2^-150. The loops below run past those bounds and find
    /// nothing there. A negative base has a real power only at an integer exponent, and its power is then a midpoint
    /// exactly where its magnitude's is.
    let private binary32ExactMidpoints : Lazy<ExactSinglePower list> =
        lazy
            [
                // Non-integer y.
                for k in 1..6 do
                    let twoK = 1 <<< k
                    let mutable r = BigInteger 3

                    while BigInteger.Pow(r, twoK).GetBitLength () <= 24L do
                        let rToTheTwoK = BigInteger.Pow (r, twoK)
                        let mutable p = 1

                        while BigInteger.Pow(r, p).GetBitLength () <= 25L do
                            let c = BigInteger.Pow (r, p)

                            for e in -200 .. 200 do
                                if isSingleValue rToTheTwoK (twoK * e) then
                                    match singleMidpointKind c (p * e) with
                                    | None -> ()
                                    | Some isNormal ->
                                        yield
                                            {
                                                X = asSingle (Math.ScaleB (float rToTheTwoK, twoK * e))
                                                Y = float32 p / float32 twoK
                                                Value = c, p * e
                                                Class =
                                                    if isNormal then
                                                        SingleMidpointClass.NonIntegerNormal
                                                    else
                                                        SingleMidpointClass.NonIntegerSubnormal
                                            }

                            p <- p + 2

                        r <- r + BigInteger 2

                // Integer y.
                for n in 2..200 do
                    let mutable x = BigInteger 3

                    while BigInteger.Pow(x, n).GetBitLength () <= 25L do
                        let c = BigInteger.Pow (x, n)

                        for e in -200 .. 200 do
                            if isSingleValue x e then
                                match singleMidpointKind c (n * e) with
                                | None -> ()
                                | Some isNormal ->
                                    let value = asSingle (Math.ScaleB (float x, e))

                                    yield
                                        {
                                            X = value
                                            Y = float32 n
                                            Value = c, n * e
                                            Class =
                                                if isNormal then
                                                    SingleMidpointClass.IntegerNormal
                                                else
                                                    SingleMidpointClass.IntegerSubnormal
                                        }

                                    if n % 2 = 1 then
                                        yield
                                            {
                                                X = -value
                                                Y = float32 n
                                                Value = -c, n * e
                                                Class = SingleMidpointClass.NegativeOddInteger
                                            }
                                    else
                                        yield
                                            {
                                                X = -value
                                                Y = float32 n
                                                Value = c, n * e
                                                Class = SingleMidpointClass.NegativeEvenInteger
                                            }

                        x <- x + BigInteger 2

                // Powers of two: y = -150 / a is a dyadic rational exactly when the odd part of a divides 150.
                for a in -149 .. 127 do
                    let mutable oddPart = abs a

                    while oddPart > 0 && oddPart % 2 = 0 do
                        oddPart <- oddPart / 2

                    if a <> 0 && 150 % oddPart = 0 then
                        let y = asSingle (-150.0 / float a)
                        let x = asSingle (Math.ScaleB (1.0, a))

                        yield
                            {
                                X = x
                                Y = y
                                Value = BigInteger.One, -150
                                Class = SingleMidpointClass.PowerOfTwo
                            }

                        match singleIntegerParity y with
                        | _, true ->
                            yield
                                {
                                    X = -x
                                    Y = y
                                    Value = BigInteger.MinusOne, -150
                                    Class = SingleMidpointClass.NegativeOddInteger
                                }
                        | true, false ->
                            yield
                                {
                                    X = -x
                                    Y = y
                                    Value = BigInteger.One, -150
                                    Class = SingleMidpointClass.NegativeEvenInteger
                                }
                        | false, _ -> ()
            ]

    [<Test>]
    let ``powSingle rounds every exact binary32 midpoint to even`` () : unit =
        let cases = binary32ExactMidpoints.Force ()

        // An independent C enumeration of the same set found these counts, and MPFR confirmed every pair a midpoint.
        // Pinning them keeps the enumeration from shrinking unseen.
        cases
        |> List.countBy (fun case -> case.Class)
        |> List.sortBy (fun (c, _) -> sprintf "%A" c)
        |> shouldEqual (
            [
                SingleMidpointClass.IntegerNormal, 111060
                SingleMidpointClass.IntegerSubnormal, 2197
                SingleMidpointClass.NegativeOddInteger, 3094
                SingleMidpointClass.NegativeEvenInteger, 110185
                SingleMidpointClass.NonIntegerNormal, 3081
                SingleMidpointClass.NonIntegerSubnormal, 156
                SingleMidpointClass.PowerOfTwo, 53
            ]
            |> List.sortBy (fun (c, _) -> sprintf "%A" c)
        )

        cases
        |> List.choose (fun case ->
            let result = DeterministicMath.powSingle case.X case.Y

            if isCorrectlyRoundedIn binary32Layout case.Value (singleSignAndMagnitude result) then
                None
            else
                Some
                    $"powSingle(%.9g{case.X}, %.9g{case.Y}) (bits %08x{BitConverter.SingleToUInt32Bits case.X}, %08x{BitConverter.SingleToUInt32Bits case.Y}) = bits %08x{BitConverter.SingleToUInt32Bits result}, but the exact value is %O{fst case.Value} * 2^%d{snd case.Value}"
        )
        |> reportSomeFailures cases.Length

    [<Test>]
    let ``the powSingle oracle agrees with the exact value at every exact binary32 midpoint`` () : unit =
        // The oracle decides ties exactly, in integers, at every pair where one can arise; check that it does so on a
        // sample of the pairs where one does, both answering the even neighbour and rejecting the odd one.
        let cases = binary32ExactMidpoints.Force () |> Array.ofList

        let property (index : int) : bool =
            let case = cases.[index]
            let isNegative = (fst case.Value).Sign < 0
            let n, e = BigInteger.Abs (fst case.Value), snd case.Value
            // The neighbours of the midpoint `n 2^e`, as binary32 patterns: the even one is the answer.
            let lower = DeterministicMath.roundToSingle (n - BigInteger.One) e
            let upper = DeterministicMath.roundToSingle (n + BigInteger.One) e
            let lowerBits = BigInteger (BitConverter.SingleToUInt32Bits lower)
            let upperBits = BigInteger (BitConverter.SingleToUInt32Bits upper)

            let even, odd =
                if lowerBits.IsEven then
                    lowerBits, upperBits
                else
                    upperBits, lowerBits

            upperBits - lowerBits = BigInteger.One
            && isCorrectlyRoundedPowSingle case.X case.Y (isNegative, even)
            && not (isCorrectlyRoundedPowSingle case.X case.Y (isNegative, odd))

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (Gen.choose (0, cases.Length - 1))) property)

    /// Whether `r^(2^k) * 2^(2^k e)` is a float32.
    let private isSingleBase (k : int) (root : BigInteger) (e : int) : bool =
        isSingleValue (BigInteger.Pow (root, 1 <<< k)) ((1 <<< k) * e)

    /// An odd `r` of a uniformly drawn bit length whose `2^k`-th power is under 2^24: `r = 1` alone from `k = 4` on,
    /// since `3^16 > 2^24`.
    let private genSingleRoot (k : int) : Gen<BigInteger> =
        let maxBits = 24 / (1 <<< k) + 1

        gen {
            let! bits = Gen.choose (1, maxBits)
            let! low = genBelowPowerOfTwo (max 0 (bits - 1))
            return (BigInteger.One <<< (bits - 1)) ||| low ||| BigInteger.One
        }
        |> Gen.filter (fun r -> BigInteger.Pow(r, 1 <<< k).GetBitLength () <= 24L)

    /// Exact powers of roots whose base is a float32, across `k` from 1 to 6 and odd `p` up to 41, with `e` drawn so that
    /// `x^y` lands near a uniformly drawn binary exponent from below binary32's subnormals to above its overflow, or, a
    /// quarter of the time, so that `x^y` is `r^p 2^-150`, a binary32 midpoint wherever `r^p` is small enough.
    let private genExactPowerCaseSingle : Gen<ExactPowerCase> =
        gen {
            let! k = Gen.choose (1, 6)
            let! root = genSingleRoot k
            let! aimAtTie = Gen.frequency [ 3, Gen.constant false ; 1, Gen.constant true ]

            // The odd p dividing 150, with e = -150 / p, put the lowest bit of r^p 2^(p e) at 2^-150.
            let! p =
                if aimAtTie then
                    Gen.elements [ 3 ; 5 ; 15 ; 25 ]
                else
                    Gen.choose (0, 20) |> Gen.map (fun i -> 2 * i + 1)

            let bits = int (BigInteger.Pow(root, p).GetBitLength ())
            let! target = Gen.choose (-170, 170)
            let! jitter = Gen.choose (-1, 1)

            let e =
                if aimAtTie then
                    -150 / p
                else
                    int (floor (float (target - bits) / float p)) + jitter
            // The e at which x is a float32, clamped to.
            let twoK = 1 <<< k
            let rootBits = int (BigInteger.Pow(root, twoK).GetBitLength ())
            let low = -(149 / twoK)
            let high = int (floor (float (128 - rootBits) / float twoK))

            return
                {
                    K = k
                    Root = root
                    P = p
                    E = max low (min high e)
                }
        }

    let private classifyExactPowerSingle (case : ExactPowerCase) : ExactPowerRegion list =
        let c, ce = exactPowerValue case
        let bits = int (c.GetBitLength ())
        let top = bits - 1 + ce

        let region =
            if top >= 128 then
                ExactPowerRegion.Overflow
            elif top < -150 then
                ExactPowerRegion.Underflow
            elif (singleMidpointKind c ce).IsSome then
                ExactPowerRegion.Midpoint
            elif bits <= 24 && ce >= -149 then
                ExactPowerRegion.Representable
            else
                ExactPowerRegion.Inexact

        [ region ; ExactPowerRegion.RootLevel case.K ]

    [<Test>]
    let ``powSingle is correctly rounded on exact powers of roots`` () : unit =
        let property (cover : ExactPowerRegion -> unit) (case : ExactPowerCase) : bool =
            classifyExactPowerSingle case |> List.iter cover
            let x = asSingle (exactPowerBase case)
            let y = asSingle (exactPowerExponent case)

            isCorrectlyRoundedIn binary32Layout (exactPowerValue case) (pawPrintPowSingle x y)

        let coverage =
            CoverageSample.check roundingConfig (Arb.fromGen genExactPowerCaseSingle) property

        requireCoverage
            coverage
            [
                ExactPowerRegion.Representable, 100
                ExactPowerRegion.Midpoint, 25
                ExactPowerRegion.Inexact, 100
                ExactPowerRegion.Overflow, 40
                ExactPowerRegion.Underflow, 40
                ExactPowerRegion.RootLevel 1, 100
                ExactPowerRegion.RootLevel 2, 100
                ExactPowerRegion.RootLevel 3, 100
                ExactPowerRegion.RootLevel 4, 100
                ExactPowerRegion.RootLevel 5, 100
                ExactPowerRegion.RootLevel 6, 100
            ]

    [<Test>]
    let ``powSingle of a negative base at a non-integer exponent is the positive quiet NaN`` () : unit =
        // C17 F.10.4.4: pow(x, y) for finite x < 0 and finite non-integer y is a domain error, however exact |x|^y is.
        let genNonInteger =
            Gen.oneof
                [
                    genExactPowerCaseSingle
                    |> Gen.map (fun case -> asSingle (exactPowerBase case), asSingle (exactPowerExponent case))
                    genPowSingleArgument
                ]
            |> Gen.filter (fun (_, y) -> not (fst (singleIntegerParity y)))

        let property (x : float32, y : float32) : bool =
            BitConverter.SingleToUInt32Bits (DeterministicMath.powSingle (-(abs x)) y) = 0x7FC0_0000u

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genNonInteger) property)

    /// The float32 with exactly these bits, a signalling NaN included.
    [<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
    let private singleOfBitsUnfolded (bits : uint32) : float32 =
        // Called with a constant, `UInt32BitsToSingle` is folded by the JIT in an optimised build, which quietens a
        // signalling NaN; behind a call it cannot inline, it is only a register move.
        BitConverter.UInt32BitsToSingle bits

    /// The IEEE 754-2019 / C17 F.10.4.4 `pow` special cases at binary32, and the ends of binary32's range, as (x, y,
    /// expected bits). Every row without a NaN in it is one every libm measured returns.
    let private powSingleSpecialCases : (float32 * float32 * uint32) list =
        let ofBits (bits : uint32) : float32 = singleOfBitsUnfolded bits
        let positiveNaN = 0x7FC0_0000u
        let one = 0x3F80_0000u
        let positiveZero = 0x0000_0000u
        let negativeZero = 0x8000_0000u
        let positiveInfinity = 0x7F80_0000u
        let negativeInfinity = 0xFF80_0000u
        // The largest odd integer float32, 2^24 - 1, and the smallest even one past it; every float32 from 2^24 up is
        // an even integer.
        let largestOdd = 16777215.0f
        let smallestEvenPast = 16777216.0f

        [
            // Anything to the zeroth power is 1, a quiet NaN included.
            nanf, 0.0f, one
            nanf, -0.0f, one
            ofBits 0x7FC0_0123u, 0.0f, one
            0.0f, 0.0f, one
            -0.0f, -0.0f, one
            infinityf, 0.0f, one
            -infinityf, -0.0f, one
            -3.5f, 0.0f, one
            // 1 to any power is 1, a quiet NaN included.
            1.0f, nanf, one
            1.0f, ofBits 0x7FC0_0123u, one
            1.0f, infinityf, one
            1.0f, -infinityf, one
            1.0f, Single.MaxValue, one
            // Otherwise a NaN propagates with its sign and payload, quieted. `Single.NaN` is the negative quiet NaN.
            nanf, 2.0f, 0xFFC0_0000u
            2.0f, nanf, 0xFFC0_0000u
            -1.0f, nanf, 0xFFC0_0000u
            ofBits 0x7FC0_0123u, 2.0f, 0x7FC0_0123u
            2.0f, ofBits 0x7FC0_0123u, 0x7FC0_0123u
            ofBits 0xFFC0_0123u, 2.0f, 0xFFC0_0123u
            ofBits 0x7F80_0123u, 2.0f, 0x7FC0_0123u
            2.0f, ofBits 0x7F80_0123u, 0x7FC0_0123u
            ofBits 0xFF80_0123u, 2.0f, 0xFFC0_0123u
            ofBits 0x7F80_0001u, 2.0f, 0x7FC0_0001u
            ofBits 0x7FBF_FFFFu, -0.5f, 0x7FFF_FFFFu
            // A negative NaN keeps its sign at an odd integer exponent too.
            ofBits 0xFFC0_0123u, 3.0f, 0xFFC0_0123u
            ofBits 0xFFC0_0123u, -1.0f, 0xFFC0_0123u
            // A *signalling* NaN beats the two overrides, which IEEE 754 clause 9.2.1 grants only against a quiet NaN.
            ofBits 0x7F80_0123u, 0.0f, 0x7FC0_0123u
            ofBits 0xFF80_0123u, -0.0f, 0xFFC0_0123u
            1.0f, ofBits 0x7F80_0123u, 0x7FC0_0123u
            // x^1 is no override: a signalling NaN comes back quieted there too, as a C library's `powf` returns it,
            // though .NET 11 on Arm returns `x` itself whenever `y` is 1, without calling `powf`.
            ofBits 0x7F80_0123u, 1.0f, 0x7FC0_0123u
            ofBits 0xFF80_0123u, 1.0f, 0xFFC0_0123u
            // Two NaNs: a signalling one first, then `x`.
            ofBits 0x7FC0_0123u, ofBits 0x7FC0_0456u, 0x7FC0_0123u
            ofBits 0x7F80_0123u, ofBits 0x7FC0_0456u, 0x7FC0_0123u
            ofBits 0x7F80_0123u, ofBits 0x7F80_0456u, 0x7FC0_0123u
            ofBits 0x7FC0_0123u, ofBits 0x7F80_0456u, 0x7FC0_0456u
            // A negative base with a non-integer exponent is a domain error, however exact its magnitude's power.
            -2.0f, 0.5f, positiveNaN
            -2.0f, 1.5f, positiveNaN
            -0.5f, -0.5f, positiveNaN
            -4.0f, 0.5f, positiveNaN
            -9.0f, 1.5f, positiveNaN
            -Single.Epsilon, 0.5f, positiveNaN
            Single.MinValue, 1.5f, positiveNaN
            -1.0f, 8388607.5f, positiveNaN
            // |x| = 1 with an infinite exponent is 1.
            -1.0f, infinityf, one
            -1.0f, -infinityf, one
            // Infinite exponents.
            0.5f, infinityf, positiveZero
            0.5f, -infinityf, positiveInfinity
            2.0f, infinityf, positiveInfinity
            2.0f, -infinityf, positiveZero
            -0.5f, infinityf, positiveZero
            -0.5f, -infinityf, positiveInfinity
            -2.0f, infinityf, positiveInfinity
            -2.0f, -infinityf, positiveZero
            ofBits 0x3F7F_FFFFu, infinityf, positiveZero
            ofBits 0x3F80_0001u, infinityf, positiveInfinity
            ofBits 0x3F7F_FFFFu, -infinityf, positiveInfinity
            ofBits 0x3F80_0001u, -infinityf, positiveZero
            0.0f, infinityf, positiveZero
            0.0f, -infinityf, positiveInfinity
            -0.0f, infinityf, positiveZero
            -0.0f, -infinityf, positiveInfinity
            // Zero bases: the sign survives only for an odd integer exponent.
            0.0f, 1.0f, positiveZero
            -0.0f, 1.0f, negativeZero
            -0.0f, 2.0f, positiveZero
            -0.0f, 3.0f, negativeZero
            -0.0f, 0.5f, positiveZero
            -0.0f, largestOdd, negativeZero
            -0.0f, smallestEvenPast, positiveZero
            -0.0f, Single.MaxValue, positiveZero
            0.0f, -1.0f, positiveInfinity
            -0.0f, -1.0f, negativeInfinity
            -0.0f, -2.0f, positiveInfinity
            -0.0f, -3.0f, negativeInfinity
            -0.0f, -0.5f, positiveInfinity
            -0.0f, -largestOdd, negativeInfinity
            -0.0f, -smallestEvenPast, positiveInfinity
            // Infinite bases, by the same rule.
            infinityf, 1.0f, positiveInfinity
            infinityf, -1.0f, positiveZero
            infinityf, 0.5f, positiveInfinity
            infinityf, -0.5f, positiveZero
            -infinityf, 1.0f, negativeInfinity
            -infinityf, 2.0f, positiveInfinity
            -infinityf, 3.0f, negativeInfinity
            -infinityf, 0.5f, positiveInfinity
            -infinityf, largestOdd, negativeInfinity
            -infinityf, -1.0f, negativeZero
            -infinityf, -2.0f, positiveZero
            -infinityf, -0.5f, positiveZero
            -infinityf, -largestOdd, negativeZero
            // Negative bases with integer exponents.
            -2.0f, 3.0f, 0xC100_0000u
            -2.0f, 2.0f, 0x4080_0000u
            -1.0f, largestOdd, 0xBF80_0000u
            -1.0f, smallestEvenPast, one
            -1.0f, -largestOdd, 0xBF80_0000u
            -1.0f, Single.MaxValue, one
            -2.0f, 127.0f, 0xFF00_0000u
            -2.0f, 128.0f, positiveInfinity
            -2.0f, 129.0f, negativeInfinity
            // The ends of binary32's range: 2^-150 is half the smallest subnormal, and ties to the even zero.
            2.0f, 127.0f, 0x7F00_0000u
            2.0f, 128.0f, positiveInfinity
            2.0f, -149.0f, 0x0000_0001u
            2.0f, -150.0f, positiveZero
            0.5f, 150.0f, positiveZero
            -2.0f, -149.0f, 0x8000_0001u
            -2.0f, -150.0f, positiveZero
            -0.5f, 149.0f, 0x8000_0001u
            -0.5f, 151.0f, negativeZero
            Single.MaxValue, 1.0f, 0x7F7F_FFFFu
            Single.MaxValue, 2.0f, positiveInfinity
            Single.Epsilon, 1.0f, 0x0000_0001u
            Single.Epsilon, 2.0f, positiveZero
            Single.Epsilon, -1.0f, positiveInfinity
            // Exact midpoints at 2^-150 from powers of two, at a non-integer exponent and with a negative base.
            ofBits 0x0D80_0000u, 1.5f, positiveZero
            ofBits 0x7180_0000u, -1.5f, positiveZero
            ofBits 0x1A00_0000u, 2.0f, positiveZero
            ofBits 0xA680_0000u, 3.0f, negativeZero
            // Exact powers of roots.
            4.0f, 0.5f, 0x4000_0000u
            9.0f, 1.5f, 0x41D8_0000u
            81.0f, 0.75f, 0x41D8_0000u
            0.25f, 1.5f, 0x3E00_0000u
            16777216.0f, 1.5f, 0x5180_0000u
            6561.0f, 0.125f, 0x4040_0000u
        ]

    [<Test>]
    let ``the powSingle special-case table holds its signalling NaNs as signalling`` () : unit =
        // A signalling NaN that arrives quieted turns a row about clause 9.2.1's overrides into one about a quiet NaN,
        // which other rows already cover, and the tests above would pass without testing it.
        let isSignalling (f : float32) : bool =
            let bits = BitConverter.SingleToUInt32Bits f

            bits &&& 0x7F80_0000u = 0x7F80_0000u
            && bits &&& 0x0040_0000u = 0u
            && bits &&& 0x007F_FFFFu <> 0u

        powSingleSpecialCases
        |> List.filter (fun (x, y, _) -> isSignalling x || isSignalling y)
        |> List.length
        |> shouldEqual 13

    [<Test>]
    let ``powSingle matches the special cases`` () : unit =
        powSingleSpecialCases
        |> List.choose (fun (x, y, expected) ->
            let actual = BitConverter.SingleToUInt32Bits (DeterministicMath.powSingle x y)

            if actual = expected then
                None
            else
                Some
                    $"powSingle(bits %08x{BitConverter.SingleToUInt32Bits x}, bits %08x{BitConverter.SingleToUInt32Bits y}): expected bits %08x{expected}, got %08x{actual}"
        )
        |> reportFailures

    [<Test>]
    let ``the powSingle special-case table agrees with the oracle wherever both arguments are finite and non-zero``
        ()
        : unit
        =
        powSingleSpecialCases
        |> List.filter (fun (x, y, _) ->
            Single.IsFinite x
            && Single.IsFinite y
            && x <> 0.0f
            && y <> 0.0f
            && (x > 0.0f || fst (singleIntegerParity y))
        )
        |> List.choose (fun (x, y, expected) ->
            if isCorrectlyRoundedPowSingle x y (singleSignAndMagnitude (BitConverter.UInt32BitsToSingle expected)) then
                None
            else
                Some
                    $"the oracle rejects powSingle(bits %08x{BitConverter.SingleToUInt32Bits x}, bits %08x{BitConverter.SingleToUInt32Bits y}) = bits %08x{expected}"
        )
        |> reportFailures

    [<Test>]
    let ``powSingle follows pow's NaN rules, keeping each NaN's sign and payload`` () : unit =
        // Stated as `pow` states them: a signalling NaN operand comes back quieted, `x`'s first; otherwise x^0 and 1^y
        // are 1, a quiet NaN included; otherwise a NaN operand comes back quieted, `x`'s first. The float32's own sign
        // and payload survive, and the quiet bit is the float32's.
        let isSignalling (bits : uint32) : bool =
            Single.IsNaN (BitConverter.UInt32BitsToSingle bits)
            && bits &&& 0x0040_0000u = 0u

        let isNaN (bits : uint32) : bool =
            Single.IsNaN (BitConverter.UInt32BitsToSingle bits)

        let expected (x : uint32) (y : uint32) : uint32 =
            if isSignalling x then x ||| 0x0040_0000u
            elif isSignalling y then y ||| 0x0040_0000u
            elif y &&& 0x7FFF_FFFFu = 0u then 0x3F80_0000u
            elif x = 0x3F80_0000u then 0x3F80_0000u
            elif isNaN x then x ||| 0x0040_0000u
            else y ||| 0x0040_0000u

        let genOperand =
            Gen.frequency
                [
                    4, genSingleNaNBits
                    1,
                    Gen.elements [ 0.0f ; -0.0f ; 1.0f ; -1.0f ; 2.0f ; 0.5f ; -3.0f ; infinityf ; -infinityf ]
                    |> Gen.map BitConverter.SingleToUInt32Bits
                    1, Gen.choose64 (0L, 0xFFFF_FFFFL) |> Gen.map uint32
                ]

        let property (x : uint32, y : uint32) : bool =
            not (isNaN x || isNaN y)
            || BitConverter.SingleToUInt32Bits (
                DeterministicMath.powSingle (BitConverter.UInt32BitsToSingle x) (BitConverter.UInt32BitsToSingle y)
            ) = expected x y

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (Gen.zip genOperand genOperand)) property)

    [<Test>]
    let ``powSingle is a pure function of its arguments`` () : unit =
        let property (x : uint32, y : uint32) : bool =
            let x = BitConverter.UInt32BitsToSingle x
            let y = BitConverter.UInt32BitsToSingle y

            BitConverter.SingleToUInt32Bits (DeterministicMath.powSingle x y) = BitConverter.SingleToUInt32Bits (
                DeterministicMath.powSingle x y
            )

        let anyBits = Gen.choose64 (0L, 0xFFFF_FFFFL) |> Gen.map uint32
        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (Gen.zip anyBits anyBits)) property)

    /// The rows of `powSingleSpecialCases` on which a host libm may answer other than PawPrint does, with the one other
    /// answer it may give, keyed on the bits of both arguments: every one a NaN's sign or payload, or a signalling NaN
    /// against an override. All measured, on glibc 2.40 and 2.44 on x86-64 and on macOS/Arm.
    let private powSingleHostAlternatives : Map<uint32 * uint32, uint32> =
        [
            // The payload of a *freshly generated* NaN is the hardware's: glibc on x86-64 gives the negative quiet NaN,
            // and macOS/Arm the positive one, which is PawPrint's.
            yield!
                powSingleSpecialCases
                |> List.filter (fun (x, y, expected) ->
                    expected = 0x7FC0_0000u && not (Single.IsNaN x) && not (Single.IsNaN y)
                )
                |> List.map (fun (x, y, _) ->
                    (BitConverter.SingleToUInt32Bits x, BitConverter.SingleToUInt32Bits y), 0xFFC0_0000u
                )
            // macOS/Arm's libm applies x^±0 = 1 and 1^y = 1 to a signalling NaN too, as its `pow` does.
            (0x7F80_0123u, 0x0000_0000u), 0x3F80_0000u
            (0xFF80_0123u, 0x8000_0000u), 0x3F80_0000u
            (0x3F80_0000u, 0x7F80_0123u), 0x3F80_0000u
            // glibc gives a negative NaN `x` at an odd integer `y` with its sign cleared.
            (0xFFC0_0123u, 0x4040_0000u), 0x7FC0_0123u
            (0xFFC0_0123u, 0xBF80_0000u), 0x7FC0_0123u
            (0xFF80_0123u, 0x3F80_0000u), 0x7FC0_0123u
            // Of two NaNs, glibc always gives `x`, quieted, and macOS/Arm's libm always `y`.
            (0x7FC0_0123u, 0x7FC0_0456u), 0x7FC0_0456u
            (0x7F80_0123u, 0x7FC0_0456u), 0x7FC0_0456u
            (0x7F80_0123u, 0x7F80_0456u), 0x7FC0_0456u
            (0x7FC0_0123u, 0x7F80_0456u), 0x7FC0_0123u
        ]
        |> Map.ofList

    [<Test>]
    let ``the host agrees about the powSingle special cases`` () : unit =
        powSingleSpecialCases
        |> List.map (fun (x, y, expected) ->
            (BitConverter.SingleToUInt32Bits x, BitConverter.SingleToUInt32Bits y),
            expected,
            BitConverter.SingleToUInt32Bits (MathF.Pow (x, y))
        )
        |> hostSpecialCaseFailuresOfPairs "MathF.Pow" powSingleHostAlternatives (sprintf "%08x")
        |> reportFailures

    [<Test>]
    let ``powSingle agrees with the host libm to within one ulp`` () : unit =
        // A sanity check rather than a specification: where the two disagree it is PawPrint that is right, as
        // `powSingle is correctly rounded` asserts.
        let property (x : float32, y : float32) : bool =
            BigInteger.Abs (
                orderedPattern (pawPrintPowSingle x y)
                - orderedPattern (singleSignAndMagnitude (MathF.Pow (x, y)))
            )
            <= BigInteger.One

        Check.One (roundingConfig, Prop.forAll (Arb.fromGen genPowSingleArgument) property)
