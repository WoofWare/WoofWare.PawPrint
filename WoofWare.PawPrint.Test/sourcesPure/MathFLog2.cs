using System;

// MathF.Log2(float) is [Intrinsic] + InternalCall in CoreCLR, as Math.Log2(double) is: it has no IL
// body, and the JIT lowers it to a call into the platform C library's `log2f`. PawPrint implements it
// with WoofWare.CorrectlyRoundedMath instead (CorrectlyRounded.log2Single), rounding once, straight to float.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on. Nothing below pins a last bit that is not forced:
// the assertions are the special cases C17 F.10.3.10 fixes exactly, the powers of two (whose binary
// logarithm is an integer, which is a float, so that any implementation less than an ulp from the
// truth returns it exactly), and identities that hold to within a slack far wider than an ulp.
//
// The NaN cases check float.IsNaN; the bit-exact specification of NaN sign, payload and quietening
// lives in WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs
// fails it rather than passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128.
public static class MathFLog2
{
    const float Ln2 = 0.693147180559945f;

    static int SpecialCases()
    {
        // C17 F.10.3.10: log2(1) is +0, and the sign of that zero is specified.
        if (MathF.Log2(1.0f) != 0.0f) return 1;
        if (float.IsNegative(MathF.Log2(1.0f))) return 2;

        // log2(±0) is -infinity, a pole rather than a domain error: both zeros alike.
        if (!float.IsNegativeInfinity(MathF.Log2(0.0f))) return 3;
        if (!float.IsNegativeInfinity(MathF.Log2(-0.0f))) return 4;

        if (!float.IsPositiveInfinity(MathF.Log2(float.PositiveInfinity))) return 5;

        // Every argument below zero is a domain error, -infinity included.
        if (!float.IsNaN(MathF.Log2(-1.0f))) return 6;
        if (!float.IsNaN(MathF.Log2(-float.Epsilon))) return 7;
        if (!float.IsNaN(MathF.Log2(float.MinValue))) return 8;
        if (!float.IsNaN(MathF.Log2(float.NegativeInfinity))) return 9;

        // NaN propagates. Which NaN is deliberately not asserted; see the file comment.
        if (!float.IsNaN(MathF.Log2(float.NaN))) return 10;

        return 0;
    }

    static int PowersOfTwo()
    {
        // Every power of two that is a float, subnormal ones included: the answer is exactly k.
        for (int k = -149; k <= 127; k++)
        {
            if (MathF.Log2(MathF.ScaleB(1.0f, k)) != k) return 20;
        }

        // The largest float is 2^128 (1 - 2^-24), so its logarithm is within 2^-23 of 128, far nearer it
        // than to the next float down, 128 - 2^-17.
        if (MathF.Log2(float.MaxValue) != 128.0f) return 21;

        return 0;
    }

    static int NextToOne()
    {
        // Next to 1 the answer is tiny, and has the sign of x - 1.
        if (!(MathF.Log2(MathF.BitIncrement(1.0f)) > 0.0f)) return 30;
        if (!(MathF.Log2(MathF.BitDecrement(1.0f)) < 0.0f)) return 31;

        // log2(1 + h) = (h - h^2/2 + ...) / ln 2: for these h the relative difference from h / ln 2 is
        // at most about 2^-17, under the slack.
        float[] offsets = { MathF.ScaleB(1.0f, -23), MathF.ScaleB(1.0f, -16), -MathF.ScaleB(1.0f, -24), -MathF.ScaleB(1.0f, -16) };

        for (int i = 0; i < offsets.Length; i++)
        {
            float h = offsets[i];
            float actual = MathF.Log2(1.0f + h);
            if (!(MathF.Abs(actual / (h / Ln2) - 1.0f) <= 5e-5f)) return 32 + i;
        }

        return 0;
    }

    static int Identities()
    {
        float[] arguments = { 1.5f, 3.0f, 0.1f, 0.7f, 1.4142135f, 10.0f, 123.456f };
        int[] shifts = { -120, -10, -1, 1, 7, 100 };

        for (int i = 0; i < arguments.Length; i++)
        {
            float x = arguments[i];

            // log2(x * 2^k) = log2(x) + k, exactly in the reals, since scaling by a power of two is exact.
            for (int j = 0; j < shifts.Length; j++)
            {
                float lhs = MathF.Log2(MathF.ScaleB(x, shifts[j]));
                float rhs = MathF.Log2(x) + shifts[j];

                if (!(MathF.Abs(lhs - rhs) <= 3e-5f)) return 40 + i;
            }

            // The float function agrees with the double one to within a couple of floats' precision.
            double wide = Math.Log2(x);
            if (!(Math.Abs(MathF.Log2(x) / wide - 1.0) <= 2.5e-7)) return 50 + i;
        }

        return 0;
    }

    static int IsMonotone()
    {
        // Sampled far enough apart that a one-ulp disagreement between implementations cannot reorder
        // adjacent results. The array is in increasing order, which this also checks.
        float[] increasing =
        {
            float.Epsilon, 1e-40f, 1e-30f, 1e-10f, 0.1f, 0.5f, 0.9f, 0.9999f, 1.0f,
            1.0001f, 1.1f, 2.0f, 3.0f, 1e10f, 1e30f, float.MaxValue,
        };

        float previous = float.NegativeInfinity;

        for (int i = 0; i < increasing.Length; i++)
        {
            float r = MathF.Log2(increasing[i]);

            if (!(r > previous)) return 60 + i;

            previous = r;
        }

        return 0;
    }

    public static int Main(string[] args)
    {
        int result;

        result = SpecialCases();
        if (result != 0) return result;

        result = PowersOfTwo();
        if (result != 0) return result;

        result = NextToOne();
        if (result != 0) return result;

        result = Identities();
        if (result != 0) return result;

        result = IsMonotone();
        if (result != 0) return result;

        return 0;
    }
}
