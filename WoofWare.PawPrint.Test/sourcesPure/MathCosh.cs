using System;

// Math.Cosh(double) is [Intrinsic] + InternalCall in CoreCLR: it has no IL body, and the JIT lowers
// it to a call into the platform C library's `cosh`. PawPrint implements it with WoofWare.CorrectlyRoundedMath instead
// (CorrectlyRounded.cosh), so that a replay cannot depend on which libm the recording machine had.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on. `cosh` is not correctly rounded by every libm,
// so most checks below allow a slack far wider than an ulp. The exceptions are the special cases
// C17 F.10.2.4 fixes exactly, evenness (which IEEE 754-2019 clause 9.2 requires of an even
// function), arguments so small that cosh x - 1 is a vanishing fraction of an ulp of 1, and
// overflow well clear of its threshold near 710.48.
//
// The NaN case checks double.IsNaN and never the bits; the bit-exact specification of PawPrint's
// own answer lives in WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs
// fails it rather than passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128. A process exit code is eight bits, so a
// code of 256 would reach the harness as 0 and a wrong answer would read as success; and codes from
// 128 up are indistinguishable from the 128+signo of a guest that died on a signal.
public static class MathCosh
{
    static readonly double[] Arguments =
    {
        double.Epsilon, 1e-300, 1e-30, 1e-12, 1e-8, 1e-4, 0.01, 0.1, 0.25, 0.5, 0.75, 1.0, 1.5, 2.0,
        3.0, 5.0, 10.0, 20.0, 50.0, 100.0, 300.0, 700.0, 710.0, 711.0, 1e300, double.MaxValue,
    };

    static int SpecialCases()
    {
        // C17 F.10.2.4: cosh(±0) is 1, for either zero.
        if (Math.Cosh(0.0) != 1.0) return 1;
        if (Math.Cosh(-0.0) != 1.0) return 2;

        // cosh(±infinity) is +infinity, for either infinity.
        if (!double.IsPositiveInfinity(Math.Cosh(double.PositiveInfinity))) return 3;
        if (!double.IsPositiveInfinity(Math.Cosh(double.NegativeInfinity))) return 4;

        // NaN propagates. Which NaN is deliberately not asserted; see the file comment.
        if (!double.IsNaN(Math.Cosh(double.NaN))) return 5;

        return 0;
    }

    static int TinyArguments()
    {
        // cosh x - 1 is about x^2 / 2: for these, under 2^-15 of an ulp of 1, so an implementation would
        // have to be off by more than half an ulp to return anything but 1, subnormals included.
        double[] tiny = { double.Epsilon, 1e-310, 1e-300, 1e-100, 1e-30, 1e-20, 1e-10 };

        for (int i = 0; i < tiny.Length; i++)
        {
            if (Math.Cosh(tiny[i]) != 1.0) return 10 + i;
            if (Math.Cosh(-tiny[i]) != 1.0) return 20 + i;
        }

        return 0;
    }

    static int Overflow()
    {
        // cosh x ≈ e^x / 2 passes the largest double near x = 1025 ln 2 ≈ 710.476: 710 is finite and
        // 711 is not, for either sign.
        double nearTop = Math.Cosh(710.0);
        if (!double.IsFinite(nearTop) || !(nearTop >= 1.1e308)) return 30;
        if (!(Math.Cosh(-710.0) == nearTop)) return 31;
        if (!double.IsPositiveInfinity(Math.Cosh(711.0))) return 32;
        if (!double.IsPositiveInfinity(Math.Cosh(-711.0))) return 33;
        if (!double.IsPositiveInfinity(Math.Cosh(double.MaxValue))) return 34;
        if (!double.IsPositiveInfinity(Math.Cosh(double.MinValue))) return 35;

        return 0;
    }

