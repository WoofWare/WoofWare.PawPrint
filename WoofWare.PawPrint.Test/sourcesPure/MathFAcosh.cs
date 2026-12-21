using System;

// MathF.Acosh(float) is [Intrinsic] + InternalCall in CoreCLR, as Math.Acosh(double) is: it has no IL
// body, and the JIT lowers it to a call into the platform C library's `acoshf`. PawPrint implements it
// with WoofWare.CorrectlyRoundedMath instead (CorrectlyRounded.acoshSingle), rounding once, straight to float.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on. Nothing below pins a last bit that is not forced:
// the assertions are the special cases C17 F.10.2.1 fixes exactly (acosh(1) = +0, acosh(+infinity)
// = +infinity, and a domain error below 1), and comparisons with the double function to within a
// slack of three float ulps, since not every libm's `acoshf` is correctly rounded.
//
// The NaN cases check float.IsNaN; the bit-exact specification of PawPrint's own answer, including
// which NaN a domain error gives, lives in WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs
// fails it rather than passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128.
public static class MathFAcosh
{
    static readonly float[] Arguments =
    {
        1.0f, 1.00000012f, 1.00000024f, 1.0001f, 1.01f, 1.1f, 1.25f, 1.5f, 2.0f, 3.0f, 10.0f, 100.0f, 1e4f,
        1e8f, 1e20f, 1e38f, float.MaxValue,
    };

    static int SpecialCases()
    {
        // C17 F.10.2.1: acosh(1) is +0.
        float one = MathF.Acosh(1.0f);
        if (one != 0.0f || float.IsNegative(one)) return 1;

        // acosh(+infinity) is +infinity.
        if (!float.IsPositiveInfinity(MathF.Acosh(float.PositiveInfinity))) return 2;

        // x < 1 is a domain error, -infinity and both zeros included, and NaN propagates.
        float[] outside =
        {
            0.99999994f, 0.5f, 0.0f, -0.0f, float.Epsilon, -1.0f, -2.0f, -1e38f, float.NegativeInfinity, float.NaN,
        };

        for (int i = 0; i < outside.Length; i++)
        {
            if (!float.IsNaN(MathF.Acosh(outside[i]))) return 3 + i;
        }

        return 0;
    }

    static int AgreesWithDouble()
    {
        // The float function is within three of its ulps of the double one, every float being a double exactly; an
        // ulp of a float is at most 2^-23 of it. Next to 1 the result is smallest and steepest, and this holds there
        // too: acosh(1 + 2^-23) is about 2^-11, its ulp 2^-34.
        for (int i = 0; i < Arguments.Length; i++)
        {
            float x = Arguments[i];
            float a = MathF.Acosh(x);
            double wide = Math.Acosh(x);

            if (!(a >= 0.0f && a < x)) return 40 + i;
            if (float.IsNegative(a)) return 60;
            if (!(Math.Abs(a - wide) <= 3.6e-7 * wide)) return 70 + i;
        }

        return 0;
    }

    static int Huge()
    {
        // At the largest float, acosh x is ln(2x) to within 1 / (4 x^2), far below an ulp.
        double expected = Math.Log(float.MaxValue) + Math.Log(2.0);
        if (!(Math.Abs(MathF.Acosh(float.MaxValue) - expected) <= 3.6e-7 * expected)) return 95;

        return 0;
    }

    static int Increasing()
    {
        float previous = float.NegativeInfinity;

        for (int i = 0; i <= 40; i++)
        {
            float value = MathF.Acosh(1.0f + i * 0.25f * i);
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

        result = Huge();
        if (result != 0) return result;

        result = Increasing();
        if (result != 0) return result;

        return 0;
    }
}
