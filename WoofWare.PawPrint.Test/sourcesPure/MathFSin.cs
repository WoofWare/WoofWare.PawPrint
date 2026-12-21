using System;

// MathF.Sin(float) is [Intrinsic] + InternalCall in CoreCLR, as Math.Sin(double) is: it has no IL
// body, and the JIT lowers it to a call into the platform C library's `sinf`. PawPrint implements it
// with WoofWare.CorrectlyRoundedMath instead (CorrectlyRounded.sinSingle), rounding once, straight to float.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on. Nothing below pins a last bit that is not forced:
// the assertions are the special cases IEEE 754-2019 clause 9.2.1 and C17 F.10.1.6 fix exactly,
// oddness (which clause 9.2 requires of an odd function), arguments so small that x - sin x is a
// vanishing fraction of an ulp of x, and comparisons with the double function to within a slack
// of two float ulps, wider than any libm measured needs.
//
// The NaN case checks float.IsNaN; the bit-exact specification of NaN sign, payload and quietening
// lives in WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs
// fails it rather than passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128.
public static class MathFSin
{
    // Every regime of the range reduction: below a quarter turn, a few turns, and magnitudes at
    // which only a multi-hundred-bit value of pi can reduce the argument.
    static readonly float[] Arguments =
    {
        float.Epsilon, 1e-30f, 1e-12f, 1e-6f, 1e-3f, 0.1f, 0.5f, 1.0f, 1.5f, 1.57f, 2.0f, 3.0f, 3.14f,
        5.0f, 10.0f, 100.0f, 12345.678f, 1e6f, 1e10f, 1e20f, 1e30f, float.MaxValue,
    };

    static int SpecialCases()
    {
        // Clause 9.2.1: sin(±0) is ±0, with the sign of the argument.
        float positive = MathF.Sin(0.0f);
        if (positive != 0.0f || float.IsNegative(positive)) return 1;
        float negative = MathF.Sin(-0.0f);
        if (negative != 0.0f || !float.IsNegative(negative)) return 2;

        // sin(±infinity) is a domain error, and NaN.
        if (!float.IsNaN(MathF.Sin(float.PositiveInfinity))) return 3;
        if (!float.IsNaN(MathF.Sin(float.NegativeInfinity))) return 4;

        // NaN propagates. Which NaN is deliberately not asserted; see the file comment.
        if (!float.IsNaN(MathF.Sin(float.NaN))) return 5;

        return 0;
    }

    static int TinyArguments()
    {
        // x - sin x is under x^3 / 6: below 2^-12 that is under half the gap to the float next below
        // x, so the correctly rounded answer is x, subnormals included; and for these it is under
        // 2^-7 of an ulp, so an implementation would have to be off by nearly half an ulp to return
        // anything else.
        float[] tiny = { float.Epsilon, 1e-40f, 1e-30f, 1e-20f, 1e-10f, 1e-5f };

        for (int i = 0; i < tiny.Length; i++)
        {
            if (MathF.Sin(tiny[i]) != tiny[i]) return 10 + i;
            if (MathF.Sin(-tiny[i]) != -tiny[i]) return 20 + i;
        }

        return 0;
    }

    static int OddnessAndRange()
    {
        for (int i = 0; i < Arguments.Length; i++)
        {
            float x = Arguments[i];
            float s = MathF.Sin(x);

            if (!(s >= -1.0f && s <= 1.0f)) return 30;
            if (MathF.Sin(-x) != -s) return 31;
        }

        return 0;
    }

    static int AgreesWithTheDoubleFunction()
    {
        // A float result within an ulp or two of the truth is within 2^-22 of it, relative, and the
        // double function is far nearer still; so this holds of every faithful `sinf` at every
        // argument, however large, and ties the reduction of a huge float to the double one's.
        for (int i = 0; i < Arguments.Length; i++)
        {
            float x = Arguments[i];
            double wide = Math.Sin(x);
            float s = MathF.Sin(x);

            if (!(Math.Abs(s - wide) <= 2.5e-7 * Math.Abs(wide))) return 40 + i;
        }

        return 0;
    }

    static int KnownValues()
    {
        // MathF.PI / 2 is within 4.4e-8 of pi/2, so its sine is 1 - 9.6e-16, within a ulp of 1.
        float top = MathF.Sin(MathF.PI / 2.0f);
        if (!(top >= 0.99999988f && top <= 1.0f)) return 70;

        // MathF.PI overshoots pi by about 8.7e-8, so its sine is about -8.742278e-8.
        float nearZero = MathF.Sin(MathF.PI);
        if (!(Math.Abs(nearZero / -8.742278e-8 - 1.0) <= 1e-6)) return 71;

        // sin 2x = 2 sin x cos x, through the double cosine.
        float[] values = { 0.3f, 0.75f, 1.0f, 1.2f, 2.5f, 7.0f, 20.0f };

        for (int i = 0; i < values.Length; i++)
        {
            float x = values[i];
            double doubled = 2.0 * MathF.Sin(x) * Math.Cos(x);
            if (!(Math.Abs(MathF.Sin(2.0f * x) - doubled) <= 1e-6)) return 80 + i;
        }

        return 0;
    }

    static int Increasing()
    {
        // sin is strictly increasing on [-pi/2, pi/2], and these samples are spaced far enough apart
        // that an ulp's disagreement between implementations cannot reorder them.
        float previous = float.NegativeInfinity;

        for (int i = -62; i <= 62; i++)
        {
            float value = MathF.Sin(i * 0.025f);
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

        result = OddnessAndRange();
        if (result != 0) return result;

        result = AgreesWithTheDoubleFunction();
        if (result != 0) return result;

        result = KnownValues();
        if (result != 0) return result;

        result = Increasing();
        if (result != 0) return result;

        return 0;
    }
}
