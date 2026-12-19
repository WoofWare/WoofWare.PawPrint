using System;

// MathF.Round(float) is [Intrinsic] in CoreCLR, and, like Math.Round(double), has an IL body: a managed emulation of
// the `roundss`/`frintn` the JIT emits, computing `CopySign((x + t) - t, x)` below 2^23, where `t` is 2^23 with the
// sign of `x`, so that `x + t` lands where the ulp is 1. Unlike Math.Round, PawPrint has no intrinsic for it and runs
// that body, so its answers rest on PawPrint's binary32 addition rounding to nearest, ties to even, at binary32: carried
// out at double precision, `(0.49999997f + 2^23) - 2^23` would keep the fraction and the result would be wrong.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so it may only assert
// things *both* must agree on. roundToIntegralTiesToEven is an exact operation (IEEE 754 clause 5.9), so that is
// everything but the bits of a NaN: every answer below is the single float the standard names, the sign of a zero
// included.
//
// Every failure code below is distinct and stays under 128.
public static class MathFRound
{
    // 2^23: the smallest magnitude whose ulp is 1, so every float at or above it is already an integer.
    const float TwoToThe23 = 8388608.0f;

    static int ZerosInfinitiesAndNaN()
    {
        if (MathF.Round(0.0f) != 0.0f || float.IsNegative(MathF.Round(0.0f))) return 1;
        if (MathF.Round(-0.0f) != 0.0f || !float.IsNegative(MathF.Round(-0.0f))) return 2;
        if (!float.IsPositiveInfinity(MathF.Round(float.PositiveInfinity))) return 3;
        if (!float.IsNegativeInfinity(MathF.Round(float.NegativeInfinity))) return 4;
        if (!float.IsNaN(MathF.Round(float.NaN))) return 5;
        return 0;
    }

    static int TiesGoToEven()
    {
        if (MathF.Round(0.5f) != 0.0f) return 11;
        if (MathF.Round(1.5f) != 2.0f) return 12;
        if (MathF.Round(2.5f) != 2.0f) return 13;
        if (MathF.Round(3.5f) != 4.0f) return 14;
        if (MathF.Round(-1.5f) != -2.0f) return 15;
        if (MathF.Round(-2.5f) != -2.0f) return 16;

        // 4194304 = 2^22 has an ulp of 1/2, so these halves are genuine midpoints.
        if (MathF.Round(4194304.5f) != 4194304.0f) return 17;
        if (MathF.Round(4194305.5f) != 4194306.0f) return 18;
        if (MathF.Round(-4194304.5f) != -4194304.0f) return 19;
        if (MathF.Round(-4194305.5f) != -4194306.0f) return 20;
        return 0;
    }

    static int SmallMagnitudesGiveSignedZero()
    {
        // At most 1/2 in magnitude rounds to the zero of the argument's sign.
        float[] small = { float.Epsilon, 1e-40f, 1e-10f, 0.25f, 0.5f };

        for (int i = 0; i < small.Length; i++)
        {
            float r = MathF.Round(small[i]);

            if (r != 0.0f || float.IsNegative(r)) return 31;

            r = MathF.Round(-small[i]);

            if (r != 0.0f || !float.IsNegative(r)) return 32;
        }

        // The float just below 1/2 is the classic trap for floor(x + 0.5), whose addition rounds up to 1.
        if (MathF.Round(0.49999997f) != 0.0f || float.IsNegative(MathF.Round(0.49999997f))) return 33;
        if (MathF.Round(-0.49999997f) != 0.0f || !float.IsNegative(MathF.Round(-0.49999997f))) return 34;

        // Just past 1/2 the answer is a one, with the argument's sign.
        if (MathF.Round(0.50000006f) != 1.0f) return 35;
        if (MathF.Round(-0.50000006f) != -1.0f) return 36;
        if (MathF.Round(0.99999994f) != 1.0f) return 37;
        return 0;
    }

    static int TheIntegralBoundary()
    {
        // Half a unit below 2^23 is the largest non-integral float, a midpoint whose even neighbour is 2^23.
        if (MathF.Round(TwoToThe23 - 0.5f) != TwoToThe23) return 41;
        if (MathF.Round(-(TwoToThe23 - 0.5f)) != -TwoToThe23) return 42;
        if (MathF.Round(TwoToThe23 - 1.5f) != TwoToThe23 - 2.0f) return 43;
        if (MathF.Round(TwoToThe23 - 1.0f) != TwoToThe23 - 1.0f) return 44;
        if (MathF.Round(TwoToThe23) != TwoToThe23) return 45;
        if (MathF.Round(TwoToThe23 + 2.0f) != TwoToThe23 + 2.0f) return 46;
        if (MathF.Round(1e30f) != 1e30f) return 47;
        if (MathF.Round(float.MaxValue) != float.MaxValue) return 48;
        if (MathF.Round(float.MinValue) != float.MinValue) return 49;
        return 0;
    }

    static int DenseSweep()
    {
        for (int n = -1000; n <= 1000; n++)
        {
            float whole = n;
            float towardsEven = (n % 2 == 0) ? whole : whole + 1.0f;

            if (MathF.Round(whole) != whole) return 51;
            if (MathF.Round(whole + 0.25f) != whole) return 52;
            if (MathF.Round(whole + 0.5f) != towardsEven) return 53;
            if (MathF.Round(whole + 0.75f) != whole + 1.0f) return 54;
        }

        return 0;
    }

    static int AgreesWithTheDoubleFunction()
    {
        // Exact at both widths, so the float answer is the double answer, signs of zeros included.
        float[] arguments =
        {
            -1e30f, -TwoToThe23, -(TwoToThe23 - 0.5f), -4194305.5f, -123.456f, -2.5f, -1.5f, -0.5f, -0.49999997f,
            -float.Epsilon, -0.0f, 0.0f, float.Epsilon, 0.49999997f, 0.5f, 0.50000006f, 1.5f, 2.5f, 123.456f,
            4194305.5f, TwoToThe23 - 0.5f, TwoToThe23, 1e30f,
        };

        for (int i = 0; i < arguments.Length; i++)
        {
            float single = MathF.Round(arguments[i]);
            double viaDouble = Math.Round((double)arguments[i]);

            if (single != viaDouble || float.IsNegative(single) != double.IsNegative(viaDouble)) return 61 + (i % 8);
        }

        return 0;
    }

    public static int Main(string[] args)
    {
        int result;

        result = ZerosInfinitiesAndNaN();
        if (result != 0) return result;

        result = TiesGoToEven();
        if (result != 0) return result;

        result = SmallMagnitudesGiveSignedZero();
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
