namespace WoofWare.PawPrint

open System
open System.Numerics

/// Host-independent implementations of the `System.Math` primitives that CoreCLR's JIT
/// lowers either to a call into the platform C library or to a machine instruction, rather
/// than executing as ordinary managed IL.
///
/// Most of them CoreCLR declares as `InternalCall`s with no IL body at all. `round` and
/// `truncate` are the exceptions: they have bodies, but neither body is a definition — one is a
/// managed emulation of the instruction the JIT emits, and the other only names an
/// `InternalCall` of its own. See their own comments.
///
/// The interpreter cannot forward these to the host's `System.Math`. `pow` and its
/// transcendental relatives are not correctly rounded and are not required to agree
/// bit-for-bit between libm implementations, so a run recorded on one machine could replay
/// differently on another — silently, and only in the last bit, which is the worst failure
/// mode this project has. Everything here is therefore computed in-tree, from integer
/// arithmetic only, and depends on nothing but its arguments. (`sqrt`, `ceiling`, `floor`,
/// `truncate` and `round` are exceptions to the *motivation* rather than to the rule: all five
/// are exactly specified, so the host would have agreed anyway. See their own comments for why
/// they are here.)
///
/// The strategy is to carry far more precision than a double needs and round once at the
/// end. Intermediate reals are held as `BigInteger` fixed-point values scaled by
/// 2^-`fractionBits`, giving roughly 200 bits of headroom below the 53 a double keeps.
/// The result is therefore the correctly rounded one unless the true value lies within
/// about 2^-200 of the midpoint between two doubles — see `pow` for when that can happen.
[<RequireQualifiedAccess>]
module DeterministicMath =

    /// Number of fractional bits in the fixed-point representation used throughout.
    /// Everything below needs about 130 of these (the error analysis in `pow`); the rest
    /// is slack, and costs only a little `BigInteger` work in an already slow interpreter.
    let internal fractionBits : int = 256

    /// The fixed-point representation of 1.0.
    let private scale : BigInteger = BigInteger.One <<< fractionBits

    /// Fixed-point multiply. Division rather than a right shift because `>>>` on
    /// `BigInteger` floors, which would leave a negative operand stuck at -1 forever
    /// instead of shrinking to zero, and the series below terminate on reaching zero.
    let private mulFixed (a : BigInteger) (b : BigInteger) : BigInteger = a * b / scale

    /// Fixed-point divide.
    let private divFixed (a : BigInteger) (b : BigInteger) : BigInteger = (a <<< fractionBits) / b

    /// The fixed-point value of `numerator / denominator`, for an exact integer ratio.
    let private ofRatio (numerator : BigInteger) (denominator : BigInteger) : BigInteger =
        (numerator <<< fractionBits) / denominator

    /// `sum over k >= 0 of first * ratio^k / (2k + 1)` in fixed point, for fixed-point `first` and
    /// `ratio`, with `ratio` in [0, 1): each power is truncated from the one before it, and each
    /// contribution truncated again, until the power reaches zero.
    let private oddReciprocalSeries (first : BigInteger) (ratio : BigInteger) : BigInteger =
        let mutable term = first
        let mutable acc = BigInteger.Zero
        let mutable k = 1

        while not term.IsZero do
            acc <- acc + term / BigInteger k
            term <- mulFixed term ratio
            k <- k + 2

        acc

    /// atanh of a fixed-point `s`, by its Taylor series `s + s^3/3 + s^5/5 + ...`. Callers keep
    /// |s| below (sqrt 2 - 1)/(sqrt 2 + 1) ≈ 0.172, so successive terms shrink by a factor of at
    /// least 34 and the loop runs about 50 times before the term underflows to zero.
    let private atanhOfFixed (s : BigInteger) : BigInteger = oddReciprocalSeries s (mulFixed s s)

    /// ln 2 = 2 * atanh(1/3), computed rather than transcribed so that there is no
    /// hand-copied constant to get wrong.
    let private lnTwo : BigInteger = BigInteger 2 * atanhOfFixed (scale / BigInteger 3)

    /// exp, by its Taylor series. Callers keep `u` in [0, ln 2), so this converges.
    let private expSmall (u : BigInteger) : BigInteger =
        let mutable term = scale
        let mutable acc = BigInteger.Zero
        let mutable k = 1

        while not term.IsZero do
            acc <- acc + term
            term <- mulFixed term u / BigInteger k
            k <- k + 1

        acc

    /// Split a finite `x` into an exact `(mantissa, exponent)` with
    /// `x = mantissa * 2^exponent`. The mantissa carries the sign.
    let internal decompose (x : float) : BigInteger * int =
        let bits = BitConverter.DoubleToUInt64Bits x
        let biasedExponent = int ((bits >>> 52) &&& 0x7FFUL)
        let fraction = bits &&& 0xF_FFFF_FFFF_FFFFUL

        let magnitude, exponent =
            if biasedExponent = 0 then
                // Subnormal (or zero): no implicit leading bit, and a fixed exponent.
                BigInteger fraction, -1074
            else
                // Normal: restore the implicit leading bit. The value is
                // (2^52 + fraction) * 2^(biasedExponent - 1023 - 52).
                BigInteger (fraction ||| 0x10_0000_0000_0000UL), biasedExponent - 1075

        (if Double.IsNegative x then -magnitude else magnitude), exponent

    /// 2^k as a double, for -1074 <= k <= 1023. Built from bits rather than by
    /// multiplication so that the subnormal end is exact too.
    let private twoPow (k : int) : float =
        if k >= -1022 then
            BitConverter.UInt64BitsToDouble (uint64 (k + 1023) <<< 52)
        else
            BitConverter.UInt64BitsToDouble (1UL <<< (k + 1074))

    /// What rounding an exact value into an IEEE 754 binary format depends on.
    type private BinaryFormat =
        {
            /// Significand bits, counting the implicit leading one.
            Precision : int
            /// The smallest subnormal is 2^MinUlpExponent, which is also one ulp of every
            /// subnormal and of the smallest binade of normals.
            MinUlpExponent : int
            /// Every finite value of the format is strictly below 2^OverflowExponent.
            OverflowExponent : int
        }

    let private binary64 : BinaryFormat =
        {
            Precision = 53
            MinUlpExponent = -1074
            OverflowExponent = 1024
        }

    let private binary32 : BinaryFormat =
        {
            Precision = 24
            MinUlpExponent = -149
            OverflowExponent = 128
        }

    /// The magnitude of an exact value, rounded to a `BinaryFormat`.
    [<RequireQualifiedAccess>]
    type private RoundedMagnitude =
        | Zero
        | Infinity
        /// `significand * 2^ulpExponent`, a finite nonzero value of the format, with `significand`
        /// in [1, 2^Precision] and `ulpExponent` in [MinUlpExponent, OverflowExponent - Precision].
        | Finite of significand : BigInteger * ulpExponent : int

    /// The value of `format` nearest to the exact value `mantissa * 2^exponent`, breaking ties to
    /// even, saturating to an infinity on overflow and to a zero on underflow: whether it is
    /// negative, and its magnitude. A zero mantissa is not negative.
    let private roundToFormat
        (format : BinaryFormat)
        (mantissa : BigInteger)
        (exponent : int)
        : bool * RoundedMagnitude
        =
        if mantissa.IsZero then
            false, RoundedMagnitude.Zero
        else

        let isNegative = mantissa.Sign < 0
        let magnitude = BigInteger.Abs mantissa

        // The exact value lies in [2^valueExponent, 2^(valueExponent + 1)). In `int64`, so that an
        // `exponent` near either end of `int` cannot wrap when the bit length is added to it.
        let valueExponent = magnitude.GetBitLength () - 1L + int64 exponent

        if valueExponent >= int64 format.OverflowExponent then
            isNegative, RoundedMagnitude.Infinity
        elif valueExponent < int64 (format.MinUlpExponent - 1) then
            // Below 2^(MinUlpExponent - 1), half the smallest subnormal, so strictly nearer zero.
            // Deciding that here also keeps `shift` below from growing with a hugely negative
            // `exponent`, which would build a `half` of that many bits.
            isNegative, RoundedMagnitude.Zero
        else

        // In [MinUlpExponent - 1, OverflowExponent - 1] now, so it fits in an `int`; and `shift` below
        // is at most the mantissa's bit length.
        let valueExponent = int valueExponent

        // The exponent of the last bit the result can represent: one ulp of a normal at
        // this magnitude, or the fixed ulp of the subnormal range, whichever is coarser.
        let ulpExponent = max (valueExponent - (format.Precision - 1)) format.MinUlpExponent

        let shift = ulpExponent - exponent

        let rounded =
            if shift <= 0 then
                // The result is finer-grained than the input; no bits are discarded.
                magnitude <<< -shift
            else
                let truncated = magnitude >>> shift
                let remainder = magnitude - (truncated <<< shift)
                let half = BigInteger.One <<< (shift - 1)

                if remainder > half || (remainder = half && not truncated.IsEven) then
                    truncated + BigInteger.One
                else
                    truncated

        if rounded.IsZero then
            isNegative, RoundedMagnitude.Zero
        // Rounding up can carry `rounded` to 2^Precision, one bit wider than a significand; that
        // names the next power of two, which is finite unless it is 2^OverflowExponent.
        elif int (rounded.GetBitLength ()) - 1 + ulpExponent >= format.OverflowExponent then
            isNegative, RoundedMagnitude.Infinity
        else
            isNegative, RoundedMagnitude.Finite (rounded, ulpExponent)

    /// The double nearest to the exact value `mantissa * 2^exponent`, breaking ties to
    /// even, saturating to an infinity on overflow and to a zero of the mantissa's sign on
    /// underflow (positive for a zero mantissa). This is the single place where precision is
    /// lost, which is what lets the callers above reason about correct rounding by an error
    /// budget alone.
    let internal roundToDouble (mantissa : BigInteger) (exponent : int) : float =
        let isNegative, magnitude = roundToFormat binary64 mantissa exponent

        let result =
            match magnitude with
            | RoundedMagnitude.Zero -> 0.0
            | RoundedMagnitude.Infinity -> infinity
            | RoundedMagnitude.Finite (significand, ulpExponent) ->
                // `significand` is at most 2^53 and so converts exactly; `ulpExponent` is in
                // [-1074, 971], so `twoPow` is in range, and the product is a double, so the
                // multiply is exact.
                float significand * twoPow ulpExponent

        if isNegative then -result else result

    /// The float32 nearest to the exact value `mantissa * 2^exponent`, breaking ties to even,
    /// saturating to an infinity on overflow and to a zero of the mantissa's sign on underflow
    /// (positive for a zero mantissa). It rounds once, straight to binary32: rounding to a double
    /// first and then to float32 would round twice, and get some values one ulp wrong.
    let internal roundToSingle (mantissa : BigInteger) (exponent : int) : float32 =
        let isNegative, magnitude = roundToFormat binary32 mantissa exponent

        let result =
            match magnitude with
            | RoundedMagnitude.Zero -> 0.0f
            | RoundedMagnitude.Infinity -> infinityf
            | RoundedMagnitude.Finite (significand, ulpExponent) ->
                // Neither step rounds, so neither the host's rounding mode nor how it converts can
                // change the answer. `significand` is at most 2^24 and `ulpExponent` is in
                // [-149, 104], so the double product is exact as `roundToDouble`'s is; and it is a
                // binary32 value, so narrowing it to `float32` is exact too.
                float32 (float significand * twoPow ulpExponent)

        if isNegative then -result else result

    /// A function's result before it is rounded to the width its caller asked for. Each function is
    /// written once, from a double argument to one of these; `System.Math` rounds it to binary64 with
    /// `unroundedToDouble` and `System.MathF` to binary32 with `unroundedToSingle`, so each width is
    /// rounded once, from the value itself, and never by narrowing a rounded double. A float32 argument
    /// reaches such a function through `widenSingle`.
    [<RequireQualifiedAccess>]
    type private Unrounded =
        /// A NaN result, as the quiet double NaN to deliver.
        | NaN of float
        | Infinity of isNegative : bool
        | Zero of isNegative : bool
        /// `mantissa * 2^exponent`, to be rounded. Either the exact result, or a value its producer argues
        /// is close enough to it that rounding the one to either width gives the same answer as
        /// rounding the other.
        | Dyadic of mantissa : BigInteger * exponent : int

    /// `value` rounded to binary64.
    let private unroundedToDouble (value : Unrounded) : float =
        match value with
        | Unrounded.NaN nan -> nan
        | Unrounded.Infinity isNegative -> if isNegative then -infinity else infinity
        | Unrounded.Zero isNegative -> if isNegative then -0.0 else 0.0
        | Unrounded.Dyadic (mantissa, exponent) -> roundToDouble mantissa exponent

    /// `x` narrowed to float32 as CoreCLR narrows a double (`conv.r4`, or a store to a float32 location)
    /// on every target it supports: a number rounded to nearest, ties to even, and a NaN to the quiet
    /// float32 NaN with its sign and the top 22 bits of its payload. Built from bits rather than by
    /// conversion, so that a NaN's answer does not depend on how the host CPU narrows one.
    let internal narrowDouble (x : float) : float32 =
        if Double.IsNaN x then
            let bits = BitConverter.DoubleToUInt64Bits x
            let sign = uint32 (bits >>> 32) &&& 0x8000_0000u
            let payload = uint32 (bits >>> 29) &&& 0x003F_FFFFu
            BitConverter.UInt32BitsToSingle (sign ||| 0x7FC0_0000u ||| payload)
        else
            // IEEE 754 makes narrowing a number round to nearest, ties to even, on every host.
            float32 x

    /// `value` rounded to binary32. A NaN is narrowed as `narrowDouble` narrows it: for a NaN
    /// `widenSingle` produced, that keeps all of the float32's own payload, so a NaN argument comes
    /// back as itself, quieted.
    let private unroundedToSingle (value : Unrounded) : float32 =
        match value with
        | Unrounded.NaN nan -> narrowDouble nan
        | Unrounded.Infinity isNegative -> if isNegative then -infinityf else infinityf
        | Unrounded.Zero isNegative -> if isNegative then -0.0f else 0.0f
        | Unrounded.Dyadic (mantissa, exponent) -> roundToSingle mantissa exponent

    /// `x` widened to double as CoreCLR widens a float32 (`conv.r8`, and the cast its JIT inserts where a
    /// float32 meets a double) on every target it supports: the same value when it is a number, and when
    /// it is a NaN the quiet double NaN with its sign and with its payload in the top bits of the
    /// double's. This is also how a float32 argument becomes the double the functions here take. Built
    /// from bits rather than by conversion, so that a NaN's answer does not depend on how the host CPU
    /// widens one.
    let internal widenSingle (x : float32) : float =
        if Single.IsNaN x then
            let bits = uint64 (BitConverter.SingleToUInt32Bits x)
            let sign = (bits &&& 0x8000_0000UL) <<< 32
            let payload = (bits &&& 0x003F_FFFFUL) <<< 29
            BitConverter.UInt64BitsToDouble (sign ||| 0x7FF8_0000_0000_0000UL ||| payload)
        else
            // Every float32 number is a double, and IEEE 754 makes widening it exact.
            float x

    /// `x = mantissa * 2^exponent`, for any positive integer `mantissa` (`decompose` gives a positive finite double
    /// in this form), as `m * 2^e` with `m` in [sqrt(1/2), sqrt 2), returned as `(e, ln m)` with `ln m` in fixed
    /// point, off by under 2^-247. Centring `m` on 1 rather than taking it from [1, 2) is what keeps `ln m` small
    /// exactly when `ln x` is: an `x` just below 1 comes out as `e = 0` and an `m` just below 1, rather than as
    /// `e = -1` and an `m` just below 2, whose two contributions would cancel.
    let private reduceForLogarithm (mantissa : BigInteger, exponent : int) : int * BigInteger =
        let bitLength = int (mantissa.GetBitLength ())

        // x = m * 2^e, where m = mantissa / 2^(bitLength - 1) lies in [1, 2).
        let mutable denominator = BigInteger.One <<< (bitLength - 1)
        let mutable e = exponent + bitLength - 1

        // Halve m if it is at least sqrt 2, bringing it into [sqrt(1/2), sqrt 2) so that
        // the atanh argument below stays under 0.172. The test `m >= sqrt 2` is
        // `mantissa^2 >= 2^(2 * bitLength - 1)`, which is exact in integers — no square
        // root, and no constant to round.
        if mantissa * mantissa >= (BigInteger.One <<< (2 * bitLength - 1)) then
            denominator <- denominator <<< 1
            e <- e + 1

        // ln m = 2 * atanh((m - 1) / (m + 1)), and the ratio is exact in integers.
        let s = ofRatio (mantissa - denominator) (mantissa + denominator)
        e, BigInteger 2 * atanhOfFixed s

    /// The natural logarithm of `x = mantissa * 2^exponent`, for any positive integer `mantissa`, in fixed point, as
    /// `e ln 2 + ln m` from `reduceForLogarithm`: off by under `(|e| + 1) 2^-247`, `lnTwo` being off by under 2^-247
    /// too. It is exactly zero at `x = 1`, where `e` and `ln m` both are.
    let private lnOfDyadic (mantissa : BigInteger, exponent : int) : BigInteger =
        let e, lnMantissa = reduceForLogarithm (mantissa, exponent)
        BigInteger e * lnTwo + lnMantissa

    /// log2 of a strictly positive finite `x`, in fixed point with `fractionBits` fractional bits, unrounded.
    let internal log2Fixed (x : float) : BigInteger =
        let e, lnMantissa = reduceForLogarithm (decompose x)

        // A power of two takes s = 0 exactly, so log2 comes out exactly integral there.
        (BigInteger e <<< fractionBits) + divFixed lnMantissa lnTwo

    /// 2 raised to the fixed-point power `t`, unrounded. Inside the band below it is a `Dyadic` within a
    /// relative 2^-246 of 2^t: writing `t = k + f`, the series argument is off from `f ln 2` by under
    /// 2^-247 + 2^-256 (`lnTwo`'s error, and a truncation), and `expSmall` is off by under 2^-249 on a
    /// value of at least 1. Outside the band it is the infinity or zero that 2^t rounds to at either
    /// width.
    let private exp2Unrounded (t : BigInteger) : Unrounded =
        // Bound the work before splitting `t`: `t` can legitimately be astronomically large (a base near
        // 1 with a huge exponent in `pow`, or `exp` of a huge argument), and everything outside this band
        // rounds to an infinity or a zero, at binary64 and at binary32, whatever its fractional part.
        // Above it 2^t >= 2^1024, which is past binary64's largest finite value and far past binary32's
        // (below 2^128); below it 2^t < 2^-1080, under half the smallest subnormal of binary64 (2^-1075)
        // and far under binary32's (2^-150). Inside the band, the rounding decides.
        if t >= BigInteger 1024 * scale then
            Unrounded.Infinity false
        elif t < BigInteger -1080 * scale then
            Unrounded.Zero false
        else

        // Arithmetic shift floors, which is what is wanted: `fraction` lands in [0, 1).
        let integerPart = t >>> fractionBits
        let fraction = t - (integerPart <<< fractionBits)

        // 2^fraction = exp(fraction * ln 2), and the argument is in [0, ln 2).
        Unrounded.Dyadic (expSmall (mulFixed fraction lnTwo), int integerPart - fractionBits)

    /// 2 raised to the fixed-point power `t`, rounded to a double.
    let internal exp2 (t : BigInteger) : float = unroundedToDouble (exp2Unrounded t)

    /// `x^y` for strictly positive finite `x` and finite `y`, via logarithms, unrounded.
    let private powOfPositiveViaLogarithmUnrounded (x : float) (y : float) : Unrounded =
        let logarithm = log2Fixed x

        // Multiply by `y` exactly: `y` is a dyadic rational, so this is an integer
        // multiply and a shift.
        let mantissa, exponent = decompose y
        let product = logarithm * mantissa

        let scaled =
            if exponent >= 0 then
                product <<< exponent
            else
                product >>> -exponent

        exp2Unrounded scaled

    /// `x^y` for strictly positive finite `x` and finite `y`, via logarithms, rounded to a double. Exposed
    /// separately from `pow` so that the accuracy of this path — the one every non-integer exponent takes unless
    /// `exactPowerOfRoot` finds its exact value — can be measured against an exact reference.
    let internal powOfPositiveViaLogarithm (x : float) (y : float) : float =
        unroundedToDouble (powOfPositiveViaLogarithmUnrounded x y)

    [<RequireQualifiedAccess>]
    type private IntegerKind =
        | NotAnInteger
        | EvenInteger
        | OddInteger

    /// Whether `y` is a mathematical integer and, if so, its parity — which is what
    /// decides the sign of a negative base raised to it.
    let private classifyInteger (y : float) : IntegerKind =
        if not (Double.IsFinite y) then
            IntegerKind.NotAnInteger
        elif y = 0.0 then
            IntegerKind.EvenInteger
        else

        let mantissa, exponent = decompose (abs y)

        if exponent >= 1 then
            // A mantissa shifted left by at least one bit is even.
            IntegerKind.EvenInteger
        elif exponent = 0 then
            if mantissa.IsEven then
                IntegerKind.EvenInteger
            else
                IntegerKind.OddInteger
        else

        // An integer iff the bits the exponent would shift out are all zero.
        let discarded = mantissa &&& ((BigInteger.One <<< -exponent) - BigInteger.One)

        if not discarded.IsZero then
            IntegerKind.NotAnInteger
        elif (mantissa >>> -exponent).IsEven then
            IntegerKind.EvenInteger
        else
            IntegerKind.OddInteger

    /// The quiet NaN produced for a domain error. IEEE 754 leaves the payload of a
    /// generated NaN to the implementation and real platforms differ — x86 hardware
    /// produces the negative quiet NaN (which is what `Double.NaN` is), Arm the positive
    /// one — so a host-independent runtime has to pick. This is IEEE 754's own
    /// recommendation, and the one Arm produces.
    let quietNaN : float = BitConverter.UInt64BitsToDouble 0x7FF8000000000000UL

    /// A NaN operand may not be handed back unchanged: IEEE 754 requires an operation given a
    /// *signaling* NaN to raise the invalid-operation exception and deliver a quiet one, so
    /// the result must have the quiet bit set with the sign and payload otherwise preserved.
    /// The platform libm CoreCLR calls does exactly this, and unlike the choice of payload
    /// for a freshly generated NaN it does not vary between platforms, so matching it costs
    /// nothing in determinism. Setting the quiet bit cannot turn a NaN into an infinity: the
    /// remaining payload bits are what made it a NaN, and they are untouched.
    let quieted (x : float) : float =
        BitConverter.UInt64BitsToDouble (BitConverter.DoubleToUInt64Bits x ||| 0x0008000000000000UL)

    /// The NaN a binary float opcode (`add`, `sub`, `mul`, `div`, `rem`) delivers, made
    /// independent of the host CPU that computed `result`.
    ///
    /// A NaN operand is propagated with its sign and payload, quieted; every platform does
    /// that for a lone NaN operand. When both operands are NaN the first is chosen, which is
    /// what x64 hardware does for the operand order the IL states, and arm64 unless only the
    /// second is signalling; the JIT's freedom to commute the operands is what makes the real
    /// runtime's answer unspecified there. A NaN made from non-NaN operands (`0 / 0`,
    /// `inf - inf`, `0 * inf`, `x % 0`, `inf % x`) is `quietNaN`: x64 would deliver the
    /// negative one and arm64 the positive, so a recorded run would otherwise replay
    /// differently across hosts. A result that is not NaN is returned as it is.
    let binaryOpcodeNaN (a : float) (b : float) (result : float) : float =
        if not (Double.IsNaN result) then result
        elif Double.IsNaN a then quieted a
        elif Double.IsNaN b then quieted b
        else quietNaN

    /// `binaryOpcodeNaN` for an opcode whose operands are both float32, which the JIT computes
    /// in single precision: the same rule, with float32's quiet bit and positive quiet NaN.
    let binaryOpcodeNaN32 (a : float32) (b : float32) (result : float32) : float32 =
        let quieted32 (x : float32) : float32 =
            BitConverter.UInt32BitsToSingle (BitConverter.SingleToUInt32Bits x ||| 0x00400000u)

        if not (Single.IsNaN result) then result
        elif Single.IsNaN a then quieted32 a
        elif Single.IsNaN b then quieted32 b
        else BitConverter.UInt32BitsToSingle 0x7FC00000u

    /// A NaN whose leading significand bit is clear: IEEE 754's *signaling* NaN, the one an
    /// operation must not silently swallow.
    let private isSignallingNaN (x : float) : bool =
        Double.IsNaN x
        && BitConverter.DoubleToUInt64Bits x &&& 0x0008000000000000UL = 0UL

    /// `isSignallingNaN` at binary32.
    let private isSignallingNaNSingle (x : float32) : bool =
        Single.IsNaN x && BitConverter.SingleToUInt32Bits x &&& 0x0040_0000u = 0u

    /// `quieted` at binary32: a NaN with the quiet bit set and its sign and payload otherwise preserved.
    let private quietedSingle (x : float32) : float32 =
        BitConverter.UInt32BitsToSingle (BitConverter.SingleToUInt32Bits x ||| 0x0040_0000u)

    /// The largest integer exponent handled by exact integer exponentiation. Chosen so
    /// that the intermediate `BigInteger` stays under about 54 000 bits.
    let private maxExactPower = 1024

    /// The integer square root of a non-negative `n`: the greatest `r` with `r * r <= n`.
    let internal integerSqrt (n : BigInteger) : BigInteger =
        if n.Sign < 0 then
            failwith $"DeterministicMath: integerSqrt of the negative value %O{n}"
        elif n.IsZero then
            // The iteration below would divide by its own zero starting point.
            BigInteger.Zero
        else

        // Newton's iteration, run entirely in integers so that it is exact rather than
        // approximate. Starting at or above the answer, `x -> (x + n/x) / 2` decreases strictly
        // until it reaches `floor(sqrt n)` and never goes below it, so the first non-decrease is
        // the termination condition and the value before it is the answer. `2^ceil(b/2)` is such
        // a starting point: `n < 2^b` gives `sqrt n < 2^(b/2)`.
        let mutable current = BigInteger.One <<< ((int (n.GetBitLength ()) + 1) / 2)
        let mutable next = (current + (n / current)) >>> 1

        while next < current do
            current <- next
            next <- (current + (n / current)) >>> 1

        current

    /// `x^y` exactly, as `(mantissa, exponent)` with value `mantissa * 2^exponent`, when `x` and `y` are positive and finite,
    /// `y = p / 2^k` with `p` odd, `p <= 33` and `1 <= k <= 5`, and `x` is the `2^k`-th power of a dyadic rational, which is
    /// when `x = r^(2^k) * 2^(2^k e)` for an odd integer `r` and an integer `e`; the value is then `r^p * 2^(p e)`. `None`
    /// for every other `x` and `y`.
    let internal exactPowerOfRoot (x : float) (y : float) : (BigInteger * int) option =
        if not (Double.IsFinite x && Double.IsFinite y && x > 0.0 && y > 0.0) then
            None
        else

        // y = p / 2^k with p odd.
        let yMantissa, yExponent = decompose y
        let yZeros = int (BigInteger.TrailingZeroCount yMantissa)
        let p = yMantissa >>> yZeros
        let k = -(yExponent + yZeros)

        // These bounds lose no exact midpoint of either width. Write x = r^(2^k) * 2^(2^k e) with r odd; x^y is then
        // r^p * 2^(p e), whose odd part is r^p. A binary64 value has an odd part of at most 53 bits and a binary64
        // midpoint, an odd multiple of half an ulp, one of at most 54; binary32's are 24 and 25.
        //  - k <= 5: x's odd part r^(2^k) is that of a double, so under 2^53. For r >= 3 that needs 3^(2^k) < 2^53, which
        //    fails from 3^64 on. For r = 1, x is a power of two, and the logarithm path is exact on it: `log2Fixed` is
        //    exactly the integer 2^k e there, `y` times it is exactly the integer p e, and `exp2Unrounded` of an integer
        //    is exactly that power of two, or the infinity or zero it rounds to.
        //  - p <= 33: for r >= 3 and odd p >= 35, r^p >= 3^35 > 2^55, too wide to be a value or a midpoint of either width.
        //    The result's range is no bound here: x = (1 + 2^-26)^2 is a double, and x^(p / 2) = (1 + 2^-26)^p is finite
        //    for every odd p up to about 2^35, which y = p / 2 can reach.
        if k < 1 || k > 5 || p > BigInteger 33 then
            None
        else

        let xMantissa, xExponent = decompose x
        let xZeros = int (BigInteger.TrailingZeroCount xMantissa)
        let xOdd = xMantissa >>> xZeros
        let xBinaryExponent = xExponent + xZeros
        let twoK = 1 <<< k

        // A multiple of 2^k has its low k bits clear, at either sign, in two's complement.
        if xBinaryExponent &&& (twoK - 1) <> 0 then
            None
        else

        // The 2^k-th root is k square roots, each exact if the one before it was.
        let rec root (value : BigInteger) (remaining : int) : BigInteger option =
            if remaining = 0 then
                Some value
            else
                let r = integerSqrt value
                if r * r = value then root r (remaining - 1) else None

        match root xOdd k with
        | None -> None
        // r < 2^27 and p <= 33, so r^p has under 900 bits; |p e| is under 33 * 1075.
        | Some r -> Some (BigInteger.Pow (r, int p), int p * (xBinaryExponent / twoK))

    /// `x^y`, unrounded; see `pow` for the semantics and the accuracy argument.
    let private powUnrounded (x : float) (y : float) : Unrounded =
        // Ordered to match IEEE 754's own case analysis. Clause 9.2.1 gives two cases that
        // override a NaN operand -- pow(x, ±0) is 1 "for any x, even a zero, quiet NaN, or
        // infinity", and pow(+1, y) is 1 "for any y, even a quiet NaN" -- but both say
        // *quiet* NaN, where the rest of the table just says NaN. A signalling NaN therefore
        // falls back to the general rule of clause 7.2 (raise invalid-operation, deliver a
        // quiet NaN) and beats the overrides instead.
        //
        // Platforms differ on this. glibc implements the reading above
        // (`return issignaling_inline (x) ? x + y : 1.0;` in
        // sysdeps/ieee754/dbl-64/e_pow.c, where the addition is what quietens the operand),
        // and Apple's libm returns 1 unconditionally. We follow the standard, which is also
        // the behaviour of the linux-x64 host this is differentially tested against in CI.
        if isSignallingNaN x then
            Unrounded.NaN (quieted x)
        elif isSignallingNaN y then
            Unrounded.NaN (quieted y)
        elif y = 0.0 then
            // Including x = quiet NaN.
            Unrounded.Dyadic (BigInteger.One, 0)
        elif x = 1.0 then
            // Including y = quiet NaN.
            Unrounded.Dyadic (BigInteger.One, 0)
        elif Double.IsNaN x then
            Unrounded.NaN (quieted x)
        elif Double.IsNaN y then
            Unrounded.NaN (quieted y)
        else

        let yKind = classifyInteger y
        let signIsNegative = Double.IsNegative x && yKind = IntegerKind.OddInteger

        if Double.IsInfinity y then
            // x is not NaN and not 1 here, so only |x| = 1 is left to special-case.
            let magnitude = abs x

            if magnitude = 1.0 then
                Unrounded.Dyadic (BigInteger.One, 0)
            elif (magnitude > 1.0) = (y > 0.0) then
                Unrounded.Infinity false
            else
                Unrounded.Zero false
        elif x = 0.0 then
            // y is finite and non-zero.
            if y < 0.0 then
                Unrounded.Infinity signIsNegative
            else
                Unrounded.Zero signIsNegative
        elif Double.IsInfinity x then
            if y < 0.0 then
                Unrounded.Zero signIsNegative
            else
                Unrounded.Infinity signIsNegative
        elif Double.IsNegative x && yKind = IntegerKind.NotAnInteger then
            // A negative base has no real non-integer power.
            Unrounded.NaN quietNaN
        else

        let magnitude = abs x

        let result =
            if yKind <> IntegerKind.NotAnInteger && y > 0.0 && y <= float maxExactPower then
                // `x` is a dyadic rational, so `x^n` is one too and fits exactly in a
                // `BigInteger`. Computing it that way makes even exact ties — a result
                // that is an odd 54-bit integer, such as 3^34 — round to even correctly,
                // which an approximation of any finite precision cannot guarantee.
                let mantissa, exponent = decompose magnitude
                let power = int y
                Unrounded.Dyadic (BigInteger.Pow (mantissa, power), exponent * power)
            else
                match exactPowerOfRoot magnitude y with
                | Some (mantissa, exponent) -> Unrounded.Dyadic (mantissa, exponent)
                | None ->
                    // Measured against macOS/Arm's libm over 200 000 random (base, exponent) pairs spanning the whole
                    // exponent range: 199 975 bit-identical, and all 25 disagreements were one ulp apart on inputs whose
                    // true value sits just under a midpoint. This path was between 0.4898 and 0.4993 ulp from the true
                    // value on every one of them, and the host between 0.5008 and 0.5102: the residual disagreement is
                    // the host's rounding error, not ours.
                    powOfPositiveViaLogarithmUnrounded magnitude y

        if not signIsNegative then
            result
        else
            // Rounding commutes with negation at either width, ties to even being symmetric.
            match result with
            | Unrounded.Dyadic (mantissa, exponent) -> Unrounded.Dyadic (-mantissa, exponent)
            | Unrounded.Infinity isNegative -> Unrounded.Infinity (not isNegative)
            | Unrounded.Zero isNegative -> Unrounded.Zero (not isNegative)
            | Unrounded.NaN _ -> failwith "unreachable: a positive base's power is never NaN"

    /// `x` raised to the power `y`, with the semantics of IEEE 754 / C99 `pow` — which is
    /// what CoreCLR's `Math.Pow` inherits from the platform C library.
    ///
    /// Accuracy: wherever `x^y` is a dyadic rational that could be a double or exactly a midpoint between two, it is
    /// computed exactly and rounded once, so it is correctly rounded without qualification, ties to even included. That is
    /// a positive integer exponent up to `maxExactPower`, and a positive non-integer exponent `p / 2^k` (`p` odd) at which
    /// `x` is the `2^k`-th power of a dyadic rational, as `exactPowerOfRoot` finds it.
    ///
    /// Every other case goes through `powOfPositiveViaLogarithm`, whose fixed-point error is under 2^-128 relative (about
    /// 75 bits below a double's own precision). Where `x` is a power of two, that path is exact whenever `x^y` is
    /// rational: log2 of `x` is an exact integer, `y` times it is then an exact integer too, and 2 to an integer power
    /// comes out exactly, so the exact value is what gets rounded, a midpoint such as `pow(0.25, 537.5) = 2^-1075`
    /// included. For every other `x`, none of those results is exactly a midpoint:
    ///
    ///  - for a negative integer exponent, `x^-n` is not a dyadic rational;
    ///  - for an integer exponent above `maxExactPower`, the odd part of `x^n` has far more than 54 bits;
    ///  - for a non-integer exponent `p / 2^k`, `x^y` is rational only when `x` is the `2^k`-th power of a dyadic
    ///    rational, since `p` and `2^k` are coprime; it is then `r^p 2^(p e)` with `r` odd and at least 3, which is not
    ///    dyadic for negative `p`, and for positive `p` is either one of the cases `exactPowerOfRoot` covers or too wide
    ///    to be a value or a midpoint.
    ///
    /// So the logarithm path is correctly rounded unless the true value lies within 2^-128 relative of a midpoint without
    /// being on one, which is the table maker's dilemma, and which no error budget can rule out.
    let pow (x : float) (y : float) : float = unroundedToDouble (powUnrounded x y)

    /// `x` raised to the power `y` at binary32, with the semantics of C17 `powf` (F.10.4.4) — which is what CoreCLR's
    /// `MathF.Pow` inherits from the platform C library: the same function as `pow`, correctly rounded, once, straight
    /// to binary32, ties to even included. The special cases are `pow`'s, and so are the NaN rules: a signalling NaN
    /// operand comes back quieted, `x` before `y`; otherwise x^±0 and 1^y are 1, even for a quiet NaN; otherwise a NaN
    /// operand comes back quieted with its sign and payload, `x` before `y`; and a negative base with a finite
    /// non-integer exponent gives the positive quiet NaN.
    let powSingle (x : float32) (y : float32) : float32 =
        let isSignalling (v : float32) : bool =
            Single.IsNaN v && BitConverter.SingleToUInt32Bits v &&& 0x0040_0000u = 0u

        let quietedSingle (v : float32) : float32 =
            BitConverter.UInt32BitsToSingle (BitConverter.SingleToUInt32Bits v ||| 0x0040_0000u)

        // `widenSingle` turns a signalling float32 NaN into a quiet double one, as CoreCLR's `conv.r8` does, but the C
        // library's `powf` sees the float32 itself; so the two rules that tell a signalling NaN from a quiet one are
        // applied here, before widening, and `powUnrounded` sees only quiet NaNs.
        if isSignalling x then
            quietedSingle x
        elif isSignalling y then
            quietedSingle y
        else

        // The arguments are widened exactly, and the unrounded value `pow` rounds to binary64 is rounded to binary32
        // instead. Two things need arguing again at this width.
        //
        // Exact results. Every binary32 midpoint is an odd multiple of half a binary32 ulp, whose odd part has at most
        // 25 bits, between 2^-150 and 2^128, so `x^y` can be one only where it is a dyadic rational whose odd part has
        // at most 25 bits. With `x` positive (a negative base's power is negated exactly, or is a domain error) and
        // `x = X 2^a` with `X` odd, that happens only where `powUnrounded` computes `x^y` exactly:
        //  - a positive integer `y` up to `maxExactPower` takes the exact integer path;
        //  - a larger integer `y` would need `X^y` under 2^25, so `X = 1`;
        //  - a negative integer `y` makes `x^y = 1 / x^|y|`, a dyadic rational only for `X = 1`;
        //  - a non-integer `y = p / 2^k` (`p` odd) makes `x^y` rational only for `X = r^(2^k)`, and then it is
        //    `r^p 2^(p a / 2^k)`, a dyadic rational only for `p > 0` or `r = 1`; for `r >= 3`, `r^(2^k)` is a float32's
        //    odd part, under 2^24, so `k <= 3`, and `r^p` under 2^25 needs `p <= 15`, both inside `exactPowerOfRoot`'s
        //    bounds (`k <= 5`, `p <= 33`);
        //  - `X = 1`, a power of two, takes the logarithm path, which is exact where `x^y` is rational (see `pow`).
        // So an exact midpoint is computed exactly and rounded to even.
        //
        // Everything else takes the logarithm path. `log2Fixed x` is off by under 2^-245 (see `log2`), and `y` is a
        // float32, under 2^128 in magnitude, so `y log2 x` is off by under 2^-117 + 2^-256, and the value 2^t that
        // `exp2Unrounded` gives within a relative 2^-246 is within a relative 2^-117 of `x^y`. That alone settles
        // overflow and underflow: a true value from 2^129 up stays above the largest float32's rounding threshold,
        // and one under 2^-151 stays under 2^-150, half the smallest subnormal. In between, `|y log2 x|` is under 151,
        // and `|log2 x|` is over 2^-24 for every float32 `x` other than 1 (the nearest are `1 - 2^-24` and
        // `1 + 2^-23`), so `|y|` is under 2^32, `t` is off by under 2^-213, and `x^y` by a relative 2^-213. A binary32
        // ulp is more than 2^-24 of the value at every magnitude, subnormals included, so the value rounded is within
        // 2^-189 ulp of `x^y`, which is therefore correctly rounded unless it lies that near a binary32 midpoint
        // without being on one.
        //
        // How near one it can come is the table maker's dilemma, which an error budget cannot settle, and the 2^64
        // pairs are too many to search, so families of them were searched, with MPFR at 300 bits:
        //  - every positive finite float32 `x` with each integer `y` from -16 to 16 other than 0 and 1, and with 1025,
        //    1027, 4097, 65537, 16777215 and the negatives of all but 1027 (85.6 billion pairs);
        //  - every positive finite float32 `x` with each `y = ±p / 2^j` for `p` in {1, 3, 5, 7} and `j` from 1 to 3
        //    (51.3 billion);
        //  - `x = 2^-o` for each odd `o` from 1 to 149, with every finite `y` for which `|y| o <= 153` (161.6 billion),
        //    which covers every power of two: `2^n` is `(2^-o)^(-n / o)` for `o` the odd part of `n`, where `-n / o` is
        //    plus or minus a power of two, and scaling `y` by one is exact;
        //  - the 4096 float32s nearest 1 on each side, each with 262 144 random `y` that put `x^y` at a random binary
        //    exponent of binary32's range (2.1 billion);
        //  - 40 billion random positive `x`, each with one such `y`, and 20 billion pairs of random bit patterns.
        // The nearest any `x^y` off a midpoint came to one was 2^-37.35 ulp, at `(0x1.d15b48p+90, -0x1.18c932p+0)`,
        // far outside the 2^-189 above. 25 287 came within 2^-24 ulp, and on every one, as on 340 372 pairs sampled
        // throughout, this function agrees with MPFR. `TestDeterministicMath` checks it on the 41 found within 2^-32
        // ulp, and on the 92 found at which narrowing `pow`'s correctly rounded double would round the wrong way: that
        // double is exactly a binary32 midpoint, and `x^y`, not on it, is on the side of its odd neighbour.
        unroundedToSingle (powUnrounded (widenSingle x) (widenSingle y))

    /// `ln x`, unrounded; see `log` for the accuracy argument.
    let private logUnrounded (x : float) : Unrounded =
        // No case overrides a NaN operand, so as for `cos` no separate signalling test is
        // needed: `quieted` is the identity on a NaN that is already quiet.
        if Double.IsNaN x then
            Unrounded.NaN (quieted x)
        elif x = 0.0 then
            // A pole rather than a domain error, and the same for both zeros: F.10.3.7 gives
            // log(±0) = -infinity. This must precede the negative case, which -0 would
            // otherwise fall into.
            Unrounded.Infinity true
        elif Double.IsNegative x then
            // Every other negative, including -infinity, is a domain error.
            Unrounded.NaN quietNaN
        elif Double.IsPositiveInfinity x then
            Unrounded.Infinity false
        else
            // x = 1 takes e = 0 and m = 1 exactly, so this is exactly zero there, and rounds to
            // the +0 that F.10.3.7 asks for.
            Unrounded.Dyadic (lnOfDyadic (decompose x), -fractionBits)

    /// The natural logarithm of `x`, with the semantics of C99 `log` (C17 F.10.3.7) — which is
    /// what CoreCLR's `Math.Log` inherits from the platform C library.
    ///
    /// Accuracy: `ln x = e ln 2 + ln m` with `m` in [sqrt(1/2), sqrt 2), each term in fixed
    /// point. `ln m` and `ln 2` each come from an `atanhOfFixed` series whose truncations cost a few
    /// hundred units of 2^-`fractionBits`, so under 2^-247 apiece; `|e|` is at most 1075, so
    /// the sum is off by under 2^-236. Relative to the answer that is under 2^-234 when `e` is
    /// non-zero, since `|ln x|` is then at least `ln 2 / 2`, and under 2^-194 when `e` is zero,
    /// since the smallest `|ln x|` of any double other than 1 is about 2^-53, at its
    /// neighbours. The result is therefore correctly rounded unless the true value lies within
    /// 2^-194 relative of a midpoint between two doubles. It never lies exactly on one: a
    /// midpoint is rational, and by Lindemann–Weierstrass the logarithm of a rational other
    /// than 1 is not. Whether some double comes that close is the table maker's dilemma, which
    /// an error budget alone cannot settle; heuristically, the expected number of such doubles
    /// is about 2^-78.
    let log (x : float) : float = unroundedToDouble (logUnrounded x)

    /// The natural logarithm at binary32, with the semantics of C17 `logf` (F.10.3.7) — which is what CoreCLR's
    /// `MathF.Log` inherits from the platform C library: the same function as `log`, correctly rounded, once, straight
    /// to binary32. The special cases are `log`'s: log(1) is +0, log(±0) is -infinity, log(+infinity) is +infinity, log
    /// of every other negative argument (-infinity included) is the positive quiet NaN, and a NaN comes back quieted
    /// with its sign and payload.
    let logSingle (x : float32) : float32 =
        // The argument is widened exactly, and the unrounded value `log` rounds to binary64 is rounded to binary32
        // instead. `logUnrounded` takes no shortcut, so only its error bound needs arguing again at this width.
        //
        // A positive finite float32 `x` other than 1 is reduced to `m 2^e` with `m` in [sqrt(1/2), sqrt 2) and `e` from
        // -149 to 128, and the fixed-point value is off from `ln x` by under `(|e| + 1) 2^-247` (`lnOfDyadic`).
        //
        // Next to 1 is where that matters. There `e` is zero and only `ln m` contributes, off by under 2^-247, while
        // the answer is as small as it gets: the float32s nearest 1 are `1 - 2^-24` and `1 + 2^-23`, and
        // `|ln(1 - h)| > h` while `ln(1 + h) > h - h^2 / 2`, so `|ln x| > 2^-24` for every float32 `x` other than 1.
        // The error is therefore under a relative 2^-223 of the answer. When `e` is not zero, `|ln x|` is at least
        // `ln 2 / 2`, over 1/4, and the error under `150 * 2^-247`, under 2^-239, which is a relative 2^-237.
        //
        // Every answer other than log(1) is normal at binary32, `|ln x|` lying between 2^-24 and 150 ln 2 < 2^7, so no
        // underflow or overflow threshold arises, and a binary32 ulp of the answer is more than 2^-24 of it: the value
        // handed to the rounding is within 2^-199 ulp of `ln x`. It rounds correctly at every float32 whose logarithm
        // lies further than that from a binary32 midpoint. It never lies on one: a midpoint is rational, and by
        // Lindemann–Weierstrass the logarithm of a rational other than 1 is not; at 1 the value is exactly zero. How
        // near one it can come is the table maker's dilemma, which an error budget cannot settle, so it was searched:
        // MPFR, at 160 bits, put the logarithm of every positive finite float32 further than 2^-24 ulp from every
        // binary32 midpoint except at 266 of them, the nearest, 0x1.b121a6p+76, about 2^-34 ulp from one.
        // `TestDeterministicMath` checks `logSingle` on the 18 within 2^-28 ulp, 8 below 1 and 10 above, and on the 8
        // whose correctly rounded double logarithm is a binary32 midpoint, where narrowing that double would round
        // twice.
        unroundedToSingle (logUnrounded (widenSingle x))

    /// ln 10 in fixed point, as `3 ln 2 + ln(5/4)` with `ln(5/4) = 2 atanh(1/9)`. `lnTwo` is off
    /// by under 2^-247 and the `atanhOfFixed` series by under 2^-248, so this is off by under 2^-244.
    let internal lnTen : BigInteger =
        BigInteger 3 * lnTwo + BigInteger 2 * atanhOfFixed (scale / BigInteger 9)

    /// `log10 x`, unrounded; see `log10` for the accuracy argument.
    let private log10Unrounded (x : float) : Unrounded =
        // The special cases are `log`'s, which F.10.3.8 repeats for this function.
        if Double.IsNaN x then
            Unrounded.NaN (quieted x)
        elif x = 0.0 then
            // A pole, the same for both zeros; it must precede the negative case, which -0 would
            // otherwise fall into.
            Unrounded.Infinity true
        elif Double.IsNegative x then
            // Every other negative, including -infinity, is a domain error.
            Unrounded.NaN quietNaN
        elif Double.IsPositiveInfinity x then
            Unrounded.Infinity false
        else
            Unrounded.Dyadic (divFixed (lnOfDyadic (decompose x)) lnTen, -fractionBits)

    /// The decimal logarithm of `x`, with the semantics of C99 `log10` (C17 F.10.3.8) — which is
    /// what CoreCLR's `Math.Log10` inherits from the platform C library.
    ///
    /// Accuracy: `ln x = e ln 2 + ln m` as in `log`, off by under 2^-236, is divided by `lnTen`,
    /// off by under 2^-244 (relative error under 2^-245), and the quotient truncated to
    /// 2^-`fractionBits`. Since `|log10 x|` is at most about 324, the result is off by under
    /// 2^-236/ln 10 + 324 * 2^-245 + 2^-256, which is under 2^-235. Relative to the answer that is
    /// under 2^-232 when `e` is non-zero, since `|log10 x|` is then at least `log10 2 / 2`. When `e`
    /// is zero only `ln m` contributes, off by under 2^-247, and the smallest `|log10 x|` of any
    /// double other than 1 is about 2^-54, at its neighbours, so the relative error is under 2^-193.
    ///
    /// The result is therefore correctly rounded unless the true value lies within 2^-193 relative
    /// of a midpoint between two doubles. `log10 x` is rational only when `x` is an integer power
    /// of ten (if `10^(p/q) = x` in lowest terms then `2^p 5^p = x^q`, which forces `q = 1`), and
    /// the powers of ten that are doubles are `10^0` to `10^22`, since `5^22 < 2^53 < 5^23`. At
    /// `10^0 = 1` the quotient is exactly zero, and the result the +0 that F.10.3.8 asks for. At
    /// `10^n` for `n` from 1 to 22 the true value is the integer `n`, which is a double; every
    /// midpoint is at least 2^-54 from it (half the ulp below 1, the finest of these), and the
    /// quotient is within 2^-235, so it rounds to `n` exactly. Every other result is irrational and
    /// so never exactly a midpoint; whether some double's comes within the bound of one is the
    /// table maker's dilemma, as for `log`, and heuristically the expected number of such doubles
    /// is under 2^-80.
    let log10 (x : float) : float = unroundedToDouble (log10Unrounded x)

    /// The decimal logarithm at binary32, with the semantics of C17 `log10f` (F.10.3.8) — which is what CoreCLR's
    /// `MathF.Log10` inherits from the platform C library: the same function as `log10`, correctly rounded, once,
    /// straight to binary32. The special cases are `log10`'s: log10(1) is +0, log10(±0) is -infinity, log10(+infinity)
    /// is +infinity, log10 of every other negative argument (-infinity included) is the positive quiet NaN, and a NaN
    /// comes back quieted with its sign and payload. At 10^n for n from 0 to 10, the powers of ten that are float32s,
    /// the result is exactly n.
    let log10Single (x : float32) : float32 =
        // The argument is widened exactly, and the unrounded value `log10` rounds to binary64 is rounded to binary32
        // instead. `log10Unrounded` takes no shortcut, so only its error bound needs arguing again at this width.
        //
        // A positive finite float32 `x` other than 1 is reduced to `m 2^e` with `m` in [sqrt(1/2), sqrt 2) and `e`
        // from -149 to 128, so `ln x` comes off `lnOfDyadic` within `150 * 2^-247`, under 2^-239. Dividing by `lnTen`,
        // over 2 and off by a relative 2^-245, and truncating the quotient to 2^-256, leaves the value within
        // 2^-240 + 45 * 2^-245 + 2^-256, under 2^-238, of `log10 x`, since `|log10 x|` is at most 45.
        //
        // Next to 1 is where that matters. There `e` is zero and only `ln m` contributes, off by under 2^-247, so the
        // value is within 2^-248 + 2^-245 |log10 x| + 2^-256 of `log10 x`. The float32s nearest 1 are `1 - 2^-24` and
        // `1 + 2^-23`, and `|ln x| > 2^-24` for every float32 `x` other than 1 (`logSingle`), so `|log10 x|` is over
        // `2^-24 / ln 10`, over 2^-26; the error is therefore under a relative 2^-222 of the answer. When `e` is not
        // zero, `|log10 x|` is at least `log10 2 / 2`, over 1/8, and the error under a relative 2^-235.
        //
        // Every answer other than log10(1) is normal at binary32, `|log10 x|` lying between 2^-26 and 45, so no
        // underflow or overflow threshold arises, and a binary32 ulp of the answer is more than 2^-24 of it: the value
        // handed to the rounding is within 2^-198 ulp of `log10 x`. At 10^n for n from 1 to 10 the answer is the
        // integer n, a float32 whose nearest midpoint is at least 2^-25 away, so the value rounds to n exactly; at 1 it
        // is exactly zero. Every other answer is irrational (`log10`), so never on a midpoint. How near one it can come
        // is the table maker's dilemma, which an error budget cannot settle, so it was searched: see
        // `TestDeterministicMath`, which checks `log10Single` on the float32s whose logarithm MPFR put nearest a
        // midpoint, and on those whose correctly rounded double logarithm is a binary32 midpoint, where narrowing that
        // double would round twice.
        unroundedToSingle (log10Unrounded (widenSingle x))

    /// The integer cube root of a non-negative `n`: the greatest `r` with `r * r * r <= n`.
    let internal integerCbrt (n : BigInteger) : BigInteger =
        if n.Sign < 0 then
            failwith $"DeterministicMath: integerCbrt of the negative value %O{n}"
        elif n.IsZero then
            // The iteration below would divide by the square of its own zero starting point.
            BigInteger.Zero
        else

        // Newton's iteration for `r^3 = n`, run entirely in integers as `integerSqrt`'s is. Starting at or above the
        // answer, `x -> (2x + n/x^2) / 3`, each division floored, decreases strictly until it reaches `floor(cbrt n)`
        // and never goes below it. It never goes below because `(x + x + n/x^2) / 3` is at least `cbrt n` for every
        // positive `x`, the arithmetic mean of three numbers being at least their geometric mean, and the two floors
        // give the floor of that exact value, `2x` being an integer. It decreases while `x` is above `floor(cbrt n)`
        // because then `x^3 > n`, so `n/x^2 < x`. So the first non-decrease is the termination condition and the value
        // before it is the answer. `2^ceil(b/3)` is such a starting point: `n < 2^b` gives `cbrt n < 2^(b/3)`.
        let step (x : BigInteger) : BigInteger =
            ((x <<< 1) + n / (x * x)) / BigInteger 3

        let mutable current = BigInteger.One <<< ((int (n.GetBitLength ()) + 2) / 3)
        let mutable next = step current

        while next < current do
            current <- next
            next <- step current

        current

    /// How far `sqrt` widens the mantissa before taking its integer square root. Two
    /// constraints: it must be even, so that halving the exponent that comes with it stays
    /// exact; and it must leave the root wider than the 54 significant bits a rounding
    /// midpoint has, which is what the argument on `sqrt` below turns on. A mantissa of `L`
    /// bits gives a root of `ceil((L + 128) / 2)`, so with `L` between 1 (the smallest
    /// subnormal) and 54 (a normal after the parity adjustment) the root runs from 65 bits to
    /// 91 — comfortably clear at both ends.
    let private sqrtGuardBits : int = 128

    /// `sqrt x`, unrounded; see `sqrt` for why rounding it is correct.
    let private sqrtUnrounded (x : float) : Unrounded =
        if Double.IsNaN x then
            Unrounded.NaN (quieted x)
        elif x = 0.0 then
            // Both zeros are their own square root; clause 5.4.1 gives squareRoot(-0) = -0,
            // so this must come before the negative case below rather than after it.
            Unrounded.Zero (Double.IsNegative x)
        elif Double.IsNegative x then
            // Every other negative, including -infinity, is a domain error.
            Unrounded.NaN quietNaN
        elif Double.IsPositiveInfinity x then
            Unrounded.Infinity false
        else

        // x = mantissa * 2^exponent exactly, with mantissa > 0. Halving the exponent needs it
        // to be even, so a spare factor of two moves into the mantissa when it is not.
        let mantissa, exponent = decompose x

        let mantissa, exponent =
            if exponent % 2 = 0 then
                mantissa, exponent
            else
                mantissa <<< 1, exponent - 1

        let scaled = mantissa <<< sqrtGuardBits
        let root = integerSqrt scaled

        let sticky =
            if root * root = scaled then
                BigInteger.Zero
            else
                BigInteger.One

        // sqrt(x) = sqrt(scaled) * 2^((exponent - sqrtGuardBits) / 2), and the bracketing
        // value is (2 * root + sticky) / 2 -- hence the extra -1 on the exponent. Both terms
        // of the subtraction are even, so the halving is exact.
        Unrounded.Dyadic ((root <<< 1) + sticky, ((exponent - sqrtGuardBits) / 2) - 1)

    /// The square root of `x`, with the semantics of IEEE 754's `squareRoot` operation —
    /// which is what CoreCLR's `Math.Sqrt` inherits from the hardware instruction the JIT
    /// emits for it.
    ///
    /// This function is the odd one out in this module. `pow`, `sin` and
    /// `cos` are clause 9.2 *recommended* operations that no mainstream libm rounds correctly,
    /// so computing them here changes the answer in the last bit; `squareRoot` is a clause
    /// 5.4.1 *required* operation, every platform implements it as a correctly rounded
    /// hardware instruction, and so this implementation agrees with the host bit-for-bit on
    /// every argument on which IEEE 754 fixes an answer at all. Computing it in-tree is
    /// therefore not about changing the result but about not having to trust that the host
    /// conforms — and about giving the tests an exact oracle, which the other three lack.
    ///
    /// Correct rounding here is a proof rather than an error budget. `integerSqrt` returns
    /// `floor(sqrt scaled)` exactly, so the true root lies in `[root, root + 1)` and equals
    /// `root` precisely when the remainder vanishes; `2 * root` with a sticky bit therefore
    /// names a value on the same side of every 53-bit rounding boundary as the truth. It can
    /// never sit *on* one: with the sticky bit set the value is odd and has at least 66 bits,
    /// while a midpoint has at most 54, and without it the root is `2^(sqrtGuardBits / 2)`
    /// times an integer of at most 27 bits and so is representable exactly. (Nor can the true
    /// square root of a double ever be a midpoint: that would need a 54-bit odd square root,
    /// whose square has 107 bits and is not a double.)
    let sqrt (x : float) : float = unroundedToDouble (sqrtUnrounded x)

    /// The square root at binary32, with the semantics of IEEE 754's `squareRoot` operation — which is what CoreCLR's
    /// `MathF.Sqrt` inherits from the `sqrtss`/`fsqrt` instruction the JIT emits for it: the same function as `sqrt`,
    /// correctly rounded, once, straight to binary32. The special cases are `sqrt`'s: each zero is its own square
    /// root, +infinity is +infinity, every other negative argument (-infinity included) gives the positive quiet NaN,
    /// and a NaN comes back quieted with its sign and payload.
    let sqrtSingle (x : float32) : float32 =
        // The argument is widened exactly, and the value `sqrt` rounds to binary64 is rounded to binary32 instead. A
        // widened float32 is a double, so `sqrt`'s argument holds for it unchanged: the value `(2 root + sticky)` is on
        // the same side of every rounding boundary as the true root, and with the sticky bit set it is odd with at least
        // 66 bits, so it cannot sit on a binary32 midpoint, which has at most 25; with the sticky bit clear it is the
        // exact root.
        //
        // Nor is the exact root of a float32 ever a binary32 midpoint, so no tie arises to break. A midpoint is `m 2^k`
        // for an odd `m` of 25 bits, and its square, `m^2 2^(2k)`, has the odd part `m^2`, which has 49 or 50 bits;
        // a float32's odd part has at most 24.
        //
        // `sqrtUnrounded` takes no shortcut, and no threshold arises at this width: the root of the smallest positive
        // float32, 2^-149, is 2^-74.5, and that of the largest, under 2^128, is under 2^64, so every root is a normal
        // float32.
        unroundedToSingle (sqrtUnrounded (widenSingle x))

    /// `ceiling x`, unrounded; see `ceiling`.
    let private ceilingUnrounded (x : float) : Unrounded =
        if Double.IsNaN x then
            // Both hardware instructions propagate a NaN operand with its sign and payload,
            // quietening a signalling one -- the same rule as `sqrt`, and likewise not a
            // place where platforms differ.
            Unrounded.NaN (quieted x)
        elif Double.IsInfinity x then
            // Already integral, and its sign is part of the answer.
            Unrounded.Infinity (Double.IsNegative x)
        elif x = 0.0 then
            // Already integral, and its sign is part of the answer. `x = 0.0` catches -0 as
            // well as +0, which is exactly what is wanted: both are returned unchanged.
            Unrounded.Zero (Double.IsNegative x)
        else

        // x = mantissa * 2^exponent exactly, with the sign carried by the mantissa.
        let mantissa, exponent = decompose x

        if exponent >= 0 then
            // An integer times a non-negative power of two is already integral, so the answer
            // is `x` itself.
            Unrounded.Dyadic (mantissa, exponent)
        else

        // `>>>` on a `BigInteger` is an arithmetic shift, so `truncated` is the floor of
        // `mantissa / 2^-exponent` for a negative mantissa as well as a positive one. The
        // ceiling is one more than the floor exactly when something was discarded.
        let shift = -exponent
        let truncated = mantissa >>> shift

        let ceiled =
            if (truncated <<< shift) = mantissa then
                truncated
            else
                truncated + BigInteger.One

        if ceiled.IsZero then
            // Only reachable from -1 < x < 0, whose ceiling clause 5.9 gives as -0. This case
            // has to be handled here because a `Dyadic` takes its sign from its mantissa and so
            // cannot tell a zero that came from below from one that came from above.
            Unrounded.Zero true
        else
            // The exact answer, and a double: `ceiled` is an integer of at most 53 bits, since
            // `exponent < 0` bounds `|x|` below 2^52.
            Unrounded.Dyadic (ceiled, 0)

    /// The smallest integral double at or above `x`, with the semantics of IEEE 754's
    /// `roundToIntegralTowardPositive` (clause 5.9) — which is what CoreCLR's `Math.Ceiling`
    /// inherits from the `roundsd`/`frintp` instruction the JIT emits for it.
    ///
    /// This is the least approximate function in the module: no rounding is involved at all.
    /// Clause 5.9 makes the result exact, and every double's ceiling is itself a double
    /// (a non-integral double has magnitude below 2^52, so adding one to its truncation
    /// cannot leave the exactly-representable integers), so there is no error term to budget
    /// and nothing for the fixed-point machinery above to do. It lives here beside `sqrt` for
    /// the same reason that one does: to keep the promise this runtime's own rather than a
    /// property of the host that recorded the run, and to give the tests an exact oracle.
    ///
    /// The two signs that are easy to get wrong are both specified rather than open: the
    /// `roundToIntegral` operations take the sign of a zero result from the operand. So the
    /// ceiling of an argument strictly between -1 and 0 is *negative* zero rather than
    /// positive, and the ceiling of a negative zero is that same negative zero. C says the
    /// same of `ceil` (C17 F.10.6.1), and the hardware obeys, so these are asserted against
    /// the host in `TestDeterministicMath` rather than merely chosen here.
    let ceiling (x : float) : float = unroundedToDouble (ceilingUnrounded x)

    /// The smallest integral float32 at or above `x`, with the semantics of IEEE 754's `roundToIntegralTowardPositive`
    /// — which is what CoreCLR's `MathF.Ceiling` inherits from the `roundss`/`frintp` instruction the JIT emits for it:
    /// the same operation as `ceiling`, at binary32, and exact. Its signs are `ceiling`'s: the ceiling of an argument
    /// in (-1, 0) is -0, each zero and each infinity is its own ceiling, and a NaN comes back quieted with its sign and
    /// payload.
    let ceilingSingle (x : float32) : float32 =
        // The argument is widened exactly, and the exact value `ceiling` rounds to binary64 is rounded to binary32
        // instead, which is exact too: from 2^23 up a float32 is already integral, and so is its own ceiling, and below
        // that its ceiling is an integer of magnitude at most 2^23, which is a float32.
        unroundedToSingle (ceilingUnrounded (widenSingle x))

    /// `floor x`, unrounded; see `floor`.
    let private floorUnrounded (x : float) : Unrounded =
        if Double.IsNaN x then
            // Both hardware instructions propagate a NaN operand with its sign and payload,
            // quietening a signalling one -- the same rule as `ceiling`.
            Unrounded.NaN (quieted x)
        elif Double.IsInfinity x then
            // Already integral, and its sign is part of the answer.
            Unrounded.Infinity (Double.IsNegative x)
        elif x = 0.0 then
            // Already integral, and its sign is part of the answer. `x = 0.0` catches -0 as
            // well as +0, which is exactly what is wanted: both are returned unchanged.
            Unrounded.Zero (Double.IsNegative x)
        else

        // x = mantissa * 2^exponent exactly, with the sign carried by the mantissa.
        let mantissa, exponent = decompose x

        if exponent >= 0 then
            // An integer times a non-negative power of two is already integral, so the answer
            // is `x` itself.
            Unrounded.Dyadic (mantissa, exponent)
        else

        // `>>>` on a `BigInteger` is an arithmetic shift, so this is the floor of
        // `mantissa / 2^-exponent` for a negative mantissa as well as a positive one, which is
        // the whole of the answer.
        let floored = mantissa >>> -exponent

        if floored.IsZero then
            // Only reachable from 0 < x < 1, whose floor clause 5.9 gives as +0. Stated rather
            // than left to a `Dyadic`, which takes its sign from its mantissa and so would give
            // +0 here only because a `BigInteger` zero carries no sign.
            Unrounded.Zero false
        else
            // The exact answer, and a double: `floored` is an integer of at most 53 bits, since
            // `exponent < 0` bounds `|x|` below 2^52.
            Unrounded.Dyadic (floored, 0)

    /// The largest integral double at or below `x`, with the semantics of IEEE 754's
    /// `roundToIntegralTowardNegative` (clause 5.9) — which is what CoreCLR's `Math.Floor`
    /// inherits from the `roundsd`/`frintm` instruction the JIT emits for it.
    ///
    /// Exact, like `ceiling` and for the same reasons: clause 5.9 fixes the result, and every
    /// double's floor is itself a double (a non-integral double has magnitude below 2^52, so
    /// subtracting one from its truncation cannot leave the exactly-representable integers).
    /// There is no error term to budget and nothing for the fixed-point machinery above to do.
    ///
    /// The signs of a zero result are specified rather than open, as for `ceiling`: the
    /// `roundToIntegral` operations take the sign of a zero result from the operand. So the
    /// floor of an argument strictly between 0 and 1 is *positive* zero, and the floor of a
    /// negative zero is that same negative zero; an argument strictly between -1 and 0 floors
    /// to -1, not to a zero. C says the same of `floor` (C17 F.10.6.3), and the hardware obeys,
    /// so these are asserted against the host in `TestDeterministicMath` rather than merely
    /// chosen here.
    let floor (x : float) : float = unroundedToDouble (floorUnrounded x)

    /// The largest integral float32 at or below `x`, with the semantics of IEEE 754's `roundToIntegralTowardNegative`
    /// — which is what CoreCLR's `MathF.Floor` inherits from the `roundss`/`frintm` instruction the JIT emits for it:
    /// the same operation as `floor`, at binary32, and exact. Its signs are `floor`'s: the floor of an argument in
    /// (0, 1) is +0, each zero and each infinity is its own floor, and a NaN comes back quieted with its sign and
    /// payload.
    let floorSingle (x : float32) : float32 =
        // The argument is widened exactly, and the exact value `floor` rounds to binary64 is rounded to binary32
        // instead, which is exact too: from 2^23 up a float32 is already integral, and so is its own floor, and below
        // that its floor is an integer of magnitude at most 2^23, which is a float32.
        unroundedToSingle (floorUnrounded (widenSingle x))

    /// `truncate x`, unrounded; see `truncate`.
    let private truncateUnrounded (x : float) : Unrounded =
        if Double.IsNaN x then
            // Both hardware instructions propagate a NaN operand with its sign and payload,
            // quietening a signalling one -- the same rule as `ceiling`.
            Unrounded.NaN (quieted x)
        elif Double.IsInfinity x then
            // Already integral, and its sign is part of the answer.
            Unrounded.Infinity (Double.IsNegative x)
        elif x = 0.0 then
            // Already integral, and its sign is part of the answer. `x = 0.0` catches -0 as
            // well as +0, which is exactly what is wanted: both are returned unchanged.
            Unrounded.Zero (Double.IsNegative x)
        else

        // x = mantissa * 2^exponent exactly, with the sign carried by the mantissa.
        let mantissa, exponent = decompose x

        if exponent >= 0 then
            // An integer times a non-negative power of two is already integral, so the answer
            // is `x` itself.
            Unrounded.Dyadic (mantissa, exponent)
        else

        // `>>>` on a `BigInteger` is an arithmetic shift, so `floored` is the floor of
        // `mantissa / 2^-exponent` for a negative mantissa as well as a positive one. Rounding
        // towards zero is that floor above zero, and one more than it below zero whenever
        // something was discarded -- the asymmetry `ceiling` has the other way round.
        let shift = -exponent
        let floored = mantissa >>> shift

        let truncated =
            if mantissa.Sign < 0 && (floored <<< shift) <> mantissa then
                floored + BigInteger.One
            else
                floored

        if truncated.IsZero then
            // Reachable from either side: -1 < x < 0 gives -0 and 0 < x < 1 gives +0. This case
            // has to be handled here because a `Dyadic` takes its sign from its mantissa and so
            // cannot tell a zero that came from below from one that came from above.
            Unrounded.Zero (Double.IsNegative x)
        else
            // The exact answer, and a double: `truncated` is an integer of at most 53 bits, since
            // `exponent < 0` bounds `|x|` below 2^52.
            Unrounded.Dyadic (truncated, 0)

    /// `x` with its fractional part discarded, with the semantics of IEEE 754's
    /// `roundToIntegralTowardZero` (clause 5.9) — which is what CoreCLR's `Math.Truncate`
    /// inherits from the `roundsd`/`frintz` instruction the JIT emits for it.
    ///
    /// Exact, like `ceiling` and for the same reasons: clause 5.9 fixes the result, and every
    /// double's truncation is itself a double (truncation only ever moves a value towards zero,
    /// so it cannot leave the exactly-representable integers). There is no error term to budget
    /// and nothing for the fixed-point machinery above to do.
    ///
    /// `Math.Truncate` is neither of the two shapes the rest of this module meets. Unlike
    /// `ceiling` it is not `InternalCall`: it has an IL body. But unlike `round`, whose body at
    /// least computes the answer, this one is `ModF(d, &d); return d;` — and `ModF` *is*
    /// `InternalCall` with no IL, so the body only names the platform C library's `modf` rather
    /// than defining anything. The operation is therefore named here as the other two are.
    /// https://github.com/dotnet/runtime/blob/7706f546bac1a99b3d891afe3591dc88c67f0cc4/src/libraries/System.Private.CoreLib/src/System/Math.cs#L1489-L1494
    ///
    /// The signs of a zero result are specified rather than open, as for `ceiling` and `round`:
    /// the `roundToIntegral` operations take the sign of a zero result from the operand. Every
    /// argument strictly between -1 and 1 truncates to a zero, and that zero is negative exactly
    /// when the argument was — so this is the one operation of the three where *both* signs of
    /// zero are reachable from a non-zero argument. C says the same of `trunc` (C17 F.10.6.8),
    /// and the hardware obeys, so these are asserted against the host in `TestDeterministicMath`
    /// rather than merely chosen here.
    ///
    /// A *signalling* NaN argument is the one place where the host is not an oracle, and it is
    /// this operation's two-implementation problem again: `frintz`/`roundsd` quieten it, but the
    /// managed body the JIT falls back to reaches `modf`, which on Apple's libm returns it
    /// unchanged. This runtime follows the instruction, which is also what `ceiling` and `round`
    /// do on every route. Measured, that is the whole of the difference between the two: they
    /// agree on every other NaN shape, on every named special value, and on a two-million-point
    /// sweep of the bit space.
    let truncate (x : float) : float = unroundedToDouble (truncateUnrounded x)

    /// `x` with its fractional part discarded, at binary32, with the semantics of IEEE 754's
    /// `roundToIntegralTowardZero` — which is what CoreCLR's `MathF.Truncate` inherits from the `roundss`/`frintz`
    /// instruction the JIT emits for it: the same operation as `truncate`, at binary32, and exact. Its signs are
    /// `truncate`'s: an argument in (-1, 1) truncates to the zero of its own sign, each zero and each infinity is its own
    /// truncation, and a NaN comes back quieted with its sign and payload.
    let truncateSingle (x : float32) : float32 =
        // The argument is widened exactly, and the exact value `truncate` rounds to binary64 is rounded to binary32
        // instead, which is exact too: from 2^23 up a float32 is already integral, and so is its own truncation, and
        // below that its truncation is an integer of smaller magnitude, which is a float32.
        unroundedToSingle (truncateUnrounded (widenSingle x))

    /// The integral double nearest to `x`, ties going to the even one, with the semantics of
    /// IEEE 754's `roundToIntegralTiesToEven` (clause 5.9) — which is what CoreCLR's
    /// `Math.Round(double)` means.
    ///
    /// Exact, like `ceiling` and for the same reasons: clause 5.9 fixes the result, and every
    /// double's rounding is itself a double (a non-integral double has magnitude below 2^52, so
    /// stepping to the next integer cannot leave the exactly-representable integers). There is
    /// no error term to budget and nothing for the fixed-point machinery above to do.
    ///
    /// `Math.Round` is the odd one out among the `System.Math` primitives implemented here in
    /// that CoreCLR gives it an IL body rather than declaring it `InternalCall`. That body is
    /// not a definition, though: it is a managed emulation of the instruction the JIT actually
    /// emits (`roundsd` with mode 0, or `frintn`), and it obtains ties-to-even from the ambient
    /// rounding mode by computing `(a + 2^52) - 2^52`. Running it would make the answer a
    /// property of whatever performed that addition, which is the class of dependency this
    /// module exists to remove, so the operation is named here instead of inherited.
    ///
    /// The two signs that are easy to get wrong are both specified rather than open. As for
    /// `ceiling`, the `roundToIntegral` operations take the sign of a zero result from the
    /// operand — so the rounding of an argument in [-1/2, 0) is *negative* zero, and the
    /// rounding of a negative zero is that same negative zero. And the tie-break is towards the
    /// even neighbour in both directions: 2.5 and 3.5 both give 2.0 and 4.0 respectively rather
    /// than moving consistently away from zero. Both are asserted against the host in
    /// `TestDeterministicMath`.
    let round (x : float) : float =
        if Double.IsNaN x then
            // Both hardware instructions propagate a NaN operand with its sign and payload,
            // quietening a signalling one -- the same rule as `ceiling`.
            quieted x
        elif Double.IsInfinity x || x = 0.0 then
            // Already integral, and their signs are part of the answer. `x = 0.0` catches -0 as
            // well as +0, which is exactly what is wanted: both are returned unchanged.
            x
        else

        // x = mantissa * 2^exponent exactly, with the sign carried by the mantissa.
        let mantissa, exponent = decompose x

        if exponent >= 0 then
            // An integer times a non-negative power of two is already integral.
            x
        else

        // `>>>` on a `BigInteger` is an arithmetic shift, so `truncated` is the floor of
        // `mantissa / 2^-exponent` for a negative mantissa as well as a positive one, and
        // `remainder` is therefore the non-negative distance up from it. The two candidate
        // answers are `truncated` and `truncated + 1`; `remainder` against half the divisor
        // says which is nearer, and the parity of `truncated` breaks an exact tie. (Exactly
        // one of the two candidates is even, so "keep `truncated` when it is even" is the
        // same rule as "choose the even one".)
        let shift = -exponent
        let truncated = mantissa >>> shift
        let remainder = mantissa - (truncated <<< shift)
        // `shift` is at least 1 here, since `exponent < 0`.
        let half = BigInteger.One <<< (shift - 1)

        let rounded =
            if remainder > half || (remainder = half && not truncated.IsEven) then
                truncated + BigInteger.One
            else
                truncated

        if rounded.IsZero then
            // Only reachable from -1/2 <= x < 0 and from 0 < x <= 1/2. Clause 5.9 gives the
            // result the operand's sign; this case has to be handled here because
            // `roundToDouble` takes the sign from its mantissa and so cannot tell a zero that
            // came from below from one that came from above.
            if Double.IsNegative x then -0.0 else 0.0
        else
            // Exact: `exponent < 0` bounds `|x|` below 2^52, so `|rounded|` is at most 2^52 and
            // is an integer of at most 53 bits.
            roundToDouble rounded 0

    /// Number of fractional bits carried by the value of pi used for trigonometric range
    /// reduction. This is not the accuracy of the answer, which `fractionBits` governs; it
    /// is the accuracy needed to *subtract* a multiple of pi/2 from an argument that may be
    /// as large as 2^1024 without the difference becoming meaningless. Every bit of the
    /// argument's exponent is a bit of pi consumed by that subtraction, so this must exceed
    /// 1024 by whatever margin the reduced argument is then wanted to.
    let internal piBits : int = 1500

    /// The fractional bits pi is summed to beyond `piBits`, so that it can be rounded to `piBits` places rather
    /// than carry the series' own error there.
    let private piGuardBits : int = 64

    /// `atan(1/n)` in fixed point with `bits` fractional bits, by its alternating series
    /// `1/n - 1/(3n^3) + 1/(5n^5) - ...`, for `n` of at least 2.
    ///
    /// Off by under `K / 2 + 1` units, for `K` the number of terms summed, those `k` with `n^(2k + 1)` at most
    /// 2^`bits`. Flooring a floor by an integer is flooring once, so the running term is exactly the floor of
    /// 2^`bits` / `n^(2k + 1)`, and each contribution the floor of 2^`bits` / ((2k + 1) `n^(2k + 1)`), under a unit
    /// below its exact value; the contributions alternate in sign, so the errors of either sign number at most
    /// `K / 2` rounded up; and the loop stops at the first term below a unit, leaving a tail under a unit.
    let private atanReciprocal (bits : int) (n : int) : BigInteger =
        let nSquared = BigInteger (n * n)
        let mutable term = (BigInteger.One <<< bits) / BigInteger n
        let mutable acc = BigInteger.Zero
        let mutable k = 0

        while not term.IsZero do
            let contribution = term / BigInteger (2 * k + 1)
            acc <- (if k % 2 = 0 then acc + contribution else acc - contribution)
            term <- term / nSquared
            k <- k + 1

        acc

    /// pi in fixed point with `piBits + piGuardBits` fractional bits, by Machin's formula
    /// `pi = 16 atan(1/5) - 4 atan(1/239)`, off by under `piWideSlack` units. Computed rather than transcribed so
    /// that there is no hand-copied constant to get wrong.
    let private piWide : BigInteger =
        let bits = piBits + piGuardBits

        (BigInteger 16 * atanReciprocal bits 5)
        - (BigInteger 4 * atanReciprocal bits 239)

    /// What `piWide` can be off by, in units of its last place.
    let private piWideSlack : BigInteger =
        // At 1564 places `atanReciprocal` sums 337 terms for 1/5 (5^673 is under 2^1564, 5^675 over) and 99 for
        // 1/239 (239^197 under, 239^199 over), so the first is off by under 170 units and the second by under 51,
        // and `16 * 170 + 4 * 51` is under 2^12.
        BigInteger.One <<< 12

    /// pi / 2^`halvings` with `piBits` fractional bits, correctly rounded. Fails unless every value within
    /// `piWideSlack` of `piWide`, as pi is, rounds to the same integer, so that the rounding is decided.
    let private roundPi (halvings : int) : BigInteger =
        let shift = piGuardBits + halvings

        let roundAt (value : BigInteger) : BigInteger =
            (value + (BigInteger.One <<< (shift - 1))) >>> shift

        let rounded = roundAt piWide

        if
            roundAt (piWide - piWideSlack) <> rounded
            || roundAt (piWide + piWideSlack) <> rounded
        then
            failwith
                $"DeterministicMath: pi / 2^%i{halvings} lies within 2^-%i{piBits + piGuardBits - 12} of a rounding boundary at %i{piBits} places, so %i{piGuardBits} guard bits cannot decide its rounding"

        rounded

    /// pi in fixed point with `piBits` fractional bits, correctly rounded: within half a unit,
    /// 2^-(`piBits` + 1). `TestDeterministicMath` checks it against a pi computed by another formula and
    /// series, and its first sixty decimal digits against the published expansion.
    let internal pi : BigInteger = roundPi 0

    /// pi/2, the period of the quadrant reduction below, in fixed point with `piBits` fractional bits, correctly
    /// rounded: within half a unit, 2^-(`piBits` + 1). Rounded from `piWide` rather than halved from `pi`, which
    /// would add a floor's half unit to `pi`'s.
    let internal piOverTwo : BigInteger = roundPi 1

    /// 2/pi, used to find how many quarter-turns an argument contains. Dividing once here
    /// turns the per-call reduction into a multiplication. The exponent is `2 piBits + 1`
    /// rather than `2 piBits` because `pi` is itself scaled by 2^`piBits`: the quotient of
    /// 2^(2 piBits + 1) by `pi` is 2^`piBits` times 2/pi, which is what the callers want.
    /// Off by under 1.2 units of 2^-`piBits`: the floor costs under one, and `pi`'s half unit
    /// moves the quotient by under `(2 / pi^2) / 2`, a tenth of one.
    let private twoOverPi : BigInteger = (BigInteger.One <<< ((2 * piBits) + 1)) / pi

    /// `sin` or `cos` of a fixed-point argument, by the shared alternating series
    /// `t0 - t0 r^2/((k+1)(k+2)) + ...`; seeding it with `(r, 1)` gives sin r, with
    /// `(1, 0)` cos r, and with `(1, 1)` sin r / r. Callers keep |r| below about pi/4, so the
    /// factorial denominators dominate immediately and the loop runs about 30 times.
    ///
    /// For `rSquared` the floor of `r^2` at `fractionBits` places and |r| at most 0.7854, just over
    /// pi/4, the sum is off from the exact series by under 16 units, 2^-252. Every truncation is toward
    /// zero and `rSquared` is floored, so each term falls short of the exact term in magnitude, never
    /// passing it, and the shortfalls alternate in sign as the terms do; a term after the last one summed
    /// falls short by all of itself. A term's shortfall is the last one's times `r^2 / ((k + 1)(k + 2))`,
    /// plus under `1 / ((k + 1)(k + 2))` of the last term's value from flooring `r^2`, plus the two
    /// truncations' `1 + 1 / ((k + 1)(k + 2))` units; and it is never more than the exact term itself.
    /// Summed over the terms of either parity that is under 16 units.
    let internal trigSeries (initialTerm : BigInteger) (initialIndex : int) (rSquared : BigInteger) : BigInteger =
        let mutable term = initialTerm
        let mutable acc = BigInteger.Zero
        let mutable k = initialIndex

        while not term.IsZero do
            acc <- acc + term
            term <- -(mulFixed term rSquared) / BigInteger ((k + 1) * (k + 2))
            k <- k + 2

        acc

    /// The number of significant bits a reduced argument must retain for the accuracy
    /// arguments on `sin`, `cos` and `tan` to hold. A double's significand is 53 of those, so this
    /// leaves a factor of two in hand over what correct rounding needs.
    let internal reducedArgumentFloor : int = 128

    /// Reduce a finite `x` modulo pi/2. Returns `(quadrant, r)` where `quadrant` is
    /// `k % 4` for the nearest integer `k` of quarter-turns in |x|, and `r` approximates
    /// `|x| - k pi/2` as a fixed-point value with `fractionBits` fractional bits satisfying
    /// |r| <= pi/4. `r` is the remainder against a `piOverTwo` within half a unit of pi/2,
    /// floored: `|x| - k pi/2 - r` lies in `[-e, 2^-fractionBits + e)` for `e = k 2^-(piBits + 1)`,
    /// which is under 2^-477 for any double.
    ///
    /// Sign is not part of the result: both `sin` and `cos` are determined on all of the
    /// reals by their behaviour on |x| together with a parity rule, so folding the sign in
    /// here would only give each caller a second thing to undo.
    ///
    /// This is Payne–Hanek reduction with the table replaced by a single wide constant.
    /// The subtraction `|x| - k pi/2` cancels every bit of `|x|`'s exponent, so `pi` must be
    /// known to `piBits` places for the difference to retain `piBits - 1024` of them; that
    /// is what makes a naive `x % (2 pi)` in double arithmetic useless above a few dozen
    /// bits and why `piBits` is what it is.
    let internal reduceModuloQuarterTurn (x : float) : int * BigInteger =
        let mantissa, exponent = decompose (abs x)

        // |x| (2/pi), with `piBits` fractional bits. The error is under 1.2 |x| 2^-piBits from
        // `twoOverPi`, and a unit of 2^-piBits from the shift, under 2^-475 for any double,
        // which decides `k` correctly unless |x| (2/pi) is within that of a half-integer — and
        // a `k` off by one is harmless anyway, since it only widens |r| past pi/4 by pi/2 times
        // that negligible amount.
        let scaledByTwoOverPi = mantissa * twoOverPi

        let quarterTurns =
            if exponent >= 0 then
                scaledByTwoOverPi <<< exponent
            else
                scaledByTwoOverPi >>> -exponent

        let k = (quarterTurns + (BigInteger.One <<< (piBits - 1))) >>> piBits

        // `exponent` is at least -1074 and `piBits` far exceeds that, so this shift is
        // left and `|x|` is represented exactly.
        let xFixed = mantissa <<< (exponent + piBits)

        // `piOverTwo` is within half a unit of pi/2, so the error here is under `k` 2^-(piBits + 1);
        // `k` is at most 2^1024 / (pi/2), under 2^1023.4, so that is under 2^-477.
        let reduced = xFixed - (k * piOverTwo)

        // |r| <= pi/4 is what makes the series in `cos` converge, and the arithmetic above
        // delivers it without the caller arranging anything. Checked anyway, because the
        // failure mode is not a wrong answer: a reduction that
        // returns a large `r` makes the alternating series grow for as many terms as it
        // takes the factorial to overtake `r^2`, which for a badly wrong `r` is longer than
        // anyone will wait. A loud failure beats a hang.
        // The slack is 2^-64: far above the 2^-474 by which a `k` off by one can
        // overshoot pi/4, and far below the pi/4 itself, so this catches only real breakage.
        let quarterTurnCeiling = (pi >>> 2) + (BigInteger.One <<< (piBits - 64))

        if BigInteger.Abs reduced > quarterTurnCeiling then
            failwith
                $"DeterministicMath: reducing %.17g{x} modulo pi/2 left a remainder outside [-pi/4, pi/4]; the reduction is broken, not merely imprecise"

        // Down to the working precision. The shift floors rather than rounds, which costs
        // at most one unit in the last place of the result.
        (int (k &&& BigInteger 3)), (reduced >>> (piBits - fractionBits))

    /// Fails unless `r`, the reduced argument `reduceModuloQuarterTurn` gave for `x`, keeps at least
    /// `reducedArgumentFloor` significant bits, which the accuracy arguments below assume wherever a result is
    /// proportional to `r`. `x` is passed only so that the failure can name the argument that produced it.
    let private requireReducedArgumentFloor (x : float) (r : BigInteger) : unit =
        // `r` is less than 1, so its bit length as a fixed-point value *is* its number
        // of significant bits.
        let significantBits = int ((BigInteger.Abs r).GetBitLength ())

        if significantBits < reducedArgumentFloor then
            failwith
                $"DeterministicMath: reducing %.17g{x} modulo pi/2 left a remainder with only %i{significantBits} significant bits, below the %i{reducedArgumentFloor} this implementation's accuracy argument assumes; the reduced argument needs to be carried at more than %i{fractionBits} places"

    /// `sin r` or `cos r` for a reduced argument `r`, which both entry points below want
    /// depending on which residue their argument fell into, in fixed point with `fractionBits`
    /// fractional bits. `x` is passed only so that a failure can name the argument that produced
    /// it.
    ///
    /// The precision floor is checked on the sine branch alone: `cos r` is at least
    /// cos(pi/4) in magnitude for any `r` the reduction can return, so it is insensitive to
    /// how many bits `r` kept, whereas `sin r` is proportional to `r` itself and inherits
    /// whatever cancellation the reduction suffered.
    let private evaluateReducedFixed (x : float) (isSine : bool) (r : BigInteger) : BigInteger =
        if isSine then
            requireReducedArgumentFloor x r

        let rSquared = mulFixed r r

        if isSine then
            trigSeries r 1 rSquared
        else
            trigSeries scale 0 rSquared

    /// `cos x`, unrounded; see `cos` for the accuracy argument.
    let private cosUnrounded (x : float) : Unrounded =
        // No case overrides a NaN operand, so unlike `pow` this needs no separate
        // signalling test: `quieted` is the identity on a NaN that is already quiet.
        if Double.IsNaN x then
            Unrounded.NaN (quieted x)
        elif Double.IsInfinity x then
            // A domain error: an infinite argument names no point on the circle.
            Unrounded.NaN quietNaN
        else

        let quadrant, r = reduceModuloQuarterTurn x

        // cos(k pi/2 + r) is cos(r), -sin(r), -cos(r), sin(r) as k runs through the
        // residues mod 4.
        let magnitude = evaluateReducedFixed x (quadrant % 2 = 1) r

        // Quadrants 1 and 2 are the half-turn on which cosine is negative.
        Unrounded.Dyadic (
            (if quadrant = 1 || quadrant = 2 then
                 -magnitude
             else
                 magnitude),
            -fractionBits
        )

    /// The cosine of `x` in radians, with the semantics of IEEE 754 / C99 `cos` — which is
    /// what CoreCLR's `Math.Cos` inherits from the platform C library.
    ///
    /// Accuracy: the argument is reduced modulo pi/2 against a `piBits`-place pi/2, and the
    /// remainder floored to `fractionBits` places, so the reduced argument `r` is off by under
    /// 2^-256 + 2^-477 (`reduceModuloQuarterTurn`); the series that follows is off by under 2^-252
    /// (`trigSeries`). For the two quadrants answering ±cos(r) the result is at least cos(pi/4) in
    /// magnitude, and `r`'s error moves it by at most sin(pi/4) times that, so its relative error is
    /// under 2^-251. For the two answering ±sin(r) the result is proportional to `r` itself: it is
    /// off by under 17 units of 2^-256, and |sin r| is at least 0.9 |r|, so the relative error is
    /// under 2^-251 / |r|, set by how much cancellation the reduction suffered.
    ///
    /// The reduced argument therefore has to stay clear of zero, and it does: the doubles
    /// nearest an odd multiple of pi/2 leave |r| near 2^-61 (Kahan's worst case for binary64
    /// reduction, 6381956970095103 * 2^797, is the standard witness and `TestDeterministicMath`
    /// measures it), which leaves `r` about 195 significant bits and the result a relative error
    /// under 2^-190. `reducedArgumentFloor` asserts
    /// a bound two-and-a-half times weaker than that rather than trusting the claim: if it
    /// ever fires, the fix is to carry the reduced argument at more than `fractionBits`
    /// places, not to relax the bound.
    let cos (x : float) : float = unroundedToDouble (cosUnrounded x)

    /// The cosine at binary32, with the semantics of C17 `cosf` (F.10.1.5) — which is what CoreCLR's
    /// `MathF.Cos` inherits from the platform C library: the same function as `cos`, correctly
    /// rounded, once, straight to binary32. The special cases are `cos`'s: cos(±0) is 1,
    /// cos(±infinity) is the positive quiet NaN, and a NaN comes back quieted with its sign and
    /// payload.
    let cosSingle (x : float32) : float32 =
        // The argument is widened exactly, and the unrounded value `cos` rounds to binary64 is rounded
        // to binary32 instead. `cos` takes no small-argument shortcut, so no threshold needs
        // justifying at this width, and its accuracy argument covers binary32 with room to spare.
        //
        // A float32 is below 2^128 in magnitude, far inside the 2^1024 `piBits` is chosen for. Below
        // pi/4 no quarter-turn is taken, `r` is the argument itself, exactly, since every float32 is a
        // multiple of 2^-149, and the answer is cos(r), at least cos(pi/4). From pi/4 up, a float32 is
        // more than 2^-30 from every non-zero multiple of pi/2 (16367173 * 2^72 is the nearest, about
        // 2^-29.21 away, which `TestDeterministicMath` finds exactly, binade by binade), so in the
        // quadrants answering ±sin(r), `r` keeps at least 225 significant bits and the cosine is above
        // 2^-31 in magnitude. So the unrounded value is within 2^-251 of the cosine at every float32
        // (the series' truncation, under 2^-252, and `r`'s, under 2^-256 + 2^-477, set that), which is
        // under 2^-196 of a binary32 ulp of the result, an ulp being more than 2^-24 of the value it belongs
        // to. So it rounds correctly at every float32 whose cosine lies further than that from a
        // binary32 midpoint. It never lies on one, the cosine of a non-zero rational being
        // transcendental (Lindemann–Weierstrass), and cos(0) is 1.
        //
        // How near one it can come is the table maker's dilemma, which an error budget cannot settle,
        // so it was searched: MPFR, at 120 bits, put the cosine of every non-negative finite float32
        // further than 2^-26 ulp from every binary32 midpoint except at 41 of them, the nearest about
        // 2^-32 ulp from one. Outside those 41, 2^-26 ulp is far more than the 2^-196 the value can be
        // off by, so it rounds correctly; `TestDeterministicMath` checks `cosSingle` on each of the 41
        // at both signs. A negative argument's cosine is its magnitude's, the reduction taking |x|.
        unroundedToSingle (cosUnrounded (widenSingle x))

    /// Below this magnitude `sin x` is answered by `x` itself rather than by the reduction
    /// and the series.
    ///
    /// Two facts meet here. Downwards: the reduction narrows its result to `fractionBits`
    /// fractional bits, so an argument below 2^-`fractionBits` reduces to nothing at all and
    /// one below 2^-(`fractionBits` - `reducedArgumentFloor`) keeps too few bits for the
    /// accuracy argument — this is exactly the magnitude at which `evaluateReducedFixed` would
    /// start to complain, hence the definition in terms of those two constants rather than
    /// a literal. `cos` needs no such bound because its answer near zero is 1 regardless.
    ///
    /// Upwards: `x - sin x` is about x^3/6, which stays under half an ulp of `x` until |x|
    /// reaches roughly 2^-25.2, so returning the argument is the correctly rounded answer
    /// anywhere below that. The threshold sits a hundred octaves inside that region, and
    /// `TestDeterministicMath` checks the whole of the gap rather than the boundary alone.
    ///
    /// At binary32 the shortcut is right below 2^-12: in the binade [2^k, 2^(k+1)), `x - sin x`
    /// is under 2^(3k + 3) / 6, which for k <= -13 is under 2^(k - 25), half the gap to the
    /// float32 next below `x` even at a power of two. So the threshold sits over a hundred
    /// octaves inside that region too. A float32 below it is a subnormal, which the shortcut
    /// returns exactly.
    let private smallArgumentThreshold : float =
        roundToDouble BigInteger.One (reducedArgumentFloor - fractionBits)

    /// `sin x`, unrounded; see `sin` for the accuracy argument.
    let private sinUnrounded (x : float) : Unrounded =
        if Double.IsNaN x then
            Unrounded.NaN (quieted x)
        elif Double.IsInfinity x then
            // A domain error, as for `cos`.
            Unrounded.NaN quietNaN
        elif x = 0.0 then
            // Clause 9.2.1 gives sin(±0) = ±0. A `Dyadic` zero would lose the sign.
            Unrounded.Zero (Double.IsNegative x)
        elif abs x < smallArgumentThreshold then
            Unrounded.Dyadic (decompose x)
        else

        let quadrant, r = reduceModuloQuarterTurn x

        // sin(k pi/2 + r) is sin(r), cos(r), -sin(r), -cos(r) as k runs through the
        // residues mod 4 — the cosine table rotated by one, since the reduction is shared.
        let magnitude = evaluateReducedFixed x (quadrant % 2 = 0) r

        // Quadrants 2 and 3 are the half-turn on which the sine of |x| is negative.
        let atMagnitude =
            if quadrant = 2 || quadrant = 3 then
                -magnitude
            else
                magnitude

        // The reduction took |x|, so the oddness of sine is applied here.
        Unrounded.Dyadic ((if Double.IsNegative x then -atMagnitude else atMagnitude), -fractionBits)

    /// The sine of `x` in radians, with the semantics of IEEE 754 / C99 `sin` — which is what
    /// CoreCLR's `Math.Sin` inherits from the platform C library.
    ///
    /// The accuracy argument is the one written out over `cos`, with the two branches
    /// exchanged: here it is the *even* residues that answer ±sin(r) and so depend on how
    /// much of `r` survived the reduction.
    let sin (x : float) : float = unroundedToDouble (sinUnrounded x)

    /// The sine at binary32, with the semantics of C17 `sinf` (F.10.1.6) — which is what CoreCLR's
    /// `MathF.Sin` inherits from the platform C library: the same function as `sin`, correctly
    /// rounded, once, straight to binary32. The special cases are `sin`'s: sin(±0) is ±0,
    /// sin(±infinity) is the positive quiet NaN, and a NaN comes back quieted with its sign and
    /// payload.
    let sinSingle (x : float32) : float32 =
        // The argument is widened exactly, and the unrounded value `sin` rounds to binary64 is rounded
        // to binary32 instead. Its accuracy argument covers binary32 with room to spare.
        //
        // A float32 is below 2^128 in magnitude, far inside the 2^1024 `piBits` is chosen for. Below
        // pi/4 no quarter-turn is taken, and `r` is the argument itself, exactly, since every float32
        // is a multiple of 2^-149; from pi/4 up, a float32 is more than 2^-30 from every non-zero
        // multiple of pi/2 (16367173 * 2^72 is the nearest, about 2^-29.21 away, which
        // `TestDeterministicMath` finds exactly, binade by binade), so `r` keeps at least 225
        // significant bits, where a double can leave it as few as 195. So the unrounded value is
        // within 2^-123 relative of the sine at every float32 (the series' truncation, under 2^-252,
        // against the smallest sine it is asked for, about 2^-128, sets that), which is under 2^-99 of
        // a binary32 ulp of the result, an ulp being more than 2^-24 of the value it belongs to. So it
        // rounds correctly at every float32 whose sine lies further than that from a binary32
        // midpoint. It never lies on one, the sine of a non-zero rational being transcendental
        // (Lindemann–Weierstrass).
        //
        // How near one it can come is the table maker's dilemma, which an error budget cannot settle,
        // so it was searched: MPFR, at 120 bits, put the sine of every positive normal float32 further
        // than 2^-26 ulp from every binary32 midpoint except at 41 of them, the nearest about 2^-31
        // ulp from one. Outside those 41, 2^-26 ulp is far more than the 2^-99 the value can be off
        // by, so it rounds correctly; `TestDeterministicMath` checks `sinSingle` on each of the 41 at
        // both signs. A negative argument's sine is the negation of its magnitude's, and a subnormal
        // argument's lies within 2^-200 ulp of the argument itself, so far from any midpoint.
        unroundedToSingle (sinUnrounded (widenSingle x))

    /// The sine and the cosine of `x` together, as CoreCLR's private `Math.SinCos(double, double*,
    /// double*)` FCall computes them through the platform C library's `sincos`: exactly
    /// `(sin x, cos x)`, bit for bit, NaNs included.
    let sinCos (x : float) : float * float = sin x, cos x

    /// `sinCos` at binary32, as CoreCLR's private `MathF.SinCos(float, float*, float*)` FCall computes
    /// it through `sincosf`: exactly `(sinSingle x, cosSingle x)`, bit for bit, NaNs included.
    let sinCosSingle (x : float32) : float32 * float32 = sinSingle x, cosSingle x

    /// Below this magnitude `tanh x` is answered by `x` itself rather than by the fixed-point
    /// exponential.
    ///
    /// Two facts meet here. Downwards: `2|x|` has binary exponent at least `-30 - 52 + 1 = -81`
    /// above this threshold, so scaling it by `2^fractionBits` is an exact left shift and leaves
    /// over 220 significant bits in the fixed-point representation. Upwards: for `x > 0`,
    /// `0 < x - tanh x < x^3 / 3`, whereas half an ulp below `x` is at least `x * 2^-54` (for
    /// powers of two, and larger for non-powers and subnormals); `x^3 / 3 < x * 2^-54` holds for
    /// all `|x| < sqrt(3) * 2^-27 ≈ 2^-26.2`, so returning `x` is provably the correctly rounded
    /// answer everywhere below `2^-30`, with more than three octaves of margin.
    let private smallTanhThreshold : float = roundToDouble BigInteger.One -30

    /// At or above this magnitude `tanh x` saturates to `±1.0`.
    ///
    /// The midpoint between `1 - 2^-53` and `1.0` is `1 - 2^-54`, which `tanh x = 1 - 2/(e^(2x) + 1)`
    /// crosses at `(1/2) ln(2^55 - 1) ≈ 19.061547465398496`. Keeping the cutoff at `20.0` lets the
    /// fixed-point path decide the actual saturation boundary rather than hardcoding a constant,
    /// while bounding the integer shift `k = floor(2|x| / ln 2)` to at most 57.
    let private largeTanhThreshold : float = 20.0

    /// `tanh x`, unrounded; see `tanh` for the accuracy argument.
    let private tanhUnrounded (x : float) : Unrounded =
        // ±1, exactly.
        let signedOne =
            Unrounded.Dyadic (
                (if Double.IsNegative x then
                     BigInteger.MinusOne
                 else
                     BigInteger.One),
                0
            )

        if Double.IsNaN x then
            Unrounded.NaN (quieted x)
        elif Double.IsInfinity x then
            signedOne
        elif x = 0.0 then
            // Clause 9.2.1 gives tanh(±0) = ±0. A `Dyadic` zero would lose the sign.
            Unrounded.Zero (Double.IsNegative x)
        elif abs x < smallTanhThreshold then
            Unrounded.Dyadic (decompose x)
        elif abs x >= largeTanhThreshold then
            signedOne
        else

        // `|x|` is finite and lies in `[2^-30, 20.0)`, so `exponent >= -82` and
        // `exponent + 1 + fractionBits >= 175 > 0`: `u = 2|x|` is exact in fixed point.
        let mantissa, exponent = decompose (abs x)
        let u = mantissa <<< (exponent + 1 + fractionBits)

        let k = u / lnTwo
        let r = u - k * lnTwo
        let expU = expSmall r <<< int k
        let value = divFixed (expU - scale) (expU + scale)

        // Oddness is required by IEEE 754-2019 clause 9.2 for roundTiesToEven.
        Unrounded.Dyadic ((if Double.IsNegative x then -value else value), -fractionBits)

    /// The hyperbolic tangent of `x`, with the semantics of IEEE 754-2019 `tanh` / C17 F.10.2.6 —
    /// which is what CoreCLR's `Math.Tanh` inherits from the platform C library.
    ///
    /// Accuracy: for `2^-30 <= |x| < 20.0`, `u = 2|x|` is exact in fixed point at `fractionBits`
    /// places. Splitting `u = k ln 2 + r` with `k = floor(u / ln 2)` leaves `r` in `[0, ln 2)` and
    /// `0 <= k <= 57`. When `k = 0`, `r = u` is exact (no `lnTwo` error), `expSmall r` has error
    /// under `2^-249`, and `expU - scale` cancels `scale` exactly in `BigInteger` arithmetic, so
    /// `(expU - scale) / (expU + scale)` has absolute error under `2^-249` and relative error under
    /// `2^-219`. When `k >= 1`, `r` inherits at most `57 * 2^-247 < 2^-241` from `lnTwo`, so
    /// `expU = expSmall r <<< k` has relative error under `2^-240`; since
    /// `|E * d/dE ((E - 1)/(E + 1))| = 2E / (E + 1)^2 <= 1/2` and `tanh(|x|) >= 1/3`, the quotient
    /// has absolute error under `2^-241` and relative error under `2^-239`.
    ///
    /// The result is therefore correctly rounded unless the true value lies within `2^-219` relative
    /// of a midpoint between two doubles. It never lies exactly on one: a midpoint is rational, and
    /// for any non-zero double `x`, `2x` is a non-zero rational so `e^(2x)` — and hence
    /// `(e^(2x) - 1) / (e^(2x) + 1)` — is transcendental by Lindemann–Weierstrass.
    let tanh (x : float) : float = unroundedToDouble (tanhUnrounded x)

    /// The hyperbolic tangent at binary32, with the semantics of C17 `tanhf` (F.10.2.6) — which is what CoreCLR's
    /// `MathF.Tanh` inherits from the platform C library: the same function as `tanh`, correctly rounded, once, straight
    /// to binary32. The special cases are `tanh`'s: tanh(±0) is ±0, tanh(±infinity) is ±1, and a NaN comes back
    /// quieted with its sign and payload.
    let tanhSingle (x : float32) : float32 =
        // The argument is widened exactly, and the unrounded value `tanh` rounds to binary64 is rounded to binary32
        // instead. `tanhUnrounded`'s two shortcuts were chosen for binary64, so each is argued again at this width.
        //
        // Below 2^-30 it answers `x` itself. For a float32 `x` there, `0 < |x| - tanh |x| < |x|^3 / 3`. If `x` is
        // normal, half the gap to the float32 next below `|x|` is at least `|x| 2^-25` (exactly that at a power of
        // two), and `|x|^3 / 3` is under `|x| 2^-61`; if it is subnormal, half the gap is 2^-150 and `|x|^3 / 3` is
        // under 2^-378. Either way `x` is the correctly rounded answer. (MPFR puts the first float32 whose answer is not
        // its argument at 0x1.713746p-12, about 2^-11.5, so the shortcut sits more than eighteen octaves inside.)
        //
        // From 20 it answers ±1. There `1 - tanh |x| = 2 / (e^(2|x|) + 1)` is under `2 e^-40`, under 2^-56, far below
        // 2^-25, half the gap to the float32 next below 1, so ±1 is the correctly rounded answer. (MPFR puts the first
        // float32 whose answer is 1 at 0x1.205968p+3, about 9.0109.)
        //
        // Between, the value is the fixed-point quotient, within a relative 2^-219 of `tanh x` (the accuracy argument
        // on `tanh`), which is under 2^-195 of a binary32 ulp of the result, an ulp being more than 2^-24 of the value it
        // belongs to. So it rounds correctly at every float32 whose tanh lies further than that from a binary32
        // midpoint. It never lies on one, `tanh` of a non-zero rational being transcendental (Lindemann–Weierstrass).
        // How near one it can come is the table maker's dilemma, which an error budget cannot settle, so it was
        // searched: MPFR, at 120 bits, put the tanh of every non-negative finite float32 further than 2^-24 ulp from
        // every binary32 midpoint except at 15 of them, the nearest, 0x1.86fbc4p-10, about 2^-26.7 ulp from one.
        // `TestDeterministicMath` checks `tanhSingle` on each of the 15 at both signs. A negative argument's tanh is
        // the negation of its magnitude's.
        //
        // `tanhSingle` was also compared with MPFR on every finite float32, both signs, and agreed on every one.
        unroundedToSingle (tanhUnrounded (widenSingle x))

    /// `exp x`, unrounded; see `exp` for the accuracy argument.
    let private expUnrounded (x : float) : Unrounded =
        // No case of C17 F.10.3.1 overrides a NaN operand, so as for `cos` no separate signalling test is
        // needed: `quieted` is the identity on a NaN that is already quiet.
        if Double.IsNaN x then
            Unrounded.NaN (quieted x)
        elif Double.IsPositiveInfinity x then
            Unrounded.Infinity false
        elif Double.IsNegativeInfinity x then
            Unrounded.Zero false
        else

        // `x` in fixed point, floored to a multiple of 2^-fractionBits. Exact for |x| of at least 2^-204;
        // below that the flooring costs under 2^-256, which the accuracy argument on `exp` absorbs. A
        // huge |x| gives a fixed-point value of up to about 1300 bits, and a quotient beyond
        // `exp2Unrounded`'s band.
        let mantissa, exponent = decompose x
        let shift = exponent + fractionBits

        let xFixed =
            if shift >= 0 then
                mantissa <<< shift
            else
                mantissa >>> -shift

        // exp x = 2^(x / ln 2). At x = ±0 everything below is exactly zero, `expSmall` returns exactly 1,
        // and so the result is the exact 1 that F.10.3.1 asks for.
        exp2Unrounded (divFixed xFixed lnTwo)

    /// The exponential function, with the semantics of IEEE 754-2019 `exp` / C17 F.10.3.1 — which is what
    /// CoreCLR's `Math.Exp` inherits from the platform C library. `expSingle` is the same function at
    /// binary32.
    ///
    /// exp(±0) is 1, exp(+infinity) is +infinity, exp(-infinity) is +0, and a NaN comes back quieted
    /// with its sign and payload. Nothing else is special-cased: overflow, subnormal results and the
    /// tail that rounds to zero all come out of the one rounding step, apart from arguments beyond the
    /// band in `exp2Unrounded`, whose comment argues, for both widths, that rounding would give the same
    /// infinity or zero.
    ///
    /// Accuracy, at either width: `x` is floored to fixed point, off by under 2^-256, and divided by
    /// `lnTwo` (off from ln 2 by under 2^-247), the quotient truncated, giving `t`. `t = k + f` is split
    /// exactly, `f lnTwo` is truncated to `r`, and the result is `expSmall r * 2^k`. Since
    /// `r + k ln 2 = t lnTwo + k (ln 2 - lnTwo) - (f lnTwo - r)`, and `t lnTwo` is within 2^-256 of the
    /// floored `x`, the exponent actually taken is within `3 * 2^-256 + |k| 2^-247` of `x`; inside the
    /// band `|k|` is at most 1080, so that is under 2^-236, and it moves the result by a relative
    /// 2^-236 or less. `expSmall`, on an argument in [0, ln 2), is off by under 2^-249 on a value of at
    /// least 1. So the value handed to the rounding is within a relative 2^-235 of `exp x`.
    ///
    /// The result is therefore correctly rounded, at binary64 and at binary32 alike, unless `exp x` lies
    /// within 2^-235 relative of a rounding boundary of that format: a midpoint between two neighbours,
    /// half the smallest subnormal, or the threshold of overflow. It never lies exactly on one. Every
    /// such boundary is a dyadic rational, and `exp x` is rational only at `x = 0`: every finite double
    /// is rational, and by Lindemann–Weierstrass `e^x` is transcendental for every non-zero algebraic
    /// `x`. At `x = 0` the result is computed exactly, as above. Whether some argument comes within the
    /// bound of a boundary is the table maker's dilemma, which an error budget alone cannot settle;
    /// heuristically, the expected number of such doubles is about 2^-120, and of such float32s far
    /// fewer.
    let exp (x : float) : float = unroundedToDouble (expUnrounded x)

    /// The exponential function at binary32, with the semantics of C17 `expf` (F.10.3.1) — which is
    /// what CoreCLR's `MathF.Exp` inherits from the platform C library. The special cases and the
    /// accuracy argument are `exp`'s: the argument is widened exactly, and the same unrounded value is
    /// rounded once, straight to binary32.
    let expSingle (x : float32) : float32 =
        unroundedToSingle (expUnrounded (widenSingle x))

    /// `log2 x`, unrounded; see `log2` for the accuracy argument.
    let private log2Unrounded (x : float) : Unrounded =
        // No case of C17 F.10.3.10 overrides a NaN operand, so as for `cos` no separate signalling test is
        // needed: `quieted` is the identity on a NaN that is already quiet.
        if Double.IsNaN x then
            Unrounded.NaN (quieted x)
        elif x = 0.0 then
            // A pole rather than a domain error, and the same for both zeros: F.10.3.10 gives
            // log2(±0) = -infinity. This must precede the negative case, which -0 would otherwise fall into.
            Unrounded.Infinity true
        elif Double.IsNegative x then
            // Every other negative, including -infinity, is a domain error.
            Unrounded.NaN quietNaN
        elif Double.IsPositiveInfinity x then
            Unrounded.Infinity false
        else
            // x = 1 takes e = 0 and m = 1 exactly, so this is exactly zero there, and rounds to the +0 that
            // F.10.3.10 asks for at either width.
            Unrounded.Dyadic (log2Fixed x, -fractionBits)

    /// The binary logarithm of `x`, with the semantics of IEEE 754-2019 `log2` / C17 F.10.3.10 — which is
    /// what CoreCLR's `Math.Log2` inherits from the platform C library. `log2Single` is the same function at
    /// binary32.
    ///
    /// log2(1) is +0, log2(±0) is -infinity, log2(+infinity) is +infinity, log2 of every other negative
    /// argument (-infinity included) is `quietNaN`, and a NaN comes back quieted with its sign and payload.
    /// Nothing else is special-cased at either width: `|log2 x|` is at most 1074, far below either format's
    /// overflow, and its smallest non-zero value, about 2^-52.5, is far above either format's subnormals.
    ///
    /// Accuracy, at either width: `log2 x = e + ln m / ln 2` with `m` in [sqrt(1/2), sqrt 2), as `log2Fixed`
    /// computes it. `e` is exact. `ln m` is off by under 2^-247, as in `log`, and `lnTwo` by under 2^-247,
    /// which is a relative 2^-246; `|ln m / ln 2|` is at most 1/2, and the quotient is truncated, so it is
    /// off by under 2^-247/ln 2 + 2^-247 + 2^-256, which is under 2^-245. Relative to the answer that is
    /// under 2^-244 when `e` is non-zero, since `|log2 x|` is then at least 1/2. When `e` is zero only the
    /// quotient contributes, and the smallest `|log2 x|` of any double other than 1 is about 2^-52.5, at its
    /// neighbours (of any float32, about 2^-23.5), so the relative error is under 2^-192.
    ///
    /// The result is therefore correctly rounded, at binary64 and at binary32 alike, unless `log2 x` lies
    /// within 2^-192 relative of a midpoint between two values of that format. It never lies exactly on one.
    /// If `log2 x = p/q` in lowest terms, with `x = n 2^a` and `n` odd, then `n^q 2^(aq) = 2^p`, which forces
    /// `n = 1`: `log2 x` is rational only when `x` is a power of two. There it is the integer `a`, at most
    /// 1074 in magnitude, which both formats represent; and it is computed exactly, since the mantissa of a
    /// power of two reduces to `m = 1`, whose `ln m` is exactly zero. Every other answer is irrational, and
    /// so not a midpoint. Whether some argument's comes within the bound of one is the table maker's dilemma,
    /// which an error budget alone cannot settle. Heuristically, from the absolute bound of 2^-245 rather than
    /// the worst relative one: the 2^63 doubles with `e` non-zero have a window of under 2^-244 relative
    /// against a midpoint spacing of at least 2^-53, so expect under 2^-127 of them; and a double with `e`
    /// zero at `k` ulps from 1 has a window of under 2^-192 / k relative, so expect under 2^-138 / k of it,
    /// which summed over every `k` either side of 1 is under 2^-131. So the expected number of such doubles
    /// is under 2^-126, and of such float32s far fewer.
    let log2 (x : float) : float = unroundedToDouble (log2Unrounded x)

    /// The binary logarithm at binary32, with the semantics of C17 `log2f` (F.10.3.10) — which is what
    /// CoreCLR's `MathF.Log2` inherits from the platform C library. The special cases and the accuracy
    /// argument are `log2`'s: the argument is widened exactly, and the same unrounded value is rounded once,
    /// straight to binary32.
    let log2Single (x : float32) : float32 =
        unroundedToSingle (log2Unrounded (widenSingle x))

    /// At or above this magnitude `sinh x` and `cosh x` are answered by an infinity rather than by the
    /// fixed-point exponential. Both exceed `sinh 1024 > e^1024 / 4 > 2^1475`, far past binary64's largest
    /// finite value (below 2^1024) and binary32's (below 2^128), so rounding would give the same infinity at
    /// either width. It is a bound on the work, not a threshold of overflow: both widths overflow well below
    /// it, near `1025 ln 2 ≈ 710.48` and `129 ln 2 ≈ 89.42`, and there the rounding decides.
    let private largeHyperbolicThreshold : float = 1024.0

    /// `x^2` in fixed point, floored, for `x` given as `decompose` gives it: off by under 2^-256, and zero for
    /// `|x|` below 2^-128.
    let private squaredToFixed (mantissa : BigInteger, exponent : int) : BigInteger =
        let squared = mantissa * mantissa
        let shift = 2 * exponent + fractionBits
        if shift >= 0 then squared <<< shift else squared >>> -shift

    /// `sum over j >= 0 of x^(2j) / (2j + i)!` in fixed point, for `|x|` below 1 given as `decompose` gives it
    /// and `i` of 0 or 1: `cosh x` for `i = 0`, and `sinh x / x` for `i = 1`. Every term is non-negative, so
    /// there is no cancellation, and the first is exactly 1. `x^2` is floored to fixed point, off by under
    /// 2^-256, and below 2^-128 it is zero and the sum exactly 1; each later term is at most half the one
    /// before, and each is truncated twice; there are at most thirty. So the sum is off by under 2^-248, on a
    /// value of at least 1.
    let private hyperbolicSeries (i : int) (mantissa : BigInteger, exponent : int) : BigInteger =
        let xSquared = squaredToFixed (mantissa, exponent)
        let mutable term = scale
        let mutable series = BigInteger.Zero
        let mutable k = i

        while not term.IsZero do
            series <- series + term
            term <- mulFixed term xSquared / BigInteger ((k + 1) * (k + 2))
            k <- k + 2

        series

    /// `e^|x|`, for `|x|` in [1, `largeHyperbolicThreshold`) given as `decompose` gives it, as `(expR, k)` with
    /// `e^|x| ≈ expR * 2^(k - fractionBits)`: `expR` is `e^r` in fixed point for an `r` in [0, ln 2), and `k`
    /// is in [1, 1477]. `|x|` is exact in fixed point, and the exponent actually taken is within
    /// `2 * 2^-256 + k 2^-247` of it, `lnTwo` being off from ln 2 by under 2^-247; that is under 2^-236, and
    /// `expSmall` adds under 2^-249 on a value of at least 1, so the result is within a relative 2^-235 of
    /// `e^|x|`.
    let private expOfMagnitude (mantissa : BigInteger, exponent : int) : BigInteger * int =
        // `exponent` is at least -52, so the shift is left. e^|x| = 2^(|x| / ln 2) = 2^k e^r, with r = f ln 2
        // for the fractional part f of |x| / ln 2, as in `exp2Unrounded`.
        let t = divFixed (BigInteger.Abs mantissa <<< (exponent + fractionBits)) lnTwo
        let integerPart = t >>> fractionBits
        expSmall (mulFixed (t - (integerPart <<< fractionBits)) lnTwo), int integerPart

    /// `sinh x`, unrounded; see `sinh` for the accuracy argument.
    let private sinhUnrounded (x : float) : Unrounded =
        // No case of C17 F.10.2.5 overrides a NaN operand, so as for `cos` no separate signalling test is
        // needed: `quieted` is the identity on a NaN that is already quiet.
        if Double.IsNaN x then
            Unrounded.NaN (quieted x)
        elif Double.IsInfinity x || abs x >= largeHyperbolicThreshold then
            Unrounded.Infinity (Double.IsNegative x)
        elif x = 0.0 then
            // F.10.2.5 gives sinh(±0) = ±0. A `Dyadic` zero would lose the sign.
            Unrounded.Zero (Double.IsNegative x)
        else

        // x = mantissa * 2^exponent exactly, with the sign carried by the mantissa; both branches below build
        // the result as a multiple of the mantissa's sign, which is what makes it exactly odd once rounded.
        let mantissa, exponent = decompose x

        if abs x < 1.0 then
            // sinh x = x S, with S = `hyperbolicSeries 1`: no cancellation, so the result is as accurate
            // relative to itself as S is, however small x is. Below 2^-128, S is exactly 1, and the result is x
            // itself.
            Unrounded.Dyadic (mantissa * hyperbolicSeries 1 (mantissa, exponent), exponent - fractionBits)
        else

        let expR, k = expOfMagnitude (mantissa, exponent)

        // sinh |x| = (2^k e^r - 2^-k e^-r) / 2 = (e^r 2^(2k) - e^-r) * 2^(-k - 1), each term in fixed point.
        let magnitude = (expR <<< (2 * k)) - divFixed scale expR

        Unrounded.Dyadic ((if mantissa.Sign < 0 then -magnitude else magnitude), -fractionBits - k - 1)

    /// The hyperbolic sine of `x`, with the semantics of IEEE 754-2019 `sinh` / C17 F.10.2.5 — which is what
    /// CoreCLR's `Math.Sinh` inherits from the platform C library. `sinhSingle` is the same function at
    /// binary32.
    ///
    /// sinh(±0) is ±0, sinh(±infinity) is ±infinity, and a NaN comes back quieted with its sign and payload.
    /// Nothing else is special-cased at either width: overflow comes out of the one rounding step, apart from
    /// arguments beyond `largeHyperbolicThreshold`, whose comment argues, for both widths, that rounding would
    /// give the same infinity; and a tiny argument comes back as itself because that is what its value rounds
    /// to. The result is exactly odd at both widths, since its magnitude is computed from `|x|` alone and
    /// rounding to nearest is symmetric, as IEEE 754-2019 clause 9.2 requires under roundTiesToEven.
    ///
    /// Accuracy, at either width. Below 1, `sinh x = x S` with `S` the series `sum x^(2j) / (2j + 1)!`, which
    /// has no cancellation in it: `x^2` is floored to fixed point, off by under 2^-256, and each of the at most
    /// thirty terms is truncated twice, so that with every term at most a sixth of the last `S` is off by under
    /// 2^-249 on a value of at least 1. The result is `x` times that, exactly, so it is within a relative 2^-249
    /// of `sinh x` whatever the magnitude of `x`, subnormals included.
    ///
    /// From 1, `sinh |x| = (E - 1/E) / 2` with `E = e^|x|`, as `exp` computes it: `|x|` is exact in fixed
    /// point, and the exponent actually taken is within `2 * 2^-256 + k 2^-247` of it, `k` being at most 1477
    /// and `lnTwo` off from ln 2 by under 2^-247; that is under 2^-236, and `expSmall` adds under 2^-249 on a
    /// value of at least 1, so `E` is within a relative 2^-235. `1/E` inherits that, and its truncation adds
    /// under 2^-255. Then the difference is off by under 2^-235 `(E + 1/E) / 2`, which is
    /// 2^-235 `cosh x`, and relative to `sinh |x|` that is 2^-235 `coth |x|`, at most 2^-235 `coth 1`, under
    /// 2^-234.
    ///
    /// The result is therefore correctly rounded, at binary64 and at binary32 alike, unless `sinh x` lies
    /// within 2^-234 relative of a rounding boundary of that format: a midpoint between two neighbours, or the
    /// threshold of overflow. It never lies exactly on one. Every such boundary is a dyadic rational, and for
    /// a non-zero rational `x`, `e^x` is transcendental by Lindemann–Weierstrass, so `sinh x` is not rational:
    /// were it `s`, `e^x` would be a root of `t^2 - 2 s t - 1`. Whether some argument comes within the bound of
    /// a boundary is the table maker's dilemma, which an error budget alone cannot settle. Heuristically: below
    /// 2^-28 at binary64 (2^-14 at binary32) `sinh x` is within a sixteenth of an ulp of `x`, a value of the
    /// format, so nearly half an ulp from any midpoint; the 2^57 or so doubles from there to the overflow have a
    /// window of 2^-234 relative against a midpoint spacing of at least 2^-53, so expect under 2^-122 of them,
    /// and of such float32s far fewer.
    let sinh (x : float) : float = unroundedToDouble (sinhUnrounded x)

    /// The hyperbolic sine at binary32, with the semantics of C17 `sinhf` (F.10.2.5) — which is what CoreCLR's
    /// `MathF.Sinh` inherits from the platform C library. The special cases and the accuracy argument are
    /// `sinh`'s: the argument is widened exactly, and the same unrounded value is rounded once, straight to
    /// binary32. Narrowing the double `sinh` gives instead would be one ulp wrong at `±0x1.250bfep-11`, where
    /// `sinh x` lies so near a binary32 midpoint that the correctly rounded double is that midpoint.
    let sinhSingle (x : float32) : float32 =
        unroundedToSingle (sinhUnrounded (widenSingle x))

    /// `cosh x`, unrounded; see `cosh` for the accuracy argument.
    let private coshUnrounded (x : float) : Unrounded =
        // No case of C17 F.10.2.4 overrides a NaN operand, so as for `cos` no separate signalling test is
        // needed: `quieted` is the identity on a NaN that is already quiet.
        if Double.IsNaN x then
            Unrounded.NaN (quieted x)
        elif Double.IsInfinity x || abs x >= largeHyperbolicThreshold then
            // F.10.2.4 gives cosh(±infinity) = +infinity, whatever the sign.
            Unrounded.Infinity false
        else

        // Both branches below read `x` only through `|x|`, which is what makes the result exactly even.
        let mantissa, exponent = decompose x

        if abs x < 1.0 then
            // cosh x = `hyperbolicSeries 0`. At x = ±0 the square is exactly zero and the series exactly 1, the
            // value F.10.2.4 gives cosh(±0).
            Unrounded.Dyadic (hyperbolicSeries 0 (mantissa, exponent), -fractionBits)
        else

        let expR, k = expOfMagnitude (mantissa, exponent)

        // cosh |x| = (2^k e^r + 2^-k e^-r) / 2 = (e^r 2^(2k) + e^-r) * 2^(-k - 1), each term in fixed point.
        Unrounded.Dyadic ((expR <<< (2 * k)) + divFixed scale expR, -fractionBits - k - 1)

    /// The hyperbolic cosine of `x`, with the semantics of IEEE 754-2019 `cosh` / C17 F.10.2.4 — which is what
    /// CoreCLR's `Math.Cosh` inherits from the platform C library. `coshSingle` is the same function at
    /// binary32.
    ///
    /// cosh(±0) is 1, cosh(±infinity) is +infinity, and a NaN comes back quieted with its sign and payload.
    /// Nothing else is special-cased at either width: overflow comes out of the one rounding step, apart from
    /// arguments beyond `largeHyperbolicThreshold`, whose comment argues, for both widths, that rounding would
    /// give the same infinity; and a tiny argument gives 1 because that is what its value rounds to. The result
    /// is exactly even at both widths, since it is computed from `|x|` alone, as IEEE 754-2019 clause 9.2
    /// requires for every rounding attribute.
    ///
    /// Accuracy, at either width. Below 1, `cosh x` is `hyperbolicSeries 0`, which has no cancellation in it,
    /// and is off by under 2^-248 on a value of at least 1. From 1, `cosh |x| = (E + 1/E) / 2` with
    /// `E = e^|x|`, which `expOfMagnitude` gives within a relative 2^-235; `1/E` inherits that, and its
    /// truncation adds under 2^-255. Both terms are positive, so their sum is within a relative 2^-235 of its
    /// value, plus the truncation, which is under 2^-234 in all.
    ///
    /// The result is therefore correctly rounded, at binary64 and at binary32 alike, unless `cosh x` lies
    /// within 2^-234 relative of a rounding boundary of that format: a midpoint between two neighbours, or the
    /// threshold of overflow. It never lies exactly on one. Every such boundary is a dyadic rational; `cosh 0`
    /// is 1, which is none of them, and is computed exactly, as above; and for a non-zero rational `x`, `e^x`
    /// is transcendental by Lindemann–Weierstrass, so `cosh x` is not rational: were it `c`, `e^x` would be a
    /// root of `t^2 - 2 c t + 1`. Whether some argument comes within the bound of a boundary is the table
    /// maker's dilemma, which an error budget alone cannot settle. Heuristically: below 2^-28 at binary64
    /// (2^-14 at binary32) `cosh x` is within a thirty-second of an ulp of 1, which is a value of the format, so
    /// nearly half an ulp from any midpoint; the 2^57 or so doubles from there to the overflow have a window of
    /// 2^-234 relative either side of a midpoint against a midpoint spacing of at least 2^-53, so expect under
    /// 2^-122 of them, and of such float32s far fewer.
    let cosh (x : float) : float = unroundedToDouble (coshUnrounded x)

    /// The hyperbolic cosine at binary32, with the semantics of C17 `coshf` (F.10.2.4) — which is what
    /// CoreCLR's `MathF.Cosh` inherits from the platform C library. The special cases and the accuracy
    /// argument are `cosh`'s: the argument is widened exactly, and the same unrounded value is rounded once,
    /// straight to binary32.
    let coshSingle (x : float32) : float32 =
        unroundedToSingle (coshUnrounded (widenSingle x))

    /// Below this magnitude `tan x` is computed from `x` itself rather than from what `reduceModuloQuarterTurn`
    /// gives. The reduction takes no quarter-turns from anything below pi/4, so for these it would only floor
    /// `|x|` to `fractionBits` places, losing a tiny argument's low bits or the whole of it; `x` is exact, and its
    /// square is all the series need.
    let private tanReductionThreshold : float = 0.5

    /// `tan x`, unrounded; see `tan` for the accuracy argument.
    let private tanUnrounded (x : float) : Unrounded =
        // No case of C17 F.10.1.7 overrides a NaN operand, so as for `cos` no separate signalling test is needed:
        // `quieted` is the identity on a NaN that is already quiet.
        if Double.IsNaN x then
            Unrounded.NaN (quieted x)
        elif Double.IsInfinity x then
            // A domain error, as for `cos` and `sin`.
            Unrounded.NaN quietNaN
        elif x = 0.0 then
            // F.10.1.7 gives tan(±0) = ±0. A `Dyadic` zero would lose the sign.
            Unrounded.Zero (Double.IsNegative x)
        elif abs x < tanReductionThreshold then
            // tan x = x S / C, with S = sin x / x and C = cos x, both series in x^2, which is floored to fixed point
            // and is zero below 2^-128, where S and C are exactly 1 and the result is x itself. The sign is the
            // mantissa's, and S and C read x only through its square, so the result is exactly odd.
            let mantissa, exponent = decompose x
            let xSquared = squaredToFixed (mantissa, exponent)
            let ratio = divFixed (trigSeries scale 1 xSquared) (trigSeries scale 0 xSquared)
            Unrounded.Dyadic (mantissa * ratio, exponent - fractionBits)
        else

        let quadrant, r = reduceModuloQuarterTurn x
        requireReducedArgumentFloor x r

        // sin r = r S and cos r = C, as above.
        let rSquared = mulFixed r r
        let s = trigSeries scale 1 rSquared
        let c = trigSeries scale 0 rSquared

        // tan(k pi/2 + r) is tan r = r S / C for even k, and -cot r = -C / (r S) for odd k: the period is a half-turn.
        // Each is formed as one quotient of integers, with `r` carrying the sign of tan |x|.
        let atMagnitude, exponent =
            if quadrant % 2 = 0 then
                r * divFixed s c, -2 * fractionBits
            else
                -((c <<< (2 * fractionBits)) / (r * s)), -fractionBits

        // The reduction took |x|, so the oddness of tan is applied here.
        Unrounded.Dyadic ((if Double.IsNegative x then -atMagnitude else atMagnitude), exponent)

    /// The tangent of `x` in radians, with the semantics of IEEE 754-2019 `tan` / C17 F.10.1.7 — which is what
    /// CoreCLR's `Math.Tan` inherits from the platform C library. `tanSingle` is the same function at binary32.
    ///
    /// tan(±0) is ±0, tan(±infinity) is `quietNaN` (a domain error, as for `cos` and `sin`), and a NaN comes back
    /// quieted with its sign and payload. Nothing else is special-cased at either width. The result never
    /// overflows: below 1/2 it is under tan(1/2) < 1, and above, the reduced argument `r` is at least 2^-61 in
    /// magnitude whenever `|x|` takes any quarter-turns (below), so `|tan x|` is at most `|cot r| < 2^61`, far
    /// below either format's largest finite value. Nor does it underflow except as `x` itself does: below 1/2,
    /// `|tan x| > |x|`, and above, `|tan x| >= |tan r| >= |r| >= 2^-61`. The result is exactly odd at both widths,
    /// since its magnitude is computed from `|x|` alone and rounding to nearest is symmetric, as IEEE 754-2019
    /// clause 9.2 requires under roundTiesToEven.
    ///
    /// Accuracy, at either width. Below 1/2, `tan x = x S / C` with `S = sin x / x` and `C = cos x`, `x` exact:
    /// `x^2` is floored to fixed point, and `S` and `C` are each off by under 2^-252 (`trigSeries`), on values of at
    /// least 0.9 and 0.7 for any argument up to pi/4; and their quotient, at least 1, is truncated, off by under
    /// 2^-256. The result is `x` times that quotient, exactly, so it is within a relative 2^-250 of `tan x` whatever
    /// the magnitude of `x`, subnormals included.
    ///
    /// From 1/2, `|x| = k pi/2 + r*` is reduced to `r` with `|r - r*|` under 2^-256 + 2^-477, under 2^-255
    /// (`reduceModuloQuarterTurn`), and `tan x` is `tan r*` or `-cot r*` as `k` is even or odd. Evaluating either at
    /// `r` instead of `r*` moves it by a relative `|r - r*| / |sin r cos r|`, which for `|r| <= pi/4` is at most
    /// `(pi/2) |r - r*| / |r|`. When `k` is zero, `|r| = |x| >= 1/2`. Otherwise `|r*|` is the distance from `|x|` to
    /// the nearest non-zero multiple of pi/2, which over every double is least, about 2^-60.9, at Kahan's witness
    /// 6381956970095103 * 2^797 (`TestDeterministicMath` finds it, exactly, binade by binade, rather than taking it
    /// from the literature); so `|r| > 2^-61` and the relative error is under
    /// 2^-193. The series and the final quotient add under 2^-250 more, as below 1/2: the quotient `S / C` formed
    /// for even `k` is at least 0.9, and `C / (r S)` for odd `k` at least 1, so truncating either costs under 2^-255
    /// relative.
    /// `requireReducedArgumentFloor` asserts a weaker bound than that one, at least 128 significant bits, rather
    /// than trusting it: if it ever fires, the fix is to carry the reduced argument at more than `fractionBits`
    /// places, not to relax the bound.
    ///
    /// The result is therefore correctly rounded, at binary64 and at binary32 alike, unless `tan x` lies within
    /// 2^-192 relative of a midpoint between two values of that format. It never lies exactly on one. Every midpoint
    /// is a dyadic rational, `tan 0` is computed exactly, and for a non-zero rational `x`, `2ix` is a non-zero
    /// algebraic number, so `e^(2ix)` is transcendental by Lindemann–Weierstrass; were `tan x` a rational `q`,
    /// `e^(2ix)` would be `(1 + iq) / (1 - iq)`, which is algebraic. Whether some argument comes within the bound of a
    /// midpoint is the table maker's dilemma, which an error budget alone cannot settle. Heuristically: below
    /// 2^-28 at binary64 (2^-14 at binary32) `tan x` is within a sixteenth of an ulp of `x`, a value of the format,
    /// so nearly half an ulp from any midpoint; the 2^63 or so other doubles have a window of 2^-192 relative
    /// against a midpoint spacing of at least 2^-53, so expect under 2^-75 of them, and of such float32s far fewer.
    let tan (x : float) : float = unroundedToDouble (tanUnrounded x)

    /// The tangent at binary32, with the semantics of C17 `tanf` (F.10.1.7) — which is what CoreCLR's `MathF.Tan`
    /// inherits from the platform C library. The special cases and the accuracy argument are `tan`'s: the argument
    /// is widened exactly, and the same unrounded value is rounded once, straight to binary32.
    let tanSingle (x : float32) : float32 =
        unroundedToSingle (tanUnrounded (widenSingle x))

    /// `sum over k >= 0 of (-1)^k u^k / (2k + 1)` in fixed point, for `u` in [0, 1/64]: `atan t / t`, at `u = t^2`.
    /// Each power of `u` is truncated, carrying an error under 1.02 units since `u` is at most 1/64, and each
    /// contribution is truncated again, so each is off by under 2.02 units; the powers vanish after at most 44 of them,
    /// so the sum is off by under 89 units, under 2^-249.5, on a value of at least 1 - 1/192.
    let private atanSeries (u : BigInteger) : BigInteger =
        let mutable power = scale
        let mutable acc = BigInteger.Zero
        let mutable k = 0

        while not power.IsZero do
            let contribution = power / BigInteger (2 * k + 1)
            acc <- (if k % 2 = 0 then acc + contribution else acc - contribution)
            power <- mulFixed power u
            k <- k + 1

        acc

    /// Below this magnitude `atan x` is `x` times `atanSeries` of `x^2`, from the exact argument, rather than going
    /// through `atanOfFixed`'s fixed-point argument; it is the most `atanSeries` takes.
    let private atanSeriesThreshold : float = 0.125

    /// `atan t` in fixed point, for `t` in fixed point in [0, 1], off by under 2^-248.
    ///
    /// `atan t = 2 atan(t / (1 + sqrt(1 + t^2)))`: each such halving of the angle more than halves `t`, so at most three
    /// bring 1 below `atanSeriesThreshold`, where `t atanSeries(t^2)` takes over. The square root is floored and the
    /// quotient truncated, so a halving is off by under two units; the exact halving, `tan(atan(t) / 2)`, has slope at
    /// most 1/2, so an error carried into it shrinks, and the halved `t` is off by under four units. `t^2` is then
    /// off by under two, `atanSeries` by under 91, and their product, at most 1/8 times that plus `atanSeries` times
    /// the error in `t` plus a truncation, by under 17; doubled once for each halving, under 136 units in all.
    let private atanOfFixed (t : BigInteger) : BigInteger =
        let mutable t = t
        let mutable halvings = 0

        while t > (scale >>> 3) do
            t <- divFixed t (scale + integerSqrt (scale * scale + t * t))
            halvings <- halvings + 1

        mulFixed t (atanSeries (mulFixed t t)) <<< halvings

    /// `atan x`, unrounded; see `atan` for the accuracy argument.
    let private atanUnrounded (x : float) : Unrounded =
        // No case of C17 F.10.1.3 overrides a NaN operand, so as for `cos` no separate signalling test is needed:
        // `quieted` is the identity on a NaN that is already quiet.
        if Double.IsNaN x then
            Unrounded.NaN (quieted x)
        elif Double.IsInfinity x then
            // F.10.1.3 gives atan(±infinity) = ±pi/2, which `pi` holds to `piBits` places.
            Unrounded.Dyadic ((if Double.IsNegative x then -pi else pi), -(piBits + 1))
        elif x = 0.0 then
            // F.10.1.3 gives atan(±0) = ±0. A `Dyadic` zero would lose the sign.
            Unrounded.Zero (Double.IsNegative x)
        else

        // x = mantissa * 2^exponent exactly, with the sign carried by the mantissa; every branch below builds the
        // result as a multiple of the mantissa's sign, and reads its magnitude from |x| alone, which is what makes it
        // exactly odd once rounded.
        let mantissa, exponent = decompose x

        if abs x < atanSeriesThreshold then
            // atan x = x T with T = `atanSeries` of x^2, which is floored to fixed point and is zero below 2^-128,
            // where T is exactly 1 and the result is x itself.
            Unrounded.Dyadic (mantissa * atanSeries (squaredToFixed (mantissa, exponent)), exponent - fractionBits)
        else

        // |x| is at least 1/8, so `exponent` is at least -55 and |x| is exact in fixed point.
        let magnitude = BigInteger.Abs mantissa <<< (exponent + fractionBits)

        let atMagnitude =
            if magnitude <= scale then
                atanOfFixed magnitude
            else
                // atan |x| = pi/2 - atan(1/|x|), and 1/|x| is truncated to fixed point; zero beyond 2^256.
                (pi >>> (piBits + 1 - fractionBits)) - atanOfFixed (divFixed scale magnitude)

        Unrounded.Dyadic ((if mantissa.Sign < 0 then -atMagnitude else atMagnitude), -fractionBits)

    /// The arctangent of `x`, in radians, with the semantics of IEEE 754-2019 `atan` / C17 F.10.1.3 — which is what
    /// CoreCLR's `Math.Atan` inherits from the platform C library. `atanSingle` is the same function at binary32.
    ///
    /// atan(±0) is ±0, atan(±infinity) is ±pi/2 correctly rounded, and a NaN comes back quieted with its sign and
    /// payload. Nothing else is special-cased at either width: a tiny argument comes back as itself and a huge one as
    /// pi/2 because that is what their values round to. The result is exactly odd at both widths, since its magnitude
    /// is computed from `|x|` alone and rounding to nearest is symmetric, as IEEE 754-2019 clause 9.2 requires under
    /// roundTiesToEven.
    ///
    /// Accuracy, at either width. Below 1/8, `atan x = x T` with `T` the series `sum (-1)^k x^(2k) / (2k + 1)`, `x`
    /// exact: `x^2` is floored to fixed point, off by under 2^-256, which moves `T` by under a third of that, and
    /// `atanSeries` adds under 2^-249.5 on a value of at least 0.99; so `T` is within a relative 2^-249, and the result
    /// is `x` times it, exactly, whatever the magnitude of `x`, subnormals included. From 1/8 to 1, `|x|` is exact in
    /// fixed point and `atanOfFixed` is off by under 2^-248 on a value of at least atan(1/8) > 2^-3.02: a relative
    /// 2^-244.9. Above 1, `atan |x| = pi/2 - atan(1/|x|)`: `1/|x|` is truncated, off by under 2^-256, which moves its
    /// arctangent by no more; `atanOfFixed` adds under 2^-248 and the floored pi/2 under 2^-256; so the result is off
    /// by under 2^-247.9 on a value of at least pi/4, a relative 2^-247.5.
    ///
    /// The result is therefore correctly rounded, at binary64 and at binary32 alike, unless `atan x` lies within
    /// 2^-244 relative of a midpoint between two values of that format. It never lies exactly on one. Every midpoint
    /// is a non-zero dyadic rational `q`, and `atan x = q` would make `tan q = x` rational, which it is not: `2iq` is a
    /// non-zero algebraic number, so `e^(2iq)` is transcendental by Lindemann–Weierstrass, and a rational `tan q = t`
    /// would make it `(1 + it) / (1 - it)`, which is algebraic. pi/2, at the infinities, is irrational, and `pi` holds
    /// it to far more places than either format's rounding can need. Whether some argument comes within the bound of
    /// a midpoint is the table maker's dilemma, which an error budget alone cannot settle. Heuristically: below 2^-28
    /// at binary64 (2^-14 at binary32) `atan x` is within a sixteenth of an ulp of `x`, a value of the format, so
    /// nearly half an ulp from any midpoint; above 2^64 (2^32), it is within 2^-64 (2^-32) of pi/2, which lies 0.22
    /// of an ulp from the nearest binary64 midpoint (0.13 from the nearest binary32 one); and the 2^63 or so doubles
    /// between have a window of 2^-244 relative against a midpoint spacing of at least 2^-53, so expect under 2^-127
    /// of them, and of such float32s far fewer.
    let atan (x : float) : float = unroundedToDouble (atanUnrounded x)

    /// The arctangent at binary32, with the semantics of C17 `atanf` (F.10.1.3) — which is what CoreCLR's `MathF.Atan`
    /// inherits from the platform C library. The special cases and the accuracy argument are `atan`'s: the argument is
    /// widened exactly, and the same unrounded value is rounded once, straight to binary32.
    let atanSingle (x : float32) : float32 =
        unroundedToSingle (atanUnrounded (widenSingle x))

    /// `atan2(y, x)`, unrounded; see `atan2` for the accuracy argument.
    let private atan2Unrounded (y : float) (x : float) : Unrounded =
        // No case of C17 F.10.1.4 overrides a NaN argument, so a lone NaN comes back quieted, and `quieted` is the
        // identity on one that is already quiet. When both are NaNs, the choice is `pow`'s and `fusedMultiplyAdd`'s.
        if isSignallingNaN y then
            Unrounded.NaN (quieted y)
        elif isSignallingNaN x then
            Unrounded.NaN (quieted x)
        elif Double.IsNaN y then
            Unrounded.NaN y
        elif Double.IsNaN x then
            Unrounded.NaN x
        else

        let yIsNegative = Double.IsNegative y

        // `numerator * pi / 2^shift` with the sign of `y`, which `pi` holds to `piBits` places.
        let piTimes (numerator : int) (shift : int) : Unrounded =
            let magnitude = BigInteger numerator * pi
            Unrounded.Dyadic ((if yIsNegative then -magnitude else magnitude), -(piBits + shift))

        // F.10.1.4's cases, each with the sign of `y`. A `Dyadic` zero would lose the sign.
        if y = 0.0 then
            // atan2(±0, x) is ±pi for x < 0 or x = -0, and ±0 for x > 0 or x = +0.
            if Double.IsNegative x then
                piTimes 1 0
            else
                Unrounded.Zero yIsNegative
        elif x = 0.0 then
            // atan2(y, ±0) is ±pi/2 for y non-zero, infinities included.
            piTimes 1 1
        elif Double.IsInfinity y then
            // atan2(±infinity, x) is ±pi/2 for finite x, ±3pi/4 for x = -infinity and ±pi/4 for x = +infinity.
            if not (Double.IsInfinity x) then piTimes 1 1
            elif Double.IsNegative x then piTimes 3 2
            else piTimes 1 2
        elif Double.IsInfinity x then
            // atan2(±y, -infinity) is ±pi and atan2(±y, +infinity) is ±0, for finite y > 0.
            if Double.IsNegative x then
                piTimes 1 0
            else
                Unrounded.Zero yIsNegative
        else

        // |y| and |x| exactly, as `mantissa * 2^exponent` with a positive mantissa. Every branch below reads only these,
        // and gives the result the sign of `y` last, which is what makes it exactly odd in `y` once rounded.
        let yMantissa, yExponent = decompose (abs y)
        let xMantissa, xExponent = decompose (abs x)

        // `a * 2^aExponent` against `b * 2^bExponent`, exactly.
        let compareMagnitudes (a : BigInteger, aExponent : int) (b : BigInteger, bExponent : int) : int =
            let common = min aExponent bExponent
            BigInteger.Compare (a <<< (aExponent - common), b <<< (bExponent - common))

        let withSignOfY (magnitude : BigInteger) : BigInteger =
            if yIsNegative then -magnitude else magnitude

        if
            not (Double.IsNegative x)
            && compareMagnitudes (yMantissa, yExponent + 3) (xMantissa, xExponent) < 0
        then
            // The angle is atan t for t = |y / x| below 1/8, which can be as small as 2^-2098, so it is computed relative
            // to t rather than in fixed point: t = q 2^tExponent with `q` the quotient floored to at least
            // `fractionBits + 2` bits, and atan t = t T with T = `atanSeries` of t^2, which is floored to fixed point.
            let shift =
                fractionBits + 2 + int (xMantissa.GetBitLength ())
                - int (yMantissa.GetBitLength ())

            let q = (yMantissa <<< shift) / xMantissa
            let tExponent = yExponent - xExponent - shift
            let product = q * atanSeries (squaredToFixed (q, tExponent))

            // Half a unit below the product: see `atan2` for why, and why it costs nothing.
            Unrounded.Dyadic (withSignOfY ((product <<< 1) - BigInteger.One), tExponent - fractionBits - 1)
        else

        // `numerator / denominator` floored to fixed point, for magnitudes with the numerator at most the denominator.
        let ratioToFixed
            (numerator : BigInteger, numeratorExponent : int)
            (denominator : BigInteger, denominatorExponent : int)
            : BigInteger
            =
            let shift = numeratorExponent - denominatorExponent + fractionBits

            if shift >= 0 then
                (numerator <<< shift) / denominator
            else
                numerator / (denominator <<< -shift)

        // atan |y / x|, in [atan(1/8), pi/2) when x is positive, and in (0, pi/2) otherwise.
        let angle =
            if compareMagnitudes (yMantissa, yExponent) (xMantissa, xExponent) <= 0 then
                atanOfFixed (ratioToFixed (yMantissa, yExponent) (xMantissa, xExponent))
            else
                (pi >>> (piBits + 1 - fractionBits))
                - atanOfFixed (ratioToFixed (xMantissa, xExponent) (yMantissa, yExponent))

        let atMagnitude =
            if Double.IsNegative x then
                (pi >>> (piBits - fractionBits)) - angle
            else
                angle

        Unrounded.Dyadic (withSignOfY atMagnitude, -fractionBits)

    /// The angle of the point `(x, y)` from the positive `x` axis, in radians in [-pi, pi], with the semantics of IEEE
    /// 754-2019 `atan2` / C17 F.10.1.4 — which is what CoreCLR's `Math.Atan2` inherits from the platform C library.
    /// `atan2Single` is the same function at binary32.
    ///
    /// atan2(±0, x) is ±0 for `x` positive or +0 and ±pi for `x` negative or -0; atan2(y, ±0) is ±pi/2 for `y` non-zero;
    /// atan2(±y, +infinity) is ±0 and atan2(±y, -infinity) is ±pi for finite `y` > 0; atan2(±infinity, x) is ±pi/2 for
    /// finite `x`, ±pi/4 for `x` = +infinity and ±3pi/4 for `x` = -infinity; every multiple of pi correctly rounded.
    /// A NaN argument comes back quieted with its sign and payload. When both are NaNs, the first signalling one does,
    /// and if neither is signalling the first, `y`, as `pow` and `fusedMultiplyAdd` choose. IEEE 754-2019 clause 6.2.3
    /// leaves that choice open and libms differ on it: measured, macOS/Arm's makes this choice at both widths; glibc's
    /// `atan2`, 2.40 and 2.44 alike, gives `x`; glibc 2.44's `atan2f` gives `y` and glibc 2.40's `x`. Nothing else is
    /// special-cased at either width: a tiny angle is rounded like any other, and may underflow to a zero with the sign
    /// of `y`, and a huge ratio gives ±pi/2, because that is what their values round to. A tiny angle is usually
    /// `y / x` rounded, but not always: atan2(3 * 2^-1074, 2) is 2^-1074, where the quotient ties to 2^-1073 (see
    /// below). The result is exactly odd in `y` at both widths, since its magnitude is computed from `|y|` and `x`
    /// alone and rounding to nearest is symmetric.
    ///
    /// Accuracy, at either width. With `x` positive and `|y|` below `|x| / 8`, the angle is `atan t` for `t = |y / x|`,
    /// as `t T` with `T = atanSeries(t^2)`: `t` is the quotient `q` of the significands, floored to at least 258 bits,
    /// which is within a relative 2^-257 of `t`; `t^2` is floored to fixed point, off by under 2^-255, which moves `T`
    /// by under a third of that; and `atanSeries` adds under 2^-249.5 on a value of at least 1 - 1/192. So `q T`,
    /// formed exactly, is within a relative 2^-249 of the angle, whatever its magnitude, subnormal results included.
    /// It is then taken half a unit low, a relative 2^-500 or so, which no error budget notices but which keeps it
    /// strictly below `t` where `q` is exact and `T` is exactly 1. Otherwise the angle is `atanOfFixed` of the smaller
    /// of `|y|` and `|x|` over the larger, floored to fixed point, off by under 2^-256 and so moving the arctangent by
    /// no more; that is off by under 2^-248; above the diagonal it is subtracted from pi/2, and with `x` negative the
    /// angle from pi, each floored to fixed point, off by under 2^-256. So it is off by under 2^-247.8 on a value of at
    /// least atan(1/8) > 2^-3.02: a relative 2^-244.7.
    ///
    /// The result is therefore correctly rounded, at binary64 and at binary32 alike, unless the angle lies within
    /// 2^-244 relative of a midpoint between two values of that format. It never lies exactly on one. Every midpoint
    /// is a non-zero dyadic rational `q`, and the angle `θ` has `tan θ = y / x`, a non-zero rational; were `θ = q`, `tan q`
    /// would be rational, and it is not: `2iq` is a non-zero algebraic number, so `e^(2iq)` is transcendental by
    /// Lindemann–Weierstrass, and a rational `tan q = t` would make it `(1 + it) / (1 - it)`, which is algebraic.
    ///
    /// One family of arguments comes far nearer a midpoint than that, and is handled exactly. The ratio `t` of two
    /// values of either format can itself be a midpoint, when the midpoint is a subnormal one with a short significand:
    /// atan2(3 * 2^-1074, 2) has `t = 3 * 2^-1075`, halfway between the two smallest subnormals. The angle `atan t` is
    /// below `t` by under `t^3 / 3`, and for so small a `t` that is far inside any error budget. Such a `t` is under
    /// 2^-126, so `t^2` floors to fewer than 16 units. Where it floors to fewer than three, as at every binary64
    /// subnormal midpoint and at binary32's below about 2^-127.2, `atanSeries` truncates its first correction to zero
    /// and `T` is exactly 1; `q` is exact, so the product is `t` itself, and only the half unit taken off it puts it
    /// below the midpoint, where the angle is. Where it floors to three or more, as at the largest binary32 subnormal
    /// midpoints, `T` is below 1 and the product is already below `t`, by under 2^-252 relative, as the angle is;
    /// nothing of the format lies between them, so either rounds to the value below the midpoint. Nothing else in the family is near: a ratio that is not
    /// itself a midpoint is at least 2^-161 relative from every midpoint (the difference has a denominator under 2^53
    /// and the midpoint a significand under 2^54, within 54 octaves of `t`'s), while `t - atan t` is under `t^2 / 3`
    /// relative, which is under 2^-165 below `t` = 2^-82; and from 2^-82 up, a ratio that is a midpoint has its angle at
    /// least 2^-166 relative below it, far outside the budget.
    ///
    /// Whether some other pair comes within the bound of a midpoint is the table maker's dilemma, which an error
    /// budget alone cannot settle. Heuristically: the angle depends only on the ratio and the signs, and the 2^117 or so
    /// distinct ratios of doubles have a window of 2^-244 relative against a midpoint spacing of at least 2^-53, so
    /// expect under 2^-73 of them, and of ratios of float32s far fewer.
    let atan2 (y : float) (x : float) : float = unroundedToDouble (atan2Unrounded y x)

    /// The angle of the point `(x, y)` at binary32, with the semantics of C17 `atan2f` (F.10.1.4) — which is what
    /// CoreCLR's `MathF.Atan2` inherits from the platform C library. The special cases and the accuracy argument are
    /// `atan2`'s: the arguments are widened exactly, and the same unrounded value is rounded once, straight to
    /// binary32. Narrowing the double `atan2` gives instead would be one ulp wrong at many pairs, such as
    /// (`0x1.e8d342p+23`, `0x1.039fd8p+22`), whose angle correctly rounded to binary64 is a binary32 midpoint.
    let atan2Single (y : float32) (x : float32) : float32 =
        // `widenSingle` turns a signalling float32 NaN into a quiet double one, as CoreCLR's `conv.r8` does, so a
        // signalling argument is chosen here, before widening, and `atan2Unrounded` sees only quiet NaNs.
        if isSignallingNaNSingle y then
            quietedSingle y
        elif isSignallingNaNSingle x then
            quietedSingle x
        else
            unroundedToSingle (atan2Unrounded (widenSingle y) (widenSingle x))

    /// `(N, D)` for `|x| = m 2^e` with `m` positive and `e` negative, as `decompose` gives a double `x` with
    /// `0 < |x| < 1`: the positive integers `N = m^2` and `D = 2^(-2e) - N`, so that `x^2 = N 2^(2e)` and
    /// `1 - x^2 = D 2^(2e)` exactly, however near 1 `|x|` lies.
    let private squareAndComplement (m : BigInteger, e : int) : BigInteger * BigInteger =
        let n = m * m
        n, (BigInteger.One <<< (-2 * e)) - n

    /// `sqrt(a / b)` floored to fixed point, for integers `a >= 0` and `b > 0`. The square root is of the quotient
    /// floored to `2 * fractionBits` places, and floors to what the root of the exact quotient would, so it is off by
    /// under one unit.
    let private sqrtOfRatioToFixed (a : BigInteger) (b : BigInteger) : BigInteger =
        integerSqrt ((a <<< (2 * fractionBits)) / b)

    /// `asin x`, unrounded; see `asin` for the accuracy argument.
    let private asinUnrounded (x : float) : Unrounded =
        // No case of C17 F.10.1.2 overrides a NaN operand, so as for `cos` no separate signalling test is needed:
        // `quieted` is the identity on a NaN that is already quiet.
        if Double.IsNaN x then
            Unrounded.NaN (quieted x)
        elif abs x > 1.0 then
            // A domain error, infinities included.
            Unrounded.NaN quietNaN
        elif x = 0.0 then
            // F.10.1.2 gives asin(±0) = ±0. A `Dyadic` zero would lose the sign.
            Unrounded.Zero (Double.IsNegative x)
        elif abs x = 1.0 then
            // asin(±1) = ±pi/2, which `pi` holds to `piBits` places.
            Unrounded.Dyadic ((if Double.IsNegative x then -pi else pi), -(piBits + 1))
        else

        // |x| = m 2^e exactly, with `m` positive and, |x| being below 1, `e` negative. Then x^2 = N 2^(2e) and
        // 1 - x^2 = D 2^(2e) exactly, for the positive integers N = m^2 and D = 2^(-2e) - N; and asin |x| = atan t for
        // t = |x| / sqrt(1 - x^2) = sqrt(N / D). Every branch below reads only these, and gives the result the sign of
        // `x` last, which is what makes it exactly odd once rounded.
        let mantissa, exponent = decompose x
        let m = BigInteger.Abs mantissa
        let n, d = squareAndComplement (m, exponent)
        let whole = n + d

        let atMagnitude, resultExponent =
            if BigInteger 65 * n <= whole then
                // t is at most 1/8, as 64 N <= D, and can be as small as 2^-1074, so the result is formed relative to
                // |x|: t = |x| R with R = 1/sqrt(1 - x^2) = sqrt(2^(-2e) / D), and atan t = t `atanSeries`(t^2) with
                // t^2 = N / D, both floored to fixed point.
                let r = sqrtOfRatioToFixed whole d
                let u = (n <<< fractionBits) / d
                m * r * atanSeries u, exponent - 2 * fractionBits
            elif BigInteger 2 * n <= whole then
                // t in (1/8, 1], as N <= D: floored to fixed point, as above.
                atanOfFixed (sqrtOfRatioToFixed n d), -fractionBits
            else
                // asin |x| = pi/2 - atan(1/t), with 1/t = sqrt(D / N) in (0, 1) floored to fixed point. `D` is exact
                // however near 1 |x| lies, which is what keeps the square-root singularity at 1 harmless.
                (pi >>> (piBits + 1 - fractionBits)) - atanOfFixed (sqrtOfRatioToFixed d n), -fractionBits

        Unrounded.Dyadic ((if mantissa.Sign < 0 then -atMagnitude else atMagnitude), resultExponent)

    /// The arcsine of `x`, in radians in [-pi/2, pi/2], with the semantics of IEEE 754-2019 `asin` / C17 F.10.1.2 —
    /// which is what CoreCLR's `Math.Asin` inherits from the platform C library. `asinSingle` is the same function at
    /// binary32.
    ///
    /// asin(±0) is ±0, asin(±1) is ±pi/2 correctly rounded, an argument beyond 1 in magnitude, infinities included, is
    /// a domain error and gives `quietNaN`, and a NaN comes back quieted with its sign and payload. IEEE 754-2019 clause
    /// 6.2.3 leaves the NaN of a domain error open, and libms differ on it: measured, glibc's `asin` on x86-64, 2.40 and
    /// 2.44 alike, gives `quietNaN` at either sign, as do glibc 2.40's and macOS/Arm's `asinf`; macOS/Arm's `asin` gives
    /// it the sign of the argument, and glibc 2.44's `asinf` gives the negative quiet NaN. Nothing else is special-cased
    /// at either width: a tiny argument comes back as itself because that is what its value rounds to. The result is
    /// exactly odd at both widths, since its magnitude is computed from `|x|` alone and rounding to nearest is
    /// symmetric, as IEEE 754-2019 clause 9.2 requires under roundTiesToEven.
    ///
    /// Accuracy, at either width. With `|x| = m 2^e`, both `x^2 = N 2^(2e)` and `1 - x^2 = D 2^(2e)` are exact integers
    /// times a power of two, and `asin |x| = atan t` with `t = sqrt(N / D)`. Each square root below is of a quotient
    /// floored to fixed point, and floors to what the root of the exact quotient would, so is off by under 2^-256.
    ///
    /// Where `t` is at most 1/8, the result is `|x| R T`, with `R = 1/sqrt(1 - x^2)` floored, at least 1 and so within
    /// a relative 2^-256, and `T = atanSeries(t^2)` with `t^2` floored, off by under 2^-256, which moves `T` by under a
    /// third of that; `atanSeries` adds under 2^-249.5 on a value of at least 1 - 1/192. So the product, formed exactly,
    /// is within a relative 2^-249.4 of `asin x`, whatever the magnitude of `x`, subnormals included. Where `t` is in
    /// (1/8, 1], it is `atanOfFixed t`, which its own argument puts within 136 units of 2^-256 of `atan` of the `t` it is
    /// given, and whose slope is at most 1, so the unit in `t` adds one more: under 137 units, under 2^-248.8, on a
    /// value of at least atan(1/8) > 2^-3.02, a relative 2^-245.8. Above, it is pi/2 - `atanOfFixed`(1/t), off by under
    /// those 137 units and the floored pi/2's one, under 2^-248.8, on a value of at least pi/4: a relative 2^-248.4. `D` is exact however near 1 `|x|` lies,
    /// so the square-root singularity there costs nothing: `1/t` is small, and its error absolute.
    ///
    /// The result is therefore correctly rounded, at binary64 and at binary32 alike, unless `asin x` lies within
    /// 2^-245 relative of a midpoint between two values of that format. It never lies exactly on one. Every midpoint is
    /// a non-zero dyadic rational `q`. pi/2, at ±1, is irrational, and `pi` holds it to far more places than either
    /// format's rounding can need. Otherwise `asin |x| = q` would make `sin q = |x|` rational, which it is not: `iq` is a
    /// non-zero algebraic number, so `e^(iq)` is transcendental by Lindemann–Weierstrass, and a rational `sin q = s`
    /// would make it `±sqrt(1 - s^2) + is`, which is algebraic. Whether some argument comes within the bound of a
    /// midpoint is the table maker's dilemma, which an error budget alone cannot settle. Heuristically: below 2^-28 at
    /// binary64 (2^-14 at binary32) `asin x` is within a sixteenth of an ulp of `x`, a value of the format, so nearly
    /// half an ulp from any midpoint; and the 2^58 or so doubles of either sign between there and 1 have a window of
    /// 2^-245 relative either side of a midpoint against a midpoint spacing of at least 2^-53, so expect under 2^-132 of
    /// them, and of such float32s far fewer.
    let asin (x : float) : float = unroundedToDouble (asinUnrounded x)

    /// The arcsine at binary32, with the semantics of C17 `asinf` (F.10.1.2) — which is what CoreCLR's `MathF.Asin`
    /// inherits from the platform C library. The special cases and the accuracy argument are `asin`'s: the argument is
    /// widened exactly, and the same unrounded value is rounded once, straight to binary32.
    let asinSingle (x : float32) : float32 =
        unroundedToSingle (asinUnrounded (widenSingle x))

    /// `acos x`, unrounded; see `acos` for the accuracy argument.
    let private acosUnrounded (x : float) : Unrounded =
        // No case of C17 F.10.1.1 overrides a NaN operand, so as for `cos` no separate signalling test is needed:
        // `quieted` is the identity on a NaN that is already quiet.
        if Double.IsNaN x then
            Unrounded.NaN (quieted x)
        elif abs x > 1.0 then
            // A domain error, infinities included.
            Unrounded.NaN quietNaN
        elif x = 1.0 then
            // F.10.1.1 gives acos(1) = +0.
            Unrounded.Zero false
        elif x = -1.0 then
            // acos(-1) = pi, which `pi` holds to `piBits` places.
            Unrounded.Dyadic (pi, -piBits)
        elif x = 0.0 then
            // acos(±0) = pi/2, likewise.
            Unrounded.Dyadic (pi, -(piBits + 1))
        else

        // |x| = m 2^e exactly, and acos |x| = atan s for s = sqrt(1 - x^2) / |x| = sqrt(D / N), with N and D from
        // `squareAndComplement`. The magnitude's arccosine is formed from these alone, and `x`'s sign read last.
        let mantissa, exponent = decompose x
        let n, d = squareAndComplement (BigInteger.Abs mantissa, exponent)

        let atMagnitude =
            if d <= n then
                // s in (0, 1], floored to fixed point. `D` is exact however near 1 |x| lies, so s is good to a unit
                // even where it, and the result, are tiny: see `acos` for why that is enough.
                atanOfFixed (sqrtOfRatioToFixed d n)
            else
                // acos |x| = pi/2 - atan(1/s), with 1/s = sqrt(N / D) in (0, 1) floored to fixed point.
                (pi >>> (piBits + 1 - fractionBits)) - atanOfFixed (sqrtOfRatioToFixed n d)

        // acos x = pi - acos |x| for negative x.
        let angle =
            if mantissa.Sign < 0 then
                (pi >>> (piBits - fractionBits)) - atMagnitude
            else
                atMagnitude

        Unrounded.Dyadic (angle, -fractionBits)

    /// The arccosine of `x`, in radians in [0, pi], with the semantics of IEEE 754-2019 `acos` / C17 F.10.1.1 — which
    /// is what CoreCLR's `Math.Acos` inherits from the platform C library. `acosSingle` is the same function at
    /// binary32.
    ///
    /// acos(1) is +0, acos(-1) is pi and acos(±0) is pi/2, both correctly rounded; an argument beyond 1 in magnitude,
    /// infinities included, is a domain error and gives `quietNaN`; and a NaN comes back quieted with its sign and
    /// payload. IEEE 754-2019 clause 6.2.3 leaves the NaN of a domain error open, and libms differ on it: measured,
    /// glibc's `acos` on x86-64, 2.40 and 2.44 alike, gives `quietNaN` at either sign, as do glibc 2.40's `acosf` and
    /// macOS/Arm's `acos` and `acosf`, while glibc 2.44's `acosf` gives the negative quiet NaN. Clause 6.3 leaves the
    /// sign of a NaN result open too, and macOS/Arm's `acos` flips a NaN argument's. Nothing else is special-cased at
    /// either width: a tiny argument gives pi/2 rounded, and one next to -1 a value next to pi, because that is what
    /// their values round to.
    ///
    /// Accuracy, at either width. With `|x| = m 2^e`, both `x^2 = N 2^(2e)` and `1 - x^2 = D 2^(2e)` are exact integers
    /// times a power of two, and `acos |x| = atan s` with `s = sqrt(D / N)`; for negative `x`, `acos x = pi - acos |x|`.
    /// Whichever of `s` and `1/s` is at most 1 is the square root of a quotient floored to fixed point, and floors to
    /// what the root of the exact quotient would, so is off by under 2^-256; `atanOfFixed`, which its own argument
    /// puts within 136 units of 2^-256 of `atan` of the value it is given, has slope at most 1, so the unit adds one
    /// more: the arctangent is off by under 137 units, under 2^-248.9.
    ///
    /// Where `|x| >= 1/sqrt 2`, `s <= 1`, and `acos |x|` is that arctangent. It is smallest next to 1, where the bound
    /// being absolute matters: there `|x|` is in [1/2, 1), so `e = -53` and `m < 2^53`, and `D = 2^106 - m^2` is at
    /// least `2^54 - 1`, which puts `s^2 = D / N` above 2^-52 and `acos |x|` above 2^-26.001. So the error is under
    /// 2^-222.9 relative to the result, however near 1 `|x|` lies; `D` being exact, the square-root singularity at 1
    /// costs nothing more. Below 1/sqrt 2, `acos |x| = pi/2 - atan(1/s)`, off by under those 137 units and the floored
    /// pi/2's one, on a value above pi/4: a relative 2^-248.5. For negative `x`, subtracting from the floored pi adds
    /// a unit more, on a value of at least pi/2: a relative 2^-249.5. So the result is within 2^-222.9 of `acos x`
    /// relative to it, everywhere.
    ///
    /// The result is therefore correctly rounded, at binary64 and at binary32 alike, unless `acos x` lies within
    /// 2^-222 relative of a midpoint between two values of that format. It never lies exactly on one. Every midpoint is
    /// a non-zero dyadic rational `q`. pi and pi/2, at -1 and 0, are irrational, and `pi` holds them to far more places
    /// than either format's rounding can need; acos 1 is zero. Otherwise `acos x = q` would make `cos q = x` rational,
    /// which it is not: `iq` is a non-zero algebraic number, so `e^(iq)` is transcendental by Lindemann–Weierstrass,
    /// and a rational `cos q = c` would make it `c ± i sqrt(1 - c^2)`, which is algebraic. Whether some argument comes
    /// within the bound of a midpoint is the table maker's dilemma, which an error budget alone cannot settle.
    /// Heuristically: below 2^-56 at binary64 (2^-27 at binary32) `acos x` is within a sixteenth of an ulp of pi/2,
    /// which lies 0.22 of an ulp from the nearest binary64 midpoint (0.13 from the nearest binary32 one); and the 2^59
    /// or so doubles of either sign between there and 1 have a window of 2^-222 relative either side of a midpoint
    /// against a midpoint spacing of at least 2^-53, so expect under 2^-109 of them, and of such float32s far fewer.
    let acos (x : float) : float = unroundedToDouble (acosUnrounded x)

    /// The arccosine at binary32, with the semantics of C17 `acosf` (F.10.1.1) — which is what CoreCLR's `MathF.Acos`
    /// inherits from the platform C library. The special cases and the accuracy argument are `acos`'s: the argument is
    /// widened exactly, and the same unrounded value is rounded once, straight to binary32. Narrowing the double `acos`
    /// gives instead would be a ulp wrong at two float32s, `0x1.110b46p-26` and `0x1.04c444p-12`, whose arccosine
    /// correctly rounded to binary64 is a binary32 midpoint.
    let acosSingle (x : float32) : float32 =
        unroundedToSingle (acosUnrounded (widenSingle x))

    /// `sum over k >= 0 of (-1)^k c_k u^k` in fixed point, with `c_k = (2k)! / (4^k (k!)^2 (2k + 1))`, for `u` in fixed
    /// point in [0, 1/64]: `asinh x / x` for `u = x^2`. Each term is the last times `u (2k + 1)^2 / ((2k + 2)(2k + 3))`,
    /// under 1/64 of it, and is formed from the last by two truncations; an error already in the last is shrunk by that
    /// factor, so each term is off by under 2.04 units. The terms vanish after at most 41 of them, so the sum is off by
    /// under 84 units, under 2^-249.6, on a value of at least 1 - 1/384.
    let private asinhSeries (u : BigInteger) : BigInteger =
        let mutable term = scale
        let mutable acc = BigInteger.Zero
        let mutable k = 0

        while not term.IsZero do
            acc <- (if k % 2 = 0 then acc + term else acc - term)

            term <-
                mulFixed term u * BigInteger ((2 * k + 1) * (2 * k + 1))
                / BigInteger ((2 * k + 2) * (2 * k + 3))

            k <- k + 1

        acc

    /// Below this magnitude `asinh x` is `x` times `asinhSeries` of `x^2`, from the exact argument, rather than the
    /// logarithm of `|x| + sqrt(x^2 + 1)` in fixed point, which would lose a small argument's low bits or the whole of
    /// it; it is the most `asinhSeries` takes.
    let private asinhSeriesThreshold : float = 0.125

    /// `asinh x`, unrounded; see `asinh` for the accuracy argument.
    let private asinhUnrounded (x : float) : Unrounded =
        // No case of C17 F.10.2.2 overrides a NaN operand, so as for `cos` no separate signalling test is needed:
        // `quieted` is the identity on a NaN that is already quiet.
        if Double.IsNaN x then
            Unrounded.NaN (quieted x)
        elif Double.IsInfinity x then
            Unrounded.Infinity (Double.IsNegative x)
        elif x = 0.0 then
            // F.10.2.2 gives asinh(±0) = ±0. A `Dyadic` zero would lose the sign.
            Unrounded.Zero (Double.IsNegative x)
        else

        // x = mantissa * 2^exponent exactly, with the sign carried by the mantissa; both branches below read the
        // magnitude from |x| alone and build the result as a multiple of the mantissa's sign, which is what makes it
        // exactly odd once rounded.
        let mantissa, exponent = decompose x

        if abs x < asinhSeriesThreshold then
            // asinh x = x A with A = `asinhSeries` of x^2, which is floored to fixed point and is zero below 2^-128,
            // where A is exactly 1 and the result is x itself.
            Unrounded.Dyadic (mantissa * asinhSeries (squaredToFixed (mantissa, exponent)), exponent - fractionBits)
        else

        // |x| is at least 1/8, so `exponent` is at least -55 and |x| is exact in fixed point, however large; x^2 + 1 is
        // then exact at twice as many places, and its root floored to fixed point. Nothing here is a double, so nothing
        // overflows: at the largest double, y = |x| + sqrt(x^2 + 1) is just under 2^1025.
        let magnitude = BigInteger.Abs mantissa <<< (exponent + fractionBits)
        let y = magnitude + integerSqrt (magnitude * magnitude + scale * scale)

        // asinh |x| = ln y = e ln 2 + ln m, with y = m 2^e and m in [sqrt(1/2), sqrt 2); y is above 1, so e is not
        // negative.
        let atMagnitude = lnOfDyadic (y, -fractionBits)

        Unrounded.Dyadic ((if mantissa.Sign < 0 then -atMagnitude else atMagnitude), -fractionBits)

    /// The inverse hyperbolic sine of `x`, with the semantics of IEEE 754-2019 `asinh` / C17 F.10.2.2 — which is what
    /// CoreCLR's `Math.Asinh` inherits from the platform C library. `asinhSingle` is the same function at binary32.
    ///
    /// asinh(±0) is ±0, asinh(±infinity) is ±infinity, and a NaN comes back quieted with its sign and payload. Nothing
    /// else is special-cased at either width: a tiny argument comes back as itself, or as the value next below it
    /// in magnitude, because that is what its value rounds to; and the largest arguments, whose squares overflow
    /// either format many times over, are handled exactly like any other. The result is exactly odd at both widths,
    /// since its magnitude is computed from `|x|` alone and rounding to nearest is symmetric, as IEEE 754-2019 clause
    /// 9.2 requires under roundTiesToEven.
    ///
    /// Accuracy, at either width. Below 1/8, `asinh x = x A` with `A` the series `sum (-1)^k c_k x^(2k)`, `x` exact:
    /// `x^2` is floored to fixed point, off by under 2^-256, which moves `A` by under a fifth of that, and
    /// `asinhSeries` adds under 2^-249.6 on a value of at least 1 - 1/384; so `A` is within a relative 2^-249.5, and
    /// the result is `x` times it, exactly, whatever the magnitude of `x`, subnormals included.
    ///
    /// From 1/8, `asinh |x| = ln y` with `y = |x| + sqrt(x^2 + 1)`: `|x|` is exact in fixed point and the root floored,
    /// so `y` is off by under 2^-256 on a value above 1.13, which moves its logarithm by no more. Then `ln y = e ln 2 +
    /// ln m` with `m` in [sqrt(1/2), sqrt 2), as `log` computes it: `ln m` is off by under 2^-247, and `lnTwo` by under
    /// 2^-247, with `e` from 0 to 1025. Where `e` is 0 the result is off by under 2^-246.9 on a value of at least
    /// asinh(1/8) > 2^-3.01, a relative 2^-243.8; and where `e` is not, by under `e 2^-247 + 2^-246.9` on a value of at
    /// least `(e - 1/2) ln 2`, which relative to it is largest at `e = 1`, under 2^-244.4.
    ///
    /// The result is therefore correctly rounded, at binary64 and at binary32 alike, unless `asinh x` lies within
    /// 2^-243 relative of a midpoint between two values of that format. It never lies exactly on one. Every midpoint is
    /// a non-zero dyadic rational `q`, and `asinh x = q` would make `sinh q = x` rational, which it is not: `e^q` is
    /// transcendental by Lindemann–Weierstrass, and `sinh q = s` makes `e^q` a root of `t^2 - 2 s t - 1`, which it could
    /// not be for a rational `s`. Whether some argument comes within the bound of a midpoint is the table maker's
    /// dilemma, which an error budget alone cannot settle. Heuristically: below 2^-28 at binary64 (2^-14 at binary32)
    /// `asinh x` is within a sixteenth of an ulp of `x`, a value of the format, so nearly half an ulp from any midpoint;
    /// and the 2^63 or so doubles from there up have a window of 2^-243 relative either side of a midpoint against a
    /// midpoint spacing of at least 2^-53, so expect under 2^-125 of them, and of such float32s far fewer.
    let asinh (x : float) : float = unroundedToDouble (asinhUnrounded x)

    /// The inverse hyperbolic sine at binary32, with the semantics of C17 `asinhf` (F.10.2.2) — which is what CoreCLR's
    /// `MathF.Asinh` inherits from the platform C library. The special cases and the accuracy argument are `asinh`'s:
    /// the argument is widened exactly, and the same unrounded value is rounded once, straight to binary32.
    /// Narrowing the double `asinh` gives instead would be a ulp wrong at six float32s, `±0x1.bacb4ap+24`,
    /// `±0x1.b121a6p+75` and `±0x1.6351d8p+94`, whose inverse hyperbolic sine correctly rounded to binary64 is a binary32
    /// midpoint.
    let asinhSingle (x : float32) : float32 =
        unroundedToSingle (asinhUnrounded (widenSingle x))

    /// `acosh x`, unrounded; see `acosh` for the accuracy argument.
    let private acoshUnrounded (x : float) : Unrounded =
        // No case of C17 F.10.2.1 overrides a NaN operand, so as for `cos` no separate signalling test is needed:
        // `quieted` is the identity on a NaN that is already quiet.
        if Double.IsNaN x then
            Unrounded.NaN (quieted x)
        elif x < 1.0 then
            // A domain error, -infinity and both zeros included.
            Unrounded.NaN quietNaN
        elif Double.IsPositiveInfinity x then
            Unrounded.Infinity false
        elif x = 1.0 then
            // F.10.2.1 gives acosh(1) = +0.
            Unrounded.Zero false
        else

        // x = mantissa * 2^exponent exactly, and x is above 1, so `exponent` is at least -52 and x is exact in fixed
        // point, however large. Then x^2 - 1 = (x - 1)(x + 1) is exact at twice as many places, however near 1 x lies,
        // and its root floored to fixed point. Nothing here is a double, so nothing overflows: at the largest double,
        // y = x + sqrt(x^2 - 1) is just under 2^1025.
        let mantissa, exponent = decompose x
        let magnitude = mantissa <<< (exponent + fractionBits)
        let y = magnitude + integerSqrt (magnitude * magnitude - scale * scale)

        // acosh x = ln y; y is above 1, so `lnOfDyadic` takes no negative multiple of ln 2.
        Unrounded.Dyadic (lnOfDyadic (y, -fractionBits), -fractionBits)

    /// The inverse hyperbolic cosine of `x`, with the semantics of IEEE 754-2019 `acosh` / C17 F.10.2.1 — which is what
    /// CoreCLR's `Math.Acosh` inherits from the platform C library. `acoshSingle` is the same function at binary32.
    ///
    /// acosh(1) is +0 and acosh(+infinity) is +infinity; an argument below 1, -infinity and both zeros included, is a
    /// domain error and gives `quietNaN`; and a NaN comes back quieted with its sign and payload. IEEE 754-2019 clause
    /// 6.2.3 leaves the NaN of a domain error open, and libms differ on it: measured, glibc's `acosh` and `acoshf` on
    /// x86-64, 2.40 and 2.44 alike, give the negative quiet NaN at every such argument, and macOS/Arm's the positive one,
    /// as PawPrint does for every NaN it generates. Nothing else is special-cased at either width: an argument next to 1
    /// gives a small, steep result, and the largest arguments, whose squares overflow either format many times over,
    /// are handled exactly like any other.
    ///
    /// Accuracy, at either width. `acosh x = ln y` with `y = x + sqrt(x^2 - 1)`: `x` is exact in fixed point and
    /// `x^2 - 1` exact at twice the places, its root floored, so `y` is off by under 2^-256 on a value above 1, which
    /// moves its logarithm by no more. Then `ln y = e ln 2 + ln m` with `y = m 2^e` and `m` in [sqrt(1/2), sqrt 2), as
    /// `lnOfDyadic` computes it, off by under `(e + 1) 2^-247` with `e` from 0 to 1025. Where `e` is 0 the result is off
    /// by under 2^-246.9, and it is smallest next to 1: `acosh(1 + t)` is at least `sqrt(2t) (1 - t / 12)`, and `t`,
    /// the double above 1 minus 1, is at least 2^-52, so the result is above 2^-25.6 and the error under 2^-221.3 relative
    /// to it. Nothing is lost there to the logarithm's error being absolute: `x - 1` enters exactly, through `x^2 - 1`,
    /// and the smallest result is far above 2^-247. Where `e` is not 0, the error is under `(e + 1) 2^-247 + 2^-256` on
    /// a value of at least `(e - 1/2) ln 2`, which relative to it is largest at `e = 1`, under 2^-244.4.
    ///
    /// The result is therefore correctly rounded, at binary64 and at binary32 alike, unless `acosh x` lies within
    /// 2^-221 relative of a midpoint between two values of that format. It never lies exactly on one. Every midpoint is
    /// a non-zero dyadic rational `q`, and acosh 1 is zero; otherwise `acosh x = q` would make `cosh q = x` rational,
    /// which it is not: `e^q` is transcendental by Lindemann–Weierstrass, and `cosh q = c` makes `e^q` a root of
    /// `t^2 - 2 c t + 1`, which it could not be for a rational `c`. Whether some argument comes within the bound of a
    /// midpoint is the table maker's dilemma, which an error budget alone cannot settle. Heuristically: the 2^62 or so
    /// doubles above 1 have a window of 2^-221 relative either side of a midpoint against a midpoint spacing of at least
    /// 2^-53, so expect under 2^-105 of them, and of such float32s far fewer.
    let acosh (x : float) : float = unroundedToDouble (acoshUnrounded x)

    /// The inverse hyperbolic cosine at binary32, with the semantics of C17 `acoshf` (F.10.2.1) — which is what
    /// CoreCLR's `MathF.Acosh` inherits from the platform C library. The special cases and the accuracy argument are
    /// `acosh`'s: the argument is widened exactly, and the same unrounded value is rounded once, straight to binary32.
    /// Narrowing the double `acosh` gives instead would be a ulp wrong at two float32s, `0x1.b121a6p+75` and
    /// `0x1.6351d8p+94`, whose inverse hyperbolic cosine correctly rounded to binary64 is a binary32 midpoint.
    let acoshSingle (x : float32) : float32 =
        unroundedToSingle (acoshUnrounded (widenSingle x))

    /// Below this magnitude `atanh x` is `x` times `oddReciprocalSeries` of `x^2`, from the exact argument, rather than
    /// half the difference of the logarithms of `1 + |x|` and `1 - |x|`, whose error is absolute and would swamp a small
    /// result; below it the series' ratio is at most 1/64.
    let private atanhSeriesThreshold : float = 0.125

    /// `atanh x`, unrounded; see `atanh` for the accuracy argument.
    let private atanhUnrounded (x : float) : Unrounded =
        // No case of C17 F.10.2.3 overrides a NaN operand, so as for `cos` no separate signalling test is needed:
        // `quieted` is the identity on a NaN that is already quiet.
        if Double.IsNaN x then
            Unrounded.NaN (quieted x)
        elif abs x > 1.0 then
            // A domain error, infinities included.
            Unrounded.NaN quietNaN
        elif abs x = 1.0 then
            // F.10.2.3 gives atanh(±1) = ±infinity, a pole.
            Unrounded.Infinity (Double.IsNegative x)
        elif x = 0.0 then
            // F.10.2.3 gives atanh(±0) = ±0. A `Dyadic` zero would lose the sign.
            Unrounded.Zero (Double.IsNegative x)
        else

        // x = mantissa * 2^exponent exactly, with the sign carried by the mantissa; both branches below read the
        // magnitude from |x| alone and build the result as a multiple of the mantissa's sign, which is what makes it
        // exactly odd once rounded.
        let mantissa, exponent = decompose x

        if abs x < atanhSeriesThreshold then
            // atanh x = x T with T = `oddReciprocalSeries` of x^2, which is floored to fixed point and is zero below
            // 2^-128, where T is exactly 1 and the result is x itself.
            Unrounded.Dyadic (
                mantissa * oddReciprocalSeries scale (squaredToFixed (mantissa, exponent)),
                exponent - fractionBits
            )
        else

        // |x| = m 2^e exactly, with `m` positive and, |x| being below 1, `e` negative. Then 1 + |x| = (2^-e + m) 2^e and
        // 1 - |x| = (2^-e - m) 2^e exactly, however near 1 |x| lies, and atanh |x| = (ln(1 + |x|) - ln(1 - |x|)) / 2,
        // each logarithm of an exact dyadic; nothing passes through a double.
        let m = BigInteger.Abs mantissa
        let whole = BigInteger.One <<< -exponent
        let twice = lnOfDyadic (whole + m, exponent) - lnOfDyadic (whole - m, exponent)

        Unrounded.Dyadic ((if mantissa.Sign < 0 then -twice else twice), -fractionBits - 1)

    /// The inverse hyperbolic tangent of `x`, with the semantics of IEEE 754-2019 `atanh` / C17 F.10.2.3 — which is what
    /// CoreCLR's `Math.Atanh` inherits from the platform C library. `atanhSingle` is the same function at binary32.
    ///
    /// atanh(±0) is ±0 and atanh(±1) is ±infinity; an argument beyond 1 in magnitude, infinities included, is a domain
    /// error and gives `quietNaN`; and a NaN comes back quieted with its sign and payload. IEEE 754-2019 clause 6.2.3
    /// leaves the NaN of a domain error open, and libms differ on it: measured, glibc's `atanh` and `atanhf` on x86-64,
    /// 2.40 and 2.44 alike, give the negative quiet NaN at every such argument, and macOS/Arm's the positive one, as
    /// PawPrint does for every NaN it generates. Nothing else is special-cased at either width: a tiny argument comes
    /// back as itself, or as the value next above it in magnitude, because that is what its value rounds to. The result
    /// is exactly odd at both widths, since its magnitude is computed from `|x|` alone and rounding to nearest is
    /// symmetric, as IEEE 754-2019 clause 9.2 requires under roundTiesToEven.
    ///
    /// Accuracy, at either width. Below 1/8, `atanh x = x T` with `T` the series `sum x^(2k) / (2k + 1)`, `x` exact:
    /// `x^2` is floored to fixed point, off by under 2^-256, which moves `T` by under 0.35 of that; each power of `x^2`
    /// is truncated from the last, which shrinks the error already in it by 64 or more, and each contribution is
    /// truncated again, so each is off by under 2.02 units of 2^-256, and the powers vanish after at most 43 of them. So
    /// `T` is off by under 87 units, under 2^-249.5, on a value of at least 1, and the result is `x` times it, exactly:
    /// within a relative 2^-249.4 of `atanh x`, whatever the magnitude of `x`, subnormals included.
    ///
    /// From 1/8, `atanh |x| = (ln(1 + |x|) - ln(1 - |x|)) / 2`, and both `1 + |x|` and `1 - |x|` are exact dyadics,
    /// however near 1 `|x|` lies, so the logarithm's singularity there costs nothing but the size of the answer.
    /// `lnOfDyadic` gives each logarithm off by under `(|e| + 1) 2^-247`, `e` being the power of two it takes out: 0 or
    /// 1 for `1 + |x|`, in [1.125, 2), and from 0 down to -53 for `1 - |x|`, which is at least 2^-53. So the difference
    /// is off by under 56 * 2^-247, and the result, halved exactly, by under 2^-242.1. That bound is absolute, which is
    /// enough here: the result is at least `atanh(1/8) > 2^-3`, so the error is under 2^-239.1 relative to it.
    ///
    /// The result is therefore correctly rounded, at binary64 and at binary32 alike, unless `atanh x` lies within
    /// 2^-239 relative of a midpoint between two values of that format. It never lies exactly on one. Every midpoint is
    /// a non-zero dyadic rational `q`, and `atanh x = q` would make `tanh q = x` rational, which it is not: `e^(2q)` is
    /// transcendental by Lindemann–Weierstrass, and `tanh q = t` makes it `(1 + t) / (1 - t)`, which is rational for a
    /// rational `t`. Whether some argument comes within the bound of a midpoint is the table maker's dilemma, which an
    /// error budget alone cannot settle. Heuristically: below 2^-28 at binary64 (2^-14 at binary32) `atanh x` is within
    /// a sixteenth of an ulp of `x`, a value of the format, so nearly half an ulp from any midpoint; and the 2^58 or so
    /// doubles of either sign between there and 1 have a window of 2^-239 relative either side of a midpoint against a
    /// midpoint spacing of at least 2^-53, so expect under 2^-127 of them, and of such float32s far fewer.
    let atanh (x : float) : float = unroundedToDouble (atanhUnrounded x)

    /// The inverse hyperbolic tangent at binary32, with the semantics of C17 `atanhf` (F.10.2.3) — which is what
    /// CoreCLR's `MathF.Atanh` inherits from the platform C library. The special cases and the accuracy argument are
    /// `atanh`'s: the argument is widened exactly, and the same unrounded value is rounded once, straight to binary32.
    /// An exhaustive search of the float32s in (-1, 1) found none whose inverse hyperbolic tangent correctly rounded to
    /// binary64 is a binary32 midpoint, so narrowing the double `atanh` gives would happen to agree at every float32.
    let atanhSingle (x : float32) : float32 =
        unroundedToSingle (atanhUnrounded (widenSingle x))

    /// How far `cbrt` widens the magnitude's integer before taking its integer cube root. Two constraints: it must be a
    /// multiple of 3, so that dividing the exponent that comes with it by 3 stays exact; and it must leave the root at
    /// least two bits wider than any significand it is rounded to, which the argument on `cbrt` turns on. An integer of
    /// `L` bits gives a root of `floor((L + 191) / 3) + 1` bits, and `L` runs from 1 (the smallest subnormal) to 55 (a
    /// normal after the exponent is made a multiple of 3), so the root has from 65 bits to 83, against the 53 of a
    /// double.
    let private cbrtGuardBits : int = 192

    /// `cbrt x`, unrounded; see `cbrt` for why rounding it gives the correctly rounded cube root at either width.
    let private cbrtUnrounded (x : float) : Unrounded =
        // No case of C17 F.10.4.1 overrides a NaN operand, so as for `cos` no separate signalling test is needed:
        // `quieted` is the identity on a NaN that is already quiet.
        if Double.IsNaN x then
            Unrounded.NaN (quieted x)
        elif Double.IsInfinity x then
            Unrounded.Infinity (Double.IsNegative x)
        elif x = 0.0 then
            // F.10.4.1 gives cbrt(±0) = ±0. A `Dyadic` zero would lose the sign.
            Unrounded.Zero (Double.IsNegative x)
        else

        // |x| = m * 2^e exactly, with `m` positive; a spare factor of 2 or 4 moves from the power of two into `m` to
        // make `e` a multiple of 3. (`%` takes the sign of the dividend, hence the extra 3.)
        let mantissa, exponent = decompose x
        let shift = ((exponent % 3) + 3) % 3
        let scaled = BigInteger.Abs mantissa <<< (shift + cbrtGuardBits)
        let root = integerCbrt scaled

        let sticky =
            if root * root * root = scaled then
                BigInteger.Zero
            else
                BigInteger.One

        // cbrt |x| = cbrt(scaled) * 2^((exponent - shift - cbrtGuardBits) / 3), the division exact, and the bracketing
        // value is (2 * root + sticky) / 2, hence the extra -1 on the exponent. The magnitude is computed from |x|
        // alone and takes the sign of `x`, which is what makes the result exactly odd once rounded.
        let magnitude = (root <<< 1) + sticky

        Unrounded.Dyadic (
            (if mantissa.Sign < 0 then -magnitude else magnitude),
            (exponent - shift - cbrtGuardBits) / 3 - 1
        )

    /// The cube root of `x`, with the semantics of C17 `cbrt` (F.10.4.1) — which is what CoreCLR's `Math.Cbrt`
    /// inherits from the platform C library — and of IEEE 754-2019 `rootn(x, 3)`. `cbrtSingle` is the same function at
    /// binary32.
    ///
    /// cbrt(±0) is ±0 and cbrt(±infinity) is ±infinity; a NaN comes back quieted with its sign and payload; and no
    /// argument is a domain error, a negative one having the negative cube root. The result is exactly odd at both
    /// widths, since its magnitude is computed from `|x|` alone and rounding to nearest is symmetric, as IEEE 754-2019
    /// clause 9.2 requires under roundTiesToEven. A non-zero argument's cube root is always a normal of its own width,
    /// at least 2^-358 for a double and 2^-50 for a float32, and below 2^342 and 2^43 respectively, so the result never
    /// underflows or overflows.
    ///
    /// The function is algebraic rather than transcendental, and correct rounding is a proof rather than an error
    /// budget, as it is for `sqrt`. `|x| = m 2^e` exactly with `e` a multiple of 3, and `integerCbrt` returns
    /// `R = floor(cbrt(m 2^cbrtGuardBits))` exactly, so the scaled cube root lies in `[R, R + 1)` and equals `R`
    /// precisely when `R^3` is the scaled integer. When it is, the value handed to rounding is the cube root itself,
    /// exactly. When it is not, the value is `R + 1/2`, and the cube root and `R + 1/2` both lie strictly between `R`
    /// and `R + 1`. `R` has at least 65 bits, and a format with `p` significand bits, 53 or 24, has values and
    /// midpoints from that magnitude up only at multiples of 2^(65 - p - 1), which are integers; so none lies strictly
    /// between `R` and `R + 1`, and the two round alike at either width.
    ///
    /// Nor is the cube root of a value of either format ever a midpoint between two values of that format, so no tie
    /// arises. A value of the format, subnormals included, is an odd integer of at most `p` bits times a power of two.
    /// A midpoint among the normals is `k 2^f` with `k` odd of `p + 1` bits, so its cube is `k^3 2^(3f)` with `k^3` odd
    /// and at least 2^(3p), of at least `3p + 1` bits, which no value of the format is; and the cube root is never small
    /// enough to fall among the subnormals, where the midpoints have fewer bits. When the cube root is exact it is
    /// `k 2^f` with `k` odd and `k^3` the argument's odd part, of at most `p` bits, so `k`, being at most `k^3`, has at
    /// most `p` bits too, and the cube root, a normal, is itself a value of the format, which rounding returns unchanged.
    let cbrt (x : float) : float = unroundedToDouble (cbrtUnrounded x)

    /// The cube root at binary32, with the semantics of C17 `cbrtf` (F.10.4.1) — which is what CoreCLR's `MathF.Cbrt`
    /// inherits from the platform C library. The special cases and the proof of correct rounding are `cbrt`'s: the
    /// argument is widened exactly, and the same unrounded value is rounded once, straight to binary32. An exhaustive
    /// search of the finite float32s found none whose cube root correctly rounded to binary64 is a binary32 midpoint, so
    /// narrowing the double `cbrt` gives would happen to agree at every float32.
    let cbrtSingle (x : float32) : float32 =
        unroundedToSingle (cbrtUnrounded (widenSingle x))

    /// `x * y + z`, unrounded, for operands none of which is a NaN; see `fusedMultiplyAdd`.
    let private fusedMultiplyAddOfNumbers (x : float) (y : float) (z : float) : Unrounded =
        let productIsNegative = Double.IsNegative x <> Double.IsNegative y

        if Double.IsInfinity x || Double.IsInfinity y then
            if x = 0.0 || y = 0.0 then
                // An infinite times a zero: invalid (C17 F.10.10.1), and the NaN is generated.
                Unrounded.NaN quietNaN
            elif Double.IsInfinity z && Double.IsNegative z <> productIsNegative then
                // An exact infinity plus the opposite one: invalid too.
                Unrounded.NaN quietNaN
            else
                Unrounded.Infinity productIsNegative
        elif Double.IsInfinity z then
            Unrounded.Infinity (Double.IsNegative z)
        elif (x = 0.0 || y = 0.0) && z = 0.0 then
            // The one exact zero sum whose sign is not +0: both terms zeros of negative sign (IEEE 754-2019 §6.3). A
            // `Dyadic` zero is +0, which is right for every other exact zero sum.
            Unrounded.Zero (productIsNegative && Double.IsNegative z)
        else
            // Every operand is finite, so `x * y + z` is a dyadic rational, formed here exactly over the smaller of the two
            // exponents.
            let xMantissa, xExponent = decompose x
            let yMantissa, yExponent = decompose y
            let zMantissa, zExponent = decompose z
            let productExponent = xExponent + yExponent
            let common = min productExponent zExponent

            Unrounded.Dyadic (
                ((xMantissa * yMantissa) <<< (productExponent - common))
                + (zMantissa <<< (zExponent - common)),
                common
            )

    /// `x * y + z` computed exactly and rounded once to binary64: IEEE 754-2019 `fusedMultiplyAdd` (§5.4.1), and C17
    /// `fma` (F.10.10.1), which is what CoreCLR's `Math.FusedMultiplyAdd` computes on every route: the JIT's `fmadd` or
    /// `vfmadd`, or the C library's `fma`. `fusedMultiplyAddSingle` is the same function at binary32.
    ///
    /// The operation is required to be correctly rounded, and this one is so by construction rather than by an error
    /// budget: for finite operands the sum is formed exactly and handed to the one rounding every function here shares,
    /// which carries an exact value of any exponent, so a sum that cancels deeply, one far below the subnormal range and
    /// one past the overflow threshold all round as IEEE 754 says, ties to even.
    ///
    /// An exact zero sum is +0, unless both `x * y` and `z` are zeros of negative sign, when it is -0 (§6.3); a non-zero
    /// sum that rounds to a zero keeps its own sign. An infinite times a zero is invalid, as is an exact infinity plus the
    /// opposite one; either gives the positive quiet NaN, as every generated NaN here is.
    ///
    /// A NaN operand comes back quieted, with its sign and payload: the first signalling NaN of `x`, `y` and `z`, in that
    /// order, or if none is signalling the first NaN, as `pow` chooses between its operands. A NaN addend comes back so
    /// even when the product is an infinite times a zero. IEEE 754-2019 §6.2.3 asks for one of the NaN operands, and
    /// leaves which one to the implementation.
    let fusedMultiplyAdd (x : float) (y : float) (z : float) : float =
        // No case of C17 F.10.10.1 overrides a NaN operand, so a quiet NaN is chosen only once every operand is known not
        // to be a signalling one.
        if isSignallingNaN x then quieted x
        elif isSignallingNaN y then quieted y
        elif isSignallingNaN z then quieted z
        elif Double.IsNaN x then x
        elif Double.IsNaN y then y
        elif Double.IsNaN z then z
        else unroundedToDouble (fusedMultiplyAddOfNumbers x y z)

    /// `x * y + z` computed exactly and rounded once, straight to binary32: C17 `fmaf` (F.10.10.1), which is what
    /// CoreCLR's `MathF.FusedMultiplyAdd` computes. The special cases and the choice of a NaN operand are
    /// `fusedMultiplyAdd`'s, a signalling NaN being one whose float32 quiet bit is clear. The operands are widened
    /// exactly, and the exact sum is rounded once to binary32, never to a double first: narrowing the double
    /// `fusedMultiplyAdd` would round twice and be a ulp out wherever the exact sum lies within half a double ulp of a
    /// binary32 midpoint, such as `(1 + 2^-12)^2 + 2^-80`.
    let fusedMultiplyAddSingle (x : float32) (y : float32) (z : float32) : float32 =
        // The NaN is chosen here rather than after widening, which would quieten a signalling NaN and so hide it.
        if isSignallingNaNSingle x then
            quietedSingle x
        elif isSignallingNaNSingle y then
            quietedSingle y
        elif isSignallingNaNSingle z then
            quietedSingle z
        elif Single.IsNaN x then
            x
        elif Single.IsNaN y then
            y
        elif Single.IsNaN z then
            z
        else

        unroundedToSingle (fusedMultiplyAddOfNumbers (widenSingle x) (widenSingle y) (widenSingle z))
