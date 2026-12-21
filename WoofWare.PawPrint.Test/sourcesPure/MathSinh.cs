using System;

// Math.Sinh(double) is [Intrinsic] + InternalCall in CoreCLR: it has no IL body, and the JIT lowers
// it to a call into the platform C library's `sinh`. PawPrint implements it with WoofWare.CorrectlyRoundedMath instead
// (CorrectlyRounded.sinh), so that a replay cannot depend on which libm the recording machine had.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on. `sinh` is not correctly rounded by every libm,
// so most checks below allow a slack far wider than an ulp. The exceptions are the special cases
// C17 F.10.2.5 fixes exactly, oddness (which IEEE 754-2019 clause 9.2 requires of an odd function
// under roundTiesToEven), arguments so small that sinh x - x is a vanishing fraction of an ulp, and
// overflow well clear of its threshold near 710.48.
//
// The NaN cases check double.IsNaN and never the bits; the bit-exact specification of PawPrint's
// own answer lives in WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs
// fails it rather than passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128. A process exit code is eight bits, so a
// code of 256 would reach the harness as 0 and a wrong answer would read as success; and codes from
// 128 up are indistinguishable from the 128+signo of a guest that died on a signal.
public static class MathSinh
{
    static readonly double[] Arguments =
    {
        double.Epsilon, 1e-300, 1e-30, 1e-12, 1e-8, 1e-4, 0.01, 0.1, 0.25, 0.5, 0.75, 1.0, 1.5, 2.0,
        3.0, 5.0, 10.0, 20.0, 50.0, 100.0, 300.0, 700.0, 710.0, 711.0, 1e300, double.MaxValue,
    };

    static int SpecialCases()
    {
        // C17 F.10.2.5: sinh(±0) is ±0, and the sign of each zero is specified.
        if (Math.Sinh(0.0) != 0.0) return 1;
        if (double.IsNegative(Math.Sinh(0.0))) return 2;
        if (Math.Sinh(-0.0) != 0.0) return 3;
        if (!double.IsNegative(Math.Sinh(-0.0))) return 4;

        // sinh(±infinity) is ±infinity.
        if (!double.IsPositiveInfinity(Math.Sinh(double.PositiveInfinity))) return 5;
        if (!double.IsNegativeInfinity(Math.Sinh(double.NegativeInfinity))) return 6;

        // NaN propagates. Which NaN is deliberately not asserted; see the file comment.
        if (!double.IsNaN(Math.Sinh(double.NaN))) return 7;

        return 0;
    }

    static int TinyArguments()
    {
        // sinh x - x is about x^3 / 6: for these, under 2^-40 of an ulp of x, so every implementation
        // within an ulp of the truth returns x itself, subnormals included.
        double[] tiny = { double.Epsilon, 1e-310, 1e-300, 1e-100, 1e-30, 1e-20 };

        for (int i = 0; i < tiny.Length; i++)
        {
            if (Math.Sinh(tiny[i]) != tiny[i]) return 10 + i;
            if (Math.Sinh(-tiny[i]) != -tiny[i]) return 20 + i;
        }

        return 0;
    }

    static int Overflow()
    {
        // sinh x ≈ e^x / 2 passes the largest double near x = 1025 ln 2 ≈ 710.476: 710 is finite and
        // 711 is not.
        double nearTop = Math.Sinh(710.0);
        if (!double.IsFinite(nearTop) || !(nearTop >= 1.1e308)) return 30;
        if (!double.IsPositiveInfinity(Math.Sinh(711.0))) return 31;
        if (!double.IsNegativeInfinity(Math.Sinh(-711.0))) return 32;
        if (!double.IsPositiveInfinity(Math.Sinh(double.MaxValue))) return 33;
        if (!double.IsNegativeInfinity(Math.Sinh(double.MinValue))) return 34;

        return 0;
    }

