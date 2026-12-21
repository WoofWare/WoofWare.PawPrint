using System;

// MathF.Atanh(float) is [Intrinsic] + InternalCall in CoreCLR, as Math.Atanh(double) is: it has no IL
// body, and the JIT lowers it to a call into the platform C library's `atanhf`. PawPrint implements it
// with WoofWare.CorrectlyRoundedMath instead (CorrectlyRounded.atanhSingle), rounding once, straight to float.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on. Nothing below pins a last bit that is not forced:
// the assertions are the special cases C17 F.10.2.3 fixes exactly (atanh(±0) = ±0, atanh(±1) =
// ±infinity, and a domain error beyond 1), oddness, which IEEE 754-2019 clause 9.2 requires, and
// comparisons with the double function to within a slack of three float ulps, since not every libm's
// `atanhf` is correctly rounded: glibc 2.40's misses even some tiny arguments' answer, the argument itself.
//
// The NaN cases check float.IsNaN; the bit-exact specification of PawPrint's own answer, including
// which NaN a domain error gives, lives in WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs
// fails it rather than passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128.
public static class MathFAtanh
{
    static readonly float[] Arguments =
    {
        float.Epsilon, 1e-40f, 1e-30f, 1e-10f, 1e-6f, 2.44140625e-4f, 0.01f, 0.1f, 0.125f, 0.25f, 0.5f, 0.75f,
        0.9f, 0.99f, 0.9999f, 0.99999994f,
    };

    static int SpecialCases()
    {
        // C17 F.10.2.3: atanh(±0) is ±0, and the sign of each zero is specified.
        float zero = MathF.Atanh(0.0f);
        if (zero != 0.0f || float.IsNegative(zero)) return 1;
        float negativeZero = MathF.Atanh(-0.0f);
        if (negativeZero != 0.0f || !float.IsNegative(negativeZero)) return 2;

        // atanh(±1) is ±infinity, a pole.
        if (!float.IsPositiveInfinity(MathF.Atanh(1.0f))) return 3;
        if (!float.IsNegativeInfinity(MathF.Atanh(-1.0f))) return 4;

        // |x| > 1 is a domain error, infinities included, and NaN propagates.
        float[] outside =
        {
            1.00000012f, -1.00000012f, 2.0f, -2.0f, float.MaxValue, float.MinValue, float.PositiveInfinity,
            float.NegativeInfinity, float.NaN,
        };

        for (int i = 0; i < outside.Length; i++)
        {
            if (!float.IsNaN(MathF.Atanh(outside[i]))) return 5 + i;
        }

        return 0;
    }

    static int AgreesWithDouble()
    {
        // The float function is within three of its ulps of the double one, every float being a double exactly; an
        // ulp of a normal float is at most 2^-23 of it. Next to 1 the result is largest and steepest, and this holds
        // there too, since 1 - x is exact. Subnormal arguments are their own answers at either width, so the relative
        // slack covers them as well.
        for (int i = 0; i < Arguments.Length; i++)
        {
            float x = Arguments[i];
            float a = MathF.Atanh(x);
            double wide = Math.Atanh(x);

            if (!(a > 0.0f)) return 30 + i;
            if (!(Math.Abs(a - wide) <= 3.6e-7 * wide)) return 50 + i;
        }

        return 0;
    }

    static int Odd()
    {
        // IEEE 754-2019 clause 9.2: an odd function is computed oddly, bit for bit, under roundTiesToEven.
        for (int i = 0; i < Arguments.Length; i++)
        {
            float x = Arguments[i];
            if (BitConverter.SingleToInt32Bits(MathF.Atanh(-x)) != BitConverter.SingleToInt32Bits(-MathF.Atanh(x)))
                return 80;
        }

        return 0;
    }

    static int Increasing()
    {
        float previous = float.NegativeInfinity;

        for (int i = -40; i <= 40; i++)
        {
            float value = MathF.Atanh(i / 41.0f);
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

        result = AgreesWithDouble();
        if (result != 0) return result;

        result = Odd();
        if (result != 0) return result;

        result = Increasing();
        if (result != 0) return result;

        return 0;
    }
}
