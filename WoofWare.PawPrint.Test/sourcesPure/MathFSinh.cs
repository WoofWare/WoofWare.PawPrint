using System;

// MathF.Sinh(float) is [Intrinsic] + InternalCall in CoreCLR, as Math.Sinh(double) is: it has no IL
// body, and the JIT lowers it to a call into the platform C library's `sinhf`. PawPrint implements it
// with WoofWare.CorrectlyRoundedMath instead (CorrectlyRounded.sinhSingle), rounding once, straight to float.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on. Nothing below pins a last bit that is not forced:
// the assertions are the special cases C17 F.10.2.5 fixes exactly, oddness (which IEEE 754-2019
// clause 9.2 requires of an odd function under roundTiesToEven), arguments so small that sinh x - x
// is a vanishing fraction of an ulp, overflow well clear of its threshold near 89.416, and identities
// that hold to within a slack far wider than an ulp.
//
// The NaN case checks float.IsNaN; the bit-exact specification of NaN sign, payload and quietening
// lives in WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs
// fails it rather than passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128.
public static class MathFSinh
{
    static readonly float[] Arguments =
    {
        float.Epsilon, 1e-30f, 1e-12f, 1e-6f, 1e-3f, 0.1f, 0.5f, 1.0f, 2.0f, 5.0f, 10.0f, 20.0f,
        50.0f, 89.0f, 90.0f, 1e30f, float.MaxValue,
    };

    static int SpecialCases()
    {
        // C17 F.10.2.5: sinh(±0) is ±0, and the sign of each zero is specified.
        if (MathF.Sinh(0.0f) != 0.0f) return 1;
        if (float.IsNegative(MathF.Sinh(0.0f))) return 2;
        if (MathF.Sinh(-0.0f) != 0.0f) return 3;
        if (!float.IsNegative(MathF.Sinh(-0.0f))) return 4;

        // sinh(±infinity) is ±infinity.
        if (!float.IsPositiveInfinity(MathF.Sinh(float.PositiveInfinity))) return 5;
        if (!float.IsNegativeInfinity(MathF.Sinh(float.NegativeInfinity))) return 6;

        // NaN propagates. Which NaN is deliberately not asserted; see the file comment.
        if (!float.IsNaN(MathF.Sinh(float.NaN))) return 7;

        return 0;
    }

    static int TinyArguments()
    {
        // sinh x - x is about x^3 / 6: for these, under 2^-20 of an ulp of x, so every implementation
        // within an ulp of the truth returns x itself, subnormals included.
        float[] tiny = { float.Epsilon, 1e-40f, 1e-30f, 1e-20f, 1e-10f };

        for (int i = 0; i < tiny.Length; i++)
        {
            if (MathF.Sinh(tiny[i]) != tiny[i]) return 10 + i;
            if (MathF.Sinh(-tiny[i]) != -tiny[i]) return 20 + i;
        }

        return 0;
    }

    static int Overflow()
    {
        // sinh x ≈ e^x / 2 passes the largest float near x = 129 ln 2 ≈ 89.416: 89 is finite and 90
        // is not.
        float nearTop = MathF.Sinh(89.0f);
        if (!float.IsFinite(nearTop) || !(nearTop >= 2.2e38f)) return 30;
        if (!float.IsPositiveInfinity(MathF.Sinh(90.0f))) return 31;
        if (!float.IsNegativeInfinity(MathF.Sinh(-90.0f))) return 32;
        if (!float.IsPositiveInfinity(MathF.Sinh(float.MaxValue))) return 33;
        if (!float.IsNegativeInfinity(MathF.Sinh(float.MinValue))) return 34;

        return 0;
    }

    static int Oddness()
    {
        for (int i = 0; i < Arguments.Length; i++)
        {
            float x = Arguments[i];
            float s = MathF.Sinh(x);

            if (float.IsNaN(s)) return 40;
            if (MathF.Sinh(-x) != -s) return 41;

            // |sinh x| >= |x|, with the sign of x.
            if (!(s >= x)) return 42;
        }

        return 0;
    }

    static int Identities()
    {
        float[] values = { 0.3f, 0.75f, 1.0f, 2.5f, 7.0f, 20.0f, 40.0f };

        for (int i = 0; i < values.Length; i++)
        {
            float x = values[i];
            float s = MathF.Sinh(x);

            // The float function agrees with the double one to within a float's precision.
            double wide = Math.Sinh(x);
            if (!(Math.Abs(s / wide - 1.0) <= 2e-7)) return 50 + i;

            // sinh x = (e^x - e^-x) / 2, tying `MathF.Sinh` to `MathF.Exp`.
            float viaExp = (MathF.Exp(x) - MathF.Exp(-x)) / 2.0f;
            if (!(MathF.Abs(s - viaExp) <= 1e-6f * s)) return 60 + i;

            // sinh 2x = 2 sinh x cosh x, with cosh x = sqrt(1 + sinh^2 x), in double to keep the square
            // from overflowing.
            double doubled = 2.0 * s * Math.Sqrt(1.0 + (double)s * s);
            if (!(Math.Abs(MathF.Sinh(2.0f * x) - doubled) <= 1e-6 * doubled)) return 70 + i;
        }

        if (!(MathF.Abs(MathF.Sinh(1.0f) - 1.17520119f) <= 1e-6f)) return 80;

        return 0;
    }

    static int StrictlyIncreasing()
    {
        float previous = float.NegativeInfinity;

        for (int i = -64; i <= 64; i++)
        {
            float value = MathF.Sinh(i * 0.375f);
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

        result = Overflow();
        if (result != 0) return result;

        result = Oddness();
        if (result != 0) return result;

        result = Identities();
        if (result != 0) return result;

        result = StrictlyIncreasing();
        if (result != 0) return result;

        return 0;
    }
}
