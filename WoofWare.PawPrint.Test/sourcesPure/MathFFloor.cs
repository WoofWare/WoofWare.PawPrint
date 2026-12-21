using System;

// MathF.Floor(float) is [Intrinsic] + InternalCall in CoreCLR, as Math.Floor(double) is: it has no IL body, and the
// JIT lowers it to `roundss`/`frintm`. PawPrint implements it with WoofWare.CorrectlyRoundedMath instead (CorrectlyRounded.floorSingle).
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so it may only assert
// things *both* must agree on. roundToIntegralTowardNegative is an exact operation (IEEE 754 clause 5.9), so that is
// everything but the bits of a NaN, which the NaN case leaves to WoofWare.CorrectlyRoundedMath's tests: every answer below is the
// single float the standard names, the sign of a zero included.
//
// Every failure code below is distinct and stays under 128.
public static class MathFFloor
{
    // 2^23: the smallest magnitude whose ulp is 1, so every float at or above it is already an integer.
    const float TwoToThe23 = 8388608.0f;

    static int ZerosInfinitiesAndNaN()
    {
        if (MathF.Floor(0.0f) != 0.0f || float.IsNegative(MathF.Floor(0.0f))) return 1;
        if (MathF.Floor(-0.0f) != 0.0f || !float.IsNegative(MathF.Floor(-0.0f))) return 2;
        if (!float.IsPositiveInfinity(MathF.Floor(float.PositiveInfinity))) return 3;
        if (!float.IsNegativeInfinity(MathF.Floor(float.NegativeInfinity))) return 4;
        if (!float.IsNaN(MathF.Floor(float.NaN))) return 5;
        return 0;
    }

    static int BelowOne()
    {
        // (0, 1) rounds down to *positive* zero, and (-1, 0) down to -1.
        float[] positive = { float.Epsilon, 1e-40f, 1e-10f, 0.25f, 0.5f, 0.75f, 0.99999994f };

        for (int i = 0; i < positive.Length; i++)
        {
            float r = MathF.Floor(positive[i]);

            if (r != 0.0f || float.IsNegative(r)) return 11;
            if (MathF.Floor(-positive[i]) != -1.0f) return 12;
        }

        return 0;
    }

    static int Fractions()
    {
        if (MathF.Floor(1.5f) != 1.0f) return 21;
        if (MathF.Floor(-1.5f) != -2.0f) return 22;
        if (MathF.Floor(2.5f) != 2.0f) return 23;
        if (MathF.Floor(-2.5f) != -3.0f) return 24;
        if (MathF.Floor(123.456f) != 123.0f) return 25;
        if (MathF.Floor(-123.456f) != -124.0f) return 26;
        if (MathF.Floor(1.00000012f) != 1.0f) return 27;
        if (MathF.Floor(-1.00000012f) != -2.0f) return 28;
        return 0;
    }

    static int TheIntegralBoundary()
    {
        // The largest non-integral float, half a unit below 2^23, and its neighbours.
        if (MathF.Floor(TwoToThe23 - 0.5f) != TwoToThe23 - 1.0f) return 31;
        if (MathF.Floor(-(TwoToThe23 - 0.5f)) != -TwoToThe23) return 32;
        if (MathF.Floor(TwoToThe23 - 1.0f) != TwoToThe23 - 1.0f) return 33;
        if (MathF.Floor(TwoToThe23) != TwoToThe23) return 34;
        if (MathF.Floor(-TwoToThe23) != -TwoToThe23) return 35;
        if (MathF.Floor(1e30f) != 1e30f) return 36;
        if (MathF.Floor(float.MaxValue) != float.MaxValue) return 37;
        if (MathF.Floor(float.MinValue) != float.MinValue) return 38;
        return 0;
    }

    static int DenseSweep()
    {
        // Quarter-integers either side of zero, each with an answer computed from its integer part.
        for (int n = -1000; n <= 1000; n++)
        {
            float whole = n;

            if (MathF.Floor(whole) != whole) return 41;
            if (MathF.Floor(whole + 0.25f) != whole) return 42;
            if (MathF.Floor(whole + 0.5f) != whole) return 43;
            if (MathF.Floor(whole + 0.75f) != whole) return 44;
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
            float single = MathF.Floor(arguments[i]);
            double viaDouble = Math.Floor((double)arguments[i]);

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
