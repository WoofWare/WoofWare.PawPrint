using System;

// MathF.Pow is [Intrinsic] + InternalCall in CoreCLR, as Math.Pow is: it has no IL body, and the JIT
// lowers it to a call into the platform C library's `powf`. PawPrint implements it with WoofWare.CorrectlyRoundedMath instead
// (CorrectlyRounded.powSingle), rounding once, straight to float.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on. Neither glibc's `powf` nor macOS/Arm's is
// correctly rounded, so nothing below pins a last bit that is not forced: the assertions are
// results that are exactly floats, which every libm measured returns exactly; the special cases
// C17 F.10.4.4 fixes; and results that are exactly a midpoint between two floats, where only the
// pair is pinned down. PawPrint rounds such a tie to even, and glibc and macOS/Arm's libm each
// round many of them the other way. The one exception is a tie at 2^-150, half the smallest
// subnormal, from a power-of-two base: every libm measured rounds those to the even zero.
//
// The NaN cases check float.IsNaN; the bit-exact specification of NaN sign, payload and quietening
// lives in WoofWare.CorrectlyRoundedMath's tests.
//
// Every failure code below is distinct within its method.
public static class MathFPow
{
    static bool IsPositiveZero(float x) => x == 0.0f && !float.IsNegative(x);

    static bool IsNegativeZero(float x) => x == 0.0f && float.IsNegative(x);

    static int ExactPowers()
    {
        // Powers of two: log2 of the base is an integer, so there is nothing to round.
        if (MathF.Pow(2.0f, 10.0f) != 1024.0f) return 1;
        if (MathF.Pow(2.0f, 0.0f) != 1.0f) return 2;
        if (MathF.Pow(2.0f, -3.0f) != 0.125f) return 3;
        if (MathF.Pow(0.5f, 3.0f) != 0.125f) return 4;
        if (MathF.Pow(2.0f, 23.0f) != 8388608.0f) return 5;
        if (MathF.Pow(2.0f, -149.0f) != float.Epsilon) return 6;
        if (MathF.Pow(2.0f, 127.0f) != 1.70141183e38f) return 7;
        if (MathF.Pow(0.25f, 0.5f) != 0.5f) return 8;

        // Small integer powers of small integers: the exact value is a float.
        if (MathF.Pow(3.0f, 2.0f) != 9.0f) return 10;
        if (MathF.Pow(3.0f, 5.0f) != 243.0f) return 11;
        if (MathF.Pow(10.0f, 7.0f) != 10000000.0f) return 12;
        if (MathF.Pow(7.0f, 3.0f) != 343.0f) return 13;
        if (MathF.Pow(-2.0f, 3.0f) != -8.0f) return 14;
        if (MathF.Pow(-2.0f, 2.0f) != 4.0f) return 15;
        if (MathF.Pow(-3.0f, 5.0f) != -243.0f) return 16;
        if (MathF.Pow(-1.0f, 101.0f) != -1.0f) return 17;
        if (MathF.Pow(-1.0f, 100.0f) != 1.0f) return 18;
        if (MathF.Pow(4095.0f, 2.0f) != 16769025.0f) return 19;

        // Roots whose exact value is a float.
        if (MathF.Pow(9.0f, 0.5f) != 3.0f) return 20;
        if (MathF.Pow(2.25f, 0.5f) != 1.5f) return 21;
        if (MathF.Pow(16.0f, 0.5f) != 4.0f) return 22;
        if (MathF.Pow(256.0f, 0.25f) != 4.0f) return 23;
        if (MathF.Pow(4.0f, 1.5f) != 8.0f) return 24;
        if (MathF.Pow(9.0f, 2.5f) != 243.0f) return 25;
        if (MathF.Pow(81.0f, 0.75f) != 27.0f) return 26;
        if (MathF.Pow(6561.0f, 0.125f) != 3.0f) return 27;
        if (MathF.Pow(16777216.0f, 1.5f) != 68719476736.0f) return 28;

        // Overflow and underflow.
        if (!float.IsPositiveInfinity(MathF.Pow(10.0f, 39.0f))) return 30;
        if (!IsPositiveZero(MathF.Pow(10.0f, -46.0f))) return 31;
        if (!float.IsPositiveInfinity(MathF.Pow(2.0f, 128.0f))) return 32;
        if (!float.IsPositiveInfinity(MathF.Pow(float.MaxValue, 2.0f))) return 33;
        if (!float.IsNegativeInfinity(MathF.Pow(-2.0f, 129.0f))) return 34;

        return 0;
    }

