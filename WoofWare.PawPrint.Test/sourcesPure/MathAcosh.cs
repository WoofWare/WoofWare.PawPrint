using System;

// Math.Acosh(double) is [Intrinsic] + InternalCall in CoreCLR: it has no IL body, and the JIT lowers
// it to a call into the platform C library's `acosh`. PawPrint implements it with WoofWare.CorrectlyRoundedMath instead
// (CorrectlyRounded.acosh), so that a replay cannot depend on which libm the recording machine had.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on. `acosh` is not correctly rounded by every libm,
// so most checks below allow a slack far wider than an ulp. The exceptions are the special cases
// C17 F.10.2.1 fixes exactly: acosh(1) = +0, acosh(+infinity) = +infinity, and a domain error below 1.
//
// The NaN cases check double.IsNaN and never the bits; the bit-exact specification of PawPrint's
// own answer, including which NaN a domain error gives, lives in WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs
// fails it rather than passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128. A process exit code is eight bits, so a
// code of 256 would reach the harness as 0 and a wrong answer would read as success; and codes from
// 128 up are indistinguishable from the 128+signo of a guest that died on a signal.
public static class MathAcosh
{
    static readonly double[] Arguments =
    {
        1.0, 1.0000000000000002, 1.0 + 1.0 / (1L << 40), 1.000001, 1.01, 1.1, 1.25, 1.5, 2.0, 3.0, 5.0, 10.0,
        100.0, 1e4, 1e8, 1e16, 1e100, 1e300, double.MaxValue,
    };

    static int SpecialCases()
    {
        // C17 F.10.2.1: acosh(1) is +0.
        double one = Math.Acosh(1.0);
        if (one != 0.0 || double.IsNegative(one)) return 1;

        // acosh(+infinity) is +infinity.
        if (!double.IsPositiveInfinity(Math.Acosh(double.PositiveInfinity))) return 2;

        // x < 1 is a domain error, -infinity and both zeros included, and NaN propagates. Which NaN is
        // deliberately not asserted; see the file comment.
        double[] outside =
        {
            0.99999999999999989, 0.5, 0.0, -0.0, double.Epsilon, -1.0, -2.0, -1e300, double.NegativeInfinity,
            double.NaN,
        };

        for (int i = 0; i < outside.Length; i++)
        {
            if (!double.IsNaN(Math.Acosh(outside[i]))) return 3 + i;
        }

        return 0;
    }

    static int NearOne()
    {
        // acosh(1 + d) = sqrt(2d) (1 - d / 12 + 3 d^2 / 160 - ...), and for d at most 2^-26 the third term is under
        // 2^-55 relative; so the first two give it to well within this slack, even next to 1, where the result is
        // steepest.
        double[] offsets = { 1.0 / (1L << 52), 1.0 / (1L << 51), 1.0 / (1L << 45), 1.0 / (1L << 40), 1.0 / (1L << 30), 1.0 / (1L << 26) };

        for (int i = 0; i < offsets.Length; i++)
        {
            double d = offsets[i];
            double expected = Math.Sqrt(2.0 * d) * (1.0 - d / 12.0);
            if (!(Math.Abs(Math.Acosh(1.0 + d) - expected) <= 2e-15 * expected)) return 20 + i;
        }

        return 0;
    }

    static int Bounds()
    {
        // 0 <= acosh x < x for x >= 1; and from 2 up, ln(2x) - 1 / (2 x^2) < acosh x < ln(2x).
        for (int i = 0; i < Arguments.Length; i++)
        {
            double x = Arguments[i];
            double a = Math.Acosh(x);

            if (!(a >= 0.0 && a < x)) return 40;
            if (double.IsNegative(a)) return 41;

            if (x >= 2.0)
            {
                // ln(2x) without forming 2x, which overflows at the largest argument.
                double lnTwoX = Math.Log(x) + Math.Log(2.0);
                if (!(a <= lnTwoX * (1.0 + 1e-15))) return 42;
                if (!(a >= (lnTwoX - 0.5 / x / x) * (1.0 - 1e-15))) return 43;
            }
        }

        return 0;
    }

    static int Huge()
    {
        // Far beyond where x^2 overflows, acosh x is ln(2x) to within 1 / (4 x^2), far below an ulp.
        double[] huge = { 1e20, 1e100, 1e200, 1e300, double.MaxValue };

        for (int i = 0; i < huge.Length; i++)
        {
            double x = huge[i];
            double expected = Math.Log(x) + Math.Log(2.0);
            if (!(Math.Abs(Math.Acosh(x) - expected) <= 1e-14 * expected)) return 50 + i;
        }

        return 0;
    }

    static int Identities()
    {
        double[] values = { 1.0 + 1e-9, 1.0001, 1.03, 1.3, 1.7, 2.5, 4.5, 30.0, 1234.5, 1e10 };

        for (int i = 0; i < values.Length; i++)
        {
            double x = values[i];
            double a = Math.Acosh(x);

            // cosh(acosh x) = x. An absolute error e in a moves cosh a by tanh(a) e relative to it, under e; a few ulps
            // of a, at most 24 here, is under 2e-14, far inside this slack.
            if (!(Math.Abs(Math.Cosh(a) - x) <= 1e-13 * x)) return 60 + i;

            // acosh x = ln(x + sqrt(x^2 - 1)). From 3/2 up the logarithm's argument is far enough from 1 that rounding
            // it costs a vanishing fraction of the result.
            if (x >= 1.5 && !(Math.Abs(a - Math.Log(x + Math.Sqrt(x * x - 1.0))) <= 1e-14 * a)) return 75 + i;
        }

        return 0;
    }

    static int Increasing()
    {
        double previous = double.NegativeInfinity;

        for (int i = 0; i <= 80; i++)
        {
            double value = Math.Acosh(1.0 + i * 0.25 * i);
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

        result = NearOne();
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
