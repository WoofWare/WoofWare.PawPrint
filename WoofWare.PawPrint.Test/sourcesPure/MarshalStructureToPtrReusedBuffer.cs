using System;
using System.Runtime.InteropServices;

public unsafe class Program
{
    // Both structs need a marshalling stub, because of the `bool`. `StructureToPtr` zeroes the whole
    // native image before it writes the fields, whatever the buffer held: here, bytes stored one at
    // a time, and then a pointer that lies partly under a field and partly under padding.
    struct WithPointer { public IntPtr P; public bool B; }

    [StructLayout(LayoutKind.Explicit)]
    struct WithPadding { [FieldOffset(0)] public int I; [FieldOffset(12)] public bool B; }

    const int Size = 16;

    public static int Main(string[] args)
    {
        if (Marshal.SizeOf<WithPointer>() != Size) return 1;
        if (Marshal.SizeOf<WithPadding>() != Size) return 2;

        IntPtr ptr = Marshal.AllocHGlobal(Size);
        IntPtr target = Marshal.AllocHGlobal(1);
        try
        {
            for (int i = 0; i < Size; i++) Marshal.WriteByte(ptr, i, 0xAB);
            Marshal.StructureToPtr(new WithPointer { P = target, B = true }, ptr, false);
            if (*(IntPtr*)ptr != target) return 3;
            if (Marshal.ReadInt64(ptr, 8) != 1) return 4;

            Marshal.StructureToPtr(new WithPadding { I = 5, B = true }, ptr, false);
            if (Marshal.ReadInt64(ptr, 0) != 5) return 5;
            if (Marshal.ReadInt32(ptr, 8) != 0) return 6;
            if (Marshal.ReadInt32(ptr, 12) != 1) return 7;

            Marshal.StructureToPtr(new WithPointer { P = target, B = true }, ptr, false);
            if (*(IntPtr*)ptr != target) return 8;
            Marshal.DestroyStructure<WithPointer>(ptr);
            if (Marshal.ReadInt64(ptr, 0) != 0) return 9;
            if (Marshal.ReadInt64(ptr, 8) != 0) return 10;
            return 0;
        }
        finally
        {
            Marshal.FreeHGlobal(target);
            Marshal.FreeHGlobal(ptr);
        }
    }
}
