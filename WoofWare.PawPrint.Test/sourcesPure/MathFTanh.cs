using System;

// MathF.Tanh(float) is [Intrinsic] + InternalCall in CoreCLR, as Math.Tanh(double) is: it has no IL
// body, and the JIT lowers it to a call into the platform C library's `tanhf`. PawPrint implements it
// with WoofWare.CorrectlyRoundedMath instead (CorrectlyRounded.tanhSingle), rounding once, straight to float.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on. Nothing below pins a last bit that is not forced:
// the assertions are the special cases IEEE 754-2019 clause 9.2.1 and C17 F.10.2.6 fix exactly,
// oddness (which clause 9.2 requires of an odd function under roundTiesToEven), arguments so small
// that x - tanh x is a vanishing fraction of an ulp of x, arguments so large that 1 - tanh x is a
// vanishing fraction of an ulp of 1, and comparisons with the double function to within a slack of
// two float ulps, wider than any libm measured needs.
//
// The NaN case checks float.IsNaN; the bit-exact specification of NaN sign, payload and quietening
// lives in WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs
// fails it rather than passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128.
public static class MathFTanh
{
    // The argument itself, the exponential's series with no reduction, with reductions by ln 2, and
    // saturated.
    static readonly float[] Arguments =
    {
        float.Epsilon, 1e-30f, 1e-12f, 1e-6f, 1e-3f, 0.01f, 0.1f, 0.25f, 0.5f, 1.0f, 1.5f, 2.0f, 3.0f,
        5.0f, 8.0f, 9.0f, 10.0f, 15.0f, 20.0f, 100.0f, 1e30f, float.MaxValue,
    };

    static int SpecialCases()
    {
        // C17 F.10.2.6 / IEEE 754-2019 clause 9.2.1: tanh(±0) is ±0, sign kept.
        if (MathF.Tanh(0.0f) != 0.0f) return 1;
        if (float.IsNegative(MathF.Tanh(0.0f))) return 2;
        if (MathF.Tanh(-0.0f) != 0.0f) return 3;
        if (!float.IsNegative(MathF.Tanh(-0.0f))) return 4;

        // tanh(±infinity) is ±1, exactly.
        if (MathF.Tanh(float.PositiveInfinity) != 1.0f) return 5;
        if (MathF.Tanh(float.NegativeInfinity) != -1.0f) return 6;

        // NaN propagates. Which NaN is deliberately not asserted; see the file comment.
        if (!float.IsNaN(MathF.Tanh(float.NaN))) return 7;

        return 0;
    }

    static int TinyArguments()
    {
        // x - tanh x is under x^3 / 3: for these it is under 2^-34 of x, a vanishing fraction of the
        // 2^-24 of x that half an ulp is at least, so an implementation would have to be off by nearly
        // half an ulp to return anything but x. Subnormals included.
        float[] tiny = { float.Epsilon, 1e-40f, 1e-30f, 1e-20f, 1e-10f, 1e-5f };

        for (int i = 0; i < tiny.Length; i++)
        {
            if (MathF.Tanh(tiny[i]) != tiny[i]) return 10 + i;
            if (MathF.Tanh(-tiny[i]) != -tiny[i]) return 20 + i;
        }

        return 0;
    }

    static int Saturation()
    {
        // 1 - tanh x is under 2 e^(-2x): at 15 that is under 2^-42, a vanishing fraction of the 2^-25
        // between 1 and the midpoint below it, so an implementation would have to be off by nearly half
        // an ulp to return anything but ±1.
        float[] large = { 15.0f, 20.0f, 100.0f, 1e30f, float.MaxValue };

        for (int i = 0; i < large.Length; i++)
        {
            if (MathF.Tanh(large[i]) != 1.0f) return 30 + i;
            if (MathF.Tanh(-large[i]) != -1.0f) return 35 + i;
        }

        // At 8, 1 - tanh x is about 2.25e-7, nearly four ulps of the float below 1, so no faithful
        // implementation answers 1.
        if (!(MathF.Tanh(8.0f) < 1.0f)) return 40;
        if (!(MathF.Tanh(-8.0f) > -1.0f)) return 41;

        return 0;
    }

    static int OddnessAndRange()
    {
        for (int i = 0; i < Arguments.Length; i++)
        {
            float x = Arguments[i];
            float t = MathF.Tanh(x);

            if (!(t > 0.0f && t <= 1.0f)) return 50;
            if (BitConverter.SingleToInt32Bits(MathF.Tanh(-x)) != (BitConverter.SingleToInt32Bits(t) ^ int.MinValue)) return 51;
        }

        return 0;
    }

    static int AgreesWithTheDoubleFunction()
    {
        // A float result within an ulp or two of the truth is within 2^-22 of it, relative, and the
        // double function is far nearer still; so this holds of every faithful `tanhf` at every
        // argument.
        for (int i = 0; i < Arguments.Length; i++)
        {
            float x = Arguments[i];
            double wide = Math.Tanh(x);
            float t = MathF.Tanh(x);

            if (!(Math.Abs(t - wide) <= 2.5e-7 * Math.Abs(wide))) return 60 + i;
        }

        return 0;
    }

    static int KnownValues()
    {
        // tanh(ln(r) / 2) = (r - 1) / (r + 1): 1/3 at r = 2, 1/2 at r = 3, 2/3 at r = 5, 4/5 at r = 9.
        // The float argument is ln(r) / 2 rounded, which moves the answer by under 2^-24 of it.
        double[] ratios = { 2.0, 3.0, 5.0, 9.0, 17.0 };

        for (int i = 0; i < ratios.Length; i++)
        {
            double r = ratios[i];
            float x = (float)(Math.Log(r) / 2.0);
            double expected = (r - 1.0) / (r + 1.0);

            if (!(Math.Abs(MathF.Tanh(x) - expected) <= 1e-6)) return 90 + i;
        }

        // tanh 2x = 2 tanh x / (1 + tanh^2 x), through the double arithmetic.
        float[] values = { 0.001f, 0.2f, 0.75f, 1.0f, 1.25f, 2.5f, 4.0f };

        for (int i = 0; i < values.Length; i++)
        {
            float x = values[i];
            double t = MathF.Tanh(x);
            if (!(Math.Abs(MathF.Tanh(2.0f * x) - 2.0 * t / (1.0 + t * t)) <= 1e-6)) return 100 + i;
        }

        return 0;
    }

    static int Increasing()
    {
        // tanh is strictly increasing, and these samples are spaced far enough apart that an ulp's
        // disagreement between implementations cannot reorder them: they stop at 7, where the gap
        // between neighbours is still several ulps.
        float previous = -1.0f;

        for (int i = -28; i <= 28; i++)
        {
            float value = MathF.Tanh(i * 0.25f);
            if (!(value > previous)) return 120;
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

        result = Saturation();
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
