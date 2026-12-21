using System;

// MathF.Asinh(float) is [Intrinsic] + InternalCall in CoreCLR, as Math.Asinh(double) is: it has no IL
// body, and the JIT lowers it to a call into the platform C library's `asinhf`. PawPrint implements it
// with WoofWare.CorrectlyRoundedMath instead (CorrectlyRounded.asinhSingle), rounding once, straight to float.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on. Nothing below pins a last bit that is not forced:
// the assertions are the special cases C17 F.10.2.2 fixes exactly, oddness (which IEEE 754-2019
// clause 9.2 requires of an odd function under roundTiesToEven), arguments so small that x - asinh x
// is a vanishing fraction of an ulp, and comparisons with the double function to within a slack of
// three float ulps, since not every libm's `asinhf` is correctly rounded.
//
// The NaN cases check float.IsNaN; the bit-exact specification of NaN sign and payload lives in
// WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs
// fails it rather than passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128.
public static class MathFAsinh
{
    static readonly float[] Arguments =
    {
        float.Epsilon, 1e-30f, 1e-12f, 1e-6f, 1e-3f, 0.1f, 0.25f, 0.5f, 0.75f, 1.0f, 1.5f, 2.0f, 3.0f,
        10.0f, 100.0f, 1e4f, 1e8f, 1e20f, 1e38f, float.MaxValue,
    };

    static int SpecialCases()
    {
        // C17 F.10.2.2: asinh(±0) is ±0, and the sign of each zero is specified.
        if (MathF.Asinh(0.0f) != 0.0f) return 1;
        if (float.IsNegative(MathF.Asinh(0.0f))) return 2;
        if (MathF.Asinh(-0.0f) != 0.0f) return 3;
        if (!float.IsNegative(MathF.Asinh(-0.0f))) return 4;

        // asinh(±infinity) is ±infinity.
        if (!float.IsPositiveInfinity(MathF.Asinh(float.PositiveInfinity))) return 5;
        if (!float.IsNegativeInfinity(MathF.Asinh(float.NegativeInfinity))) return 6;

        if (!float.IsNaN(MathF.Asinh(float.NaN))) return 7;

        return 0;
    }

    static int TinyArguments()
    {
        // asinh x = x - x^3 / 6 + ..., and below 2^-16 the second term is under 2^-7 of an ulp of x, so every
        // implementation returns x itself, subnormals included.
        float[] tiny = { float.Epsilon, 1e-40f, 1e-30f, 1e-20f, 1e-6f };

        for (int i = 0; i < tiny.Length; i++)
        {
            if (MathF.Asinh(tiny[i]) != tiny[i]) return 10 + i;
            if (MathF.Asinh(-tiny[i]) != -tiny[i]) return 20 + i;
        }

        return 0;
    }

    static int Odd()
    {
        for (int i = 0; i < Arguments.Length; i++)
        {
            float x = Arguments[i];
            if (BitConverter.SingleToInt32Bits(MathF.Asinh(-x)) != BitConverter.SingleToInt32Bits(-MathF.Asinh(x)))
                return 30;
        }

        return 0;
    }

    static int AgreesWithDouble()
    {
        // The float function is within three of its ulps of the double one, every float being a double exactly; an
        // ulp of a float is at most 2^-23 of it.
        for (int i = 0; i < Arguments.Length; i++)
        {
            float x = Arguments[i];
            float a = MathF.Asinh(x);
            double wide = Math.Asinh(x);

            if (!(a > 0.0f && a <= x)) return 40 + i;
            if (!(Math.Abs(a - wide) <= 3.6e-7 * wide)) return 60 + i;
        }

        return 0;
    }

    static int Huge()
    {
        // At the largest float, asinh x is ln(2x) to within 1 / (4 x^2), far below an ulp.
        double expected = Math.Log(float.MaxValue) + Math.Log(2.0);
        if (!(Math.Abs(MathF.Asinh(float.MaxValue) - expected) <= 3.6e-7 * expected)) return 85;

        return 0;
    }

    static int Increasing()
    {
        float previous = float.NegativeInfinity;

        for (int i = -40; i <= 40; i++)
        {
            float value = MathF.Asinh(i * 0.25f * Math.Abs(i));
            if (!(value > previous)) return 90;
            previous = value;
        }

        return 0;
    }

    public static int Main(string[] args)
    {
        int result;

        result = SpecialCases();
        if (result != 0) return result;

        result = TinyArguments();
        if (result != 0) return result;

        result = Odd();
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
