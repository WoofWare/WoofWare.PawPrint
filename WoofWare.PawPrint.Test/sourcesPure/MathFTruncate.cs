using System;

// MathF.Truncate(float) is [Intrinsic] in CoreCLR, as Math.Truncate(double) is. Its IL body, `ModF(x, &x); return x;`,
// only names the C library's `modff` through a private InternalCall; the JIT lowers the call to `roundss`/`frintz`
// instead. PawPrint implements it with WoofWare.CorrectlyRoundedMath (CorrectlyRounded.truncateSingle).
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so it may only assert
// things *both* must agree on. roundToIntegralTowardZero is an exact operation (IEEE 754 clause 5.9), so that is
// everything but the bits of a NaN, which the NaN case leaves to WoofWare.CorrectlyRoundedMath's tests: every answer below is the
// single float the standard names, the sign of a zero included.
//
// Every failure code below is distinct and stays under 128.
public static class MathFTruncate
{
    // 2^23: the smallest magnitude whose ulp is 1, so every float at or above it is already an integer.
    const float TwoToThe23 = 8388608.0f;

    static int ZerosInfinitiesAndNaN()
    {
        if (MathF.Truncate(0.0f) != 0.0f || float.IsNegative(MathF.Truncate(0.0f))) return 1;
        if (MathF.Truncate(-0.0f) != 0.0f || !float.IsNegative(MathF.Truncate(-0.0f))) return 2;
        if (!float.IsPositiveInfinity(MathF.Truncate(float.PositiveInfinity))) return 3;
        if (!float.IsNegativeInfinity(MathF.Truncate(float.NegativeInfinity))) return 4;
        if (!float.IsNaN(MathF.Truncate(float.NaN))) return 5;
        return 0;
    }

    static int BelowOne()
    {
        // (-1, 1) truncates to the zero of the argument's own sign.
        float[] positive = { float.Epsilon, 1e-40f, 1e-10f, 0.25f, 0.5f, 0.75f, 0.99999994f };

        for (int i = 0; i < positive.Length; i++)
        {
            float r = MathF.Truncate(positive[i]);

            if (r != 0.0f || float.IsNegative(r)) return 11;

            r = MathF.Truncate(-positive[i]);

            if (r != 0.0f || !float.IsNegative(r)) return 12;
        }

        return 0;
    }

    static int Fractions()
    {
        if (MathF.Truncate(1.5f) != 1.0f) return 21;
        if (MathF.Truncate(-1.5f) != -1.0f) return 22;
        if (MathF.Truncate(2.5f) != 2.0f) return 23;
        if (MathF.Truncate(-2.5f) != -2.0f) return 24;
        if (MathF.Truncate(123.456f) != 123.0f) return 25;
        if (MathF.Truncate(-123.456f) != -123.0f) return 26;
        if (MathF.Truncate(1.99999988f) != 1.0f) return 27;
        if (MathF.Truncate(-1.99999988f) != -1.0f) return 28;
        return 0;
    }

    static int TheIntegralBoundary()
    {
        // The largest non-integral float, half a unit below 2^23, and its neighbours.
        if (MathF.Truncate(TwoToThe23 - 0.5f) != TwoToThe23 - 1.0f) return 31;
        if (MathF.Truncate(-(TwoToThe23 - 0.5f)) != -(TwoToThe23 - 1.0f)) return 32;
        if (MathF.Truncate(TwoToThe23 - 1.0f) != TwoToThe23 - 1.0f) return 33;
        if (MathF.Truncate(TwoToThe23) != TwoToThe23) return 34;
        if (MathF.Truncate(-TwoToThe23) != -TwoToThe23) return 35;
        if (MathF.Truncate(1e30f) != 1e30f) return 36;
        if (MathF.Truncate(float.MaxValue) != float.MaxValue) return 37;
        if (MathF.Truncate(float.MinValue) != float.MinValue) return 38;
        return 0;
    }

    static int DenseSweep()
    {
        // Quarter-integers either side of zero, each with an answer computed from its integer part: towards zero, so
        // down above zero and up below it.
        for (int n = -1000; n <= 1000; n++)
        {
            float whole = n;
            float towardsZero = n < 0 ? whole + 1.0f : whole;

            if (MathF.Truncate(whole) != whole) return 41;
            if (MathF.Truncate(whole + 0.25f) != towardsZero) return 42;
            if (MathF.Truncate(whole + 0.5f) != towardsZero) return 43;
            if (MathF.Truncate(whole + 0.75f) != towardsZero) return 44;
        }

        return 0;
    }

    static int AgreesWithTheDoubleFunction()
    {
        // Exact at both widths, so the float answer is the double answer, signs of zeros included.
        float[] arguments =
        {
            -1e30f, -TwoToThe23, -(TwoToThe23 - 0.5f), -123.456f, -1.5f, -1.0f, -0.75f, -float.Epsilon, -0.0f, 0.0f,
            float.Epsilon, 0.75f, 1.0f, 1.5f, 123.456f, TwoToThe23 - 0.5f, TwoToThe23, 1e30f,
        };

        for (int i = 0; i < arguments.Length; i++)
        {
            float single = MathF.Truncate(arguments[i]);
            double viaDouble = Math.Truncate((double)arguments[i]);

            if (single != viaDouble || float.IsNegative(single) != double.IsNegative(viaDouble)) return 51 + (i % 8);
        }

        return 0;
    }

    public static int Main(string[] args)
    {
        int result;

        result = ZerosInfinitiesAndNaN();
        if (result != 0) return result;

        result = BelowOne();
        if (result != 0) return result;

        result = Fractions();
        if (result != 0) return result;

        result = TheIntegralBoundary();
        if (result != 0) return result;

        result = DenseSweep();
        if (result != 0) return result;

        result = AgreesWithTheDoubleFunction();
        if (result != 0) return result;

        return 0;
    }
}
