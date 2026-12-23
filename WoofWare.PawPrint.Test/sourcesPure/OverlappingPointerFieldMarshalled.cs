using System;
using System.Runtime.InteropServices;

// A struct in which a native int and a number share their bytes, taken to native memory and back.
// Whichever of the two was stored last says what the bytes are (issue #802).
//
// Returns 0 on success, or the number of the first check that failed.
public static class Program
{
    [StructLayout(LayoutKind.Explicit)]
    private struct Union
    {
        [FieldOffset(0)]
        public long Raw;

        [FieldOffset(0)]
        public IntPtr Handle;

        [FieldOffset(8)]
        public int Beside;
    }

    public static int Main(string[] args)
    {
        IntPtr block = Marshal.AllocHGlobal(16);
        IntPtr native = Marshal.AllocHGlobal(Marshal.SizeOf<Union>());

        try
        {
            Marshal.WriteInt32(block, 5);

            Union union = default;
            union.Handle = block;
            union.Beside = 6;
            if (union.Handle != block) return 1;
            if (union.Raw != (long) block) return 2;

            Marshal.StructureToPtr(union, native, false);
            if (Marshal.ReadIntPtr(native) != block) return 3;
            if (Marshal.ReadInt32(native, 8) != 6) return 4;

            Union back = Marshal.PtrToStructure<Union>(native);
            if (back.Handle != block || back.Beside != 6) return 5;
            if (Marshal.ReadInt32(back.Handle) != 5) return 6;

            union.Raw = 7;
            Marshal.StructureToPtr(union, native, false);
            if (Marshal.ReadInt64(native) != 7) return 7;
            if (Marshal.PtrToStructure<Union>(native).Handle != (IntPtr) 7) return 8;

            return 0;
        }
        finally
        {
            Marshal.FreeHGlobal(native);
            Marshal.FreeHGlobal(block);
        }
    }
}
