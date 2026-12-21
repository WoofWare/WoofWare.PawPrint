using System;

// Math.Tan(double) is [Intrinsic] + InternalCall in CoreCLR: it has no IL body, and the JIT lowers
// it to a call into the platform C library's `tan`. PawPrint implements it with WoofWare.CorrectlyRoundedMath instead
// (CorrectlyRounded.tan), so that a replay cannot depend on which libm the recording machine had.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on. `tan` is not correctly rounded by every libm
// (macOS/Arm's is up to three ulps out), so most checks below allow a slack far wider than an ulp.
// The exceptions are the special cases C17 F.10.1.7 fixes exactly, oddness (which IEEE 754-2019
// clause 9.2 requires of an odd function), and arguments so small that tan x - x is a vanishing
// fraction of an ulp of x.
//
// The NaN case checks double.IsNaN and never the bits; the bit-exact specification of PawPrint's
// own answer lives in WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs
// fails it rather than passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128. A process exit code is eight bits, so a
// code of 256 would reach the harness as 0 and a wrong answer would read as success; and codes from
// 128 up are indistinguishable from the 128+signo of a guest that died on a signal.
public static class MathTan
{
    static readonly double[] Arguments =
    {
        double.Epsilon, 1e-300, 1e-30, 1e-12, 1e-8, 1e-4, 0.01, 0.1, 0.25, 0.5, 0.75, 1.0, 1.5, 1.57,
        2.0, 3.0, 3.14, 5.0, 10.0, 20.0, 100.0, 1e6, 1e22, 1e300, double.MaxValue,
    };

    static int SpecialCases()
    {
        // C17 F.10.1.7: tan(±0) is ±0, with the sign of the argument.
        double positive = Math.Tan(0.0);
        if (positive != 0.0 || double.IsNegative(positive)) return 1;
        double negative = Math.Tan(-0.0);
        if (negative != 0.0 || !double.IsNegative(negative)) return 2;

        // tan(±infinity) is a domain error, and NaN.
        if (!double.IsNaN(Math.Tan(double.PositiveInfinity))) return 3;
        if (!double.IsNaN(Math.Tan(double.NegativeInfinity))) return 4;

        // NaN propagates. Which NaN is deliberately not asserted; see the file comment.
        if (!double.IsNaN(Math.Tan(double.NaN))) return 5;

        return 0;
    }

    static int TinyArguments()
    {
        // tan x - x is about x^3 / 3: for these, under 2^-15 of an ulp of x, so an implementation would
        // have to be off by more than half an ulp to return anything but x, subnormals included.
        double[] tiny = { double.Epsilon, 1e-310, 1e-300, 1e-100, 1e-30, 1e-20, 1e-10 };

        for (int i = 0; i < tiny.Length; i++)
        {
            if (Math.Tan(tiny[i]) != tiny[i]) return 10 + i;
            if (Math.Tan(-tiny[i]) != -tiny[i]) return 20 + i;
        }

        return 0;
    }

    static int Oddness()
    {
        for (int i = 0; i < Arguments.Length; i++)
        {
            double x = Arguments[i];
            double t = Math.Tan(x);

            if (!double.IsFinite(t)) return 30;
            if (Math.Tan(-x) != -t) return 31;
        }

        return 0;
    }

    static int Signs()
    {
        // On (0, pi/2) tan x is positive and at least x; on (pi/2, pi) it is negative.
        double[] firstQuadrant = { 1e-8, 0.1, 0.5, 1.0, 1.5, 1.57 };

        for (int i = 0; i < firstQuadrant.Length; i++)
        {
            double x = firstQuadrant[i];
            if (!(Math.Tan(x) >= x)) return 40 + i;
        }

        double[] secondQuadrant = { 1.58, 2.0, 2.5, 3.0, 3.14 };

        for (int i = 0; i < secondQuadrant.Length; i++)
        {
            if (!(Math.Tan(secondQuadrant[i]) < 0.0)) return 46 + i;
        }

        return 0;
    }

    static int KnownValues()
    {
        // Values known to far more digits than a double holds, checked to a relative tolerance of a few
        // ulps. tan 1e10 needs the argument reduced against pi to about 45 bits beyond a double's.
        (double x, double tan)[] table =
        {
            (0.5, 0.54630248984379051326),
            (1.0, 1.5574077246549022305),
            (2.0, -2.1850398632615189916),
            (10.0, 0.64836082745908667126),
            (100.0, -0.58721391515692907668),
            (1e10, -0.55834963781124184656),
        };

        for (int i = 0; i < table.Length; i++)
        {
            double actual = Math.Tan(table[i].x);

            if (!(Math.Abs(actual - table[i].tan) <= 1e-15 * Math.Abs(table[i].tan))) return 60 + i;
        }

        // Math.PI / 2 and Math.PI miss the multiples of pi they are nearest by about 6.1e-17 and 1.2e-16,
        // so the tangent is huge at the one and tiny at the other: 1 / 6.123233995736766e-17 and
        // -1.2246467991473532e-16.
        double nearPole = Math.Tan(Math.PI / 2.0);
        if (!(Math.Abs(nearPole - 1.633123935319537e16) <= 1e2)) return 66;
        double nearZero = Math.Tan(Math.PI);
        if (!(Math.Abs(nearZero + 1.2246467991473532e-16) <= 1e-30)) return 67;

        return 0;
    }

    static int Identities()
    {
        double[] values = { 0.3, 0.75, 1.0, 1.2, 2.5, 7.0, 20.0, 100.0 };

        for (int i = 0; i < values.Length; i++)
        {
            double x = values[i];
            double t = Math.Tan(x);

            // tan x = sin x / cos x, tying `Math.Tan` to `Math.Sin` and `Math.Cos`.
            double quotient = Math.Sin(x) / Math.Cos(x);
            if (!(Math.Abs(t - quotient) <= 1e-14 * Math.Abs(t))) return 70 + i;

            // tan 2x = 2 tan x / (1 - tan^2 x), at arguments where neither side is near a pole.
            double doubled = 2.0 * t / (1.0 - t * t);
            if (!(Math.Abs(Math.Tan(2.0 * x) - doubled) <= 1e-13 * Math.Abs(doubled))) return 80 + i;
        }

        // tan(x + pi) = tan x. Math.PI is off from pi by about 1.2e-16, which moves the tangent by that
        // times 1 + tan^2 x, a relative 1e-15 or so at these arguments.
        double[] shifted = { 0.3, 1.0, 2.0, 4.0 };

        for (int i = 0; i < shifted.Length; i++)
        {
            double t = Math.Tan(shifted[i]);
            if (!(Math.Abs(Math.Tan(shifted[i] + Math.PI) - t) <= 1e-13 * Math.Abs(t))) return 90 + i;
        }

        return 0;
    }

    static int Increasing()
    {
        // tan is strictly increasing on (-pi/2, pi/2); these are spaced far enough apart that a few ulps of
        // disagreement between implementations cannot reorder adjacent samples.
        double previous = double.NegativeInfinity;

        for (int i = -60; i <= 60; i++)
        {
            double value = Math.Tan(i * 0.025);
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

        result = Oddness();
        if (result != 0) return result;

        result = Signs();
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
