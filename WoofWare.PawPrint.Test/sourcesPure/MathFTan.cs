using System;

// MathF.Tan(float) is [Intrinsic] + InternalCall in CoreCLR, as Math.Tan(double) is: it has no IL
// body, and the JIT lowers it to a call into the platform C library's `tanf`. PawPrint implements it
// with WoofWare.CorrectlyRoundedMath instead (CorrectlyRounded.tanSingle), rounding once, straight to float.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on. Nothing below pins a last bit that is not forced:
// the assertions are the special cases C17 F.10.1.7 fixes exactly, oddness (which IEEE 754-2019
// clause 9.2 requires of an odd function), arguments so small that tan x - x is a vanishing
// fraction of an ulp of x, and identities that hold to within a slack far wider than an ulp.
//
// The NaN case checks float.IsNaN; the bit-exact specification of NaN sign, payload and quietening
// lives in WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs
// fails it rather than passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128.
public static class MathFTan
{
    static readonly float[] Arguments =
    {
        float.Epsilon, 1e-30f, 1e-12f, 1e-6f, 1e-3f, 0.1f, 0.5f, 1.0f, 1.5f, 1.57f, 2.0f, 3.14f, 5.0f,
        10.0f, 100.0f, 1e6f, 1e30f, float.MaxValue,
    };

    static int SpecialCases()
    {
        // C17 F.10.1.7: tan(±0) is ±0, with the sign of the argument.
        float positive = MathF.Tan(0.0f);
        if (positive != 0.0f || float.IsNegative(positive)) return 1;
        float negative = MathF.Tan(-0.0f);
        if (negative != 0.0f || !float.IsNegative(negative)) return 2;

        // tan(±infinity) is a domain error, and NaN.
        if (!float.IsNaN(MathF.Tan(float.PositiveInfinity))) return 3;
        if (!float.IsNaN(MathF.Tan(float.NegativeInfinity))) return 4;

        // NaN propagates. Which NaN is deliberately not asserted; see the file comment.
        if (!float.IsNaN(MathF.Tan(float.NaN))) return 5;

        return 0;
    }

    static int TinyArguments()
    {
        // tan x - x is about x^3 / 3: for these, under 2^-10 of an ulp of x, so an implementation would
        // have to be off by more than half an ulp to return anything but x, subnormals included.
        float[] tiny = { float.Epsilon, 1e-40f, 1e-30f, 1e-20f, 1e-10f, 1e-5f };

        for (int i = 0; i < tiny.Length; i++)
        {
            if (MathF.Tan(tiny[i]) != tiny[i]) return 10 + i;
            if (MathF.Tan(-tiny[i]) != -tiny[i]) return 20 + i;
        }

        return 0;
    }

    static int Oddness()
    {
        for (int i = 0; i < Arguments.Length; i++)
        {
            float x = Arguments[i];
            float t = MathF.Tan(x);

            if (!float.IsFinite(t)) return 30;
            if (MathF.Tan(-x) != -t) return 31;
        }

        return 0;
    }

    static int Signs()
    {
        // On (0, pi/2) tan x is positive and at least x; on (pi/2, pi) it is negative.
        float[] firstQuadrant = { 1e-8f, 0.1f, 0.5f, 1.0f, 1.5f, 1.57f };

        for (int i = 0; i < firstQuadrant.Length; i++)
        {
            float x = firstQuadrant[i];
            if (!(MathF.Tan(x) >= x)) return 40 + i;
        }

        float[] secondQuadrant = { 1.58f, 2.0f, 2.5f, 3.0f, 3.14f };

        for (int i = 0; i < secondQuadrant.Length; i++)
        {
            if (!(MathF.Tan(secondQuadrant[i]) < 0.0f)) return 46 + i;
        }

        return 0;
    }

    static int Identities()
    {
        float[] values = { 0.3f, 0.75f, 1.0f, 1.2f, 2.5f, 7.0f, 20.0f, 100.0f };

        for (int i = 0; i < values.Length; i++)
        {
            float x = values[i];
            float t = MathF.Tan(x);

            // The float function agrees with the double one to within a float's precision.
            double wide = Math.Tan(x);
            if (!(Math.Abs(t / wide - 1.0) <= 1e-6)) return 60 + i;

            // tan x = sin x / cos x, through the double functions.
            double quotient = Math.Sin(x) / Math.Cos(x);
            if (!(Math.Abs(t / quotient - 1.0) <= 1e-6)) return 70 + i;
        }

        // MathF.PI / 2 and MathF.PI overshoot the multiples of pi they are nearest by about 4.4e-8 and
        // 8.7e-8, so the tangent is huge and negative at the one and tiny and positive at the other.
        float nearPole = MathF.Tan(MathF.PI / 2.0f);
        if (!(Math.Abs(nearPole / -22877332.0 - 1.0) <= 1e-6)) return 80;
        float nearZero = MathF.Tan(MathF.PI);
        if (!(Math.Abs(nearZero / 8.742278e-8 - 1.0) <= 1e-6)) return 81;

        return 0;
    }

    static int Increasing()
    {
        float previous = float.NegativeInfinity;

        for (int i = -60; i <= 60; i++)
        {
            float value = MathF.Tan(i * 0.025f);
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

        result = Oddness();
        if (result != 0) return result;

        result = Signs();
        if (result != 0) return result;

        result = Identities();
        if (result != 0) return result;

        result = Increasing();
        if (result != 0) return result;

        return 0;
    }
}
