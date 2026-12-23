using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

public unsafe class Program
{
    // Storing a pointer replaces the eight bytes it covers, whatever values they were written as, and
    // leaves every other byte alone. PawPrint keeps a pointer in raw memory as a typed cell, since it
    // has no bytes, so the store must displace the narrower cells beneath it.
    struct Holder { public int* P; public int A; public int B; }

    // The `bool` makes marshalling go through a stub, field by field.
    struct Marshalled { public IntPtr P; public bool B; }

    const int Size = 40;
    const byte Soil = 0xAB;

    // Soil every byte without writing a value of any width, so that the values a check writes next are
    // the only ones there.
    static void Blank(byte* m) => Unsafe.InitBlock(m, Soil, Size);

    // Write every byte as a value of its own.
    static void Fill(byte* m)
    {
        // Every pointer from an earlier check goes first: PawPrint refuses to store part of one.
        Unsafe.InitBlock(m, 0, Size);
        for (int i = 0; i < Size; i++) Marshal.WriteByte((IntPtr)m, i, Soil);
    }

    static bool SoiledOutside(byte* m, int start, int end)
    {
        for (int i = 0; i < Size; i++)
        {
            if ((i < start || i >= end) && m[i] != Soil) return false;
        }
        return true;
    }

    static int Check(byte* m, int* target)
    {
        // Over single bytes.
        Fill(m);
        *(int**)(m + 8) = target;
        if (*(int**)(m + 8) != target) return 1;
        if (**(int**)(m + 8) != 42) return 2;
        if (!SoiledOutside(m, 8, 16)) return 3;

        // Over a mixture of widths.
        Blank(m);
        *(short*)(m + 8) = 0x1122;
        *(short*)(m + 10) = 0x3344;
        *(int*)(m + 12) = 0x55667788;
        *(int*)(m + 16) = 0x0A0B0C0D;
        *(int**)(m + 8) = target;
        if (**(int**)(m + 8) != 42) return 4;
        if (*(int*)(m + 16) != 0x0A0B0C0D) return 5;
        if (!SoiledOutside(m, 8, 20)) return 6;

        // Over the end of one value and the start of another, whose other bytes survive.
        Blank(m);
        *(int*)(m + 6) = 0x11223344;
        *(int*)(m + 14) = 0x55667788;
        *(int**)(m + 8) = target;
        if (**(int**)(m + 8) != 42) return 7;
        if (m[6] != 0x44 || m[7] != 0x33) return 8;
        if (m[16] != 0x66 || m[17] != 0x55) return 9;
        if (!SoiledOutside(m, 6, 18)) return 10;

        // The same address and a wider store than the value there.
        Blank(m);
        *(int*)(m + 8) = 0x11223344;
        *(IntPtr*)(m + 8) = (IntPtr)target;
        if (*(int**)(m + 8) != target) return 11;
        if (!SoiledOutside(m, 8, 16)) return 12;

        // Through a span, whose elements are reached through a view of the memory.
        Fill(m);
        new Span<IntPtr>(m, Size / sizeof(IntPtr))[1] = (IntPtr)target;
        if (*(int**)(m + 8) != target) return 13;
        if (!SoiledOutside(m, 8, 16)) return 14;

        // As an `int64`, which is how `WriteIntPtr` stores.
        Fill(m);
        Marshal.WriteIntPtr((IntPtr)m, 8, (IntPtr)target);
        if (*(int**)(m + 8) != target) return 15;
        if (!SoiledOutside(m, 8, 16)) return 16;

        // A whole struct holding a pointer, over single bytes and then over a mixture.
        Fill(m);
        *(Holder*)(m + 8) = new Holder { P = target, A = 7, B = 9 };
        if (((Holder*)(m + 8))->P != target) return 17;
        if (((Holder*)(m + 8))->A != 7 || *(int*)(m + 20) != 9) return 18;
        if (!SoiledOutside(m, 8, 24)) return 19;

        Blank(m);
        *(short*)(m + 7) = 0x1122;
        *(int*)(m + 12) = 0x33445566;
        *(long*)(m + 18) = 0x0102030405060708;
        *(Holder*)(m + 8) = new Holder { P = target, A = 7, B = 9 };
        if (*(*(Holder*)(m + 8)).P != 42) return 20;
        if (*(int*)(m + 16) != 7 || *(int*)(m + 20) != 9) return 21;
        if (m[7] != 0x22 || m[24] != 0x02 || m[25] != 0x01) return 22;
        if (!SoiledOutside(m, 7, 26)) return 23;

        // A pointer field of a struct already stored there changes only that field.
        int other = 43;
        ((Holder*)(m + 8))->P = &other;
        if (*((Holder*)(m + 8))->P != 43) return 24;
        if (((Holder*)(m + 8))->A != 7 || ((Holder*)(m + 8))->B != 9) return 25;

        // Marshalling field by field. The `bool` is written as a four-byte BOOL.
        Fill(m);
        Marshal.StructureToPtr(new Marshalled { P = (IntPtr)target, B = true }, (IntPtr)(m + 8), false);
        if (*(int**)(m + 8) != target) return 26;
        if (*(int*)(m + 16) != 1) return 27;
        if (!SoiledOutside(m, 8, 24)) return 28;
        Marshalled back = Marshal.PtrToStructure<Marshalled>((IntPtr)(m + 8));
        if (*(int*)back.P != 42 || !back.B) return 29;

        return 0;
    }

    public static int Main(string[] args)
    {
        int local = 42;

        byte* stack = stackalloc byte[Size];
        int result = Check(stack, &local);
        if (result != 0) return result;

        IntPtr native = Marshal.AllocHGlobal(Size);
        result = Check((byte*)native, &local);
        Marshal.FreeHGlobal(native);
        return result == 0 ? 0 : 100 + result;
    }
}
