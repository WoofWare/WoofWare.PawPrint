using System;

// Math.SinCos(double) has an IL body of its own: unless the JIT can see its argument is a constant, it calls a private
// InternalCall, SinCos(double, double*, double*), which stores the platform C library's `sincos` through the two
// pointers. PawPrint implements that InternalCall with WoofWare.CorrectlyRoundedMath (CorrectlyRounded.sinCos), as exactly the sine and cosine
// Math.Sin and Math.Cos give.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so it may only assert
// things *both* must agree on. A C library's `sincos` need not agree bit for bit with its own `sin` and `cos`: macOS's
// sine differs from its `sin` by an ulp on some arguments below 1. So the comparisons with Math.Sin and Math.Cos allow
// a slack of a few ulps, and nothing below pins a last bit that is not forced: the exact assertions are the special
// cases IEEE 754-2019 clause 9.2.1 and C17 F.10.1 fix, and arguments so small that the sine is the argument and the
// cosine is 1 under any implementation within an ulp of the truth.
//
// The NaN cases check double.IsNaN and never the bits; the bit-exact specification of PawPrint's own answer, NaN
// payloads included, lives in WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs fails it rather than
// passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128.
public static class MathSinCos
{
    // Every regime of the range reduction: below a quarter turn, a few turns, and magnitudes at which only a
    // multi-hundred-bit value of pi can reduce the argument.
    static readonly double[] Arguments =
    {
        1e-8, 0.25, 0.5, 1.0, 1.5, 2.0, 3.0, 3.5, 6.0, 7.0, 11.0, 123.456, 12345.6789, 1e8, 1e15, 1e20, 1e100,
        1e300, double.MaxValue,
    };

    static int SpecialCases()
    {
        // Clause 9.2.1 fixes sin(±0) as ±0, sign included; C17 F.10.1.5 fixes cos(±0) as 1.
        var (s, c) = Math.SinCos(0.0);
        if (s != 0.0 || double.IsNegative(s)) return 1;
        if (c != 1.0) return 2;

        (s, c) = Math.SinCos(-0.0);
        if (s != 0.0 || !double.IsNegative(s)) return 3;
        if (c != 1.0) return 4;

        // An infinite argument names no point on the circle: a domain error, for both.
        (s, c) = Math.SinCos(double.PositiveInfinity);
        if (!double.IsNaN(s) || !double.IsNaN(c)) return 5;

        (s, c) = Math.SinCos(double.NegativeInfinity);
        if (!double.IsNaN(s) || !double.IsNaN(c)) return 6;

        // A NaN propagates to both. Which NaN is deliberately not asserted; see the file comment.
        (s, c) = Math.SinCos(double.NaN);
        if (!double.IsNaN(s) || !double.IsNaN(c)) return 7;

        return 0;
    }

    static int TinyArguments()
    {
        // x - sin x is under x^3 / 6 and 1 - cos x under x^2 / 2: for these the first is under 2^-80 of x and the
        // second under 2^-80, vanishing fractions of an ulp of x and of 1, so an implementation would have to be off
        // by nearly half an ulp to answer anything but (x, 1).
        double[] tiny = { double.Epsilon, 1e-300, 1e-100, 1e-30 };

        for (int i = 0; i < tiny.Length; i++)
        {
            var (s, c) = Math.SinCos(tiny[i]);
            if (s != tiny[i] || c != 1.0) return 10 + i;

            (s, c) = Math.SinCos(-tiny[i]);
            if (s != -tiny[i] || c != 1.0) return 20 + i;
        }

        return 0;
    }

    static int AgreesWithSinAndCos()
    {
        // Each half of the pair is the same function as Math.Sin or Math.Cos, so within an ulp or two of it; a slack of
        // 2^-50 of the larger of the value and 2^-30 allows a few ulps of either, and nothing near the gross error of a
        // swapped pair, a dropped sign or a value stored through the wrong pointer.
        for (int i = 0; i < Arguments.Length; i++)
        {
            double x = Arguments[i];
            var (s, c) = Math.SinCos(x);
            double sine = Math.Sin(x);
            double cosine = Math.Cos(x);

            if (!(Math.Abs(s - sine) <= Math.ScaleB(Math.Max(Math.Abs(sine), Math.ScaleB(1.0, -30)), -50))) return 30 + i;
            if (!(Math.Abs(c - cosine) <= Math.ScaleB(Math.Max(Math.Abs(cosine), Math.ScaleB(1.0, -30)), -50))) return 50 + i;
        }

        return 0;
    }

    static int ParityAndRange()
    {
        // Clause 9.2 requires the sine to be odd and the cosine even, bit for bit, under roundTiesToEven.
        for (int i = 0; i < Arguments.Length; i++)
        {
            double x = Arguments[i];
            var (s, c) = Math.SinCos(x);
            var (negatedS, negatedC) = Math.SinCos(-x);

            if (!(s >= -1.0 && s <= 1.0 && c >= -1.0 && c <= 1.0)) return 70;
            if (BitConverter.DoubleToInt64Bits(negatedS) != BitConverter.DoubleToInt64Bits(-s)) return 71;
            if (BitConverter.DoubleToInt64Bits(negatedC) != BitConverter.DoubleToInt64Bits(c)) return 72;
        }

        return 0;
    }

    static int PythagoreanIdentity()
    {
        for (int i = 0; i < Arguments.Length; i++)
        {
            var (s, c) = Math.SinCos(Arguments[i]);
            if (!(Math.Abs(s * s + c * c - 1.0) <= 1e-12)) return 80;
        }

        return 0;
    }

    static int KnownValues()
    {
        // Math.PI / 2 falls short of pi/2 by about 6.1e-17, which is its cosine; its sine is within 2^-110 of 1.
        var (s, c) = Math.SinCos(Math.PI / 2.0);
        if (s != 1.0) return 90;
        if (!(Math.Abs(c / 6.123233995736766e-17 - 1.0) <= 1e-12)) return 91;

        // Math.PI falls short of pi by about 1.22e-16, which is its sine; its cosine is within 2^-105 of -1.
        (s, c) = Math.SinCos(Math.PI);
        if (!(Math.Abs(s / 1.2246467991473532e-16 - 1.0) <= 1e-12)) return 92;
        if (c != -1.0) return 93;

        // A literal argument, which real .NET's JIT may answer through Math.Sin and Math.Cos rather than the
        // InternalCall; either way the answer is near the truth.
        (s, c) = Math.SinCos(0.5);
        if (!(Math.Abs(s - 0.479425538604203) <= 1e-15)) return 94;
        if (!(Math.Abs(c - 0.8775825618903728) <= 1e-15)) return 95;

        return 0;
    }

    public static int Main(string[] args)
    {
        int result;

        result = SpecialCases();
        if (result != 0) return result;

        result = TinyArguments();
        if (result != 0) return result;

        result = AgreesWithSinAndCos();
        if (result != 0) return result;

        result = ParityAndRange();
        if (result != 0) return result;

        result = PythagoreanIdentity();
        if (result != 0) return result;

        result = KnownValues();
        if (result != 0) return result;

        return 0;
    }
}