    static int Evenness()
    {
        for (int i = 0; i < Arguments.Length; i++)
        {
            double x = Arguments[i];
            double c = Math.Cosh(x);

            if (double.IsNaN(c)) return 40;
            if (Math.Cosh(-x) != c) return 41;

            // cosh x >= 1 and cosh x >= |x|.
            if (!(c >= 1.0)) return 42;
            if (!(c >= x)) return 43;
        }

        return 0;
    }

    static int SmallArguments()
    {
        // (cosh x - 1) / x^2 tends to 1/2. cosh x is within a factor of two of 1, so the subtraction is
        // exact, and the left side is off only by cosh's own rounding, under 1e-9 of it here, plus the
        // x^2 / 24 of the next term of the series; this fails by orders of magnitude if cosh x is just 1,
        // or is computed with a cancellation the subtraction exposes.
        double[] small = { 1e-3, 3e-3, -2e-3 };

        for (int i = 0; i < small.Length; i++)
        {
            double x = small[i];
            double ratio = (Math.Cosh(x) - 1.0) / (x * x);

            if (!(Math.Abs(2.0 * ratio - 1.0) <= 1e-5)) return 50 + i;
        }

        return 0;
    }

    static int KnownValues()
    {
        // Values known to far more digits than a double holds, checked to a relative tolerance of a few
        // ulps.
        (double x, double cosh)[] table =
        {
            (0.5, 1.1276259652063807852),
            (1.0, 1.5430806348152437785),
            (2.0, 3.7621956910836314596),
            (10.0, 11013.232920103323140),
            (100.0, 1.3440585709080677242e43),
        };

        for (int i = 0; i < table.Length; i++)
        {
            double actual = Math.Cosh(table[i].x);

            if (!(Math.Abs(actual - table[i].cosh) <= 8e-16 * table[i].cosh)) return 60 + i;
        }

        return 0;
    }

    static int Identities()
    {
        double[] values = { 0.3, 0.75, 1.0, 2.5, 7.0, 20.0, 100.0, 300.0 };

        for (int i = 0; i < values.Length; i++)
        {
            double x = values[i];
            double c = Math.Cosh(x);

            // cosh x = (e^x + e^-x) / 2, tying `Math.Cosh` to `Math.Exp`.
            double viaExp = (Math.Exp(x) + Math.Exp(-x)) / 2.0;
            if (!(Math.Abs(c - viaExp) <= 1e-14 * c)) return 70 + i;

            // cosh 2x = 2 cosh^2 x - 1.
            double doubled = 2.0 * c * c - 1.0;
            if (!(Math.Abs(Math.Cosh(2.0 * x) - doubled) <= 1e-13 * doubled)) return 80 + i;
        }

        // cosh(ln r) = (r + 1/r) / 2, tying `Math.Cosh` to `Math.Log` at rational outputs.
        double[] ratios = { 2.0, 3.0, 5.0, 10.0, 1e10 };

        for (int i = 0; i < ratios.Length; i++)
        {
            double r = ratios[i];
            double expected = (r + 1.0 / r) / 2.0;

            if (!(Math.Abs(Math.Cosh(Math.Log(r)) - expected) <= 1e-14 * expected)) return 90 + i;
        }

        // cosh^2 x - sinh^2 x = 1, where neither square is so large that the difference cancels away.
        double[] moderate = { 0.1, 0.5, 1.0, 2.0 };

        for (int i = 0; i < moderate.Length; i++)
        {
            double c = Math.Cosh(moderate[i]);
            double s = Math.Sinh(moderate[i]);

            if (!(Math.Abs(c * c - s * s - 1.0) <= 1e-13)) return 100 + i;
        }

        return 0;
    }

    static int Increasing()
    {
        // Spaced far enough apart that a one-ulp disagreement between implementations cannot reorder
        // adjacent samples: cosh is strictly increasing in |x|.
        double previous = 0.0;

        for (int i = 0; i <= 64; i++)
        {
            double value = Math.Cosh(i * 0.375);
            if (!(value > previous)) return 110;
            if (Math.Cosh(-i * 0.375) != value) return 111;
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

        result = Evenness();
        if (result != 0) return result;

        result = SmallArguments();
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
