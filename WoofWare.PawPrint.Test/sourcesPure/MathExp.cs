using System;

// Math.Exp(double) is [Intrinsic] + InternalCall in CoreCLR: it has no IL body, and the JIT lowers
// it to a call into the platform C library's `exp`. PawPrint implements it with WoofWare.CorrectlyRoundedMath instead
// (CorrectlyRounded.exp), so that a replay cannot depend on which libm the recording machine had.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on. `exp` is not correctly rounded by mainstream
// libms, so nothing below pins a last bit that is not forced: the assertions are the special cases
// C17 F.10.3.1 fixes exactly, overflow and underflow well clear of their thresholds, arguments whose
// exponential lies so close to a double that any implementation within an ulp of the truth rounds
// to it, and identities that hold of the real exponential and so must hold of any faithful
// approximation to within a slack far wider than an ulp.
//
// The NaN case checks double.IsNaN; the bit-exact specification of NaN sign, payload and
// quietening lives in WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs
// fails it rather than passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128. A process exit code is eight bits, so a
// code of 256 would reach the harness as 0 and a wrong answer would read as success; and codes from
// 128 up are indistinguishable from the 128+signo of a guest that died on a signal.
public static class MathExp
{
    const double Ln2 = 0.69314718055994530942;

    static int SpecialCases()
    {
        // C17 F.10.3.1: exp(±0) = 1, exp(-infinity) = +0, exp(+infinity) = +infinity.
        if (Math.Exp(0.0) != 1.0) return 1;
        if (Math.Exp(-0.0) != 1.0) return 2;
        if (Math.Exp(double.NegativeInfinity) != 0.0) return 3;
        if (double.IsNegative(Math.Exp(double.NegativeInfinity))) return 4;
        if (!double.IsPositiveInfinity(Math.Exp(double.PositiveInfinity))) return 5;

        // NaN propagates. Which NaN is deliberately not asserted; see the file comment.
        if (!double.IsNaN(Math.Exp(double.NaN))) return 6;

        return 0;
    }

    static int OverflowAndUnderflow()
    {
        // exp overflows above ln(DBL_MAX) ≈ 709.78; 709 is finite and 710 is not.
        double nearTop = Math.Exp(709.0);
        if (!double.IsFinite(nearTop) || !(nearTop >= 8.2e307)) return 10;
        if (!double.IsPositiveInfinity(Math.Exp(710.0))) return 11;
        if (!double.IsPositiveInfinity(Math.Exp(double.MaxValue))) return 12;

        // Subnormal results: exp(-740) ≈ 4.2e-322 is below the smallest normal and above zero.
        double subnormal = Math.Exp(-740.0);
        if (!(subnormal > 0.0) || !(subnormal < 2.2250738585072014E-308)) return 13;

        // exp(-745) ≈ 2.8e-324 lies between half the smallest subnormal (2.47e-324) and the smallest
        // subnormal itself (4.94e-324), more than a tenth of the way from the midpoint, so it rounds
        // to the smallest subnormal; exp(-746) ≈ 1.03e-324 rounds to zero, a positive one.
        if (Math.Exp(-745.0) != double.Epsilon) return 14;
        if (Math.Exp(-746.0) != 0.0) return 15;
        if (double.IsNegative(Math.Exp(-746.0))) return 16;
        if (Math.Exp(double.MinValue) != 0.0) return 17;
        if (double.IsNegative(Math.Exp(double.MinValue))) return 18;

        return 0;
    }

    static int NextToZero()
    {
        // exp(x) = 1 + x + x^2/2 + ..., which for |x| below 2^-54 is nearer 1 than either neighbour
        // of 1, so every faithful implementation returns 1 exactly.
        if (Math.Exp(1e-20) != 1.0) return 20;
        if (Math.Exp(-1e-20) != 1.0) return 21;
        if (Math.Exp(double.Epsilon) != 1.0) return 22;
        if (Math.Exp(-double.Epsilon) != 1.0) return 23;

        // exp(2^-40) = 1 + 2^-40 + 2^-81 + ..., within 2^-80 of the double 1 + 2^-40.
        double small = Math.ScaleB(1.0, -40);
        if (Math.Exp(small) != 1.0 + small) return 24;

        return 0;
    }

    static int PowersOfTwo()
    {
        // exp(k ln 2) = 2^k; the double nearest k ln 2 is off by under half its ulp, which moves the
        // exponential by a relative 2^-45 or less over this range.
        for (int k = -1000; k <= 1000; k += 50)
        {
            double expected = Math.ScaleB(1.0, k);
            double actual = Math.Exp(k * Ln2);
            if (!(Math.Abs(actual / expected - 1.0) <= 1e-12)) return 30;
        }

        return 0;
    }

    static int Identities()
    {
        double[] values = { -20.5, -3.0, -1.0, -0.25, 0.1, 0.5, 1.0, 2.0, 7.5, 30.0 };

        for (int i = 0; i < values.Length; i++)
        {
            double a = values[i];

            // exp(a) exp(-a) = 1.
            if (!(Math.Abs(Math.Exp(a) * Math.Exp(-a) - 1.0) <= 1e-14)) return 40;

            // exp(log(y)) = y, tying `Math.Exp` to `Math.Log`.
            double y = Math.Abs(a) + 0.5;
            if (!(Math.Abs(Math.Exp(Math.Log(y)) / y - 1.0) <= 1e-14)) return 41;

            for (int j = 0; j < values.Length; j++)
            {
                double b = values[j];

                // exp(a + b) = exp(a) exp(b).
                double lhs = Math.Exp(a + b);
                double rhs = Math.Exp(a) * Math.Exp(b);
                if (!(Math.Abs(lhs / rhs - 1.0) <= 1e-13)) return 42;
            }
        }

        // e itself, and the identity exp(1)^2 = exp(2).
        if (!(Math.Abs(Math.Exp(1.0) - 2.718281828459045) <= 1e-15)) return 43;
        if (!(Math.Abs(Math.Exp(1.0) * Math.Exp(1.0) / Math.Exp(2.0) - 1.0) <= 1e-15)) return 44;

        return 0;
    }

    static int StrictlyIncreasing()
    {
        // Spaced far enough apart that a one-ulp disagreement between implementations cannot reorder
        // adjacent samples.
        double previous = -1.0;

        for (int i = -64; i <= 64; i++)
        {
            double value = Math.Exp(i * 0.375);
            if (!(value > previous)) return 50;
            previous = value;
        }

        return 0;
    }

    public static int Main(string[] args)
    {
        int result;

        result = SpecialCases();
        if (result != 0) return result;

        result = OverflowAndUnderflow();
        if (result != 0) return result;

        result = NextToZero();
        if (result != 0) return result;

        result = PowersOfTwo();
        if (result != 0) return result;

        result = Identities();
        if (result != 0) return result;

        result = StrictlyIncreasing();
        if (result != 0) return result;

        return 0;
    }
}
