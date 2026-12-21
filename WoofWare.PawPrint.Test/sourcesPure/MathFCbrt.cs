using System;

// MathF.Cbrt(float) is [Intrinsic] + InternalCall in CoreCLR, as Math.Cbrt(double) is: it has no IL
// body, and the JIT lowers it to a call into the platform C library's `cbrtf`. PawPrint implements it
// with WoofWare.CorrectlyRoundedMath instead (CorrectlyRounded.cbrtSingle), rounding once, straight to float.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on: the special cases C17 F.10.4.1 fixes exactly
// (cbrt(±0) = ±0 and cbrt(±infinity) = ±infinity), oddness, which IEEE 754-2019 clause 9.2 requires,
// and comparisons with the double function to within a slack of a few float ulps, since not every
// libm's `cbrtf` is correctly rounded: glibc 2.40's is a ulp out on about one float32 in ten.
// Exact cubes are the exception, pinned exactly: on every float32 whose cube root is a float32, every
// libm measured (glibc 2.40 and 2.44 on x86-64, and macOS/Arm's) returns that root exactly, as
// PawPrint does.
//
// The NaN case checks float.IsNaN; the bit-exact specification of PawPrint's own answer lives in
// WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs
// fails it rather than passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128.
public static class MathFCbrt
{
    static readonly float[] Arguments =
    {
        float.Epsilon, 1e-40f, 1e-30f, 1e-10f, 1e-6f, 0.001f, 0.1f, 0.5f, 1.0f, 2.0f, 3.0f, 10.0f, 27.0f, 1000.0f,
        1e30f, float.MaxValue,
    };

    static int SpecialCases()
    {
        // C17 F.10.4.1: cbrt(±0) is ±0, and the sign of each zero is specified.
        float zero = MathF.Cbrt(0.0f);
        if (zero != 0.0f || float.IsNegative(zero)) return 1;
        float negativeZero = MathF.Cbrt(-0.0f);
        if (negativeZero != 0.0f || !float.IsNegative(negativeZero)) return 2;

        // cbrt(±infinity) is ±infinity, and NaN propagates.
        if (!float.IsPositiveInfinity(MathF.Cbrt(float.PositiveInfinity))) return 3;
        if (!float.IsNegativeInfinity(MathF.Cbrt(float.NegativeInfinity))) return 4;
        if (!float.IsNaN(MathF.Cbrt(float.NaN))) return 5;

        return 0;
    }

    static int ExactCubes()
    {
        // n^3 for every n up to 255, so that the cube has at most 24 bits, and scaled by 2^-120 and 2^60.
        for (int n = 1; n <= 255; n++)
        {
            for (int k = -120; k <= 60; k += 60)
            {
                float root = MathF.ScaleB((float)n, k / 3);
                float cube = MathF.ScaleB((float)(n * n * n), k);
                if (MathF.Cbrt(cube) != root) return 10;
                if (MathF.Cbrt(-cube) != -root) return 11;
            }
        }

        return 0;
    }

    static int AgreesWithDouble()
    {
        // The float function is within two of its ulps of the double one, every float being a double exactly, and
        // the double one within three of its own; an ulp of a float is at most 2^-23 of it, and no non-zero float's
        // cube root is subnormal.
        for (int i = 0; i < Arguments.Length; i++)
        {
            float x = Arguments[i];
            float a = MathF.Cbrt(x);
            double wide = Math.Cbrt(x);

            if (!(a > 0.0f)) return 30 + i;
            if (!(Math.Abs(a - wide) <= 2.5e-7 * wide)) return 50 + i;
        }

        return 0;
    }

    static int Odd()
    {
        // IEEE 754-2019 clause 9.2: an odd function is computed oddly, bit for bit, under roundTiesToEven.
        for (int i = 0; i < Arguments.Length; i++)
        {
            float x = Arguments[i];
            if (BitConverter.SingleToInt32Bits(MathF.Cbrt(-x)) != BitConverter.SingleToInt32Bits(-MathF.Cbrt(x)))
                return 80;
        }

        return 0;
    }

    static int Increasing()
    {
        float previous = float.NegativeInfinity;

        for (int i = -40; i <= 40; i++)
        {
            float value = MathF.Cbrt(i * 1.7f);
            if (!(value > previous)) return 100;
            previous = value;
        }

        return 0;
    }

    public static int Main(string[] args)
    {
        int result;

        result = SpecialCases();
        if (result != 0) return result;

        result = ExactCubes();
        if (result != 0) return result;

        result = AgreesWithDouble();
        if (result != 0) return result;

        result = Odd();
        if (result != 0) return result;

        result = Increasing();
        if (result != 0) return result;

        return 0;
    }
}
