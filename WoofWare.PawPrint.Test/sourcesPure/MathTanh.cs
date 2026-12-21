using System;

// Math.Tanh(double) is [Intrinsic] + InternalCall in CoreCLR: it has no IL body, and the JIT
// lowers it to a call into the platform C library's `tanh`. PawPrint implements it with WoofWare.CorrectlyRoundedMath
// instead (CorrectlyRounded.tanh), so that a replay cannot depend on which libm the recording
// machine had.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on. `tanh` is not guaranteed correctly rounded by
// every libm, so non-exact checks allow a slack far wider than an ulp. The exceptions are the
// special cases IEEE 754-2019 / C17 F.10.2.6 fix exactly, oddness (required by IEEE 754 clause
// 9.2 for roundTiesToEven), small-argument identity where x - tanh(x) is far below half an ulp,
// and saturation to ±1.0 well past the 1 - 2^-54 crossover near 19.06.
//
// The NaN case checks double.IsNaN; the bit-exact specification of NaN sign, payload, and
// quietening lives in WoofWare.CorrectlyRoundedMath's tests.
//
// Every failure code below is distinct and stays under 128.
public static class MathTanh
{
    static readonly double[] Arguments =
    {
        0.0, 1e-300, 1e-30, 1e-12, 1e-8, 1e-4, 0.01, 0.1, 0.25, 0.34657359027997264,
        0.5, 1.0, 1.5, 2.0, 3.0, 5.0, 10.0, 15.0, 19.0, 20.0, 100.0, 1e300,
    };

    static int SpecialCases()
    {
        // C17 F.10.2.6 / IEEE 754-2019 clause 9.2.1: tanh(±0) = ±0 with the sign preserved.
        if (Math.Tanh(0.0) != 0.0) return 1;
        if (double.IsNegative(Math.Tanh(0.0))) return 2;
        if (Math.Tanh(-0.0) != 0.0) return 3;
        if (!double.IsNegative(Math.Tanh(-0.0))) return 4;

        // tanh(±infinity) = ±1.
        if (Math.Tanh(double.PositiveInfinity) != 1.0) return 5;
        if (Math.Tanh(double.NegativeInfinity) != -1.0) return 6;

        // NaN propagates.
        if (!double.IsNaN(Math.Tanh(double.NaN))) return 7;

        // Small arguments: x - tanh(x) ≈ x^3 / 3 is far below half an ulp for |x| <= 1e-10, so
        // every faithful implementation returns x itself (subnormals included).
        if (Math.Tanh(1e-30) != 1e-30) return 8;
        if (Math.Tanh(-1e-30) != -1e-30) return 9;
        if (Math.Tanh(1e-300) != 1e-300) return 10;
        if (Math.Tanh(double.Epsilon) != double.Epsilon) return 11;
        if (Math.Tanh(-double.Epsilon) != -double.Epsilon) return 12;

        // Saturation: 1 - tanh(x) ≈ 2 e^(-2x) crosses 2^-54 near 19.0615, so 18.0 stays ~4 ulps
        // below 1.0 (well clear of rounding differences between libms) while 20.0 and above
        // saturate to ±1.0 exactly.
        if (!(Math.Tanh(18.0) < 1.0)) return 13;
        if (!(Math.Tanh(-18.0) > -1.0)) return 14;
        if (Math.Tanh(20.0) != 1.0) return 15;
        if (Math.Tanh(-20.0) != -1.0) return 16;
        if (Math.Tanh(double.MaxValue) != 1.0) return 17;
        if (Math.Tanh(double.MinValue) != -1.0) return 18;

        return 0;
    }

    static int RangeAndOddness()
    {
        for (int i = 0; i < Arguments.Length; i++)
        {
            double x = Arguments[i];
            double t = Math.Tanh(x);

            if (double.IsNaN(t)) return 20;
            if (t < -1.0 || t > 1.0) return 21;

            // IEEE 754-2019 clause 9.2 requires odd operations to be exact odd under
            // roundTiesToEven, so both runtimes agree bit-for-bit here.
            if (Math.Tanh(-x) != -t) return 22;
        }

        return 0;
    }