    static int Midpoints()
    {
        // 4097^2 = 16785409, an odd 25-bit integer: exactly halfway between two floats.
        float a = MathF.Pow(4097.0f, 2.0f);
        if (a != 16785408.0f && a != 16785410.0f) return 1;

        // 257^3 = 16974593, as (257^2)^1.5.
        float b = MathF.Pow(66049.0f, 1.5f);
        if (b != 16974592.0f && b != 16974594.0f) return 2;

        // (3 * 2^-75)^2 = 4.5 * 2^-149, half an odd number of the smallest subnormal.
        float c = MathF.Pow(3.0f * MathF.Pow(2.0f, -75.0f), 2.0f);
        if (c != 4.0f * float.Epsilon && c != 5.0f * float.Epsilon) return 3;

        // (9 * 2^-100)^1.5 = 27 * 2^-150 = 13.5 * 2^-149.
        float d = MathF.Pow(9.0f * MathF.Pow(2.0f, -100.0f), 1.5f);
        if (d != 13.0f * float.Epsilon && d != 14.0f * float.Epsilon) return 4;

        // A power of two's tie at 2^-150 goes to the even zero, with the sign of the result.
        if (!IsPositiveZero(MathF.Pow(2.0f, -150.0f))) return 10;
        if (!IsPositiveZero(MathF.Pow(0.5f, 150.0f))) return 11;
        if (!IsPositiveZero(MathF.Pow(MathF.Pow(2.0f, -100.0f), 1.5f))) return 12;
        if (!IsPositiveZero(MathF.Pow(MathF.Pow(2.0f, 100.0f), -1.5f))) return 13;
        if (!IsPositiveZero(MathF.Pow(MathF.Pow(2.0f, -75.0f), 2.0f))) return 14;
        if (!IsNegativeZero(MathF.Pow(-MathF.Pow(2.0f, -50.0f), 3.0f))) return 15;
        if (!IsPositiveZero(MathF.Pow(-2.0f, -150.0f))) return 16;
        if (!IsNegativeZero(MathF.Pow(-0.5f, 151.0f))) return 17;

        // A negative base still has no real non-integer power, however exact its magnitude's.
        if (!float.IsNaN(MathF.Pow(-66049.0f, 1.5f))) return 20;
        if (!float.IsNaN(MathF.Pow(-4.0f, 1.5f))) return 21;
        if (!float.IsNaN(MathF.Pow(-81.0f, 0.75f))) return 22;

        return 0;
    }

    static int ZeroAndOneRules()
    {
        // Anything to the zeroth power is 1, including NaN and the infinities.
        if (MathF.Pow(float.NaN, 0.0f) != 1.0f) return 1;
        if (MathF.Pow(float.NaN, -0.0f) != 1.0f) return 2;
        if (MathF.Pow(0.0f, 0.0f) != 1.0f) return 3;
        if (MathF.Pow(float.PositiveInfinity, 0.0f) != 1.0f) return 4;
        if (MathF.Pow(-3.5f, 0.0f) != 1.0f) return 5;

        // 1 to any power is 1, including NaN and the infinities.
        if (MathF.Pow(1.0f, float.NaN) != 1.0f) return 10;
        if (MathF.Pow(1.0f, float.PositiveInfinity) != 1.0f) return 11;
        if (MathF.Pow(1.0f, float.NegativeInfinity) != 1.0f) return 12;
        if (MathF.Pow(1.0f, float.MaxValue) != 1.0f) return 13;

        // |x| = 1 with an infinite exponent is 1, not NaN.
        if (MathF.Pow(-1.0f, float.PositiveInfinity) != 1.0f) return 20;
        if (MathF.Pow(-1.0f, float.NegativeInfinity) != 1.0f) return 21;

        // Every float from 2^24 up is an even integer, and 2^24 - 1 is the largest odd one.
        if (MathF.Pow(-1.0f, 16777215.0f) != -1.0f) return 30;
        if (MathF.Pow(-1.0f, 16777216.0f) != 1.0f) return 31;
        if (MathF.Pow(-1.0f, float.MaxValue) != 1.0f) return 32;

        return 0;
    }

    static int NaNRules()
    {
        if (!float.IsNaN(MathF.Pow(float.NaN, 2.0f))) return 1;
        if (!float.IsNaN(MathF.Pow(2.0f, float.NaN))) return 2;
        if (!float.IsNaN(MathF.Pow(-1.0f, float.NaN))) return 3;
        if (!float.IsNaN(MathF.Pow(float.NaN, float.NaN))) return 4;

        if (!float.IsNaN(MathF.Pow(-2.0f, 0.5f))) return 10;
        if (!float.IsNaN(MathF.Pow(-2.0f, 1.5f))) return 11;
        if (!float.IsNaN(MathF.Pow(-0.5f, -0.5f))) return 12;
        if (!float.IsNaN(MathF.Pow(float.MinValue, 1.5f))) return 13;

        return 0;
    }

