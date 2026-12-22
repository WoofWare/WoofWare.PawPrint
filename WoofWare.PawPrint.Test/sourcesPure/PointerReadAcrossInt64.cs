using System;
using System.Runtime.InteropServices;

public unsafe class Program
{
    // `Marshal.ReadIntPtr` and `Marshal.WriteIntPtr` access memory as an `int64`. A pointer stored
    // through a pointer-typed location must come back from the first, and one stored by the second
    // must come back from a pointer-typed read.
    struct Pointers { public int I; public IntPtr P; public byte* B; }

    // The `bool` makes marshalling go through a stub, field by field.
    struct Marshalled { public IntPtr P; public bool B; }

    static int Check(byte* memory, IntPtr target)
    {
        *(IntPtr*)memory = target;
        if (Marshal.ReadIntPtr((IntPtr)memory) != target) return 1;
        if (*(long*)memory != (long)target) return 2;
        if (*(ulong*)memory != (ulong)target) return 3;

        *(byte**)(memory + 8) = (byte*)target + 1;
        if (Marshal.ReadIntPtr((IntPtr)memory, 8) != target + 1) return 4;
        if (*(byte*)Marshal.ReadIntPtr((IntPtr)memory, 8) != 22) return 5;

        Marshal.WriteIntPtr((IntPtr)memory, target);
        if (*(IntPtr*)memory != target) return 6;
        if (*(byte**)memory != (byte*)target) return 7;
        if (**(byte**)memory != 11) return 8;

        // Through the fields of a struct.
        Pointers* s = (Pointers*)memory;
        s->P = target;
        s->B = (byte*)target + 1;
        if (Marshal.ReadIntPtr((IntPtr)memory, 8) != target) return 9;
        if (Marshal.ReadIntPtr((IntPtr)memory, 16) != target + 1) return 10;
        NativeMemory.Clear(memory, 24);
        Marshal.WriteIntPtr((IntPtr)memory, 8, target + 1);
        Marshal.WriteIntPtr((IntPtr)memory, 16, target);
        if (s->P != target + 1) return 11;
        if (s->B != (byte*)target) return 12;
        if (*s->B != 11) return 13;

        // A null pointer, and one that names no storage.
        NativeMemory.Clear(memory, 24);
        s->B = null;
        if (Marshal.ReadIntPtr((IntPtr)memory, 16) != IntPtr.Zero) return 14;
        s->B = (byte*)0x1234;
        if (Marshal.ReadInt64((IntPtr)memory, 16) != 0x1234) return 15;
        return 0;
    }

    public static int Main(string[] args)
    {
        IntPtr target = Marshal.AllocHGlobal(2);
        Marshal.WriteByte(target, 0, 11);
        Marshal.WriteByte(target, 1, 22);

        IntPtr native = Marshal.AllocHGlobal(24);
        int result = Check((byte*)native, target);
        if (result != 0) return result;

        byte* local = stackalloc byte[24];
        result = Check(local, target);
        if (result != 0) return 20 + result;

        Marshal.StructureToPtr(new Marshalled { P = target, B = true }, native, false);
        if (Marshal.ReadIntPtr(native) != target) return 40;
        Marshal.WriteIntPtr(native, target + 1);
        if (Marshal.PtrToStructure<Marshalled>(native).P != target + 1) return 41;

        Marshal.FreeHGlobal(native);
        Marshal.FreeHGlobal(target);
        return 0;
    }
}
