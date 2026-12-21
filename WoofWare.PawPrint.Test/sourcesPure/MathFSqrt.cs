using System;

// MathF.Sqrt(float) is [Intrinsic] + InternalCall in CoreCLR, as Math.Sqrt(double) is: it has no IL body, and the JIT
// lowers it to the hardware square-root instruction (`sqrtss`, `fsqrt`). PawPrint implements it with WoofWare.CorrectlyRoundedMath instead
// (CorrectlyRounded.sqrtSingle), rounding the exact root once, straight to float.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so it may only assert
// things *both* must agree on. squareRoot is an IEEE 754 clause 5.4.1 operation and must be correctly rounded, so that
// is nearly everything: the irrational roots below are pinned exactly, not to within a tolerance. The one thing left
// open is the NaN made for a negative argument, which is x86's negative quiet NaN and Arm's positive one, so the NaN
// cases check float.IsNaN and never the bits; the bit-exact specification lives in WoofWare.CorrectlyRoundedMath's tests.
//
// Every failure code below is distinct and stays under 128.
public static class MathFSqrt
{
    // A spread over the whole exponent range, in increasing order.
    static readonly float[] Arguments =
    {
        0.0f, float.Epsilon, 1e-40f, 1e-30f, 1e-8f, 0.25f, 0.5f, 1.0f, 2.0f, 3.0f, 4.0f, 6.25f, 10.0f, 123.456f,
        12345.6789f, 1e8f, 1e30f, float.MaxValue,
    };

    static int ExactCases()
    {
        // squareRoot(±0) is that same zero, and the sign is specified.
        if (MathF.Sqrt(0.0f) != 0.0f) return 1;
        if (float.IsNegative(MathF.Sqrt(0.0f))) return 2;
        if (MathF.Sqrt(-0.0f) != 0.0f) return 3;
        if (!float.IsNegative(MathF.Sqrt(-0.0f))) return 4;
        if (!float.IsPositiveInfinity(MathF.Sqrt(float.PositiveInfinity))) return 5;

        // Roots that are themselves floats.
        if (MathF.Sqrt(1.0f) != 1.0f) return 6;
        if (MathF.Sqrt(4.0f) != 2.0f) return 7;
        if (MathF.Sqrt(9.0f) != 3.0f) return 8;
        if (MathF.Sqrt(2.25f) != 1.5f) return 9;
        if (MathF.Sqrt(0.25f) != 0.5f) return 10;
        if (MathF.Sqrt(6.25f) != 2.5f) return 11;
        if (MathF.Sqrt(16777216.0f) != 4096.0f) return 12;

        return 0;
    }

    static int CorrectlyRoundedCases()
    {
        // Each literal is the shortest decimal that round-trips to the correctly rounded float.
        if (MathF.Sqrt(2.0f) != 1.4142135f) return 21;
        if (MathF.Sqrt(3.0f) != 1.7320508f) return 22;
        if (MathF.Sqrt(10.0f) != 3.1622777f) return 23;
        if (MathF.Sqrt(0.5f) != 0.70710677f) return 24;

        // Both ends of the range: the smallest subnormal, which has no implicit leading bit, and the largest float.
        if (MathF.Sqrt(float.Epsilon) != 3.7433921E-23f) return 25;
        if (MathF.Sqrt(float.MaxValue) != 1.8446743E+19f) return 26;

        // The floats either side of 1, whose roots lie a hair to the near side of the midpoint between the two floats
        // nearest them: sqrt(1 + 2^-23) is just under 1 + 2^-24, and sqrt(1 - 2^-24) just under 1 - 2^-25.
        if (MathF.Sqrt(1.00000012f) != 1.0f) return 27;
        if (MathF.Sqrt(0.99999994f) != 0.99999994f) return 28;

        return 0;
    }

    static int NaNRules()
    {
        // Every negative argument other than -0 is outside the domain.
        if (!float.IsNaN(MathF.Sqrt(-1.0f))) return 31;
        if (!float.IsNaN(MathF.Sqrt(-float.Epsilon))) return 32;
        if (!float.IsNaN(MathF.Sqrt(float.MinValue))) return 33;
        if (!float.IsNaN(MathF.Sqrt(float.NegativeInfinity))) return 34;
        if (!float.IsNaN(MathF.Sqrt(float.NaN))) return 35;

        return 0;
    }

    static int PerfectSquares()
    {
        // Every integer up to 4095 has a square that is a float, so its root comes back exactly.
        for (int i = 0; i < 4096; i++)
        {
            float n = i;

            if (MathF.Sqrt(n * n) != n) return 41 + (i % 8);
        }

        // And at magnitudes the loop cannot reach, either parity of exponent: 2^k and 2^(k+1) for every k the range
        // allows, the odd powers' roots being irrational and the even powers' exact.
        float square = 1.0f;
        float root = 1.0f;

        for (int i = 0; i < 63; i++)
        {
            if (MathF.Sqrt(square) != root) return 51;
            if (MathF.Sqrt(1.0f / square) != 1.0f / root) return 52;

            square *= 4.0f;
            root *= 2.0f;
        }

        return 0;
    }

    static int AgreesWithTheDoubleFunction()
    {
        // The correctly rounded double root, narrowed, is the correctly rounded float root: 53 >= 2 * 24 + 2, so the
        // double rounding cannot go wrong for a square root.
        for (int i = 0; i < Arguments.Length; i++)
        {
            float x = Arguments[i];

            if (MathF.Sqrt(x) != (float)Math.Sqrt(x)) return 61 + (i % 8);
        }

        return 0;
    }

    static int IsMonotone()
    {
        float previous = -1.0f;

        for (int i = 0; i < Arguments.Length; i++)
        {
            float r = MathF.Sqrt(Arguments[i]);

            if (!(r >= previous)) return 71 + (i % 8);

            previous = r;
        }

        return 0;
    }

    public static int Main(string[] args)
    {
        int result;

        result = ExactCases();
        if (result != 0) return result;

        result = CorrectlyRoundedCases();
        if (result != 0) return result;

        result = NaNRules();
        if (result != 0) return result;

        result = PerfectSquares();
        if (result != 0) return result;

        result = AgreesWithTheDoubleFunction();
        if (result != 0) return result;

        result = IsMonotone();
        if (result != 0) return result;

        return 0;
    }
}
