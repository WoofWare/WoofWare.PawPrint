using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

public unsafe class Program
{
    // A pointer or an object reference is not a number, and nor is the storage that holds one. A
    // load that reaches none of its bytes does not ask what number it would be: `*(ushort*)&s.B6`,
    // with `s` holding eight one-byte fields and a pointer, reads `B6` and `B7` and nothing else.
    //
    // Every storage below holds the byte 0x81 + i at offset i, apart from its pointers and
    // references, so each load has one right answer, and it is computed here from the offset alone.

    private struct BesideAPointer
    {
        public byte B0, B1, B2, B3, B4, B5, B6, B7;
        public int* Pointer;

        public static BesideAPointer Make(int* pointer)
        {
            BesideAPointer s;
            s.B0 = 0x81; s.B1 = 0x82; s.B2 = 0x83; s.B3 = 0x84;
            s.B4 = 0x85; s.B5 = 0x86; s.B6 = 0x87; s.B7 = 0x88;
            s.Pointer = pointer;
            return s;
        }
    }

    // The runtime lays a struct holding an object reference out as it likes, and puts the
    // reference first. The eight one-byte fields stay together and in order, and no load below
    // leaves them.
    private struct BesideAReference
    {
        public byte B0, B1, B2, B3, B4, B5, B6, B7;
        public object Reference;

        public static BesideAReference Make(object reference)
        {
            BesideAReference s;
            s.B0 = 0x81; s.B1 = 0x82; s.B2 = 0x83; s.B3 = 0x84;
            s.B4 = 0x85; s.B5 = 0x86; s.B6 = 0x87; s.B7 = 0x88;
            s.Reference = reference;
            return s;
        }
    }

    [StructLayout(LayoutKind.Explicit)]
    private class ObjectBesideAReference
    {
        [FieldOffset(0)] public byte B0;
        [FieldOffset(1)] public byte B1;
        [FieldOffset(2)] public byte B2;
        [FieldOffset(3)] public byte B3;
        [FieldOffset(4)] public byte B4;
        [FieldOffset(5)] public byte B5;
        [FieldOffset(6)] public byte B6;
        [FieldOffset(7)] public byte B7;
        [FieldOffset(8)] public object Reference;
    }

    // Twenty-four bytes with no padding, the pointer in the middle eight. `Make(at, ...)` is the
    // one whose first byte is at offset `at` of the storage holding it.
    private struct AroundAPointer
    {
        public long Head;
        public int* Pointer;
        public long Tail;

        public static AroundAPointer Make(int at, int* pointer)
        {
            AroundAPointer s;
            s.Head = unchecked((long)Expected(at, 8));
            s.Pointer = pointer;
            s.Tail = unchecked((long)Expected(at + 16, 8));
            return s;
        }
    }

    private static BesideAReference s_besideAReference;

    // The `count` bytes at `offset`, read little-endian.
    private static ulong Expected(int offset, int count)
    {
        ulong result = 0;

        for (int i = count - 1; i >= 0; i--)
        {
            result = (result << 8) | (ulong)(byte)(0x81 + offset + i);
        }

        return result;
    }

    // Every width and signedness of `ldind` that reads at least `atLeast` bytes, through a pointer
    // to the byte at `offset`. Reads at most eight bytes.
    private static int Loads(byte* p, int offset, int atLeast)
    {
        if (atLeast <= 1)
        {
            if (*(sbyte*)p != unchecked((sbyte)Expected(offset, 1))) return 1;
            if (*p != (byte)Expected(offset, 1)) return 2;
        }

        if (atLeast <= 2)
        {
            if (*(short*)p != unchecked((short)Expected(offset, 2))) return 3;
            if (*(ushort*)p != (ushort)Expected(offset, 2)) return 4;
            if (*(char*)p != (char)Expected(offset, 2)) return 5;
        }

        if (atLeast <= 4)
        {
            if (*(int*)p != unchecked((int)Expected(offset, 4))) return 6;
            if (*(uint*)p != (uint)Expected(offset, 4)) return 7;
            if (BitConverter.SingleToUInt32Bits(*(float*)p) != (uint)Expected(offset, 4)) return 8;

            // Neither of these changes the address or reads anything: the load that follows is
            // the same `ldind.i4`.
            if (Unsafe.As<int, int>(ref *(int*)p) != unchecked((int)Expected(offset, 4))) return 9;
            if (Unsafe.AsRef<int>(p) != unchecked((int)Expected(offset, 4))) return 10;
        }

        if (*(long*)p != unchecked((long)Expected(offset, 8))) return 11;
        if (*(ulong*)p != Expected(offset, 8)) return 12;
        if (*(nint*)p != unchecked((nint)(long)Expected(offset, 8))) return 13;
        if (*(nuint*)p != (nuint)Expected(offset, 8)) return 14;
        if (BitConverter.DoubleToUInt64Bits(*(double*)p) != Expected(offset, 8)) return 15;
        return 0;
    }

