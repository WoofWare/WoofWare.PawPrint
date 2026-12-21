using System;

// MathF.Acos(float) is [Intrinsic] + InternalCall in CoreCLR, as Math.Acos(double) is: it has no IL
// body, and the JIT lowers it to a call into the platform C library's `acosf`. PawPrint implements it
// with WoofWare.CorrectlyRoundedMath instead (CorrectlyRounded.acosSingle), rounding once, straight to float.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on. Nothing below pins a last bit that is not forced:
// the assertions are the special case C17 F.10.1.1 fixes exactly (acosf(1) = +0), acosf(±0) = pi/2,
// which every libm measured rounds correctly, arguments so small that they move pi/2 by a vanishing
// fraction of an ulp, and identities that hold to within a slack far wider than an ulp. acosf(-1) is
// not pinned: macOS/Arm's is a ulp below MathF.PI, which is pi correctly rounded.
//
// The NaN cases check float.IsNaN; the bit-exact specification of NaN sign, payload and quietening,
// and of which NaN a domain error gives, lives in WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs
// fails it rather than passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128.
public static class MathFAcos
{
    static readonly float[] Arguments =
    {
        float.Epsilon, 1e-30f, 1e-12f, 1e-6f, 1e-3f, 0.1f, 0.25f, 0.5f, 0.7f, 0.71f, 0.75f, 0.9f, 0.99f,
        0.9999f, 0.99999994f, 1.0f,
    };

    static int SpecialCases()
    {
        // C17 F.10.1.1: acos(1) is +0.
        float one = MathF.Acos(1.0f);
        if (one != 0.0f || float.IsNegative(one)) return 1;

        // acos(±0) is pi/2, which MathF.PI / 2 is correctly rounded; acos(-1) is pi, to within an ulp of
        // MathF.PI (see the file comment).
        if (MathF.Acos(0.0f) != MathF.PI / 2.0f) return 2;
        if (MathF.Acos(-0.0f) != MathF.PI / 2.0f) return 3;
        if (!(Math.Abs(MathF.Acos(-1.0f) - MathF.PI) <= 2.4e-7f)) return 4;

        // |x| > 1 is a domain error, infinities included, and NaN propagates. Which NaN is deliberately
        // not asserted; see the file comment.
        float[] outside = { 1.00000012f, -1.00000012f, 2.0f, -1e30f, float.PositiveInfinity, float.NegativeInfinity, float.NaN };

        for (int i = 0; i < outside.Length; i++)
        {
            if (!float.IsNaN(MathF.Acos(outside[i]))) return 5 + i;
        }

        return 0;
    }

    static int TinyArguments()
    {
        // acos x is pi/2 - x to within x^3 / 6, and pi/2 lies 0.13 of an ulp above the midpoint below
        // MathF.PI / 2, which is pi/2 rounded up: these move it by under a thousandth of an ulp either way, so
        // an implementation would have to be off by more than a tenth of an ulp to return anything but
        // MathF.PI / 2, subnormals included.
        float[] tiny = { float.Epsilon, 1e-40f, 1e-30f, 1e-20f, 1e-10f };

        for (int i = 0; i < tiny.Length; i++)
        {
            if (MathF.Acos(tiny[i]) != MathF.PI / 2.0f) return 20 + i;
            if (MathF.Acos(-tiny[i]) != MathF.PI / 2.0f) return 30 + i;
        }

        return 0;
    }

    static int Range()
    {
        // For 0 <= x <= 1, 0 <= acos x <= acos(-x) <= pi; and MathF.PI is pi rounded up, so a faithful rounding
        // cannot pass it.
        for (int i = 0; i < Arguments.Length; i++)
        {
            float x = Arguments[i];
            float a = MathF.Acos(x);
            float b = MathF.Acos(-x);

            if (!(a >= 0.0f && !float.IsNegative(a))) return 40;
            if (!(a <= b)) return 41;
            if (!(b <= MathF.PI)) return 42;
        }

        return 0;
    }

    static int NearOne()
    {
        // acos(1 - d) = sqrt(2d) (1 + d / 12 + ...): the result is tiny, and an implementation must be accurate
        // relative to it rather than to pi/2. 1 - d is a float exactly for each of these.
        for (int k = 12; k <= 24; k += 2)
        {
            double d = Math.ScaleB(1.0, -k);
            double expected = Math.Sqrt(2.0 * d) * (1.0 + d / 12.0);
            float actual = MathF.Acos((float)(1.0 - d));

            if (!(Math.Abs(actual - expected) <= 2.4e-7 * expected)) return 50;

            // And the other end: pi less the same, to within an ulp of pi.
            if (!(Math.Abs(MathF.Acos((float)(-1.0 + d)) - (Math.PI - expected)) <= 2.4e-7)) return 51;
        }

        return 0;
    }

    static int Identities()
    {
        float[] values = { 0.01f, 0.2f, 0.45f, 0.6f, 0.8f, 0.95f, 0.999f, -0.3f, -0.9f };

        for (int i = 0; i < values.Length; i++)
        {
            float x = values[i];
            float a = MathF.Acos(x);

            // The float function agrees with the double one to within a float's precision.
            double wide = Math.Acos(x);
            if (!(Math.Abs(a / wide - 1.0) <= 2.4e-7)) return 60 + i;

            // cos(acos x) = x. The cosine's slope is at most 1, and an ulp of the angle is at most 2^-22.
            if (!(Math.Abs(Math.Cos(a) - x) <= 4.8e-7)) return 70 + i;
        }

        return 0;
    }

    static int Decreasing()
    {
        float previous = float.PositiveInfinity;

        for (int i = -39; i <= 39; i++)
        {
            float value = MathF.Acos(i * 0.025f);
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

        result = Range();
        if (result != 0) return result;

        result = NearOne();
        if (result != 0) return result;

        result = Identities();
        if (result != 0) return result;

        result = Decreasing();
        if (result != 0) return result;

        return 0;
    }
}
