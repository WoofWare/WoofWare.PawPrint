using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

public unsafe class Program
{
    // `Unsafe.As<TFrom, TTo>(ref TFrom)` handed a pointer where its byref parameter goes. C# writes
    // `ref *p` as the pointer itself, with no conversion, so what the method receives is a native
    // int, and it answers with a byref to the same address: the storage the pointer was taken
    // from, null, or an address nothing is known about, which stays that address until something
    // reads through it.

    private static nint Opaque(nint value)
    {
        return value;
    }

    // The control: a pointer local holds the byref it was pinned from, and never was a native int.
    private static int ThroughAPointerLocal()
    {
        byte[] bytes = new byte[8] { 1, 2, 3, 4, 5, 6, 7, 8 };

        fixed (byte* p = bytes)
        {
            ref int r = ref Unsafe.As<byte, int>(ref *p);
            if (r != 0x04030201) return 1;
            r = 0x0A0B0C0D;
        }

        if (bytes[0] != 0x0D || bytes[3] != 0x0A || bytes[4] != 5) return 2;
        return 0;
    }

    private static int ThroughANativeIntOfAnArray()
    {
        byte[] bytes = new byte[8] { 1, 2, 3, 4, 5, 6, 7, 8 };

        fixed (byte* p = bytes)
        {
            nint address = (nint)p;

            ref int r = ref Unsafe.As<byte, int>(ref *(byte*)address);
            if (r != 0x04030201) return 10;
            r = 0x0A0B0C0D;
            if (bytes[0] != 0x0D || bytes[3] != 0x0A || bytes[4] != 5) return 11;

            // The same type on both sides changes nothing, and is the same place.
            ref byte b = ref Unsafe.As<byte, byte>(ref *(byte*)address);
            if (!Unsafe.AreSame(ref b, ref bytes[0])) return 12;
            b = 0x7F;
            if (bytes[0] != 0x7F) return 13;

            // Both spellings of one address are one byref.
            if (!Unsafe.AreSame(ref r, ref Unsafe.As<byte, int>(ref *p))) return 14;
            if (!Unsafe.AreSame(ref r, ref Unsafe.As<byte, int>(ref bytes[0]))) return 15;

            // A wider element type than the storage has.
            ref short s = ref Unsafe.As<byte, short>(ref *(byte*)Opaque(address));
            if (s != 0x0C7F) return 16;
        }

        return 0;
    }

    // The pointer's own type says nothing about the storage: here it is the same on both sides of
    // the call, and neither side is what the array holds.
    private static int SameTypeOverStorageOfAnotherType()
    {
        int[] ints = new int[2] { 0x04030201, 0x08070605 };

        fixed (int* p = ints)
        {
            nint address = (nint)p;

            ref byte b = ref Unsafe.As<byte, byte>(ref *(byte*)address);
            if (b != 1) return 60;
            b = 0x7F;
            if (ints[0] != 0x0403027F) return 61;
            if (Unsafe.Add(ref b, 5) != 6) return 62;

            ref long l = ref Unsafe.As<long, long>(ref *(long*)address);
            if (l != 0x080706050403027FL) return 63;
            l = 0x1122334455667788L;
            if (ints[0] != 0x55667788 || ints[1] != 0x11223344) return 64;

            ref short s = ref Unsafe.As<byte, short>(ref *(byte*)(address + 2));
            if (s != 0x5566) return 65;
        }

        return 0;
    }

    private struct FourBytes
    {
        public byte A;
        public byte B;
        public byte C;
        public byte D;
    }

    // Nor is the storage an array: the address of one byte field, viewed as the four it begins.
    private static int SameTypeOverAFieldOfAnotherType()
    {
        FourBytes f = new FourBytes { A = 1, B = 2, C = 3, D = 4 };
        nint address = (nint)(&f.A);

        ref int r = ref Unsafe.As<int, int>(ref *(int*)address);
        if (r != 0x04030201) return 70;
        r = 0x0A0B0C0D;
        if (f.A != 0x0D || f.B != 0x0C || f.C != 0x0B || f.D != 0x0A) return 71;

        ref short s = ref Unsafe.As<short, short>(ref *(short*)(address + 2));
        if (s != 0x0A0B) return 72;
        return 0;
    }