    // Through a pointer to a one-byte field, where every load but the one-byte ones is wider than
    // the field.
    private static int Loads(byte* p, int offset)
    {
        return Loads(p, offset, 1);
    }

    private static int FieldBesideAPointer()
    {
        int target = 5;
        BesideAPointer s = BesideAPointer.Make(&target);

        int r = Loads(&s.B0, 0);
        if (r != 0) return r;
        if (*(short*)&s.B6 != unchecked((short)Expected(6, 2))) return 3;
        if (*(int*)&s.B4 != unchecked((int)Expected(4, 4))) return 6;
        return *s.Pointer == 5 ? 0 : 15;
    }

    private static int FieldBesideAReference()
    {
        BesideAReference s = BesideAReference.Make("held");

        int r = Loads(&s.B0, 0);
        if (r != 0) return r;
        if (*(short*)&s.B6 != unchecked((short)Expected(6, 2))) return 3;
        if (*(int*)&s.B4 != unchecked((int)Expected(4, 4))) return 6;
        return (string)s.Reference == "held" ? 0 : 15;
    }

    // The same struct in each place a struct can be stored other than a local.
    private static int FieldBesideAReferenceElsewhere()
    {
        s_besideAReference = BesideAReference.Make("static");

        fixed (byte* p = &s_besideAReference.B0)
        {
            if (Loads(p, 0) != 0) return 1;
        }

        BesideAReference[] array = new BesideAReference[3];
        array[1] = BesideAReference.Make("element");

        fixed (byte* p = &array[1].B0)
        {
            if (Loads(p, 0) != 0) return 2;
        }

        fixed (byte* p = &array[1].B6)
        {
            if (*(ushort*)p != (ushort)Expected(6, 2)) return 3;
        }

        object box = BesideAReference.Make("boxed");
        ref BesideAReference unboxed = ref Unsafe.Unbox<BesideAReference>(box);

        fixed (byte* p = &unboxed.B0)
        {
            if (Loads(p, 0) != 0) return 4;
        }

        fixed (byte* p = &unboxed.B6)
        {
            if (*(ushort*)p != (ushort)Expected(6, 2)) return 5;
        }

        if ((string)s_besideAReference.Reference != "static") return 6;
        if ((string)array[1].Reference != "element") return 7;
        if ((string)unboxed.Reference != "boxed") return 8;
        return 0;
    }

    // A load wider than a field of an object leaves the field for the object's other fields, one
    // of which is a reference.
    private static int FieldOfAnObjectBesideAReference()
    {
        ObjectBesideAReference o = new ObjectBesideAReference();
        o.B0 = 0x81; o.B1 = 0x82; o.B2 = 0x83; o.B3 = 0x84;
        o.B4 = 0x85; o.B5 = 0x86; o.B6 = 0x87; o.B7 = 0x88;
        o.Reference = "held";

        fixed (byte* p = &o.B0)
        {
            int r = Loads(p, 0);
            if (r != 0) return r;
        }

        fixed (byte* p = &o.B6)
        {
            if (*(ushort*)p != (ushort)Expected(6, 2)) return 4;
        }

        fixed (byte* p = &o.B4)
        {
            if (*(int*)p != unchecked((int)Expected(4, 4))) return 6;
        }

        return (string)o.Reference == "held" ? 0 : 15;
    }

