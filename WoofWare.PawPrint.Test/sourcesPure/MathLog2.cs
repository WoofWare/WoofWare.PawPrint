using System;

// Math.Log2(double) is [Intrinsic] + InternalCall in CoreCLR: it has no IL body, and the JIT lowers
// it to a call into the platform C library's `log2`. PawPrint implements it with WoofWare.CorrectlyRoundedMath instead
// (CorrectlyRounded.log2), so that a replay cannot depend on which libm the recording machine had.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on. `log2` is not correctly rounded by every libm,
// so most checks below allow a slack far wider than an ulp. The exceptions are the special cases
// C17 F.10.3.10 fixes exactly, and the powers of two, the only doubles whose binary logarithm is
// rational: there the answer is an integer, which is a double, and any implementation less than an
// ulp from the truth returns it exactly.
//
// The NaN cases check double.IsNaN and never the bits: hosts differ on the payload and the sign of
// both a generated NaN and a propagated one. The bit-exact specification of PawPrint's own answer
// lives in WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs
// fails it rather than passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128. A process exit code is eight bits, so a
// code of 256 would reach the harness as 0 and a wrong answer would read as success; and codes from
// 128 up are indistinguishable from the 128+signo of a guest that died on a signal.
public static class MathLog2
{
    const double Ln2 = 0.69314718055994530942;

    static int SpecialCases()
    {
        // C17 F.10.3.10: log2(1) is +0, and the sign of that zero is specified.
        if (Math.Log2(1.0) != 0.0) return 1;
        if (double.IsNegative(Math.Log2(1.0))) return 2;

        // log2(±0) is -infinity, a pole rather than a domain error: both zeros alike.
        if (!double.IsNegativeInfinity(Math.Log2(0.0))) return 3;
        if (!double.IsNegativeInfinity(Math.Log2(-0.0))) return 4;

        if (!double.IsPositiveInfinity(Math.Log2(double.PositiveInfinity))) return 5;

        // Every argument below zero is a domain error, -infinity included.
        if (!double.IsNaN(Math.Log2(-1.0))) return 6;
        if (!double.IsNaN(Math.Log2(-double.Epsilon))) return 7;
        if (!double.IsNaN(Math.Log2(double.MinValue))) return 8;
        if (!double.IsNaN(Math.Log2(double.NegativeInfinity))) return 9;

        // NaN propagates. Which NaN is deliberately not asserted; see the file comment.
        if (!double.IsNaN(Math.Log2(double.NaN))) return 10;

        return 0;
    }

    static int PowersOfTwo()
    {
        // Every power of two that is a double, subnormal ones included: the answer is exactly k.
        for (int k = -1074; k <= 1023; k++)
        {
            if (Math.Log2(Math.ScaleB(1.0, k)) != k) return 20;
        }

        // The largest double is 2^1024 (1 - 2^-53), so its logarithm is within 2^-52 of 1024, far nearer
        // it than to the next double down, 1024 - 2^-43.
        if (Math.Log2(double.MaxValue) != 1024.0) return 21;

        return 0;
    }

    static int NextToOne()
    {
        // Next to 1 the answer is tiny, and has the sign of x - 1.
        double above = Math.BitIncrement(1.0);
        double below = Math.BitDecrement(1.0);
        if (!(Math.Log2(above) > 0.0)) return 30;
        if (!(Math.Log2(below) < 0.0)) return 31;

        // log2(1 + h) = (h - h^2/2 + ...) / ln 2: for these h the relative difference from h / ln 2 is
        // about h/2, far under the slack.
        double[] offsets = { Math.ScaleB(1.0, -52), Math.ScaleB(1.0, -40), Math.ScaleB(1.0, -34), -Math.ScaleB(1.0, -53), -Math.ScaleB(1.0, -40) };

        for (int i = 0; i < offsets.Length; i++)
        {
            double h = offsets[i];
            double actual = Math.Log2(1.0 + h);
            if (!(Math.Abs(actual / (h / Ln2) - 1.0) <= 1e-9)) return 32 + i;
        }

        return 0;
    }

    static int KnownValues()
    {
        // Values whose binary logarithm is known to far more digits than a double holds, checked to a
        // relative tolerance of a few ulps.
        (double x, double log2)[] table =
        {
            (3.0, 1.5849625007211561815),
            (10.0, 3.3219280948873623479),
            (1.5, 0.58496250072115618145),
            (0.1, -3.3219280948873622678),
            (Math.E, 1.4426950408889634074),
            (123.456, 6.9478531433870164558),
            (6.02214076e23, 78.994622612056221971),
        };

        for (int i = 0; i < table.Length; i++)
        {
            double actual = Math.Log2(table[i].x);

            if (!(Math.Abs(actual - table[i].log2) <= 8e-16 * Math.Abs(table[i].log2))) return 40 + i;
        }

        return 0;
    }

    static int IsMonotone()
    {
        // A strictly increasing function, sampled far enough apart that a one-ulp disagreement
        // between implementations cannot reorder adjacent results. The array is in increasing
        // order, which this also checks.
        double[] increasing =
        {
            double.Epsilon, 1e-320, 1e-300, 1e-100, 1e-10, 0.1, 0.5, 0.9, 0.999999, 1.0,
            1.000001, 1.1, 2.0, 3.0, 1e10, 1e100, 1e300, double.MaxValue,
        };

        double previous = double.NegativeInfinity;

        for (int i = 0; i < increasing.Length; i++)
        {
            double r = Math.Log2(increasing[i]);

            if (!(r > previous)) return 60 + i;

            previous = r;
        }

        return 0;
    }

    static int Identities()
    {
        // log2(x * 2^k) = log2(x) + k: scaling by a power of two is exact, so both sides are the same
        // real number, and a mistake in how the exponent is split off from the mantissa shows up here
        // by a margin of order one, not of order an ulp.
        double[] arguments = { 1.5, 3.0, 0.1, 0.7, 1.4142135623730951, 10.0, 6.02214076e23 };
        int[] shifts = { -900, -100, -1, 1, 7, 100, 900 };

        for (int i = 0; i < arguments.Length; i++)
        {
            double x = arguments[i];

            for (int j = 0; j < shifts.Length; j++)
            {
                double lhs = Math.Log2(Math.ScaleB(x, shifts[j]));
                double rhs = Math.Log2(x) + shifts[j];

                if (!(Math.Abs(lhs - rhs) <= 1e-12)) return 80 + i;
            }

            // log2(x) = ln(x) / ln(2), tying `Math.Log2` to `Math.Log`.
            if (!(Math.Abs(Math.Log2(x) - Math.Log(x) / Ln2) <= 1e-14 * Math.Abs(Math.Log2(x)))) return 90 + i;

            // 2^log2(x) = x, tying it to `Math.Pow`.
            if (!(Math.Abs(Math.Pow(2.0, Math.Log2(x)) / x - 1.0) <= 1e-13)) return 100 + i;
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

        result = KnownValues();
        if (result != 0) return result;

        result = IsMonotone();
        if (result != 0) return result;

        result = Identities();
        if (result != 0) return result;

        return 0;
    }
}
