using System;

// Math.Cbrt(double) is [Intrinsic] + InternalCall in CoreCLR: it has no IL body, and the JIT lowers
// it to a call into the platform C library's `cbrt`. PawPrint implements it with WoofWare.CorrectlyRoundedMath instead
// (CorrectlyRounded.cbrt), so that a replay cannot depend on which libm the recording machine had.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on. `cbrt` is not correctly rounded by every libm:
// glibc's is up to three ulps out, and misses even exact cubes, returning 3.0000000000000004 for
// cbrt(27). So most checks below allow a slack far wider than an ulp. The exceptions are the special
// cases C17 F.10.4.1 fixes exactly (cbrt(±0) = ±0 and cbrt(±infinity) = ±infinity) and oddness,
// which IEEE 754-2019 clause 9.2 requires of an odd function under roundTiesToEven.
//
// The NaN case checks double.IsNaN and never the bits; the bit-exact specification of PawPrint's
// own answer lives in WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs
// fails it rather than passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128. A process exit code is eight bits, so a
// code of 256 would reach the harness as 0 and a wrong answer would read as success; and codes from
// 128 up are indistinguishable from the 128+signo of a guest that died on a signal.
public static class MathCbrt
{
    static readonly double[] Arguments =
    {
        double.Epsilon, 1e-310, 1e-300, 1e-30, 1e-8, 0.001, 0.1, 0.5, 1.0, 2.0, 3.0, 10.0, 27.0, 1000.0, 1e30,
        1e300, double.MaxValue,
    };

    static int SpecialCases()
    {
        // C17 F.10.4.1: cbrt(±0) is ±0, and the sign of each zero is specified.
        if (Math.Cbrt(0.0) != 0.0) return 1;
        if (double.IsNegative(Math.Cbrt(0.0))) return 2;
        if (Math.Cbrt(-0.0) != 0.0) return 3;
        if (!double.IsNegative(Math.Cbrt(-0.0))) return 4;

        // cbrt(±infinity) is ±infinity, and NaN propagates.
        if (!double.IsPositiveInfinity(Math.Cbrt(double.PositiveInfinity))) return 5;
        if (!double.IsNegativeInfinity(Math.Cbrt(double.NegativeInfinity))) return 6;
        if (!double.IsNaN(Math.Cbrt(double.NaN))) return 7;

        return 0;
    }

    static int Odd()
    {
        // IEEE 754-2019 clause 9.2: an odd function is computed oddly, bit for bit, under roundTiesToEven.
        for (int i = 0; i < Arguments.Length; i++)
        {
            double x = Arguments[i];
            if (BitConverter.DoubleToInt64Bits(Math.Cbrt(-x)) != BitConverter.DoubleToInt64Bits(-Math.Cbrt(x)))
                return 10 + i;
        }

        return 0;
    }

    static int Cubes()
    {
        // cbrt(n^3) = n for the integers, and for them scaled by 2^-600 and 2^600, where the cube is exact.
        // Within four ulps of n, an ulp of a double being at most 2^-52 of it.
        for (int n = 1; n <= 100; n++)
        {
            for (int k = -600; k <= 600; k += 600)
            {
                double root = Math.ScaleB((double)n, k / 3);
                double cube = Math.ScaleB((double)n * n * n, k);
                if (!(Math.Abs(Math.Cbrt(cube) - root) <= 9e-16 * root)) return 30;
                if (!(Math.Abs(Math.Cbrt(-cube) + root) <= 9e-16 * root)) return 31;
            }
        }

        return 0;
    }

    static int Inverts()
    {
        // cbrt(x)^3 = x, to three ulps of the root tripled and the two roundings of the cubing, all under 2.2e-15 of x.
        for (int i = 0; i < Arguments.Length; i++)
        {
            double x = Arguments[i];

            // The cube of the root of the largest double may round past it, and below 2^-1022 / 2^-104 the cubing
            // runs into the subnormals.
            if (x > 1e300 || x < 1e-290) continue;

            double r = Math.Cbrt(x);
            if (!(Math.Abs(r * r * r - x) <= 4e-15 * x)) return 40 + i;
        }

        // At the ends of the range the root is checked against a power of two instead: 2^-1074 = (2^-358)^3, and
        // the largest double is just under 2^1024 = (2^341 cbrt 2)^3, with cbrt 2 = 1.25992104989487316...
        if (!(Math.Abs(Math.Cbrt(double.Epsilon) - Math.ScaleB(1.0, -358)) <= 9e-16 * Math.ScaleB(1.0, -358))) return 60;
        double top = Math.ScaleB(1.2599210498948732, 341);
        if (!(Math.Abs(Math.Cbrt(double.MaxValue) - top) <= 2e-15 * top)) return 61;

        return 0;
    }

    static int Increasing()
    {
        double previous = double.NegativeInfinity;

        for (int i = -40; i <= 40; i++)
        {
            double value = Math.Cbrt(i * 1.7);
            if (!(value > previous)) return 70;
            previous = value;
        }

        return 0;
    }

    public static int Main(string[] args)
    {
        int result;

        result = SpecialCases();
        if (result != 0) return result;

        result = Odd();
        if (result != 0) return result;

        result = Cubes();
        if (result != 0) return result;

        result = Inverts();
        if (result != 0) return result;

        result = Increasing();
        if (result != 0) return result;

        return 0;
    }
}
