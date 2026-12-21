using System;

// Math.Asin(double) is [Intrinsic] + InternalCall in CoreCLR: it has no IL body, and the JIT lowers
// it to a call into the platform C library's `asin`. PawPrint implements it with WoofWare.CorrectlyRoundedMath instead
// (CorrectlyRounded.asin), so that a replay cannot depend on which libm the recording machine had.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on. `asin` is not correctly rounded by every libm, so
// most checks below allow a slack far wider than an ulp. The exceptions are the special cases C17
// F.10.1.2 fixes exactly, oddness (which IEEE 754-2019 clause 9.2 requires of an odd function), and
// arguments so small that asin x - x is a vanishing fraction of an ulp of x.
//
// The NaN cases check double.IsNaN and never the bits; the bit-exact specification of PawPrint's
// own answer, including which NaN a domain error gives, lives in WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs
// fails it rather than passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128. A process exit code is eight bits, so a
// code of 256 would reach the harness as 0 and a wrong answer would read as success; and codes from
// 128 up are indistinguishable from the 128+signo of a guest that died on a signal.
public static class MathAsin
{
    static readonly double[] Arguments =
    {
        double.Epsilon, 1e-300, 1e-30, 1e-12, 1e-8, 1e-4, 0.01, 0.1, 0.124, 0.125, 0.25, 0.5, 0.7, 0.71,
        0.75, 0.9, 0.99, 0.999999, 1.0 - 1.0 / (1L << 40), 0.99999999999999989, 1.0,
    };

    static int SpecialCases()
    {
        // C17 F.10.1.2: asin(±0) is ±0, with the sign of the argument.
        double positive = Math.Asin(0.0);
        if (positive != 0.0 || double.IsNegative(positive)) return 1;
        double negative = Math.Asin(-0.0);
        if (negative != 0.0 || !double.IsNegative(negative)) return 2;

        // asin(±1) is ±pi/2. Math.PI / 2 is pi/2 correctly rounded, and every libm measured returns
        // exactly that.
        if (Math.Asin(1.0) != Math.PI / 2.0) return 3;
        if (Math.Asin(-1.0) != -Math.PI / 2.0) return 4;

        // |x| > 1 is a domain error, infinities included, and NaN propagates. Which NaN is deliberately
        // not asserted; see the file comment.
        double[] outside = { 1.0000000000000002, -1.0000000000000002, 2.0, -1e300, double.PositiveInfinity, double.NegativeInfinity, double.NaN };

        for (int i = 0; i < outside.Length; i++)
        {
            if (!double.IsNaN(Math.Asin(outside[i]))) return 5 + i;
        }

        return 0;
    }

    static int TinyArguments()
    {
        // asin x - x is about x^3 / 6: for these, under 2^-15 of an ulp of x, so an implementation would
        // have to be off by more than half an ulp to return anything but x, subnormals included.
        double[] tiny = { double.Epsilon, 1e-310, 1e-300, 1e-100, 1e-30, 1e-20, 1e-10 };

        for (int i = 0; i < tiny.Length; i++)
        {
            if (Math.Asin(tiny[i]) != tiny[i]) return 20 + i;
            if (Math.Asin(-tiny[i]) != -tiny[i]) return 30 + i;
        }

        return 0;
    }

    static int Oddness()
    {
        for (int i = 0; i < Arguments.Length; i++)
        {
            double x = Arguments[i];
            double a = Math.Asin(x);

            if (!double.IsFinite(a)) return 40;
            if (Math.Asin(-x) != -a) return 41;
        }

        return 0;
    }

    static int Range()
    {
        // For 0 < x <= 1, x <= asin x <= pi/2. x is itself a double, so a faithful rounding of asin x,
        // which is above x, cannot be below it. Math.PI / 2 is pi/2 rounded down, but for x below 1, asin x
        // is below pi/2 by at least about 2^-26, so a faithful rounding cannot pass Math.PI / 2 either.
        for (int i = 0; i < Arguments.Length; i++)
        {
            double x = Arguments[i];
            double a = Math.Asin(x);

            if (!(a >= x)) return 50;
            if (!(a <= Math.PI / 2.0)) return 51;
        }

        return 0;
    }

    static int KnownValues()
    {
        // Values known to far more digits than a double holds, checked to a relative tolerance of a few
        // ulps. Every argument is far enough from 1 that the slope of asin there cannot magnify the
        // argument's own rounding past the tolerance, or is a double exactly.
        (double x, double asin)[] table =
        {
            (0.1, 0.1001674211615597963455232),
            (0.5, 0.5235987755982988730771072),
            (-0.3, -0.304692654015397507972003),
            (0.7, 0.7753974966107530637403534),
            (0.9, 1.119769514998634186686677),
            (0.99, 1.429256853470469400485532),
            (1.0 - 1.0 / (1L << 20), 1.569415258753134202049213),
            (1.0 - 1.0 / (1L << 30), 1.570753168422018114212193),
        };

        for (int i = 0; i < table.Length; i++)
        {
            double actual = Math.Asin(table[i].x);

            if (!(Math.Abs(actual - table[i].asin) <= 1e-15 * Math.Abs(table[i].asin))) return 60 + i;
        }

        return 0;
    }

    static int Identities()
    {
        double[] values = { 0.01, 0.2, 0.45, 0.6, 0.8, 0.95 };

        for (int i = 0; i < values.Length; i++)
        {
            double x = values[i];
            double a = Math.Asin(x);

            // sin(asin x) = x, tying `Math.Asin` to `Math.Sin`. The sine's slope is at most 1.
            if (!(Math.Abs(Math.Sin(a) - x) <= 1e-15)) return 70 + i;

            // asin x = atan(x / sqrt(1 - x^2)), tying it to `Math.Atan`. The quotient's own rounding moves the
            // arctangent by at most about one ulp of the angle.
            if (!(Math.Abs(Math.Atan(x / Math.Sqrt(1.0 - x * x)) - a) <= 1e-15)) return 80 + i;
        }

        return 0;
    }

    static int Increasing()
    {
        // asin is strictly increasing; these are spaced far enough apart that a few ulps of disagreement
        // between implementations cannot reorder adjacent samples.
        double previous = double.NegativeInfinity;

        for (int i = -39; i <= 39; i++)
        {
            double value = Math.Asin(i * 0.025);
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

        result = KnownValues();
        if (result != 0) return result;

        result = Identities();
        if (result != 0) return result;

        result = Increasing();
        if (result != 0) return result;

        return 0;
    }
}
