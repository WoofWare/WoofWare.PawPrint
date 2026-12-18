using System;

// What converting a NaN between float32 and double does, which is the same on every CoreCLR
// platform: widening quiets it and puts its payload at the top of the double's, narrowing quiets
// it and keeps the top 22 bits of its payload, and both keep its sign. Each widened value is read
// back as a double and each narrowed one as a float32, never converted straight back, because the
// JIT drops a `conv.r8` that a `conv.r4` immediately undoes.
public class Program
{
    private static float storedSingle;
    private static double storedDouble;

    private static int Check(string what, long got, long expected, int code)
    {
        if (got == expected) return 0;
        Console.WriteLine($"{what}: got {got:X}, expected {expected:X}");
        return code;
    }

    public static int Main(string[] args)
    {
        int zero = args.Length;
        double one = 1.0 + zero;

        // Widening: signalling and quiet, both signs, with payloads at either end.
        int[] singles = { 0x7F800001, 0x7FA01234, 0x7FC00000, 0x7FC00001, 0x7FFFFFFF, unchecked((int)0xFF800001), unchecked((int)0xFFBFFFFF), unchecked((int)0xFFC05678) };
        long[] widened = { 0x7FF8000020000000, 0x7FFC024680000000, 0x7FF8000000000000, 0x7FF8000020000000, 0x7FFFFFFFE0000000, unchecked((long)0xFFF8000020000000UL), unchecked((long)0xFFFFFFFFE0000000UL), unchecked((long)0xFFF80ACF00000000UL) };
        for (int i = 0; i < singles.Length; i++)
        {
            float f = BitConverter.Int32BitsToSingle(singles[i] + zero);
            int r;
            if ((r = Check($"(double) {singles[i]:X8}", BitConverter.DoubleToInt64Bits((double)f), widened[i], 100 + i)) != 0) return r;
            storedDouble = f;
            if ((r = Check($"store {singles[i]:X8} to a double", BitConverter.DoubleToInt64Bits(storedDouble), widened[i], 200 + i)) != 0) return r;
            // A lone NaN operand comes through an operation as itself; this one is widened first.
            if ((r = Check($"{singles[i]:X8} + 1.0", BitConverter.DoubleToInt64Bits(f + one), widened[i], 300 + i)) != 0) return r;
        }

        // Narrowing: payloads in the kept top 22 bits, in the dropped low 29 bits, and in both.
        long[] doubles = { 0x7FF0000000000001, 0x7FF0000020000000, 0x7FF7FFFFFFFFFFFF, 0x7FF8000000000000, 0x7FF8000012345678, unchecked((long)0xFFF0123450000000UL), unchecked((long)0xFFF000001FFFFFFFUL), unchecked((long)0xFFFFFFFFFFFFFFFFUL) };
        int[] narrowed = { 0x7FC00000, 0x7FC00001, 0x7FFFFFFF, 0x7FC00000, 0x7FC00000, unchecked((int)0xFFC091A2), unchecked((int)0xFFC00000), unchecked((int)0xFFFFFFFF) };
        for (int i = 0; i < doubles.Length; i++)
        {
            double d = BitConverter.Int64BitsToDouble(doubles[i] + zero);
            int r;
            if ((r = Check($"(float) {doubles[i]:X16}", BitConverter.SingleToInt32Bits((float)d), narrowed[i], 400 + i)) != 0) return r;
            storedSingle = (float)d;
            if ((r = Check($"store {doubles[i]:X16} to a float", BitConverter.SingleToInt32Bits(storedSingle), narrowed[i], 500 + i)) != 0) return r;
        }

        return 0;
    }
}
