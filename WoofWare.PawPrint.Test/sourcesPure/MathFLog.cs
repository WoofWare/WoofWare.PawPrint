using System;

// MathF.Log(float) is [Intrinsic] + InternalCall in CoreCLR, as Math.Log(double) is: it has no IL
// body, and the JIT lowers it to a call into the platform C library's `logf`. PawPrint implements it
// with WoofWare.CorrectlyRoundedMath instead (CorrectlyRounded.logSingle), rounding once, straight to float.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on. Nothing below pins a last bit that is not forced:
// the assertions are the special cases C17 F.10.3.7 fixes exactly, the sign of the answer either
// side of 1, and identities and comparisons with the double function that hold to within a slack
// far wider than an ulp.
//
// The NaN cases check float.IsNaN; the bit-exact specification of NaN sign, payload and quietening
// lives in WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs
// fails it rather than passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128.
public static class MathFLog
{
    const double Ln2 = 0.69314718055994531;

    // Subnormal, tiny, either side of 1, and huge.
    static readonly float[] Arguments =
    {
        float.Epsilon, 1e-40f, 1e-30f, 1e-10f, 1e-3f, 0.1f, 0.5f, 0.75f, 0.999f, 1.001f, 1.5f, 2.0f,
        2.718281828f, 3.0f, 10.0f, 1000.0f, 1e10f, 1e30f, float.MaxValue,
    };

    static int SpecialCases()
    {
        // C17 F.10.3.7: log(1) is +0, and the sign of that zero is specified.
        if (MathF.Log(1.0f) != 0.0f) return 1;
        if (float.IsNegative(MathF.Log(1.0f))) return 2;

        // log(±0) is -infinity, a pole rather than a domain error: both zeros alike.
        if (!float.IsNegativeInfinity(MathF.Log(0.0f))) return 3;
        if (!float.IsNegativeInfinity(MathF.Log(-0.0f))) return 4;

        if (!float.IsPositiveInfinity(MathF.Log(float.PositiveInfinity))) return 5;

        // Every argument below zero is a domain error, -infinity included.
        if (!float.IsNaN(MathF.Log(-1.0f))) return 6;
        if (!float.IsNaN(MathF.Log(-float.Epsilon))) return 7;
        if (!float.IsNaN(MathF.Log(float.MinValue))) return 8;
        if (!float.IsNaN(MathF.Log(float.NegativeInfinity))) return 9;

        // NaN propagates. Which NaN is deliberately not asserted; see the file comment.
        if (!float.IsNaN(MathF.Log(float.NaN))) return 10;

        return 0;
    }

    static int NextToOne()
    {
        // Next to 1 the answer is tiny, and has the sign of x - 1.
        if (!(MathF.Log(MathF.BitIncrement(1.0f)) > 0.0f)) return 20;
        if (!(MathF.Log(MathF.BitDecrement(1.0f)) < 0.0f)) return 21;

        // log(1 + h) = h - h^2/2 + h^3/3 - ...: for these h, all at most 2^-12 in magnitude, h - h^2/2
        // is within a relative 2^-25 of it, about a tenth of the slack, so the answer must be within a
        // few float ulps of it. Each h is exact, and so is 1 + h.
        float[] offsets =
        {
            MathF.ScaleB(1.0f, -23), 3 * MathF.ScaleB(1.0f, -23), MathF.ScaleB(1.0f, -16), MathF.ScaleB(1.0f, -12),
            -MathF.ScaleB(1.0f, -24), -3 * MathF.ScaleB(1.0f, -24), -MathF.ScaleB(1.0f, -16), -MathF.ScaleB(1.0f, -12),
        };

        for (int i = 0; i < offsets.Length; i++)
        {
            double h = offsets[i];
            double expected = h - h * h / 2.0;
            float actual = MathF.Log(1.0f + offsets[i]);
            if (!(Math.Abs(actual - expected) <= 3e-7 * Math.Abs(expected))) return 22 + i;
        }

        return 0;
    }

    static int PowersOfTwo()
    {
        // log(2^k) = k ln 2. Every power of two that is a float, subnormal ones included.
        for (int k = -149; k <= 127; k++)
        {
            float actual = MathF.Log(MathF.ScaleB(1.0f, k));
            double expected = k * Ln2;

            if (k == 0)
            {
                if (actual != 0.0f) return 40;
            }
            else if (!(Math.Abs(actual - expected) <= 3e-7 * Math.Abs(expected)))
            {
                return 41;
            }
        }

        return 0;
    }

    static int AgreesWithTheDoubleFunction()
    {
        // A float result within an ulp or two of the truth is within 2^-22 of it, relative, and the
        // double function is far nearer still; so this holds of every faithful `logf` at every
        // argument other than 1, where both are exactly zero.
        for (int i = 0; i < Arguments.Length; i++)
        {
            float x = Arguments[i];
            double wide = Math.Log(x);
            float actual = MathF.Log(x);

            if (!(Math.Abs(actual - wide) <= 2.5e-7 * Math.Abs(wide))) return 60 + i;
        }

        return 0;
    }

    static int Identities()
    {
        // log(x^2) = 2 log x and log(x / 4) = log x - 2 ln 2. Each x has a short significand, so x^2 is
        // exact, and so is x / 4; each answer is then within an ulp or so of the truth, far inside the
        // slack.
        float[] values = { 0.375f, 0.75f, 1.25f, 3.0f, 5.0f, 7.0f, 1000.0f };

        for (int i = 0; i < values.Length; i++)
        {
            float x = values[i];
            double single = MathF.Log(x);
            double square = MathF.Log(x * x);
            if (!(Math.Abs(square - 2.0 * single) <= 5e-7 * Math.Abs(square))) return 80 + i;

            double quarter = MathF.Log(x / 4.0f);
            if (!(Math.Abs(quarter - (single - 2.0 * Ln2)) <= 5e-7 * Math.Max(Math.Abs(quarter), Math.Abs(single)))) return 90 + i;
        }

        return 0;
    }

    static int Increasing()
    {
        // log is strictly increasing, and these samples, about a quarter-octave apart, are spaced far
        // enough apart that an ulp's disagreement between implementations cannot reorder them: their
        // logarithms differ by about ln 2 / 4, thousands of ulps even of the largest.
        float[] steps = { 1.0f, 1.1892071f, 1.4142135f, 1.6817929f };
        float previous = float.NegativeInfinity;

        for (int k = -126; k <= 127; k++)
        {
            for (int j = 0; j < steps.Length; j++)
            {
                float value = MathF.Log(MathF.ScaleB(steps[j], k));
                if (!(value > previous)) return 110;
                previous = value;
            }
        }

        return 0;
    }

    public static int Main(string[] args)
    {
        int result;

        result = SpecialCases();
        if (result != 0) return result;

        result = NextToOne();
        if (result != 0) return result;

        result = PowersOfTwo();
        if (result != 0) return result;

        result = AgreesWithTheDoubleFunction();
        if (result != 0) return result;

        result = Identities();
        if (result != 0) return result;

        result = Increasing();
        if (result != 0) return result;

        return 0;
    }
}
