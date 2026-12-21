using System;

// MathF.Exp(float) is [Intrinsic] + InternalCall in CoreCLR, as Math.Exp(double) is: it has no IL
// body, and the JIT lowers it to a call into the platform C library's `expf`. PawPrint implements it
// with WoofWare.CorrectlyRoundedMath instead (CorrectlyRounded.expSingle), rounding once, straight to float.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on. glibc's `expf` is not correctly rounded, so
// nothing below pins a last bit that is not forced: the assertions are the special cases C17
// F.10.3.1 fixes exactly, overflow and underflow well clear of their thresholds, arguments whose
// exponential lies so close to a float that any implementation within an ulp of the truth rounds to
// it, and identities that hold to within a slack far wider than an ulp.
//
// The NaN case checks float.IsNaN; the bit-exact specification of NaN sign, payload and quietening
// lives in WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs
// fails it rather than passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128.
public static class MathFExp
{
    const float Ln2 = 0.693147180559945f;

    static int SpecialCases()
    {
        // C17 F.10.3.1: exp(±0) = 1, exp(-infinity) = +0, exp(+infinity) = +infinity.
        if (MathF.Exp(0.0f) != 1.0f) return 1;
        if (MathF.Exp(-0.0f) != 1.0f) return 2;
        if (MathF.Exp(float.NegativeInfinity) != 0.0f) return 3;
        if (float.IsNegative(MathF.Exp(float.NegativeInfinity))) return 4;
        if (!float.IsPositiveInfinity(MathF.Exp(float.PositiveInfinity))) return 5;

        // NaN propagates. Which NaN is deliberately not asserted; see the file comment.
        if (!float.IsNaN(MathF.Exp(float.NaN))) return 6;

        return 0;
    }

    static int OverflowAndUnderflow()
    {
        // expf overflows above ln(FLT_MAX) ≈ 88.72; 88 is finite and 89 is not.
        float nearTop = MathF.Exp(88.0f);
        if (!float.IsFinite(nearTop) || !(nearTop >= 1.6e38f)) return 10;
        if (!float.IsPositiveInfinity(MathF.Exp(89.0f))) return 11;
        if (!float.IsPositiveInfinity(MathF.Exp(float.MaxValue))) return 12;

        // Subnormal results: exp(-100) ≈ 3.7e-44 is below the smallest normal and above zero.
        float subnormal = MathF.Exp(-100.0f);
        if (!(subnormal > 0.0f) || !(subnormal < 1.17549435E-38f)) return 13;

        // exp(-103.5) ≈ 1.1e-45 lies between half the smallest subnormal (0.7e-45) and the smallest
        // subnormal itself (1.4e-45), well clear of the midpoint, so it rounds to the smallest
        // subnormal; exp(-104.5) ≈ 4.1e-46 is below the midpoint and rounds to a positive zero.
        if (MathF.Exp(-103.5f) != float.Epsilon) return 14;
        if (MathF.Exp(-104.5f) != 0.0f) return 15;
        if (float.IsNegative(MathF.Exp(-104.5f))) return 16;
        if (MathF.Exp(float.MinValue) != 0.0f) return 17;
        if (float.IsNegative(MathF.Exp(float.MinValue))) return 18;

        return 0;
    }

    static int NextToZero()
    {
        // For |x| below 2^-25, exp(x) is nearer 1 than either neighbour of 1.
        if (MathF.Exp(1e-10f) != 1.0f) return 20;
        if (MathF.Exp(-1e-10f) != 1.0f) return 21;
        if (MathF.Exp(float.Epsilon) != 1.0f) return 22;
        if (MathF.Exp(-float.Epsilon) != 1.0f) return 23;

        // exp(2^-12) = 1 + 2^-12 + 2^-25 + ..., about a quarter of an ulp above the float 1 + 2^-12, so
        // any implementation within three quarters of an ulp of the truth returns that float.
        float small = MathF.ScaleB(1.0f, -12);
        if (MathF.Exp(small) != 1.0f + small) return 24;

        return 0;
    }

    static int PowersOfTwo()
    {
        // exp(k ln 2) = 2^k, to within a few float ulps of relative error.
        for (int k = -120; k <= 120; k += 10)
        {
            float expected = MathF.ScaleB(1.0f, k);
            float actual = MathF.Exp(k * Ln2);
            if (!(MathF.Abs(actual / expected - 1.0f) <= 1e-4f)) return 30;
        }

        return 0;
    }

    static int Identities()
    {
        float[] values = { -20.5f, -3.0f, -1.0f, -0.25f, 0.1f, 0.5f, 1.0f, 2.0f, 7.5f, 30.0f };

        for (int i = 0; i < values.Length; i++)
        {
            float a = values[i];

            if (!(MathF.Abs(MathF.Exp(a) * MathF.Exp(-a) - 1.0f) <= 1e-6f)) return 40;

            for (int j = 0; j < values.Length; j++)
            {
                float b = values[j];
                float lhs = MathF.Exp(a + b);
                float rhs = MathF.Exp(a) * MathF.Exp(b);
                if (!(MathF.Abs(lhs / rhs - 1.0f) <= 1e-5f)) return 41;
            }

            // The float function agrees with the double one to within a float's precision.
            double wide = Math.Exp(a);
            if (!(Math.Abs(MathF.Exp(a) / wide - 1.0) <= 1e-7)) return 42;
        }

        if (!(MathF.Abs(MathF.Exp(1.0f) - 2.7182817f) <= 1e-6f)) return 43;

        return 0;
    }

    static int StrictlyIncreasing()
    {
        float previous = -1.0f;

        for (int i = -64; i <= 64; i++)
        {
            float value = MathF.Exp(i * 0.375f);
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
