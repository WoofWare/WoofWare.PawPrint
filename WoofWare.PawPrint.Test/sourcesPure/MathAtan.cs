using System;

// Math.Atan(double) is [Intrinsic] + InternalCall in CoreCLR: it has no IL body, and the JIT lowers
// it to a call into the platform C library's `atan`. PawPrint implements it with WoofWare.CorrectlyRoundedMath instead
// (CorrectlyRounded.atan), so that a replay cannot depend on which libm the recording machine had.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on. `atan` is not correctly rounded by every libm
// (glibc's and macOS/Arm's are each a ulp out on some arguments), so most checks below allow a
// slack far wider than an ulp. The exceptions are the special cases C17 F.10.1.3 fixes exactly,
// oddness (which IEEE 754-2019 clause 9.2 requires of an odd function), and arguments so small that
// x - atan x is a vanishing fraction of an ulp of x.
//
// The NaN case checks double.IsNaN and never the bits; the bit-exact specification of PawPrint's
// own answer lives in WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs
// fails it rather than passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128. A process exit code is eight bits, so a
// code of 256 would reach the harness as 0 and a wrong answer would read as success; and codes from
// 128 up are indistinguishable from the 128+signo of a guest that died on a signal.
public static class MathAtan
{
    static readonly double[] Arguments =
    {
        double.Epsilon, 1e-300, 1e-30, 1e-12, 1e-8, 1e-4, 0.01, 0.1, 0.125, 0.25, 0.5, 0.75, 1.0, 1.5,
        2.0, 3.0, 8.0, 10.0, 100.0, 1e6, 1e16, 1e22, 1e300, double.MaxValue,
    };

    static int SpecialCases()
    {
        // C17 F.10.1.3: atan(±0) is ±0, with the sign of the argument.
        double positive = Math.Atan(0.0);
        if (positive != 0.0 || double.IsNegative(positive)) return 1;
        double negative = Math.Atan(-0.0);
        if (negative != 0.0 || !double.IsNegative(negative)) return 2;

        // atan(±infinity) is ±pi/2. Math.PI / 2 is pi/2 correctly rounded, and every libm measured
        // returns exactly that.
        if (Math.Atan(double.PositiveInfinity) != Math.PI / 2.0) return 3;
        if (Math.Atan(double.NegativeInfinity) != -Math.PI / 2.0) return 4;

        // NaN propagates. Which NaN is deliberately not asserted; see the file comment.
        if (!double.IsNaN(Math.Atan(double.NaN))) return 5;

        return 0;
    }

    static int TinyArguments()
    {
        // x - atan x is about x^3 / 3: for these, under 2^-15 of an ulp of x, so an implementation would
        // have to be off by more than half an ulp to return anything but x, subnormals included.
        double[] tiny = { double.Epsilon, 1e-310, 1e-300, 1e-100, 1e-30, 1e-20, 1e-10 };

        for (int i = 0; i < tiny.Length; i++)
        {
            if (Math.Atan(tiny[i]) != tiny[i]) return 10 + i;
            if (Math.Atan(-tiny[i]) != -tiny[i]) return 20 + i;
        }

        return 0;
    }

    static int Oddness()
    {
        for (int i = 0; i < Arguments.Length; i++)
        {
            double x = Arguments[i];
            double a = Math.Atan(x);

            if (!double.IsFinite(a)) return 30;
            if (Math.Atan(-x) != -a) return 31;
        }

        return 0;
    }

    static int Range()
    {
        // For x > 0, 0 < atan x < x and atan x < pi/2; x and Math.PI / 2 are themselves doubles, so a
        // faithful rounding cannot cross either.
        for (int i = 0; i < Arguments.Length; i++)
        {
            double x = Arguments[i];
            double a = Math.Atan(x);

            if (!(a > 0.0)) return 40;
            if (!(a <= x)) return 41;
            if (!(a <= Math.PI / 2.0)) return 42;
        }

        return 0;
    }

    static int KnownValues()
    {
        // Values known to far more digits than a double holds, checked to a relative tolerance of a few
        // ulps.
        (double x, double atan)[] table =
        {
            (0.1, 0.099668652491162027378),
            (0.5, 0.46364760900080611621),
            (1.0, 0.78539816339744830962),
            (2.0, 1.1071487177940905030),
            (-3.0, -1.2490457723982544258),
            (10.0, 1.4711276743037345919),
            (100.0, 1.5607966601082313810),
            (1e10, 1.5707963266948966192),
        };

        for (int i = 0; i < table.Length; i++)
        {
            double actual = Math.Atan(table[i].x);

            if (!(Math.Abs(actual - table[i].atan) <= 1e-15 * Math.Abs(table[i].atan))) return 50 + i;
        }

        return 0;
    }

    static int Identities()
    {
        double[] values = { 0.01, 0.3, 0.75, 1.0, 1.2, 2.5, 7.0, 20.0, 1e5 };

        for (int i = 0; i < values.Length; i++)
        {
            double x = values[i];
            double a = Math.Atan(x);

            // atan x + atan(1/x) = pi/2 for x > 0.
            if (!(Math.Abs(a + Math.Atan(1.0 / x) - Math.PI / 2.0) <= 1e-15)) return 60 + i;

            // tan(atan x) = x, tying `Math.Atan` to `Math.Tan`. The tangent's slope at atan x is 1 + x^2,
            // which scales an ulp of the angle into a relative error of up to 2x there.
            double back = Math.Tan(a);
            if (!(Math.Abs(back - x) <= 1e-15 * (2.0 + 2.0 * x * x))) return 70 + i;
        }

        // atan(2x / (1 - x^2)) = 2 atan x for |x| < 1.
        double[] halved = { 0.05, 0.2, 0.4 };

        for (int i = 0; i < halved.Length; i++)
        {
            double x = halved[i];
            double doubled = Math.Atan(2.0 * x / (1.0 - x * x));
            if (!(Math.Abs(doubled - 2.0 * Math.Atan(x)) <= 1e-15)) return 80 + i;
        }

        return 0;
    }

    static int Increasing()
    {
        // atan is strictly increasing; these are spaced far enough apart that a few ulps of disagreement
        // between implementations cannot reorder adjacent samples.
        double previous = double.NegativeInfinity;

        for (int i = -60; i <= 60; i++)
        {
            double value = Math.Atan(i * 0.25);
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
