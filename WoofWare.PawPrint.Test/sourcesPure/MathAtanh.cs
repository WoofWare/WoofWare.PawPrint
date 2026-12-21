using System;

// Math.Atanh(double) is [Intrinsic] + InternalCall in CoreCLR: it has no IL body, and the JIT lowers
// it to a call into the platform C library's `atanh`. PawPrint implements it with WoofWare.CorrectlyRoundedMath instead
// (CorrectlyRounded.atanh), so that a replay cannot depend on which libm the recording machine had.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on. `atanh` is not correctly rounded by every libm,
// so most checks below allow a slack far wider than an ulp. The exceptions are the special cases
// C17 F.10.2.3 fixes exactly (atanh(±0) = ±0, atanh(±1) = ±infinity, and a domain error beyond 1),
// oddness (which IEEE 754-2019 clause 9.2 requires of an odd function under roundTiesToEven), and
// arguments so small that atanh x - x is a vanishing fraction of an ulp.
//
// The NaN cases check double.IsNaN and never the bits; the bit-exact specification of PawPrint's
// own answer, including which NaN a domain error gives, lives in WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs
// fails it rather than passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128. A process exit code is eight bits, so a
// code of 256 would reach the harness as 0 and a wrong answer would read as success; and codes from
// 128 up are indistinguishable from the 128+signo of a guest that died on a signal.
public static class MathAtanh
{
    static readonly double[] Arguments =
    {
        double.Epsilon, 1e-300, 1e-30, 1e-12, 1e-8, 1e-4, 0.01, 0.1, 0.125, 0.25, 0.5, 0.75, 0.9, 0.99,
        0.999999, 0.99999999999999989,
    };

    static int SpecialCases()
    {
        // C17 F.10.2.3: atanh(±0) is ±0, and the sign of each zero is specified.
        if (Math.Atanh(0.0) != 0.0) return 1;
        if (double.IsNegative(Math.Atanh(0.0))) return 2;
        if (Math.Atanh(-0.0) != 0.0) return 3;
        if (!double.IsNegative(Math.Atanh(-0.0))) return 4;

        // atanh(±1) is ±infinity, a pole.
        if (!double.IsPositiveInfinity(Math.Atanh(1.0))) return 5;
        if (!double.IsNegativeInfinity(Math.Atanh(-1.0))) return 6;

        // |x| > 1 is a domain error, infinities included, and NaN propagates. Which NaN is deliberately not
        // asserted; see the file comment.
        double[] outside =
        {
            1.0000000000000002, -1.0000000000000002, 2.0, -2.0, 1e300, double.MaxValue, double.MinValue,
            double.PositiveInfinity, double.NegativeInfinity, double.NaN,
        };

        for (int i = 0; i < outside.Length; i++)
        {
            if (!double.IsNaN(Math.Atanh(outside[i]))) return 7 + i;
        }

        return 0;
    }

    static int TinyArguments()
    {
        // atanh x = x + x^3 / 3 + ..., and below 2^-30 the second term is under 2^-7 of an ulp of x, so every
        // implementation returns x itself, subnormals included.
        double[] tiny = { double.Epsilon, 1e-310, 1e-300, 1e-100, 1e-20, 1e-10 };

        for (int i = 0; i < tiny.Length; i++)
        {
            if (Math.Atanh(tiny[i]) != tiny[i]) return 20 + i;
            if (Math.Atanh(-tiny[i]) != -tiny[i]) return 30 + i;
        }

        return 0;
    }

    static int Odd()
    {
        // IEEE 754-2019 clause 9.2: an odd function is computed oddly, bit for bit, under roundTiesToEven.
        for (int i = 0; i < Arguments.Length; i++)
        {
            double x = Arguments[i];
            if (BitConverter.DoubleToInt64Bits(Math.Atanh(-x)) != BitConverter.DoubleToInt64Bits(-Math.Atanh(x)))
                return 40;
        }

        return 0;
    }

    static int Bounds()
    {
        // x < atanh x < x / (1 - x^2) for x in (0, 1), the series x + x^3/3 + x^5/5 + ... being bounded term by
        // term by x + x^3 + x^5 + ...; so a faithful rounding lies in [x, x / (1 - x^2)], up to an ulp of slack.
        for (int i = 0; i < Arguments.Length; i++)
        {
            double x = Arguments[i];
            double a = Math.Atanh(x);

            if (!(a >= x * (1.0 - 1e-15))) return 41;
            if (!(a <= x / ((1.0 - x) * (1.0 + x)) * (1.0 + 1e-15))) return 42;
        }

        return 0;
    }

    static int NearOne()
    {
        // atanh(1 - 2^-k) = ln((2 - 2^-k) / 2^-k) / 2 = (k ln 2 + ln(2 - 2^-k)) / 2: 1 - 2^-k is exact, and so is
        // the logarithm's argument, so this is good to a few ulps of the result, which is up to about 18.7.
        for (int k = 1; k <= 53; k++)
        {
            double x = 1.0 - Math.ScaleB(1.0, -k);
            double expected = (k * Math.Log(2.0) + Math.Log(2.0 - Math.ScaleB(1.0, -k))) / 2.0;
            if (!(Math.Abs(Math.Atanh(x) - expected) <= 1e-14 * expected)) return 50;
            if (!(Math.Abs(Math.Atanh(-x) + expected) <= 1e-14 * expected)) return 51;
        }

        return 0;
    }

    static int Identities()
    {
        double[] values = { 1e-6, 0.03, 0.3, 0.5, 0.7, 0.9, 0.999, -0.2, -0.95 };

        for (int i = 0; i < values.Length; i++)
        {
            double x = values[i];
            double a = Math.Atanh(x);

            // tanh(atanh x) = x. Two ulps of the result, magnified by the slope 1 - x^2 of tanh against x / a, which is
            // at most 1, stays far inside this slack.
            if (!(Math.Abs(Math.Tanh(a) - x) <= 1e-14 * Math.Abs(x))) return 60 + i;

            // atanh x = ln((1 + x) / (1 - x)) / 2. From 1/4 up the logarithm's argument is far enough from 1 that
            // rounding it costs a vanishing fraction of the result.
            if (Math.Abs(x) >= 0.25 && !(Math.Abs(a - Math.Log((1.0 + x) / (1.0 - x)) / 2.0) <= 1e-14 * Math.Abs(a)))
                return 75 + i;
        }

        return 0;
    }

    static int Increasing()
    {
        double previous = double.NegativeInfinity;

        for (int i = -40; i <= 40; i++)
        {
            double value = Math.Atanh(i / 41.0);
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

        result = Odd();
        if (result != 0) return result;

        result = Bounds();
        if (result != 0) return result;

        result = NearOne();
        if (result != 0) return result;

        result = Identities();
        if (result != 0) return result;

        result = Increasing();
        if (result != 0) return result;

        return 0;
    }
}