    // A load that starts in the last bytes of one element and ends in the first bytes of the next
    // reaches neither element's pointer.
    private static int AcrossArrayElementsHoldingPointers()
    {
        int target = 5;
        AroundAPointer[] array = new AroundAPointer[2];
        array[0] = AroundAPointer.Make(0, &target);
        array[1] = AroundAPointer.Make(24, &target);

        fixed (long* tail = &array[0].Tail)
        {
            byte* p = (byte*)tail;
            if (*(ushort*)(p + 7) != (ushort)Expected(23, 2)) return 4;
            int r = Loads(p + 7, 23);
            if (r != 0) return r;
            r = Loads(p + 4, 20);
            if (r != 0) return r;
            r = Loads(p + 1, 17);
            if (r != 0) return r;

            // Part of `Tail`, and all of it.
            if (*(int*)p != unchecked((int)Expected(16, 4))) return 6;
            if (*(ushort*)(p + 5) != (ushort)Expected(21, 2)) return 4;
            if (*(ulong*)p != Expected(16, 8)) return 12;
        }

        fixed (long* head = &array[1].Head)
        {
            byte* p = (byte*)head;
            if (*(int*)(p + 4) != unchecked((int)Expected(28, 4))) return 6;
            if (*(ushort*)(p + 1) != (ushort)Expected(25, 2)) return 4;
            if (*(ulong*)p != Expected(24, 8)) return 12;
        }

        return *array[0].Pointer == 5 && *array[1].Pointer == 5 ? 0 : 15;
    }

    // Two of them side by side in memory that is not an array's: `block` is forty-eight bytes.
    private static int AcrossStructsInABlock(AroundAPointer* block)
    {
        int target = 5;
        block[0] = AroundAPointer.Make(0, &target);
        block[1] = AroundAPointer.Make(24, &target);

        byte* p = (byte*)block;
        int r = Loads(p, 0);
        if (r != 0) return r;
        if (*(ushort*)(p + 6) != (ushort)Expected(6, 2)) return 4;
        if (*(int*)(p + 4) != unchecked((int)Expected(4, 4))) return 6;
        if (*(ushort*)(p + 23) != (ushort)Expected(23, 2)) return 4;
        r = Loads(p + 23, 23);
        if (r != 0) return r;
        r = Loads(p + 20, 20);
        if (r != 0) return r;
        r = Loads((byte*)&block[0].Tail + 7, 23);
        if (r != 0) return r;
        r = Loads(p + 40, 40);
        if (r != 0) return r;
        return *block[0].Pointer == 5 && *block[1].Pointer == 5 ? 0 : 15;
    }

    private static int AcrossStructsInStackMemory()
    {
        AroundAPointer* block = stackalloc AroundAPointer[2];
        return AcrossStructsInABlock(block);
    }

    private static int AcrossStructsInNativeMemory()
    {
        AroundAPointer* block = (AroundAPointer*)NativeMemory.Alloc((nuint)(2 * sizeof(AroundAPointer)));

        try
        {
            return AcrossStructsInABlock(block);
        }
        finally
        {
            NativeMemory.Free(block);
        }
    }

    // A null reference is eight zero bytes.
    private static int BytesOfANullReference()
    {
        BesideAReference s = BesideAReference.Make(null);
        if (Unsafe.As<object, long>(ref s.Reference) != 0) return 1;
        if (Unsafe.As<object, int>(ref s.Reference) != 0) return 2;
        if (Unsafe.Add(ref Unsafe.As<object, byte>(ref s.Reference), 7) != 0) return 3;

        object[] array = new object[2];
        if (Unsafe.As<object, long>(ref array[1]) != 0) return 4;
        if (Unsafe.Add(ref Unsafe.As<object, ushort>(ref array[0]), 3) != 0) return 5;
        return 0;
    }

    public static int Main(string[] args)
    {
        int r = FieldBesideAPointer();
        if (r != 0) return r;
        r = FieldBesideAReference();
        if (r != 0) return 16 + r;
        r = FieldBesideAReferenceElsewhere();
        if (r != 0) return 32 + r;
        r = FieldOfAnObjectBesideAReference();
        if (r != 0) return 48 + r;
        r = AcrossArrayElementsHoldingPointers();
        if (r != 0) return 64 + r;
        r = AcrossStructsInStackMemory();
        if (r != 0) return 80 + r;
        r = AcrossStructsInNativeMemory();
        if (r != 0) return 96 + r;
        r = BytesOfANullReference();
        if (r != 0) return 112 + r;
        return 0;
    }
}
