using System;

// MathF.SinCos(float) has an IL body of its own: unless the JIT can see its argument is a constant, it calls a private
// InternalCall, SinCos(float, float*, float*), which stores the platform C library's `sincosf` through the two
// pointers. PawPrint implements that InternalCall with WoofWare.CorrectlyRoundedMath (CorrectlyRounded.sinCosSingle), as exactly the sine and
// cosine MathF.Sin and MathF.Cos give, each rounded once, straight to float.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared, so it may only assert
// things *both* must agree on. A C library's `sincosf` need not agree bit for bit with its own `sinf` and `cosf`, and
// neither is correctly rounded everywhere, so the comparisons with MathF.Sin, MathF.Cos and the double functions allow
// a slack of a few ulps, and nothing below pins a last bit that is not forced: the exact assertions are the special
// cases IEEE 754-2019 clause 9.2.1 and C17 F.10.1 fix, and arguments so small that the sine is the argument and the
// cosine is 1 under any implementation within an ulp of the truth.
//
// The NaN cases check float.IsNaN and never the bits; the bit-exact specification of PawPrint's own answer, NaN
// payloads included, lives in WoofWare.CorrectlyRoundedMath's tests.
// Every tolerance check is written as `!(error <= slack)`, so that a NaN where a number belongs fails it rather than
// passing every ordered comparison.
//
// Every failure code below is distinct and stays under 128.
public static class MathFSinCos
{
    // Every regime of the range reduction: below a quarter turn, a few turns, and magnitudes at which only a
    // multi-hundred-bit value of pi can reduce the argument.
    static readonly float[] Arguments =
    {
        1e-3f, 0.1f, 0.5f, 1.0f, 1.5f, 1.57f, 2.0f, 3.0f, 3.14f, 5.0f, 10.0f, 100.0f, 12345.678f, 1e6f, 1e10f, 1e20f,
        1e30f, float.MaxValue,
    };

    static int SpecialCases()
    {
        // Clause 9.2.1 fixes sin(±0) as ±0, sign included; C17 F.10.1.5 fixes cos(±0) as 1.
        var (s, c) = MathF.SinCos(0.0f);
        if (s != 0.0f || float.IsNegative(s)) return 1;
        if (c != 1.0f) return 2;

        (s, c) = MathF.SinCos(-0.0f);
        if (s != 0.0f || !float.IsNegative(s)) return 3;
        if (c != 1.0f) return 4;

        // An infinite argument names no point on the circle: a domain error, for both.
        (s, c) = MathF.SinCos(float.PositiveInfinity);
        if (!float.IsNaN(s) || !float.IsNaN(c)) return 5;

        (s, c) = MathF.SinCos(float.NegativeInfinity);
        if (!float.IsNaN(s) || !float.IsNaN(c)) return 6;

        // A NaN propagates to both. Which NaN is deliberately not asserted; see the file comment.
        (s, c) = MathF.SinCos(float.NaN);
        if (!float.IsNaN(s) || !float.IsNaN(c)) return 7;

        return 0;
    }

    static int TinyArguments()
    {
        // x - sin x is under x^3 / 6 and 1 - cos x under x^2 / 2: for these the first is under 2^-33 of x and the
        // second under 2^-33, vanishing fractions of a float ulp of x and of 1, so an implementation would have to be
        // off by nearly half an ulp to answer anything but (x, 1).
        float[] tiny = { float.Epsilon, 1e-40f, 1e-30f, 1e-20f, 1e-10f, 1e-5f };

        for (int i = 0; i < tiny.Length; i++)
        {
            var (s, c) = MathF.SinCos(tiny[i]);
            if (s != tiny[i] || c != 1.0f) return 10 + i;

            (s, c) = MathF.SinCos(-tiny[i]);
            if (s != -tiny[i] || c != 1.0f) return 20 + i;
        }

        return 0;
    }

    static int AgreesWithSinAndCos()
    {
        // Each half of the pair is the same function as MathF.Sin or MathF.Cos, and a float within an ulp or two of
        // the truth is within 2^-22 of it, relative, the double function being far nearer still. A slack of 2^-21 of
        // the larger of the value and 2^-30 allows that, and nothing near the gross error of a swapped pair, a dropped
        // sign or a value stored through the wrong pointer.
        for (int i = 0; i < Arguments.Length; i++)
        {
            float x = Arguments[i];
            var (s, c) = MathF.SinCos(x);

            double[] sines = { MathF.Sin(x), Math.Sin(x) };
            double[] cosines = { MathF.Cos(x), Math.Cos(x) };

            for (int j = 0; j < 2; j++)
            {
                if (!(Math.Abs(s - sines[j]) <= Math.ScaleB(Math.Max(Math.Abs(sines[j]), Math.ScaleB(1.0, -30)), -21)))
                    return 30 + i;
                if (!(Math.Abs(c - cosines[j]) <= Math.ScaleB(Math.Max(Math.Abs(cosines[j]), Math.ScaleB(1.0, -30)), -21)))
                    return 50 + i;
            }
        }

        return 0;
    }

    static int ParityAndRange()
    {
        // Clause 9.2 requires the sine to be odd and the cosine even, bit for bit, under roundTiesToEven.
        for (int i = 0; i < Arguments.Length; i++)
        {
            float x = Arguments[i];
            var (s, c) = MathF.SinCos(x);
            var (negatedS, negatedC) = MathF.SinCos(-x);

            if (!(s >= -1.0f && s <= 1.0f && c >= -1.0f && c <= 1.0f)) return 70;
            if (BitConverter.SingleToInt32Bits(negatedS) != BitConverter.SingleToInt32Bits(-s)) return 71;
            if (BitConverter.SingleToInt32Bits(negatedC) != BitConverter.SingleToInt32Bits(c)) return 72;
        }

        return 0;
    }

    static int PythagoreanIdentity()
    {
        for (int i = 0; i < Arguments.Length; i++)
        {
            var (s, c) = MathF.SinCos(Arguments[i]);
            double sum = (double)s * s + (double)c * c;
            if (!(Math.Abs(sum - 1.0) <= 1e-6)) return 80;
        }

        return 0;
    }

    static int KnownValues()
    {
        // MathF.PI / 2 overshoots pi/2 by about 4.37e-8, so its cosine is about -4.371139e-8 and its sine within 2^-48
        // of 1.
        var (s, c) = MathF.SinCos(MathF.PI / 2.0f);
        if (s != 1.0f) return 90;
        if (!(Math.Abs(c / -4.371139e-8 - 1.0) <= 1e-6)) return 91;

        // MathF.PI overshoots pi by about 8.74e-8, so its sine is about -8.742278e-8 and its cosine within 2^-47 of -1.
        (s, c) = MathF.SinCos(MathF.PI);
        if (!(Math.Abs(s / -8.742278e-8 - 1.0) <= 1e-6)) return 92;
        if (c != -1.0f) return 93;

        // A literal argument, which real .NET's JIT may answer through MathF.Sin and MathF.Cos rather than the
        // InternalCall; either way the answer is near the truth.
        (s, c) = MathF.SinCos(0.5f);
        if (!(Math.Abs(s - 0.479425538604203) <= 1e-7)) return 94;
        if (!(Math.Abs(c - 0.8775825618903728) <= 1e-7)) return 95;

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