    static int SignedZeroAndInfinityRules()
    {
        // A zero or infinite base keeps its sign only for an odd integer exponent.
        if (!float.IsPositiveInfinity(MathF.Pow(0.0f, -1.0f))) return 1;
        if (!float.IsNegativeInfinity(MathF.Pow(-0.0f, -1.0f))) return 2;
        if (!float.IsPositiveInfinity(MathF.Pow(-0.0f, -2.0f))) return 3;
        if (!float.IsNegativeInfinity(MathF.Pow(-0.0f, -3.0f))) return 4;
        if (!float.IsPositiveInfinity(MathF.Pow(-0.0f, -0.5f))) return 5;
        if (!float.IsNegativeInfinity(MathF.Pow(-0.0f, -16777215.0f))) return 6;

        if (!IsPositiveZero(MathF.Pow(0.0f, 1.0f))) return 10;
        if (!IsNegativeZero(MathF.Pow(-0.0f, 1.0f))) return 11;
        if (!IsPositiveZero(MathF.Pow(-0.0f, 2.0f))) return 12;
        if (!IsNegativeZero(MathF.Pow(-0.0f, 3.0f))) return 13;
        if (!IsPositiveZero(MathF.Pow(-0.0f, 0.5f))) return 14;
        if (!IsPositiveZero(MathF.Pow(-0.0f, 16777216.0f))) return 15;

        if (!float.IsPositiveInfinity(MathF.Pow(float.PositiveInfinity, 1.0f))) return 20;
        if (!IsPositiveZero(MathF.Pow(float.PositiveInfinity, -1.0f))) return 21;
        if (!float.IsNegativeInfinity(MathF.Pow(float.NegativeInfinity, 3.0f))) return 22;
        if (!float.IsPositiveInfinity(MathF.Pow(float.NegativeInfinity, 2.0f))) return 23;
        if (!float.IsPositiveInfinity(MathF.Pow(float.NegativeInfinity, 0.5f))) return 24;
        if (!IsNegativeZero(MathF.Pow(float.NegativeInfinity, -1.0f))) return 25;
        if (!IsPositiveZero(MathF.Pow(float.NegativeInfinity, -2.0f))) return 26;

        // Infinite exponents.
        if (!IsPositiveZero(MathF.Pow(0.5f, float.PositiveInfinity))) return 30;
        if (!float.IsPositiveInfinity(MathF.Pow(0.5f, float.NegativeInfinity))) return 31;
        if (!float.IsPositiveInfinity(MathF.Pow(2.0f, float.PositiveInfinity))) return 32;
        if (!IsPositiveZero(MathF.Pow(2.0f, float.NegativeInfinity))) return 33;
        if (!IsPositiveZero(MathF.Pow(-0.5f, float.PositiveInfinity))) return 34;
        if (!float.IsPositiveInfinity(MathF.Pow(-2.0f, float.PositiveInfinity))) return 35;
        if (!IsPositiveZero(MathF.Pow(MathF.BitDecrement(1.0f), float.PositiveInfinity))) return 36;
        if (!float.IsPositiveInfinity(MathF.Pow(MathF.BitIncrement(1.0f), float.PositiveInfinity))) return 37;

        return 0;
    }

    static int AgreesWithTheDoubleFunction()
    {
        // Away from the exact cases, both runtimes are within an ulp or two of the true value, and so
        // is the double function narrowed: compare with a slack far wider than either.
        float[] bases = { 1e-30f, 0.1f, 0.5f, 0.999f, 1.001f, 1.5f, 2.718281828f, 3.0f, 10.0f, 1e10f };
        float[] exponents = { -7.25f, -2.0f, -0.5f, 0.1f, 0.333333343f, 1.0f, 2.5f, 3.7f };
        foreach (float x in bases)
        {
            foreach (float y in exponents)
            {
                double expected = Math.Pow(x, y);
                if (expected == 0.0 || double.IsInfinity(expected) || Math.Abs(expected) < 1e-37 || Math.Abs(expected) > 1e37)
                {
                    continue;
                }

                float actual = MathF.Pow(x, y);
                double relative = Math.Abs(actual - expected) / Math.Abs(expected);
                if (!(relative <= 1e-6)) return 1;
            }
        }

        return 0;
    }

    public static int Main(string[] args)
    {
        // Each method's codes stay under 40, and every exit code under 256, which is all a process exit status keeps.
        int result;

        result = ExactPowers();
        if (result != 0) return result;

        result = Midpoints();
        if (result != 0) return 40 + result;

        result = ZeroAndOneRules();
        if (result != 0) return 80 + result;

        result = NaNRules();
        if (result != 0) return 120 + result;

        result = SignedZeroAndInfinityRules();
        if (result != 0) return 160 + result;

        result = AgreesWithTheDoubleFunction();
        if (result != 0) return 200 + result;

        return 0;
    }
}
