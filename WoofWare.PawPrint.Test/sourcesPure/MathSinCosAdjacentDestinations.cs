using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// The private SinCos InternalCalls, called through [UnsafeAccessor] with destinations that share one storage but do not
// overlap: adjacent elements of one array, and adjacent slots of one native block. Each result lands in its own slot,
// and the slots either side of them keep their sentinels.
//
// PawPrint refuses a call whose two destinations overlap in any byte (TestSinCosOverlapRefusals.fs), since the value
// left there depends on the order the C library stores in. This guest pins the other side of that line: destinations
// that merely neighbour each other are not refused.
//
// This file runs under both PawPrint and the real runtime and the two exit codes are compared. macOS's `sincos` need not
// agree with its own `sin` to the last bit, so the values are checked against Math.Sin and Math.Cos with a slack of a
// few ulps, written as `!(error <= slack)` so that a NaN fails it.
//
// Every failure code below is distinct and stays under 128.
public static unsafe class MathSinCosAdjacentDestinations
{
    const double Sentinel = -7.0;
    const float SentinelF = -7.0f;

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "SinCos")]
    private static extern void SinCos(
        [UnsafeAccessorType("System.Math, System.Private.CoreLib")] object math, double x, double* sin, double* cos);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "SinCos")]
    private static extern void SinCosF(
        [UnsafeAccessorType("System.MathF, System.Private.CoreLib")] object math, float x, float* sin, float* cos);

    static bool Near(double actual, double expected) =>
        Math.Abs(actual - expected) <= 4 * (Math.BitIncrement(Math.Abs(expected)) - Math.Abs(expected));

    static bool NearF(float actual, float expected) =>
        Math.Abs(actual - expected) <= 4 * (MathF.BitIncrement(Math.Abs(expected)) - Math.Abs(expected));

    static int Run()
    {
        double[] doubles = { Sentinel, Sentinel, Sentinel, Sentinel };
        fixed (double* p = doubles)
        {
            SinCos(null, 0.5, p + 1, p + 2);
        }
        if (doubles[0] != Sentinel) return 1;
        if (!Near(doubles[1], Math.Sin(0.5))) return 2;
        if (!Near(doubles[2], Math.Cos(0.5))) return 3;
        if (doubles[3] != Sentinel) return 4;

        // The cosine's slot before the sine's: adjacency in either order is disjoint.
        fixed (double* p = doubles)
        {
            SinCos(null, 1.0, p + 2, p + 1);
        }
        if (!Near(doubles[2], Math.Sin(1.0))) return 5;
        if (!Near(doubles[1], Math.Cos(1.0))) return 6;

        float[] floats = { SentinelF, SentinelF, SentinelF, SentinelF };
        fixed (float* p = floats)
        {
            SinCosF(null, 0.5f, p + 1, p + 2);
        }
        if (floats[0] != SentinelF) return 7;
        if (!NearF(floats[1], MathF.Sin(0.5f))) return 8;
        if (!NearF(floats[2], MathF.Cos(0.5f))) return 9;
        if (floats[3] != SentinelF) return 10;

        byte* block = (byte*)NativeMemory.AllocZeroed(32);
        try
        {
            SinCos(null, 2.0, (double*)(block + 8), (double*)(block + 16));
            if (*(double*)block != 0.0) return 11;
            if (!Near(*(double*)(block + 8), Math.Sin(2.0))) return 12;
            if (!Near(*(double*)(block + 16), Math.Cos(2.0))) return 13;
            if (*(double*)(block + 24) != 0.0) return 14;

            SinCosF(null, 2.0f, (float*)(block + 4), (float*)block);
            if (!NearF(*(float*)(block + 4), MathF.Sin(2.0f))) return 15;
            if (!NearF(*(float*)block, MathF.Cos(2.0f))) return 16;
        }
        finally
        {
            NativeMemory.Free(block);
        }

        return 0;
    }

    // `Main` only delegates, so that an accessor which left an argument on its caller's evaluation stack is caught by
    // the caller's return.
    public static int Main() => Run();
}
