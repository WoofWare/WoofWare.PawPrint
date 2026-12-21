using System;

// Math.Acos(double) is [Intrinsic] + InternalCall in CoreCLR: it has no IL body, and the JIT lowers
// it to a call into the platform C library's `acos`. PawPrint implements it with WoofWare.CorrectlyRoundedMath instead
// (CorrectlyRounded.acos), so that a replay cannot depend on which libm the recording machine had.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on. `acos` is not correctly rounded by every libm, so
// most checks below allow a slack far wider than an ulp. The exceptions are the special cases C17
// F.10.1.1 fixes exactly (acos(1) = +0), acos(-1) = pi and acos(±0) = pi/2, which every libm measured
// rounds correctly, and arguments so small that they move pi/2 by a vanishing fraction of an ulp.
//
// The NaN cases check double.IsNaN and never the bits; the bit-exact specification of PawPrint's
// own answer, including which NaN a domain error gives, lives in WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs
// fails it rather than passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128. A process exit code is eight bits, so a
// code of 256 would reach the harness as 0 and a wrong answer would read as success; and codes from
// 128 up are indistinguishable from the 128+signo of a guest that died on a signal.
public static class MathAcos
{
    static readonly double[] Arguments =
    {
        double.Epsilon, 1e-300, 1e-30, 1e-12, 1e-8, 1e-4, 0.01, 0.1, 0.25, 0.5, 0.7, 0.71, 0.75, 0.9, 0.99,
        0.999999, 1.0 - 1.0 / (1L << 40), 0.99999999999999989, 1.0,
    };

    static int SpecialCases()
    {
        // C17 F.10.1.1: acos(1) is +0.
        double one = Math.Acos(1.0);
        if (one != 0.0 || double.IsNegative(one)) return 1;

        // acos(-1) is pi and acos(±0) is pi/2. Math.PI and Math.PI / 2 are each correctly rounded, and
        // every libm measured returns exactly those.
        if (Math.Acos(-1.0) != Math.PI) return 2;
        if (Math.Acos(0.0) != Math.PI / 2.0) return 3;
        if (Math.Acos(-0.0) != Math.PI / 2.0) return 4;

        // |x| > 1 is a domain error, infinities included, and NaN propagates. Which NaN is deliberately
        // not asserted; see the file comment.
        double[] outside = { 1.0000000000000002, -1.0000000000000002, 2.0, -1e300, double.PositiveInfinity, double.NegativeInfinity, double.NaN };

        for (int i = 0; i < outside.Length; i++)
        {
            if (!double.IsNaN(Math.Acos(outside[i]))) return 5 + i;
        }

        return 0;
    }

    static int TinyArguments()
    {
        // acos x is pi/2 - x to within x^3 / 6, and pi/2 lies 0.28 of an ulp above Math.PI / 2, which is pi/2
        // rounded down, and 0.22 of an ulp below the midpoint above it: these move it by under 2^-14 of an ulp
        // either way, so an implementation would have to be off by more than a fifth of an ulp to return
        // anything but Math.PI / 2, subnormals included.
        double[] tiny = { double.Epsilon, 1e-310, 1e-300, 1e-100, 1e-30, 1e-20 };

        for (int i = 0; i < tiny.Length; i++)
        {
            if (Math.Acos(tiny[i]) != Math.PI / 2.0) return 20 + i;
            if (Math.Acos(-tiny[i]) != Math.PI / 2.0) return 30 + i;
        }

        return 0;
    }

    static int Range()
    {
        // For 0 <= x <= 1, 0 <= acos x <= acos(-x) <= pi. Math.PI is pi rounded down, but acos(-x) is below pi
        // by at least about 2^-26 for x below 1, and is exactly Math.PI at 1 (above), so a faithful rounding
        // cannot pass it.
        for (int i = 0; i < Arguments.Length; i++)
        {
            double x = Arguments[i];
            double a = Math.Acos(x);
            double b = Math.Acos(-x);

            if (!(a >= 0.0 && !double.IsNegative(a))) return 40;
            if (!(a <= b)) return 41;
            if (!(b <= Math.PI)) return 42;
        }

        return 0;
    }

    static int KnownValues()
    {
        // Values known to far more digits than a double holds, checked to a relative tolerance of a few
        // ulps. Every argument is far enough from ±1 that the slope of acos there cannot magnify the
        // argument's own rounding past the tolerance, or is a double exactly.
        (double x, double acos)[] table =
        {
            (0.1, 1.470628905633336817306718),
            (0.5, 1.047197551196597746154214),
            (-0.5, 2.094395102393195492308429),
            (-0.3, 1.875488980810294115565025),
            (0.7, 0.7953988301841436176758959),
            (0.9, 0.4510268117962623816041186),
            (0.99, 0.1415394733244272817070882),
            (-0.99, 3.000053180265365956755555),
            (1.0 - 1.0 / (1L << 20), 0.001381068041762417182108838),
            (-1.0 + 1.0 / (1L << 20), 3.140211585548030821280535),
        };

        for (int i = 0; i < table.Length; i++)
        {
            double actual = Math.Acos(table[i].x);

            if (!(Math.Abs(actual - table[i].acos) <= 1e-15 * Math.Abs(table[i].acos))) return 50 + i;
        }

        return 0;
    }

    static int NearOne()
    {
        // acos(1 - d) = sqrt(2d) (1 + d / 12 + 3 d^2 / 160 + ...): the result is tiny, and an implementation must
        // be accurate relative to it rather than to pi/2. 1 - d is a double exactly for each of these, and the
        // neglected terms are far below the tolerance.
        for (int k = 30; k <= 52; k += 2)
        {
            double d = Math.ScaleB(1.0, -k);
            double expected = Math.Sqrt(2.0 * d) * (1.0 + d / 12.0);
            double actual = Math.Acos(1.0 - d);

            if (!(Math.Abs(actual - expected) <= 1e-15 * expected)) return 70;

            // And the other end: pi less the same, to within an ulp or two of pi.
            if (!(Math.Abs(Math.Acos(-1.0 + d) - (Math.PI - expected)) <= 1e-15)) return 71;
        }

        return 0;
    }

    static int Identities()
    {
        double[] values = { 0.01, 0.2, 0.45, 0.6, 0.8, 0.95 };

        for (int i = 0; i < values.Length; i++)
        {
            double x = values[i];
            double a = Math.Acos(x);

            // cos(acos x) = x, tying `Math.Acos` to `Math.Cos`. The cosine's slope is at most 1.
            if (!(Math.Abs(Math.Cos(a) - x) <= 1e-15)) return 80 + i;

            // acos x + asin x = pi/2, tying it to `Math.Asin`.
            if (!(Math.Abs(a + Math.Asin(x) - Math.PI / 2.0) <= 1e-15)) return 90 + i;

            // acos(-x) = pi - acos x.
            if (!(Math.Abs(Math.Acos(-x) - (Math.PI - a)) <= 1e-15)) return 100 + i;
        }

        return 0;
    }

    static int Decreasing()
    {
        // acos is strictly decreasing; these are spaced far enough apart that a few ulps of disagreement
        // between implementations cannot reorder adjacent samples.
        double previous = double.PositiveInfinity;

        for (int i = -39; i <= 39; i++)
        {
            double value = Math.Acos(i * 0.025);
            if (!(value < previous)) return 110;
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

        result = KnownValues();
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