    private static int ThroughANativeIntOfNativeMemory()
    {
        byte* block = (byte*)NativeMemory.AllocZeroed(16);

        try
        {
            nint address = (nint)block;
            Unsafe.As<byte, long>(ref *(byte*)address) = 0x0102030405060708L;
            if (block[0] != 8 || block[7] != 1 || block[8] != 0) return 20;
            if (Unsafe.As<byte, long>(ref *(byte*)address) != 0x0102030405060708L) return 21;
            if (Unsafe.As<byte, int>(ref *(byte*)address) != 0x05060708) return 22;
        }
        finally
        {
            NativeMemory.Free(block);
        }

        return 0;
    }

    private static int ThroughANativeIntOfTheStack()
    {
        byte* block = stackalloc byte[8];

        for (int i = 0; i < 8; i++)
        {
            block[i] = (byte)(i + 1);
        }

        nint address = (nint)block;
        if (Unsafe.As<byte, int>(ref *(byte*)address) != 0x04030201) return 30;
        Unsafe.As<byte, int>(ref *(byte*)address) = 0x11223344;
        if (block[0] != 0x44 || block[3] != 0x11 || block[4] != 5) return 31;
        return 0;
    }

    // A null pointer is a null byref, whichever types it is viewed as.
    private static int Null()
    {
        if (!Unsafe.IsNullRef(ref Unsafe.As<byte, int>(ref *(byte*)null))) return 40;
        if (!Unsafe.IsNullRef(ref Unsafe.As<byte, byte>(ref *(byte*)null))) return 41;
        if (!Unsafe.IsNullRef(ref Unsafe.As<byte, int>(ref *(byte*)Opaque(0)))) return 42;
        if (!Unsafe.IsNullRef(ref Unsafe.As<long, Guid>(ref *(long*)Opaque(0)))) return 43;

        if (!Unsafe.AreSame(ref Unsafe.As<byte, int>(ref *(byte*)null), ref Unsafe.NullRef<int>())) return 44;
        return 0;
    }

    // An address nothing is known about is carried, not refused: nothing here reads through it.
    private static int AddressWithNoProvenance()
    {
        ref int r = ref Unsafe.As<byte, int>(ref *(byte*)Opaque(0x1000));
        if (Unsafe.IsNullRef(ref r)) return 50;
        if (!Unsafe.AreSame(ref r, ref Unsafe.AsRef<int>((void*)0x1000))) return 51;
        if (Unsafe.AreSame(ref r, ref Unsafe.AsRef<int>((void*)0x1004))) return 52;

        ref byte b = ref Unsafe.As<byte, byte>(ref *(byte*)Opaque(0x1000));
        if (Unsafe.IsNullRef(ref b)) return 53;
        if (!Unsafe.AreSame(ref b, ref Unsafe.AsRef<byte>((void*)0x1000))) return 54;

        // The address comes back out as the number that went in.
        if ((nint)Unsafe.AsPointer(ref r) != 0x1000) return 55;
        if (Unsafe.ByteOffset(ref Unsafe.NullRef<int>(), ref r) != 0x1000) return 56;
        return 0;
    }

    public static int Main(string[] args)
    {
        int r = ThroughAPointerLocal();
        if (r != 0) return r;
        r = ThroughANativeIntOfAnArray();
        if (r != 0) return r;
        r = SameTypeOverStorageOfAnotherType();
        if (r != 0) return r;
        r = SameTypeOverAFieldOfAnotherType();
        if (r != 0) return r;
        r = ThroughANativeIntOfNativeMemory();
        if (r != 0) return r;
        r = ThroughANativeIntOfTheStack();
        if (r != 0) return r;
        r = Null();
        if (r != 0) return r;
        r = AddressWithNoProvenance();
        if (r != 0) return r;
        return 0;
    }
}
