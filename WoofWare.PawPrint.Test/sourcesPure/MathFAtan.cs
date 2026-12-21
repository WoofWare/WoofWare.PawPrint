using System;

// MathF.Atan(float) is [Intrinsic] + InternalCall in CoreCLR, as Math.Atan(double) is: it has no IL
// body, and the JIT lowers it to a call into the platform C library's `atanf`. PawPrint implements it
// with WoofWare.CorrectlyRoundedMath instead (CorrectlyRounded.atanSingle), rounding once, straight to float.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on. Nothing below pins a last bit that is not forced:
// the assertions are the special cases C17 F.10.1.3 fixes exactly, oddness (which IEEE 754-2019
// clause 9.2 requires of an odd function), arguments so small that x - atan x is a vanishing
// fraction of an ulp of x, and identities that hold to within a slack far wider than an ulp. Even
// atanf(±infinity) is not pinned: macOS/Arm's is a ulp below MathF.PI / 2, which is pi/2 correctly
// rounded.
//
// The NaN case checks float.IsNaN; the bit-exact specification of NaN sign, payload and quietening
// lives in WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs
// fails it rather than passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128.
public static class MathFAtan
{
    static readonly float[] Arguments =
    {
        float.Epsilon, 1e-30f, 1e-12f, 1e-6f, 1e-3f, 0.1f, 0.125f, 0.5f, 1.0f, 1.5f, 2.0f, 3.0f, 8.0f,
        10.0f, 100.0f, 1e6f, 1e8f, 1e30f, float.MaxValue,
    };

    static int SpecialCases()
    {
        // C17 F.10.1.3: atan(±0) is ±0, with the sign of the argument.
        float positive = MathF.Atan(0.0f);
        if (positive != 0.0f || float.IsNegative(positive)) return 1;
        float negative = MathF.Atan(-0.0f);
        if (negative != 0.0f || !float.IsNegative(negative)) return 2;

        // atan(±infinity) is ±pi/2, to within an ulp of MathF.PI / 2 (see the file comment).
        if (!(Math.Abs(MathF.Atan(float.PositiveInfinity) - MathF.PI / 2.0f) <= 2.4e-7f)) return 3;
        if (!(Math.Abs(MathF.Atan(float.NegativeInfinity) + MathF.PI / 2.0f) <= 2.4e-7f)) return 4;

        // NaN propagates. Which NaN is deliberately not asserted; see the file comment.
        if (!float.IsNaN(MathF.Atan(float.NaN))) return 5;

        return 0;
    }

    static int TinyArguments()
    {
        // x - atan x is about x^3 / 3: for these, under 2^-10 of an ulp of x, so an implementation would
        // have to be off by more than half an ulp to return anything but x, subnormals included.
        float[] tiny = { float.Epsilon, 1e-40f, 1e-30f, 1e-20f, 1e-10f, 1e-5f };

        for (int i = 0; i < tiny.Length; i++)
        {
            if (MathF.Atan(tiny[i]) != tiny[i]) return 10 + i;
            if (MathF.Atan(-tiny[i]) != -tiny[i]) return 20 + i;
        }

        return 0;
    }

    static int Oddness()
    {
        for (int i = 0; i < Arguments.Length; i++)
        {
            float x = Arguments[i];
            float a = MathF.Atan(x);

            if (!float.IsFinite(a)) return 30;
            if (MathF.Atan(-x) != -a) return 31;
        }

        return 0;
    }

    static int Range()
    {
        // For x > 0, 0 < atan x < x, and atan x is within an ulp of pi/2 at most.
        for (int i = 0; i < Arguments.Length; i++)
        {
            float x = Arguments[i];
            float a = MathF.Atan(x);

            if (!(a > 0.0f)) return 40;
            if (!(a <= x)) return 41;
            if (!(a <= MathF.PI / 2.0f)) return 42;
        }

        return 0;
    }

    static int Identities()
    {
        float[] values = { 0.01f, 0.3f, 0.75f, 1.0f, 1.2f, 2.5f, 7.0f, 20.0f, 1e5f };

        for (int i = 0; i < values.Length; i++)
        {
            float x = values[i];
            float a = MathF.Atan(x);

            // The float function agrees with the double one to within a float's precision.
            double wide = Math.Atan(x);
            if (!(Math.Abs(a / wide - 1.0) <= 2.4e-7)) return 50 + i;

            // atan x + atan(1/x) = pi/2 for x > 0, in float arithmetic.
            if (!(Math.Abs(a + MathF.Atan(1.0f / x) - MathF.PI / 2.0f) <= 5e-7f)) return 60 + i;
        }

        return 0;
    }

    static int Increasing()
    {
        float previous = float.NegativeInfinity;

        for (int i = -60; i <= 60; i++)
        {
            float value = MathF.Atan(i * 0.25f);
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