    static int DoublingIdentity()
    {
        // tanh(2x) = 2 tanh(x) / (1 + tanh(x)^2). Checks that all regimes (small, k = 0, k >= 1,
        // and near saturation) compute the actual hyperbolic tangent rather than a constant or
        // linear placeholder.
        for (int i = 0; i < Arguments.Length; i++)
        {
            double x = Arguments[i];
            double t = Math.Tanh(x);
            double doubled = Math.Tanh(2.0 * x);
            double expected = (2.0 * t) / (1.0 + t * t);

            if (Math.Abs(doubled - expected) > 1e-12) return 30;
        }

        return 0;
    }

    static int AdditionIdentity()
    {
        // tanh(a + b) = (tanh(a) + tanh(b)) / (1 + tanh(a) * tanh(b)).
        double[] values = { -3.5, -1.25, -0.3, 0.2, 0.75, 2.5 };

        for (int i = 0; i < values.Length; i++)
        {
            for (int j = 0; j < values.Length; j++)
            {
                double a = values[i];
                double b = values[j];
                double ta = Math.Tanh(a);
                double tb = Math.Tanh(b);
                double lhs = Math.Tanh(a + b);
                double rhs = (ta + tb) / (1.0 + ta * tb);

                if (Math.Abs(lhs - rhs) > 1e-12) return 40;
            }
        }

        return 0;
    }

    static int ExactLogRatios()
    {
        // tanh(ln(r) / 2) = (r - 1) / (r + 1), tying `Math.Tanh` to `Math.Log` at known rational
        // outputs: 1/3 at r = 2, 1/2 at r = 3, 2/3 at r = 5, 4/5 at r = 9.
        double[] ratios = { 2.0, 3.0, 5.0, 9.0, 17.0 };

        for (int i = 0; i < ratios.Length; i++)
        {
            double r = ratios[i];
            double actual = Math.Tanh(Math.Log(r) / 2.0);
            double expected = (r - 1.0) / (r + 1.0);

            if (Math.Abs(actual - expected) > 1e-12) return 50 + i;
        }

        return 0;
    }

    static int StrictlyIncreasingOnModerateRange()
    {
        // Spaced far enough apart that a 1-ulp disagreement between implementations cannot
        // reorder adjacent samples.
        double previous = -2.0;

        for (int i = -40; i <= 40; i++)
        {
            double x = i * 0.25;
            double t = Math.Tanh(x);

            if (!(t > previous)) return 60;

            previous = t;
        }

        return 0;
    }

    static int BackoffCurveShape()
    {
        // Mirrors Polly's DecorrelatedJitterBackoffV2 shaping term: Math.Tanh(Math.Sqrt(pFactor * t)).
        const double pFactor = 4.0;
        double prev = -1.0;

        for (int step = 0; step <= 8; step++)
        {
            double t = step * 0.5;
            double value = Math.Tanh(Math.Sqrt(pFactor * t));

            if (double.IsNaN(value) || value < 0.0 || value > 1.0) return 70;
            if (!(value > prev)) return 71;

            prev = value;
        }

        return 0;
    }

    public static int Main(string[] args)
    {
        int result;

        result = SpecialCases();
        if (result != 0) return result;

        result = RangeAndOddness();
        if (result != 0) return result;

        result = DoublingIdentity();
        if (result != 0) return result;

        result = AdditionIdentity();
        if (result != 0) return result;

        result = ExactLogRatios();
        if (result != 0) return result;

        result = StrictlyIncreasingOnModerateRange();
        if (result != 0) return result;

        result = BackoffCurveShape();
        if (result != 0) return result;

        return 0;
    }
}
