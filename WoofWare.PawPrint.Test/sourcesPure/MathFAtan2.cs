using System;

// MathF.Atan2(float, float) is [Intrinsic] + InternalCall in CoreCLR, as Math.Atan2(double, double) is:
// it has no IL body, and the JIT lowers it to a call into the platform C library's `atan2f`. PawPrint
// implements it with WoofWare.CorrectlyRoundedMath instead (CorrectlyRounded.atan2Single), rounding once, straight to float.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so
// it may only assert things *both* must agree on. Nothing below pins a last bit that is not forced:
// the assertions are the special cases C17 F.10.1.4 fixes exactly, oddness in y, ratios so small that
// the angle is y / x to a vanishing fraction of an ulp, and identities that hold to within a slack far
// wider than an ulp. An angle of ±pi is not pinned even where C17 fixes it: macOS/Arm's atan2f rounds
// pi a ulp below MathF.PI, which is pi correctly rounded.
//
// The NaN cases check float.IsNaN; the bit-exact specification of NaN sign, payload and quietening
// lives in WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs
// fails it rather than passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128.
public static class MathFAtan2
{
    static readonly float[] Magnitudes =
    {
        float.Epsilon, 1e-40f, 1e-30f, 1e-8f, 0.1f, 0.5f, 1.0f, 2.0f, 10.0f, 1e8f, 1e30f, float.MaxValue,
    };

    // Two ulps of pi, at float.
    const float PiSlack = 4.8e-7f;

    // The float next below MathF.PI / 2, which is itself pi/2 rounded up.
    const float HalfPiBelow = 1.57079625f;

    static bool IsPositiveZero(float f) => f == 0.0f && !float.IsNegative(f);
    static bool IsNegativeZero(float f) => f == 0.0f && float.IsNegative(f);

    static int SpecialCases()
    {
        // C17 F.10.1.4: atan2(±0, +0) is ±0 and atan2(±0, -0) is ±pi; the sign of a zero x decides.
        if (!IsPositiveZero(MathF.Atan2(0.0f, 0.0f))) return 1;
        if (!IsNegativeZero(MathF.Atan2(-0.0f, 0.0f))) return 2;
        if (!(Math.Abs(MathF.Atan2(0.0f, -0.0f) - MathF.PI) <= PiSlack)) return 3;
        if (!(Math.Abs(MathF.Atan2(-0.0f, -0.0f) + MathF.PI) <= PiSlack)) return 4;

        // atan2(±0, x) is ±0 for x > 0, and ±pi for x < 0.
        if (!IsPositiveZero(MathF.Atan2(0.0f, 5.0f))) return 5;
        if (!IsNegativeZero(MathF.Atan2(-0.0f, float.PositiveInfinity))) return 6;
        if (!(Math.Abs(MathF.Atan2(0.0f, -5.0f) - MathF.PI) <= PiSlack)) return 7;

        // atan2(y, ±0) is ±pi/2 with the sign of y, and so is atan2(±infinity, x) for finite x; MathF.PI / 2 is pi/2
        // correctly rounded, and every libm measured gives exactly that here.
        if (MathF.Atan2(3.0f, 0.0f) != MathF.PI / 2.0f) return 8;
        if (MathF.Atan2(-3.0f, -0.0f) != -MathF.PI / 2.0f) return 9;
        if (MathF.Atan2(float.PositiveInfinity, -7.0f) != MathF.PI / 2.0f) return 10;
        if (MathF.Atan2(float.NegativeInfinity, 7.0f) != -MathF.PI / 2.0f) return 11;

        // atan2(±y, +infinity) is ±0 for finite y > 0.
        if (!IsPositiveZero(MathF.Atan2(2.0f, float.PositiveInfinity))) return 12;
        if (!IsNegativeZero(MathF.Atan2(-2.0f, float.PositiveInfinity))) return 13;

        // atan2(±infinity, ±infinity) is ±pi/4 or ±3pi/4, which every libm measured rounds correctly.
        if (MathF.Atan2(float.PositiveInfinity, float.PositiveInfinity) != MathF.PI / 4.0f) return 14;
        if (MathF.Atan2(float.NegativeInfinity, float.PositiveInfinity) != -MathF.PI / 4.0f) return 15;
        if (MathF.Atan2(float.PositiveInfinity, float.NegativeInfinity) != 3.0f * (MathF.PI / 4.0f)) return 16;
        if (MathF.Atan2(float.NegativeInfinity, float.NegativeInfinity) != -3.0f * (MathF.PI / 4.0f)) return 17;

        // A NaN argument gives a NaN, whatever the other.
        if (!float.IsNaN(MathF.Atan2(float.NaN, 1.0f))) return 18;
        if (!float.IsNaN(MathF.Atan2(1.0f, float.NaN))) return 19;
        if (!float.IsNaN(MathF.Atan2(float.NaN, float.NaN))) return 20;
        if (!float.IsNaN(MathF.Atan2(-0.0f, float.NaN))) return 21;

        return 0;
    }

