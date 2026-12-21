using System;

// Math.Asinh(double) is [Intrinsic] + InternalCall in CoreCLR: it has no IL body, and the JIT lowers
// it to a call into the platform C library's `asinh`. PawPrint implements it with WoofWare.CorrectlyRoundedMath instead
// (CorrectlyRounded.asinh), so that a replay cannot depend on which libm the recording machine had.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on. `asinh` is not correctly rounded by every libm,
// so most checks below allow a slack far wider than an ulp. The exceptions are the special cases
// C17 F.10.2.2 fixes exactly, oddness (which IEEE 754-2019 clause 9.2 requires of an odd function
// under roundTiesToEven), and arguments so small that x - asinh x is a vanishing fraction of an ulp.
//
// The NaN cases check double.IsNaN and never the bits; the bit-exact specification of PawPrint's
// own answer lives in WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs
// fails it rather than passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128. A process exit code is eight bits, so a
// code of 256 would reach the harness as 0 and a wrong answer would read as success; and codes from
// 128 up are indistinguishable from the 128+signo of a guest that died on a signal.
public static class MathAsinh
{
    static readonly double[] Arguments =
    {
        double.Epsilon, 1e-300, 1e-30, 1e-12, 1e-8, 1e-4, 0.01, 0.1, 0.25, 0.5, 0.75, 1.0, 1.5, 2.0,
        3.0, 5.0, 10.0, 100.0, 1e4, 1e8, 1e16, 1e100, 1e300, double.MaxValue,
    };

    static int SpecialCases()
    {
        // C17 F.10.2.2: asinh(±0) is ±0, and the sign of each zero is specified.
        if (Math.Asinh(0.0) != 0.0) return 1;
        if (double.IsNegative(Math.Asinh(0.0))) return 2;
        if (Math.Asinh(-0.0) != 0.0) return 3;
        if (!double.IsNegative(Math.Asinh(-0.0))) return 4;

        // asinh(±infinity) is ±infinity.
        if (!double.IsPositiveInfinity(Math.Asinh(double.PositiveInfinity))) return 5;
        if (!double.IsNegativeInfinity(Math.Asinh(double.NegativeInfinity))) return 6;

        // A NaN propagates. Which NaN is deliberately not asserted; see the file comment.
        if (!double.IsNaN(Math.Asinh(double.NaN))) return 7;

        return 0;
    }

    static int TinyArguments()
    {
        // asinh x = x - x^3 / 6 + ..., and below 2^-30 the second term is under 2^-7 of an ulp of x, so every
        // implementation returns x itself, subnormals included.
        double[] tiny = { double.Epsilon, 1e-310, 1e-300, 1e-100, 1e-20, 1e-10 };

        for (int i = 0; i < tiny.Length; i++)
        {
            if (Math.Asinh(tiny[i]) != tiny[i]) return 10 + i;
            if (Math.Asinh(-tiny[i]) != -tiny[i]) return 20 + i;
        }

        return 0;
    }

    static int Odd()
    {
        // IEEE 754-2019 clause 9.2: an odd function is computed oddly, bit for bit, under roundTiesToEven.
        for (int i = 0; i < Arguments.Length; i++)
        {
            double x = Arguments[i];
            if (BitConverter.DoubleToInt64Bits(Math.Asinh(-x)) != BitConverter.DoubleToInt64Bits(-Math.Asinh(x)))
                return 30;
        }

        return 0;
    }

    static int Bounds()
    {
        // 0 < asinh x < x for positive x, so a faithful rounding lies in (0, x]; and asinh x < ln(2x) + 1 / (4 x^2),
        // with asinh x > ln(2x) from x = 1 up.
        for (int i = 0; i < Arguments.Length; i++)
        {
            double x = Arguments[i];
            double a = Math.Asinh(x);

            if (!(a > 0.0 && a <= x)) return 40;

            if (x >= 1.0)
            {
                // ln(2x) without forming 2x, which overflows at the largest argument.
                double lnTwoX = Math.Log(x) + Math.Log(2.0);
                if (!(a >= lnTwoX * (1.0 - 1e-15))) return 41;
                if (!(a <= (lnTwoX + 0.25 / x / x) * (1.0 + 1e-15))) return 42;
            }
        }

        return 0;
    }

    static int Huge()
    {
        // Far beyond where x^2 overflows, asinh x is ln(2x) to within 1 / (4 x^2), far below an ulp.
        double[] huge = { 1e20, 1e100, 1e200, 1e300, double.MaxValue };

        for (int i = 0; i < huge.Length; i++)
        {
            double x = huge[i];
            double expected = Math.Log(x) + Math.Log(2.0);
            if (!(Math.Abs(Math.Asinh(x) - expected) <= 1e-14 * expected)) return 50 + i;
        }

        return 0;
    }

    static int Identities()
    {
        double[] values = { 1e-6, 0.03, 0.3, 0.7, 1.2, 4.5, 30.0, 1234.5, 1e10, -0.2, -7.0 };

        for (int i = 0; i < values.Length; i++)
        {
            double x = values[i];
            double a = Math.Asinh(x);

            // sinh(asinh x) = x. Two ulps of the result, magnified by the slope cosh a against sinh a, which is at most
            // asinh's own magnitude over tanh of it, stays far inside this slack.
            if (!(Math.Abs(Math.Sinh(a) - x) <= 1e-13 * Math.Abs(x))) return 60 + i;

            // asinh x = ln(x + sqrt(x^2 + 1)). From 1/4 up the logarithm's argument is far enough from 1 that rounding
            // it costs a vanishing fraction of the result.
            if (x >= 0.25 && !(Math.Abs(a - Math.Log(x + Math.Sqrt(x * x + 1.0))) <= 1e-14 * a)) return 75 + i;
        }

        return 0;
    }

    static int Increasing()
    {
        double previous = double.NegativeInfinity;

        for (int i = -40; i <= 40; i++)
        {
            double value = Math.Asinh(i * 0.25 * Math.Abs(i));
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

        result = Huge();
        if (result != 0) return result;

        result = Identities();
        if (result != 0) return result;

        result = Increasing();
        if (result != 0) return result;

        return 0;
    }
}
