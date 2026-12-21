using System;

// Math.Atan2(double, double) is [Intrinsic] + InternalCall in CoreCLR: it has no IL body, and the JIT
// lowers it to a call into the platform C library's `atan2`. PawPrint implements it with WoofWare.CorrectlyRoundedMath instead
// (CorrectlyRounded.atan2), so that a replay cannot depend on which libm the recording machine had.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on. `atan2` is not correctly rounded by every libm
// (glibc's and macOS/Arm's are each a ulp out on some arguments), so most checks below allow a
// slack far wider than an ulp. The exceptions are the special cases C17 F.10.1.4 fixes exactly,
// oddness in y, and ratios so small that the angle is y / x, or pi, to a vanishing fraction of an ulp.
//
// The NaN cases check double.IsNaN and never the bits: which NaN comes back when both arguments are
// NaNs differs between libms. The bit-exact specification of PawPrint's own answer lives in
// WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs
// fails it rather than passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128. A process exit code is eight bits, so a
// code of 256 would reach the harness as 0 and a wrong answer would read as success; and codes from
// 128 up are indistinguishable from the 128+signo of a guest that died on a signal.
public static class MathAtan2
{
    static readonly double[] Magnitudes =
    {
        double.Epsilon, 1e-300, 1e-30, 1e-8, 0.1, 0.5, 1.0, 2.0, 10.0, 1e8, 1e30, 1e300, double.MaxValue,
    };

    // The double next above Math.PI / 2, which is itself pi/2 rounded down.
    const double HalfPiAbove = 1.5707963267948968;

    static bool IsPositiveZero(double d) => d == 0.0 && !double.IsNegative(d);
    static bool IsNegativeZero(double d) => d == 0.0 && double.IsNegative(d);

    static int SpecialCases()
    {
        // C17 F.10.1.4: atan2(±0, +0) is ±0 and atan2(±0, -0) is ±pi; the sign of a zero x decides.
        if (!IsPositiveZero(Math.Atan2(0.0, 0.0))) return 1;
        if (!IsNegativeZero(Math.Atan2(-0.0, 0.0))) return 2;
        if (Math.Atan2(0.0, -0.0) != Math.PI) return 3;
        if (Math.Atan2(-0.0, -0.0) != -Math.PI) return 4;

        // atan2(±0, x) is ±0 for x > 0 and ±pi for x < 0, infinities included.
        if (!IsPositiveZero(Math.Atan2(0.0, 5.0))) return 5;
        if (!IsNegativeZero(Math.Atan2(-0.0, double.PositiveInfinity))) return 6;
        if (Math.Atan2(0.0, -5.0) != Math.PI) return 7;
        if (Math.Atan2(-0.0, double.NegativeInfinity) != -Math.PI) return 8;

        // atan2(y, ±0) is ±pi/2 with the sign of y, and so is atan2(±infinity, x) for finite x.
        if (Math.Atan2(3.0, 0.0) != Math.PI / 2.0) return 9;
        if (Math.Atan2(-3.0, -0.0) != -Math.PI / 2.0) return 10;
        if (Math.Atan2(double.PositiveInfinity, -7.0) != Math.PI / 2.0) return 11;
        if (Math.Atan2(double.NegativeInfinity, 7.0) != -Math.PI / 2.0) return 12;

        // atan2(±y, -infinity) is ±pi and atan2(±y, +infinity) is ±0, for finite y > 0.
        if (Math.Atan2(2.0, double.NegativeInfinity) != Math.PI) return 13;
        if (Math.Atan2(-2.0, double.NegativeInfinity) != -Math.PI) return 14;
        if (!IsPositiveZero(Math.Atan2(2.0, double.PositiveInfinity))) return 15;
        if (!IsNegativeZero(Math.Atan2(-2.0, double.PositiveInfinity))) return 16;

        // atan2(±infinity, ±infinity) is ±pi/4 or ±3pi/4; Math.PI / 4 is pi/4 correctly rounded, and every libm
        // measured gives 3pi/4 correctly rounded too, which 3 * (Math.PI / 4) is.
        if (Math.Atan2(double.PositiveInfinity, double.PositiveInfinity) != Math.PI / 4.0) return 17;
        if (Math.Atan2(double.NegativeInfinity, double.PositiveInfinity) != -Math.PI / 4.0) return 18;
        if (Math.Atan2(double.PositiveInfinity, double.NegativeInfinity) != 3.0 * (Math.PI / 4.0)) return 19;
        if (Math.Atan2(double.NegativeInfinity, double.NegativeInfinity) != -3.0 * (Math.PI / 4.0)) return 20;

        // A NaN argument gives a NaN, whatever the other. Which NaN is deliberately not asserted; see the file
        // comment.
        if (!double.IsNaN(Math.Atan2(double.NaN, 1.0))) return 21;
        if (!double.IsNaN(Math.Atan2(1.0, double.NaN))) return 22;
        if (!double.IsNaN(Math.Atan2(double.NaN, double.NaN))) return 23;
        if (!double.IsNaN(Math.Atan2(0.0, double.NaN))) return 24;
        if (!double.IsNaN(Math.Atan2(double.NaN, double.NegativeInfinity))) return 25;

        return 0;
    }

