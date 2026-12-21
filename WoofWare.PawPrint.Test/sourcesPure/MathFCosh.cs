using System;

// MathF.Cosh(float) is [Intrinsic] + InternalCall in CoreCLR, as Math.Cosh(double) is: it has no IL
// body, and the JIT lowers it to a call into the platform C library's `coshf`. PawPrint implements it
// with WoofWare.CorrectlyRoundedMath instead (CorrectlyRounded.coshSingle), rounding once, straight to float.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on. Nothing below pins a last bit that is not forced:
// the assertions are the special cases C17 F.10.2.4 fixes exactly, evenness (which IEEE 754-2019
// clause 9.2 requires of an even function), arguments so small that cosh x - 1 is a vanishing
// fraction of an ulp of 1, overflow well clear of its threshold near 89.416, and identities that
// hold to within a slack far wider than an ulp.
//
// The NaN case checks float.IsNaN; the bit-exact specification of NaN sign, payload and quietening
// lives in WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs
// fails it rather than passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128.
public static class MathFCosh
{
    static readonly float[] Arguments =
    {
        float.Epsilon, 1e-30f, 1e-12f, 1e-6f, 1e-3f, 0.1f, 0.5f, 1.0f, 2.0f, 5.0f, 10.0f, 20.0f,
        50.0f, 89.0f, 90.0f, 1e30f, float.MaxValue,
    };

    static int SpecialCases()
    {
        // C17 F.10.2.4: cosh(±0) is 1, for either zero.
        if (MathF.Cosh(0.0f) != 1.0f) return 1;
        if (MathF.Cosh(-0.0f) != 1.0f) return 2;

        // cosh(±infinity) is +infinity, for either infinity.
        if (!float.IsPositiveInfinity(MathF.Cosh(float.PositiveInfinity))) return 3;
        if (!float.IsPositiveInfinity(MathF.Cosh(float.NegativeInfinity))) return 4;

        // NaN propagates. Which NaN is deliberately not asserted; see the file comment.
        if (!float.IsNaN(MathF.Cosh(float.NaN))) return 5;

        return 0;
    }

    static int TinyArguments()
    {
        // cosh x - 1 is about x^2 / 2: for these, under 2^-11 of an ulp of 1, so an implementation would
        // have to be off by more than half an ulp to return anything but 1, subnormals included.
        float[] tiny = { float.Epsilon, 1e-40f, 1e-30f, 1e-20f, 1e-10f, 1e-5f };

        for (int i = 0; i < tiny.Length; i++)
        {
            if (MathF.Cosh(tiny[i]) != 1.0f) return 10 + i;
            if (MathF.Cosh(-tiny[i]) != 1.0f) return 20 + i;
        }

        return 0;
    }

    static int Overflow()
    {
        // cosh x ≈ e^x / 2 passes the largest float near x = 129 ln 2 ≈ 89.416: 89 is finite and 90
        // is not, for either sign.
        float nearTop = MathF.Cosh(89.0f);
        if (!float.IsFinite(nearTop) || !(nearTop >= 2.2e38f)) return 30;
        if (!(MathF.Cosh(-89.0f) == nearTop)) return 31;
        if (!float.IsPositiveInfinity(MathF.Cosh(90.0f))) return 32;
        if (!float.IsPositiveInfinity(MathF.Cosh(-90.0f))) return 33;
        if (!float.IsPositiveInfinity(MathF.Cosh(float.MaxValue))) return 34;
        if (!float.IsPositiveInfinity(MathF.Cosh(float.MinValue))) return 35;

        return 0;
    }

    static int Evenness()
    {
        for (int i = 0; i < Arguments.Length; i++)
        {
            float x = Arguments[i];
            float c = MathF.Cosh(x);

            if (float.IsNaN(c)) return 40;
            if (MathF.Cosh(-x) != c) return 41;

            // cosh x >= 1 and cosh x >= |x|.
            if (!(c >= 1.0f)) return 42;
            if (!(c >= x)) return 43;
        }

        return 0;
    }

    static int Identities()
    {
        float[] values = { 0.3f, 0.75f, 1.0f, 2.5f, 7.0f, 20.0f, 40.0f };

        for (int i = 0; i < values.Length; i++)
        {
            float x = values[i];
            float c = MathF.Cosh(x);

            // The float function agrees with the double one to within a float's precision.
            double wide = Math.Cosh(x);
            if (!(Math.Abs(c / wide - 1.0) <= 2e-7)) return 50 + i;

            // cosh x = (e^x + e^-x) / 2, tying `MathF.Cosh` to `MathF.Exp`.
            float viaExp = (MathF.Exp(x) + MathF.Exp(-x)) / 2.0f;
            if (!(MathF.Abs(c - viaExp) <= 1e-6f * c)) return 60 + i;

            // cosh 2x = 2 cosh^2 x - 1, in double to keep the square from overflowing.
            double doubled = 2.0 * (double)c * c - 1.0;
            if (!(Math.Abs(MathF.Cosh(2.0f * x) - doubled) <= 1e-6 * doubled)) return 70 + i;
        }

        if (!(MathF.Abs(MathF.Cosh(1.0f) - 1.54308063f) <= 1e-6f)) return 80;

        return 0;
    }

    static int Increasing()
    {
        float previous = 0.0f;

        for (int i = 0; i <= 64; i++)
        {
            float value = MathF.Cosh(i * 0.375f);
            if (!(value > previous)) return 90;
            if (MathF.Cosh(-i * 0.375f) != value) return 91;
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

        result = Overflow();
        if (result != 0) return result;

        result = Evenness();
        if (result != 0) return result;

        result = Identities();
        if (result != 0) return result;

        result = Increasing();
        if (result != 0) return result;

        return 0;
    }
}
