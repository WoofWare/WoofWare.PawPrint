using System;

// MathF.Cos(float) is [Intrinsic] + InternalCall in CoreCLR, as Math.Cos(double) is: it has no IL
// body, and the JIT lowers it to a call into the platform C library's `cosf`. PawPrint implements it
// with WoofWare.CorrectlyRoundedMath instead (CorrectlyRounded.cosSingle), rounding once, straight to float.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on. Nothing below pins a last bit that is not forced:
// the assertions are the special cases IEEE 754-2019 clause 9.2.1 and C17 F.10.1.5 fix exactly,
// evenness (which clause 9.2 requires of an even function), arguments so small that 1 - cos x is a
// vanishing fraction of an ulp of 1, and comparisons with the double function to within a slack
// of two float ulps, wider than any libm measured needs.
//
// The NaN case checks float.IsNaN; the bit-exact specification of NaN sign, payload and quietening
// lives in WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs
// fails it rather than passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128.
public static class MathFCos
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
        // C17 F.10.1.5: cos(±0) is 1, exactly.
        if (MathF.Cos(0.0f) != 1.0f) return 1;
        if (MathF.Cos(-0.0f) != 1.0f) return 2;

        // cos(±infinity) is a domain error, and NaN.
        if (!float.IsNaN(MathF.Cos(float.PositiveInfinity))) return 3;
        if (!float.IsNaN(MathF.Cos(float.NegativeInfinity))) return 4;

        // NaN propagates. Which NaN is deliberately not asserted; see the file comment.
        if (!float.IsNaN(MathF.Cos(float.NaN))) return 5;

        return 0;
    }

    static int TinyArguments()
    {
        // 1 - cos x is under x^2 / 2: for these it is under 2^-33, a vanishing fraction of the 2^-24
        // between 1 and the float below it, so an implementation would have to be off by nearly half
        // an ulp to return anything but 1.
        float[] tiny = { float.Epsilon, 1e-40f, 1e-30f, 1e-20f, 1e-10f, 1e-5f };

        for (int i = 0; i < tiny.Length; i++)
        {
            if (MathF.Cos(tiny[i]) != 1.0f) return 10 + i;
            if (MathF.Cos(-tiny[i]) != 1.0f) return 20 + i;
        }

        return 0;
    }

    static int EvennessAndRange()
    {
        for (int i = 0; i < Arguments.Length; i++)
        {
            float x = Arguments[i];
            float c = MathF.Cos(x);

            if (!(c >= -1.0f && c <= 1.0f)) return 30;
            if (BitConverter.SingleToInt32Bits(MathF.Cos(-x)) != BitConverter.SingleToInt32Bits(c)) return 31;
        }

        return 0;
    }

    static int AgreesWithTheDoubleFunction()
    {
        // A float result within an ulp or two of the truth is within 2^-22 of it, relative, and the
        // double function is far nearer still; so this holds of every faithful `cosf` at every
        // argument, however large, and ties the reduction of a huge float to the double one's.
        for (int i = 0; i < Arguments.Length; i++)
        {
            float x = Arguments[i];
            double wide = Math.Cos(x);
            float c = MathF.Cos(x);

            if (!(Math.Abs(c - wide) <= 2.5e-7 * Math.Abs(wide))) return 40 + i;
        }

        return 0;
    }

    static int KnownValues()
    {
        // MathF.PI overshoots pi by about 8.7e-8, so its cosine is -1 + 3.8e-15, within a ulp of -1.
        float bottom = MathF.Cos(MathF.PI);
        if (!(bottom >= -1.0f && bottom <= -0.99999994f)) return 70;

        // MathF.PI / 2 overshoots pi/2 by about 4.37e-8, so its cosine is about -4.371139e-8.
        float nearZero = MathF.Cos(MathF.PI / 2.0f);
        if (!(Math.Abs(nearZero / -4.371139e-8 - 1.0) <= 1e-6)) return 71;

        // cos 2x = 2 cos^2 x - 1, through the double arithmetic.
        float[] values = { 0.3f, 0.75f, 1.0f, 1.2f, 2.5f, 7.0f, 20.0f };

        for (int i = 0; i < values.Length; i++)
        {
            float x = values[i];
            double c = MathF.Cos(x);
            if (!(Math.Abs(MathF.Cos(2.0f * x) - (2.0 * c * c - 1.0)) <= 1e-6)) return 80 + i;
        }

        return 0;
    }

    static int Decreasing()
    {
        // cos is strictly decreasing on [0, pi], and these samples are spaced far enough apart that
        // an ulp's disagreement between implementations cannot reorder them.
        float previous = float.PositiveInfinity;

        for (int i = 0; i <= 124; i++)
        {
            float value = MathF.Cos(i * 0.025f);
            if (!(value < previous)) return 90;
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

        result = EvennessAndRange();
        if (result != 0) return result;

        result = AgreesWithTheDoubleFunction();
        if (result != 0) return result;

        result = KnownValues();
        if (result != 0) return result;

        result = Decreasing();
        if (result != 0) return result;

        return 0;
    }
}