    static int TinyRatios()
    {
        // With x = 1 the ratio y / x is y itself, exactly, and for these y the angle is y to under 2^-15 of an ulp: an
        // implementation would have to be off by more than half an ulp to return anything else. With x = -1 and y up
        // to 1e-20 the angle is pi less y, which is 0.22 of an ulp from the nearest midpoint, and so rounds to
        // Math.PI.
        double[] tiny = { double.Epsilon, 1e-310, 1e-300, 1e-100, 1e-30, 1e-20, 1e-10 };

        for (int i = 0; i < tiny.Length; i++)
        {
            if (Math.Atan2(tiny[i], 1.0) != tiny[i]) return 30 + i;
            if (Math.Atan2(-tiny[i], 1.0) != -tiny[i]) return 40 + i;
            if (tiny[i] <= 1e-20 && Math.Atan2(tiny[i], -1.0) != Math.PI) return 50 + i;
        }

        // The angle of (1e300, 1e-300) is pi/2 to within 1e-600, and of (1e-300, 1e300) is 1e-600, far below half the
        // smallest subnormal.
        if (Math.Atan2(1e300, 1e-300) != Math.PI / 2.0) return 57;
        if (!IsPositiveZero(Math.Atan2(1e-300, 1e300))) return 58;
        if (!IsNegativeZero(Math.Atan2(-1e-300, 1e300))) return 59;

        return 0;
    }

    static int OddnessAndRange()
    {
        // atan2(-y, x) is -atan2(y, x) bit for bit, for every libm measured; and the angle has the sign of y, at most
        // pi/2 in magnitude when x > 0, at least pi/2 when x < 0, and never above pi. Math.PI / 2 is pi/2 rounded down,
        // so a faithful rounding of an angle above pi/2 cannot fall below it; but one of an angle just below pi/2 may be
        // the double above it, so with x > 0 the upper bound is that double, HalfPiAbove. Math.PI is pi rounded down
        // too, but an angle between it and pi is under 0.28 of an ulp above it, so only an implementation more than
        // 0.72 of an ulp out returns the double above; no libm measured does.
        for (int i = 0; i < Magnitudes.Length; i++)
        {
            for (int j = 0; j < Magnitudes.Length; j++)
            {
                double y = Magnitudes[i];
                double x = Magnitudes[j];
                double right = Math.Atan2(y, x);
                double left = Math.Atan2(y, -x);

                if (Math.Atan2(-y, x) != -right) return 60;
                if (Math.Atan2(-y, -x) != -left) return 61;
                if (!(right >= 0.0 && right <= HalfPiAbove)) return 62;
                if (!(left >= Math.PI / 2.0 && left <= Math.PI)) return 63;
            }
        }

        return 0;
    }

    static int KnownValues()
    {
        // Values known to far more digits than a double holds, checked to a relative tolerance of a few ulps.
        (double y, double x, double angle)[] table =
        {
            (1.0, 1.0, 0.78539816339744830962),
            (1.0, -1.0, 2.3561944901923449288),
            (-1.0, -1.0, -2.3561944901923449288),
            (1.0, 2.0, 0.46364760900080611621),
            (2.0, 1.0, 1.1071487177940905030),
            (-3.0, 4.0, -0.64350110879328438680),
            (3.0, -4.0, 2.4980915447965088517),
            (1e-5, -1.0, 3.1415826535897935718),
            (5e200, 5e199, 1.4711276743037345986),
        };

        for (int i = 0; i < table.Length; i++)
        {
            double actual = Math.Atan2(table[i].y, table[i].x);

            if (!(Math.Abs(actual - table[i].angle) <= 1e-15 * Math.Abs(table[i].angle))) return 70 + i;
        }

        return 0;
    }

    static int Identities()
    {
        double[] values = { 0.01, 0.3, 0.75, 1.0, 1.2, 2.5, 7.0, 20.0, 1e5 };

        for (int i = 0; i < values.Length; i++)
        {
            double v = values[i];

            // atan2(y, x) is atan(y / x) for x > 0, tying `Math.Atan2` to `Math.Atan`; with x = 1 the ratio is exact.
            if (!(Math.Abs(Math.Atan2(v, 1.0) - Math.Atan(v)) <= 1e-15)) return 80 + i;

            // atan2(y, x) + atan2(x, y) is pi/2 for positive x and y.
            if (!(Math.Abs(Math.Atan2(v, 3.0) + Math.Atan2(3.0, v) - Math.PI / 2.0) <= 1e-15)) return 90 + i;

            // The angles of (x, y) and (-x, y) sum to pi.
            if (!(Math.Abs(Math.Atan2(v, 3.0) + Math.Atan2(v, -3.0) - Math.PI) <= 2e-15)) return 100 + i;
        }

        return 0;
    }

    static int Increasing()
    {
        // Around the unit circle, from just past -pi to pi, the angle increases; these points are spaced far enough
        // apart that a few ulps of disagreement between implementations cannot reorder adjacent samples.
        double previous = double.NegativeInfinity;

        for (int i = -179; i <= 180; i++)
        {
            double t = i * Math.PI / 180.0;
            double value = Math.Atan2(Math.Sin(t), Math.Cos(t));
            if (!(value > previous)) return 110;
            previous = value;
        }

        return 0;
    }

    public static int Main(string[] args)
    {
        int result;

        result = SpecialCases();
        if (result != 0) return result;

        result = TinyRatios();
        if (result != 0) return result;

        result = OddnessAndRange();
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