    static int Oddness()
    {
        for (int i = 0; i < Arguments.Length; i++)
        {
            double x = Arguments[i];
            double s = Math.Sinh(x);

            if (double.IsNaN(s)) return 40;
            if (Math.Sinh(-x) != -s) return 41;

            // |sinh x| >= |x|, with the sign of x.
            if (!(s >= x)) return 42;
        }

        return 0;
    }

    static int SmallArguments()
    {
        // (sinh x - x) / x^3 tends to 1/6. Both terms are near enough that the subtraction is exact, so
        // the left side is off only by sinh's own rounding, under 1e-9 of it here, plus the x^2 / 20 of
        // the next term of the series; this fails by orders of magnitude if sinh x is computed with
        // cancellation, or is just x.
        double[] small = { 1e-3, 3e-3, -2e-3 };

        for (int i = 0; i < small.Length; i++)
        {
            double x = small[i];
            double ratio = (Math.Sinh(x) - x) / (x * x * x);

            if (!(Math.Abs(6.0 * ratio - 1.0) <= 1e-5)) return 50 + i;
        }

        return 0;
    }

    static int KnownValues()
    {
        // Values known to far more digits than a double holds, checked to a relative tolerance of a few
        // ulps.
        (double x, double sinh)[] table =
        {
            (0.5, 0.52109530549374736162),
            (1.0, 1.1752011936438014569),
            (2.0, 3.6268604078470187677),
            (10.0, 11013.232874703393377),
            (100.0, 1.3440585709080677242e43),
        };

        for (int i = 0; i < table.Length; i++)
        {
            double actual = Math.Sinh(table[i].x);

            if (!(Math.Abs(actual - table[i].sinh) <= 8e-16 * table[i].sinh)) return 60 + i;
        }

        return 0;
    }

    static int Identities()
    {
        double[] values = { 0.3, 0.75, 1.0, 2.5, 7.0, 20.0, 100.0, 300.0 };

        for (int i = 0; i < values.Length; i++)
        {
            double x = values[i];
            double s = Math.Sinh(x);

            // sinh x = (e^x - e^-x) / 2, tying `Math.Sinh` to `Math.Exp`.
            double viaExp = (Math.Exp(x) - Math.Exp(-x)) / 2.0;
            if (!(Math.Abs(s - viaExp) <= 1e-14 * s)) return 70 + i;

            // sinh 2x = 2 sinh x cosh x, with cosh x = sqrt(1 + sinh^2 x).
            double doubled = 2.0 * s * Math.Sqrt(1.0 + s * s);
            if (!(Math.Abs(Math.Sinh(2.0 * x) - doubled) <= 1e-13 * doubled)) return 80 + i;
        }

        // sinh(ln r) = (r - 1/r) / 2, tying `Math.Sinh` to `Math.Log` at rational outputs.
        double[] ratios = { 2.0, 3.0, 5.0, 10.0, 1e10 };

        for (int i = 0; i < ratios.Length; i++)
        {
            double r = ratios[i];
            double expected = (r - 1.0 / r) / 2.0;

            if (!(Math.Abs(Math.Sinh(Math.Log(r)) - expected) <= 1e-14 * expected)) return 90 + i;
        }

        return 0;
    }

    static int StrictlyIncreasing()
    {
        // Spaced far enough apart that a one-ulp disagreement between implementations cannot reorder
        // adjacent samples.
        double previous = double.NegativeInfinity;

        for (int i = -64; i <= 64; i++)
        {
            double value = Math.Sinh(i * 0.375);
            if (!(value > previous)) return 100;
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

        result = Overflow();
        if (result != 0) return result;

        result = Oddness();
        if (result != 0) return result;

        result = SmallArguments();
        if (result != 0) return result;

        result = KnownValues();
        if (result != 0) return result;

        result = Identities();
        if (result != 0) return result;

        result = StrictlyIncreasing();
        if (result != 0) return result;

        return 0;
    }
}
