using System;

// Math.FusedMultiplyAdd(double, double, double) is [Intrinsic] + InternalCall in CoreCLR: it has no IL body, and
// the JIT expands it to Arm's `fmadd` or, with AVX2, x86's `vfmadd`, and otherwise calls the platform C library's
// `fma`. PawPrint implements it in-tree instead (DeterministicMath.fusedMultiplyAdd).
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so it may only
// assert things *both* must agree on -- and, as for Math.Sqrt, that is nearly everything: IEEE 754-2019 clause
// 5.4.1 requires fusedMultiplyAdd to be computed exactly and rounded once, so every finite result below is pinned
// exactly, the signs of zeros included, which clause 6.3 fixes.
//
// What is left open is a NaN result's sign and payload: the NaN an invalid product generates is the negative quiet
// NaN on x86 and the positive one on Arm, and an infinite times a zero plus a quiet NaN gives that NaN on x86 and
// Arm's own on Arm. So the NaN cases check double.IsNaN and never the bits; the bit-exact specification of
// PawPrint's own answer lives in TestDeterministicMath.fs.
//
// Every failure code below is distinct and stays under 128. A process exit code is eight bits, so a code of 256
// would reach the harness as 0 and a wrong answer would read as success; and codes from 128 up are
// indistinguishable from the 128+signo of a guest that died on a signal.
public static class MathFusedMultiplyAdd
{
    static bool IsPositiveZero(double d) => d == 0.0 && !double.IsNegative(d);
    static bool IsNegativeZero(double d) => d == 0.0 && double.IsNegative(d);
    static bool SameBits(double a, double b) => BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b);

    static int SignedZeros()
    {
        // An exact zero sum is -0 only when both terms are zeros of negative sign.
        if (!IsPositiveZero(Math.FusedMultiplyAdd(0.0, 1.0, 0.0))) return 1;
        if (!IsNegativeZero(Math.FusedMultiplyAdd(-0.0, 1.0, -0.0))) return 2;
        if (!IsNegativeZero(Math.FusedMultiplyAdd(0.0, -1.0, -0.0))) return 3;
        if (!IsPositiveZero(Math.FusedMultiplyAdd(-0.0, -1.0, -0.0))) return 4;
        if (!IsPositiveZero(Math.FusedMultiplyAdd(0.0, 1.0, -0.0))) return 5;
        if (!IsNegativeZero(Math.FusedMultiplyAdd(1.0, -0.0, -0.0))) return 14;
        if (!IsNegativeZero(Math.FusedMultiplyAdd(-double.MaxValue, 0.0, -0.0))) return 15;
        // A product that cancels the addend exactly gives +0, whatever the signs.
        if (!IsPositiveZero(Math.FusedMultiplyAdd(1.0, 1.0, -1.0))) return 6;
        if (!IsPositiveZero(Math.FusedMultiplyAdd(-3.0, -5.0, -15.0))) return 7;
        // A tiny product rounds to a zero only at the end, keeping its own sign.
        double tiny = Math.ScaleB(1.0, -600);
        if (!IsPositiveZero(Math.FusedMultiplyAdd(tiny, tiny, -0.0))) return 8;
        if (!IsNegativeZero(Math.FusedMultiplyAdd(-tiny, tiny, 0.0))) return 9;
        if (!SameBits(Math.FusedMultiplyAdd(tiny, tiny, -double.Epsilon), -double.Epsilon)) return 10;
        // 2^-1075, half the smallest subnormal, is a tie that goes to the even zero; three quarters of it goes up.
        if (!IsPositiveZero(Math.FusedMultiplyAdd(Math.ScaleB(1.0, -538), Math.ScaleB(1.0, -537), 0.0))) return 11;
        if (!IsNegativeZero(Math.FusedMultiplyAdd(-Math.ScaleB(1.0, -538), Math.ScaleB(1.0, -537), 0.0))) return 12;
        if (Math.FusedMultiplyAdd(Math.ScaleB(1.5, -538), Math.ScaleB(1.0, -537), 0.0) != double.Epsilon) return 13;
        return 0;
    }

    static int RoundsOnce()
    {
        // 0.1 * 10 is 1 + 2^-54 exactly; rounding the product first would lose it.
        if (Math.FusedMultiplyAdd(0.1, 10.0, -1.0) != Math.ScaleB(1.0, -54)) return 20;
        // x * y - round(x * y) is the product's rounding error, exactly: (1 + 2^-30)^2 = 1 + 2^-29 + 2^-60.
        double x = 1.0 + Math.ScaleB(1.0, -30);
        if (Math.FusedMultiplyAdd(x, x, -(x * x)) != Math.ScaleB(1.0, -60)) return 21;
        // (1 + 2^-26)(1 + 2^-27) = 1 + 2^-26 + 2^-27 + 2^-53, a midpoint whose lower neighbour is even, which a tiny
        // addend decides either way.
        double a = 1.0 + Math.ScaleB(1.0, -26), b = 1.0 + Math.ScaleB(1.0, -27);
        double low = 1.0 + Math.ScaleB(3.0, -27);
        if (Math.FusedMultiplyAdd(a, b, 0.0) != low) return 22;
        if (Math.FusedMultiplyAdd(a, b, Math.ScaleB(1.0, -200)) != Math.BitIncrement(low)) return 23;
        if (Math.FusedMultiplyAdd(a, b, -Math.ScaleB(1.0, -200)) != low) return 24;
        if (Math.FusedMultiplyAdd(a, b, double.Epsilon) != Math.BitIncrement(low)) return 25;
        // (1 + 3 * 2^-27)(1 + 2^-26) = 1 + 5 * 2^-27 + 2^-52 + 2^-53, a midpoint whose lower neighbour is odd: the tie
        // goes up, and a tiny negative addend takes it down.
        double c = 1.0 + Math.ScaleB(3.0, -27), d = 1.0 + Math.ScaleB(1.0, -26);
        double oddLow = 1.0 + Math.ScaleB(5.0, -27) + Math.ScaleB(1.0, -52);
        if (Math.FusedMultiplyAdd(c, d, 0.0) != Math.BitIncrement(oddLow)) return 26;
        if (Math.FusedMultiplyAdd(c, d, -double.Epsilon) != oddLow) return 27;
        return 0;
    }

    static int Overflow()
    {
        if (Math.FusedMultiplyAdd(double.MaxValue, 2.0, -double.MaxValue) != double.MaxValue) return 30;
        if (!double.IsPositiveInfinity(Math.FusedMultiplyAdd(double.MaxValue, 2.0, 0.0))) return 31;
        // The largest double plus half an ulp of it is a midpoint whose upper neighbour, 2^1024, is infinity.
        double half = Math.ScaleB(1.0, 970);
        if (!double.IsPositiveInfinity(Math.FusedMultiplyAdd(double.MaxValue, 1.0, half))) return 32;
        if (Math.FusedMultiplyAdd(double.MaxValue, 1.0, Math.BitDecrement(half)) != double.MaxValue) return 33;
        if (!double.IsNegativeInfinity(Math.FusedMultiplyAdd(-double.MaxValue, 1.0, -half))) return 34;
        return 0;
    }

    static int Infinities()
    {
        if (!double.IsPositiveInfinity(Math.FusedMultiplyAdd(double.PositiveInfinity, 1.0, 1.0))) return 40;
        if (!double.IsPositiveInfinity(Math.FusedMultiplyAdd(double.NegativeInfinity, -2.0, 5.0))) return 41;
        if (!double.IsNegativeInfinity(Math.FusedMultiplyAdd(1.0, 1.0, double.NegativeInfinity))) return 42;
        if (!double.IsNegativeInfinity(Math.FusedMultiplyAdd(double.MaxValue, double.MaxValue, double.NegativeInfinity))) return 43;
        if (!double.IsNegativeInfinity(Math.FusedMultiplyAdd(double.PositiveInfinity, -1.0, double.NegativeInfinity))) return 44;

        // C17 F.10.10.1: an infinite times a zero, or an exact infinity plus the opposite one, is invalid.
        if (!double.IsNaN(Math.FusedMultiplyAdd(0.0, double.PositiveInfinity, 1.0))) return 45;
        if (!double.IsNaN(Math.FusedMultiplyAdd(double.PositiveInfinity, -0.0, double.NaN))) return 46;
        if (!double.IsNaN(Math.FusedMultiplyAdd(double.PositiveInfinity, 1.0, double.NegativeInfinity))) return 47;
        if (!double.IsNaN(Math.FusedMultiplyAdd(double.NaN, 1.0, 1.0))) return 48;
        if (!double.IsNaN(Math.FusedMultiplyAdd(1.0, 1.0, double.NaN))) return 49;
        return 0;
    }

    static int Symmetries()
    {
        double[] values = { double.Epsilon, 1e-310, 1e-200, 1e-20, 0.1, 1.0 / 3.0, 1.0, 1.5, 2.0, Math.PI, 1e20, 1e200 };

        for (int i = 0; i < values.Length; i++)
        {
            for (int j = 0; j < values.Length; j++)
            {
                for (int k = 0; k < values.Length; k++)
                {
                    double x = values[i], y = values[j], z = values[k];
                    double r = Math.FusedMultiplyAdd(x, y, z);
                    if (!SameBits(Math.FusedMultiplyAdd(y, x, z), r)) return 60;
                    if (!SameBits(Math.FusedMultiplyAdd(-x, y, -z), -r)) return 61;
                    if (!SameBits(Math.FusedMultiplyAdd(x, -y, -z), -r)) return 62;
                    // Every value here is positive, so the exact sum lies strictly above the product and z alike.
                    if (!(r >= z)) return 63;
                }
            }
        }

        return 0;
    }

    public static int Main(string[] args)
    {
        int result;

        result = SignedZeros();
        if (result != 0) return result;

        result = RoundsOnce();
        if (result != 0) return result;

        result = Overflow();
        if (result != 0) return result;

        result = Infinities();
        if (result != 0) return result;

        result = Symmetries();
        if (result != 0) return result;

        return 0;
    }
}
