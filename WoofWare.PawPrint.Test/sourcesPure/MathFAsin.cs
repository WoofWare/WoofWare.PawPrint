using System;

// MathF.Asin(float) is [Intrinsic] + InternalCall in CoreCLR, as Math.Asin(double) is: it has no IL
// body, and the JIT lowers it to a call into the platform C library's `asinf`. PawPrint implements it
// with WoofWare.CorrectlyRoundedMath instead (CorrectlyRounded.asinSingle), rounding once, straight to float.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on. Nothing below pins a last bit that is not forced:
// the assertions are the special cases C17 F.10.1.2 fixes exactly, oddness (which IEEE 754-2019
// clause 9.2 requires of an odd function), arguments so small that asin x - x is a vanishing
// fraction of an ulp of x, and identities that hold to within a slack far wider than an ulp. Even
// asinf(±1) is not pinned: macOS/Arm's is a ulp below MathF.PI / 2, which is pi/2 correctly rounded.
//
// The NaN cases check float.IsNaN; the bit-exact specification of NaN sign, payload and quietening,
// and of which NaN a domain error gives, lives in WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs
// fails it rather than passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128.
public static class MathFAsin
{
    static readonly float[] Arguments =
    {
        float.Epsilon, 1e-30f, 1e-12f, 1e-6f, 1e-3f, 0.1f, 0.124f, 0.125f, 0.25f, 0.5f, 0.7f, 0.71f, 0.75f,
        0.9f, 0.99f, 0.9999f, 0.99999994f, 1.0f,
    };

    static int SpecialCases()
    {
        // C17 F.10.1.2: asin(±0) is ±0, with the sign of the argument.
        float positive = MathF.Asin(0.0f);
        if (positive != 0.0f || float.IsNegative(positive)) return 1;
        float negative = MathF.Asin(-0.0f);
        if (negative != 0.0f || !float.IsNegative(negative)) return 2;

        // asin(±1) is ±pi/2, to within an ulp of MathF.PI / 2 (see the file comment).
        if (!(Math.Abs(MathF.Asin(1.0f) - MathF.PI / 2.0f) <= 2.4e-7f)) return 3;
        if (!(Math.Abs(MathF.Asin(-1.0f) + MathF.PI / 2.0f) <= 2.4e-7f)) return 4;

        // |x| > 1 is a domain error, infinities included, and NaN propagates. Which NaN is deliberately
        // not asserted; see the file comment.
        float[] outside = { 1.00000012f, -1.00000012f, 2.0f, -1e30f, float.PositiveInfinity, float.NegativeInfinity, float.NaN };

        for (int i = 0; i < outside.Length; i++)
        {
            if (!float.IsNaN(MathF.Asin(outside[i]))) return 5 + i;
        }

        return 0;
    }

    static int TinyArguments()
    {
        // asin x - x is about x^3 / 6: for these, under 2^-10 of an ulp of x, so an implementation would
        // have to be off by more than half an ulp to return anything but x, subnormals included.
        float[] tiny = { float.Epsilon, 1e-40f, 1e-30f, 1e-20f, 1e-10f, 1e-5f };

        for (int i = 0; i < tiny.Length; i++)
        {
            if (MathF.Asin(tiny[i]) != tiny[i]) return 20 + i;
            if (MathF.Asin(-tiny[i]) != -tiny[i]) return 30 + i;
        }

        return 0;
    }

    static int Oddness()
    {
        for (int i = 0; i < Arguments.Length; i++)
        {
            float x = Arguments[i];
            float a = MathF.Asin(x);

            if (!float.IsFinite(a)) return 40;
            if (MathF.Asin(-x) != -a) return 41;
        }

        return 0;
    }

    static int Range()
    {
        // For 0 < x <= 1, x <= asin x <= pi/2. x is itself a float, so a faithful rounding of asin x,
        // which is above x, cannot be below it; and MathF.PI / 2 is pi/2 rounded up, so a faithful rounding
        // cannot pass it either.
        for (int i = 0; i < Arguments.Length; i++)
        {
            float x = Arguments[i];
            float a = MathF.Asin(x);

            if (!(a >= x)) return 50;
            if (!(a <= MathF.PI / 2.0f)) return 51;
        }

        return 0;
    }

    static int Identities()
    {
        float[] values = { 0.01f, 0.2f, 0.45f, 0.6f, 0.8f, 0.95f, 0.999f };

        for (int i = 0; i < values.Length; i++)
        {
            float x = values[i];
            float a = MathF.Asin(x);

            // The float function agrees with the double one to within a float's precision.
            double wide = Math.Asin(x);
            if (!(Math.Abs(a / wide - 1.0) <= 2.4e-7)) return 60 + i;

            // sin(asin x) = x. The sine's slope is at most 1, and an ulp of the angle is at most 2^-23.
            if (!(Math.Abs(Math.Sin(a) - x) <= 2.4e-7)) return 70 + i;
        }

        return 0;
    }

    static int Increasing()
    {
        float previous = float.NegativeInfinity;

        for (int i = -39; i <= 39; i++)
        {
            float value = MathF.Asin(i * 0.025f);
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

        result = Range();
        if (result != 0) return result;

        result = Identities();
        if (result != 0) return result;

        result = Increasing();
        if (result != 0) return result;

        return 0;
    }
}