    static int TinyRatios()
    {
        // With x = 1 the ratio y / x is y itself, exactly, and for these y the angle is y to under 2^-10 of an ulp, so
        // an implementation would have to be off by more than half an ulp to return anything else.
        float[] tiny = { float.Epsilon, 1e-40f, 1e-30f, 1e-20f, 1e-10f, 1e-5f };

        for (int i = 0; i < tiny.Length; i++)
        {
            if (MathF.Atan2(tiny[i], 1.0f) != tiny[i]) return 30 + i;
            if (MathF.Atan2(-tiny[i], 1.0f) != -tiny[i]) return 40 + i;
        }

        // The angle of (1e-30, 1e30) is 1e-60, far below half the smallest subnormal.
        if (!IsPositiveZero(MathF.Atan2(1e-30f, 1e30f))) return 47;
        if (!IsNegativeZero(MathF.Atan2(-1e-30f, 1e30f))) return 48;

        return 0;
    }

    static int OddnessAndRange()
    {
        // atan2(-y, x) is -atan2(y, x) bit for bit, for every libm measured; and the angle has the sign of y, at most
        // pi/2 in magnitude when x > 0, at least pi/2 when x < 0, and at most pi. MathF.PI / 2 and MathF.PI are pi/2
        // and pi rounded up, so a faithful rounding of an angle below either cannot exceed it; but one of an angle just
        // above pi/2 may be the float below MathF.PI / 2, as glibc 2.40's atan2f is at (1, -1e-30) among others, so
        // with x < 0 the lower bound is that float, HalfPiBelow.
        for (int i = 0; i < Magnitudes.Length; i++)
        {
            for (int j = 0; j < Magnitudes.Length; j++)
            {
                float y = Magnitudes[i];
                float x = Magnitudes[j];
                float right = MathF.Atan2(y, x);
                float left = MathF.Atan2(y, -x);

                if (MathF.Atan2(-y, x) != -right) return 60;
                if (MathF.Atan2(-y, -x) != -left) return 61;
                if (!(right >= 0.0f && right <= MathF.PI / 2.0f)) return 62;
                if (!(left >= HalfPiBelow && left <= MathF.PI)) return 63;
            }
        }

        return 0;
    }

    static int Identities()
    {
        float[] values = { 0.01f, 0.3f, 0.75f, 1.0f, 1.2f, 2.5f, 7.0f, 20.0f, 1e5f };

        for (int i = 0; i < values.Length; i++)
        {
            float v = values[i];

            // The float function agrees with the double one to within a float's precision, on either side.
            float right = MathF.Atan2(v, 3.0f);
            float left = MathF.Atan2(v, -3.0f);
            if (!(Math.Abs(right / Math.Atan2(v, 3.0) - 1.0) <= 2.4e-7)) return 70 + i;
            if (!(Math.Abs(left / Math.Atan2(v, -3.0) - 1.0) <= 2.4e-7)) return 80 + i;

            // atan2(y, x) + atan2(x, y) is pi/2 for positive x and y, in float arithmetic.
            if (!(Math.Abs(right + MathF.Atan2(3.0f, v) - MathF.PI / 2.0f) <= 5e-7f)) return 90 + i;
        }

        return 0;
    }

    static int Increasing()
    {
        // Around the unit circle, from just past -pi to pi, the angle increases; the points are spaced far enough apart
        // that a few ulps of disagreement between implementations cannot reorder adjacent samples.
        float previous = float.NegativeInfinity;

        for (int i = -179; i <= 179; i++)
        {
            double t = i * Math.PI / 180.0;
            float value = MathF.Atan2((float)Math.Sin(t), (float)Math.Cos(t));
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

        result = Identities();
        if (result != 0) return result;

        result = Increasing();
        if (result != 0) return result;

        return 0;
    }
}
