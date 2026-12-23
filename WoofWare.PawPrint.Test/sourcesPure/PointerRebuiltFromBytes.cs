using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// A pointer or a reference put together from bytes that were stored one at a time, or that belong
// to storage of another shape.
//
// Returns 0 on success, or the number of the first check that failed.
public static unsafe class Program
{
    private struct TwoPointers
    {
        public int* First;
        public nint Second;
    }

    private struct Padded
    {
        public byte Lead;
        public long Number;
    }

    private static int FromAByteArray()
    {
        int pointee = 5;
        nint pointer = (nint) (&pointee);
        byte* source = (byte*) &pointer;

        byte[] bytes = new byte[24];

        for (int i = 0; i < 8; i++)
        {
            bytes[4 + i] = source[i];
            bytes[12 + i] = source[i];
        }

        ref byte start = ref bytes[4];

        if (Unsafe.ReadUnaligned<nint>(ref start) != pointer) return 1;
        if (*(int*) Unsafe.ReadUnaligned<nint>(ref start) != 5) return 2;
        if (*(int*) Unsafe.ReadUnaligned<long>(ref start) != 5) return 3;
        if (*(int*) Unsafe.ReadUnaligned<nuint>(ref Unsafe.Add(ref start, 8)) != 5) return 4;

        TwoPointers both = Unsafe.ReadUnaligned<TwoPointers>(ref start);
        if (*both.First != 5 || *(int*) both.Second != 5) return 5;

        // The names stay where they are: a byte beside them is still a number.
        if (bytes[3] != 0 || bytes[20] != 0) return 6;

        return 0;
    }

    // Seven of a pointer's bytes land in padding. They are still there when the padding is read.
    private static int ThroughPadding()
    {
        int pointee = 6;
        nint pointer = (nint) (&pointee);
        byte* source = (byte*) &pointer;

        byte[] bytes = new byte[16];

        for (int i = 0; i < 8; i++)
        {
            bytes[i] = source[i];
        }

        bytes[8] = 7;

        Padded padded = Unsafe.ReadUnaligned<Padded>(ref bytes[0]);
        if (padded.Number != 7) return 10;

        nint read = Unsafe.As<Padded, nint>(ref padded);
        if (read != pointer) return 11;
        if (*(int*) read != 6) return 12;

        return 0;
    }

    public static int Main(string[] args)
    {
        int result = FromAByteArray();
        if (result != 0) return result;

        return ThroughPadding();
    }
}
