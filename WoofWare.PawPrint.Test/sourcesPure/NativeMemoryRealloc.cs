using System;
using System.Runtime.InteropServices;

// `NativeMemory.Realloc` and `AlignedRealloc`, and `Marshal`'s wrappers of the former: a block's
// contents survive its growing and its shrinking, whatever they are and however it was allocated.
unsafe class Program
{
    [DllImport("libSystem.Native", SetLastError = true)]
    static extern void* SystemNative_Realloc(void* ptr, nuint newSize);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern void* SystemNative_AlignedRealloc(void* ptr, nuint alignment, nuint newSize);

    // The same number on Linux and Darwin.
    const int ENOMEM = 12;

    static int GrowKeepsContents()
    {
        int* p = (int*)NativeMemory.Alloc(16);
        for (int i = 0; i < 4; i++) p[i] = 0x01020304 * (i + 1);

        p = (int*)NativeMemory.Realloc(p, 64);
        for (int i = 0; i < 4; i++)
        {
            if (p[i] != 0x01020304 * (i + 1)) return 1;
        }

        for (int i = 4; i < 16; i++) p[i] = i;
        p = (int*)NativeMemory.Realloc(p, 256);
        for (int i = 0; i < 16; i++)
        {
            if (p[i] != (i < 4 ? 0x01020304 * (i + 1) : i)) return 2;
        }

        NativeMemory.Free(p);
        return 0;
    }

    static int ShrinkKeepsPrefix()
    {
        long* p = (long*)NativeMemory.Alloc(32);
        for (int i = 0; i < 4; i++) p[i] = 0x1122334455667788L + i;

        // Ends in the middle of the second long.
        byte* b = (byte*)NativeMemory.Realloc(p, 11);
        if (*(long*)b != 0x1122334455667788L) return 10;
        if (b[8] != 0x89 || b[9] != 0x77 || b[10] != 0x66) return 11;

        NativeMemory.Free(b);
        return 0;
    }

    // Memory `calloc` zeroed is still zero after the block is moved, although the guest never
    // wrote it.
    static int ZeroedMemoryStaysZero()
    {
        byte* p = (byte*)NativeMemory.AllocZeroed(24);
        p[5] = 7;
        p = (byte*)NativeMemory.Realloc(p, 100);
        for (int i = 0; i < 24; i++)
        {
            if (p[i] != (i == 5 ? 7 : 0)) return 20;
        }

        p = (byte*)NativeMemory.Realloc(p, 12);
        p = (byte*)NativeMemory.Realloc(p, 48);
        for (int i = 0; i < 12; i++)
        {
            if (p[i] != (i == 5 ? 7 : 0)) return 21;
        }

        NativeMemory.Free(p);
        return 0;
    }

    static int PointersSurvive()
    {
        int* target = (int*)NativeMemory.Alloc(4);
        *target = 42;

        int** p = (int**)NativeMemory.Alloc((nuint)(2 * sizeof(int*)));
        p[0] = target;
        p[1] = null;
        p = (int**)NativeMemory.Realloc(p, (nuint)(5 * sizeof(int*)));
        if (p[0] != target || *p[0] != 42 || p[1] != null) return 30;

        p = (int**)NativeMemory.Realloc(p, (nuint)sizeof(int*));
        if (p[0] != target || *p[0] != 42) return 31;

        NativeMemory.Free(p);
        NativeMemory.Free(target);
        return 0;
    }

    static int NullAndZero()
    {
        int* p = (int*)NativeMemory.Realloc(null, 4);
        if (p == null) return 40;
        *p = 9;

        void* empty = NativeMemory.Realloc(p, 0);
        if (empty == null) return 41;
        NativeMemory.Free(empty);
        return 0;
    }

    // A failed `realloc` leaves the block it was given alone.
    static int FailureKeepsTheOldBlock()
    {
        int* p = (int*)NativeMemory.Alloc(4);
        *p = 77;

        try
        {
            NativeMemory.Realloc(p, nuint.MaxValue);
            return 50;
        }
        catch (OutOfMemoryException)
        {
        }

        if (*p != 77) return 51;

        if (SystemNative_Realloc(p, nuint.MaxValue) != null) return 52;
        if (Marshal.GetLastPInvokeError() != ENOMEM) return 53;
        if (SystemNative_AlignedRealloc(p, 64, nuint.MaxValue - 63) != null) return 54;
        if (Marshal.GetLastPInvokeError() != ENOMEM) return 55;
        if (*p != 77) return 56;

        NativeMemory.Free(p);
        return 0;
    }

    static int Aligned()
    {
        int* p = (int*)NativeMemory.AlignedRealloc(null, 8, 16);
        p[0] = 5;
        p[1] = 6;

        p = (int*)NativeMemory.AlignedRealloc(p, 128, 64);
        if (p[0] != 5 || p[1] != 6) return 60;

        p = (int*)NativeMemory.AlignedRealloc(p, 4, 1);
        if (p[0] != 5) return 61;

        try
        {
            NativeMemory.AlignedRealloc(p, nuint.MaxValue - 63, 64);
            return 62;
        }
        catch (OutOfMemoryException)
        {
        }

        if (p[0] != 5) return 63;
        NativeMemory.AlignedFree(p);
        return 0;
    }

    static int ThroughMarshal()
    {
        IntPtr h = Marshal.AllocHGlobal(4);
        Marshal.WriteInt32(h, 1234);
        h = Marshal.ReAllocHGlobal(h, 40);
        if (Marshal.ReadInt32(h) != 1234) return 70;
        Marshal.FreeHGlobal(h);

        IntPtr c = Marshal.AllocCoTaskMem(4);
        Marshal.WriteInt32(c, 5678);
        c = Marshal.ReAllocCoTaskMem(c, 40);
        if (Marshal.ReadInt32(c) != 5678) return 71;
        if (Marshal.ReAllocCoTaskMem(c, 0) != IntPtr.Zero) return 72;
        return 0;
    }

    static int Main(string[] args)
    {
        int result = GrowKeepsContents();
        if (result == 0) result = ShrinkKeepsPrefix();
        if (result == 0) result = ZeroedMemoryStaysZero();
        if (result == 0) result = PointersSurvive();
        if (result == 0) result = NullAndZero();
        if (result == 0) result = FailureKeepsTheOldBlock();
        if (result == 0) result = Aligned();
        if (result == 0) result = ThroughMarshal();
        return result;
    }
}
