using System;

// MathF.FusedMultiplyAdd(float, float, float) is [Intrinsic] + InternalCall in CoreCLR, as the double overload is:
// the JIT expands it to Arm's `fmadd` or, with AVX2, x86's `vfmadd`, and otherwise calls the C library's `fmaf`.
// PawPrint implements it in-tree instead (DeterministicMath.fusedMultiplyAddSingle), rounding once, straight to
// float.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so it may only
// assert things *both* must agree on. IEEE 754-2019 clause 5.4.1 requires fusedMultiplyAdd to be computed exactly
// and rounded once, so every finite result below is pinned exactly, the signs of zeros included (clause 6.3), and
// so is one where rounding the double fused multiply-add to float would round twice and land a ulp away.
//
// A NaN result's sign and payload are left open, as in MathFusedMultiplyAdd.cs, so the NaN cases check
// float.IsNaN and never the bits.
//
// Every failure code below is distinct and stays under 128.
public static class MathFFusedMultiplyAdd
{
    static bool IsPositiveZero(float f) => f == 0.0f && !float.IsNegative(f);
    static bool IsNegativeZero(float f) => f == 0.0f && float.IsNegative(f);
    static bool SameBits(float a, float b) => BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);

    static int SignedZeros()
    {
        if (!IsPositiveZero(MathF.FusedMultiplyAdd(0.0f, 1.0f, 0.0f))) return 1;
        if (!IsNegativeZero(MathF.FusedMultiplyAdd(-0.0f, 1.0f, -0.0f))) return 2;
        if (!IsNegativeZero(MathF.FusedMultiplyAdd(0.0f, -1.0f, -0.0f))) return 3;
        if (!IsPositiveZero(MathF.FusedMultiplyAdd(-0.0f, -1.0f, -0.0f))) return 4;
        if (!IsPositiveZero(MathF.FusedMultiplyAdd(1.0f, 1.0f, -1.0f))) return 5;
        float tiny = MathF.ScaleB(1.0f, -80);
        if (!IsPositiveZero(MathF.FusedMultiplyAdd(tiny, tiny, -0.0f))) return 6;
        if (!IsNegativeZero(MathF.FusedMultiplyAdd(-tiny, tiny, 0.0f))) return 7;
        if (!SameBits(MathF.FusedMultiplyAdd(tiny, tiny, -float.Epsilon), -float.Epsilon)) return 8;
        // 2^-150, half the smallest subnormal, is a tie that goes to the even zero; three quarters of it goes up.
        if (!IsPositiveZero(MathF.FusedMultiplyAdd(MathF.ScaleB(1.0f, -75), MathF.ScaleB(1.0f, -75), 0.0f))) return 9;
        if (MathF.FusedMultiplyAdd(MathF.ScaleB(1.5f, -75), MathF.ScaleB(1.0f, -75), 0.0f) != float.Epsilon) return 10;
        return 0;
    }

    static int RoundsOnce()
    {
        // 0.1f * 10 is 1 + 2^-26 exactly.
        if (MathF.FusedMultiplyAdd(0.1f, 10.0f, -1.0f) != MathF.ScaleB(1.0f, -26)) return 20;
        // (1 + 2^-12)^2 = 1 + 2^-11 + 2^-24, a midpoint whose lower neighbour is even.
        float a = 1.0f + MathF.ScaleB(1.0f, -12);
        float low = 1.0f + MathF.ScaleB(1.0f, -11);
        if (MathF.FusedMultiplyAdd(a, a, 0.0f) != low) return 21;
        if (MathF.FusedMultiplyAdd(a, a, -MathF.ScaleB(1.0f, -100)) != low) return 22;
        // A sticky 2^-80 decides it upwards. Rounding the double fused multiply-add to float rounds twice: the double
        // nearest 1 + 2^-11 + 2^-24 + 2^-80 is the midpoint itself, which then goes to even, down.
        float up = MathF.FusedMultiplyAdd(a, a, MathF.ScaleB(1.0f, -80));
        if (up != MathF.BitIncrement(low)) return 23;
        if ((float)Math.FusedMultiplyAdd(a, a, MathF.ScaleB(1.0f, -80)) != low) return 24;
        if (MathF.FusedMultiplyAdd(-a, a, -MathF.ScaleB(1.0f, -80)) != -up) return 25;
        return 0;
    }

    static int Overflow()
    {
        if (MathF.FusedMultiplyAdd(float.MaxValue, 2.0f, -float.MaxValue) != float.MaxValue) return 30;
        if (!float.IsPositiveInfinity(MathF.FusedMultiplyAdd(float.MaxValue, 2.0f, 0.0f))) return 31;
        float half = MathF.ScaleB(1.0f, 103);
        if (!float.IsPositiveInfinity(MathF.FusedMultiplyAdd(float.MaxValue, 1.0f, half))) return 32;
        if (MathF.FusedMultiplyAdd(float.MaxValue, 1.0f, MathF.BitDecrement(half)) != float.MaxValue) return 33;
        return 0;
    }

    static int Infinities()
    {
        if (!float.IsPositiveInfinity(MathF.FusedMultiplyAdd(float.PositiveInfinity, 1.0f, 1.0f))) return 40;
        if (!float.IsNegativeInfinity(MathF.FusedMultiplyAdd(1.0f, 1.0f, float.NegativeInfinity))) return 41;
        if (!float.IsNaN(MathF.FusedMultiplyAdd(0.0f, float.PositiveInfinity, 1.0f))) return 42;
        if (!float.IsNaN(MathF.FusedMultiplyAdd(float.PositiveInfinity, 1.0f, float.NegativeInfinity))) return 43;
        if (!float.IsNaN(MathF.FusedMultiplyAdd(float.NaN, 1.0f, 1.0f))) return 44;
        return 0;
    }

    static int Symmetries()
    {
        float[] values = { float.Epsilon, 1e-40f, 1e-20f, 0.1f, 1.0f / 3.0f, 1.0f, 1.5f, 2.0f, MathF.PI, 1e20f };

        for (int i = 0; i < values.Length; i++)
        {
            for (int j = 0; j < values.Length; j++)
            {
                for (int k = 0; k < values.Length; k++)
                {
                    float x = values[i], y = values[j], z = values[k];
                    float r = MathF.FusedMultiplyAdd(x, y, z);
                    if (!SameBits(MathF.FusedMultiplyAdd(y, x, z), r)) return 60;
                    if (!SameBits(MathF.FusedMultiplyAdd(-x, y, -z), -r)) return 61;
                    if (!(r >= z)) return 62;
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
