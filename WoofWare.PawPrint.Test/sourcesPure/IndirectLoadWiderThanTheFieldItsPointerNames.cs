using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

public unsafe class Program
{
    // An indirect load reads as many bytes as its opcode says, from the address it is handed. The
    // pointer's type decides nothing: C# changes a pointer's type without emitting an instruction,
    // so `*(int*)p`, with `p` the address of a one-byte field, is `ldind.i4` at that address, and
    // it reads the four bytes there: the field and the three that follow it in whatever holds it.
    //
    // Every storage below holds the byte 0x81 + i at offset i, so each load has one right answer,
    // and it is computed here from the offset alone.

    private struct Sixteen
    {
        public byte B0, B1, B2, B3, B4, B5, B6, B7, B8, B9, B10, B11, B12, B13, B14, B15;

        public static Sixteen Make()
        {
            Sixteen s;
            s.B0 = 0x81; s.B1 = 0x82; s.B2 = 0x83; s.B3 = 0x84;
            s.B4 = 0x85; s.B5 = 0x86; s.B6 = 0x87; s.B7 = 0x88;
            s.B8 = 0x89; s.B9 = 0x8A; s.B10 = 0x8B; s.B11 = 0x8C;
            s.B12 = 0x8D; s.B13 = 0x8E; s.B14 = 0x8F; s.B15 = 0x90;
            return s;
        }
    }

    private class Holder
    {
        public int Before;
        public Sixteen Value;
    }

    private struct Outer
    {
        public int Before;
        public Sixteen Value;
        public int After;
    }

    private struct Widths
    {
        public short A;
        public short B;
        public int C;
        public long D;
    }

    private struct Kinds
    {
        public byte X;
        public byte Y;
        public char C;
        public float F;
        public double D;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct Overlapped
    {
        [FieldOffset(0)] public long Whole;
        [FieldOffset(0)] public byte B0;
        [FieldOffset(2)] public byte B2;
        [FieldOffset(8)] public long Next;
    }

    private struct Buffer
    {
        public fixed byte Bytes[16];
    }

    private static Sixteen s_static;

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

    private static int FieldOfALocal()
    {
        Sixteen s = Sixteen.Make();

        int r = Loads(&s.B0, 0);
        if (r != 0) return r;
        return Loads(&s.B2, 2);
    }

    // The pointer held in a local of the wider type, and not held in anything.
    private static int PointerLocalAndPointerExpression()
    {
        Sixteen s = Sixteen.Make();

        int* q = (int*)&s.B0;
        if (*q != unchecked((int)0x84838281)) return 1;
        if (Unsafe.As<int, int>(ref *q) != unchecked((int)0x84838281)) return 2;
        if (Unsafe.AsRef<int>(q) != unchecked((int)0x84838281)) return 3;
        if (Unsafe.As<int, uint>(ref *q) != 0x84838281) return 4;
        if (q[1] != unchecked((int)0x88878685)) return 5;

        if (*(int*)&s.B0 != unchecked((int)0x84838281)) return 6;
        if (*(long*)&s.B2 != unchecked((long)0x8A89888786858483)) return 7;
        if (*(short*)&s.B14 != unchecked((short)0x908F)) return 8;
        return 0;
    }

    private static int FieldOfAnObjectsField()
    {
        Holder h = new Holder();
        h.Value = Sixteen.Make();

        fixed (byte* p = &h.Value.B0)
        {
            int r = Loads(p, 0);
            if (r != 0) return r;
        }

        fixed (byte* p = &h.Value.B2)
        {
            return Loads(p, 2);
        }
    }

    private static int FieldOfAStatic()
    {
        s_static = Sixteen.Make();

        fixed (byte* p = &s_static.B0)
        {
            int r = Loads(p, 0);
            if (r != 0) return r;
        }

        fixed (byte* p = &s_static.B2)
        {
            return Loads(p, 2);
        }
    }

    private static int FieldOfAnArrayElement()
    {
        Sixteen[] array = new Sixteen[3];
        array[1] = Sixteen.Make();

        fixed (byte* p = &array[1].B0)
        {
            int r = Loads(p, 0);
            if (r != 0) return r;
        }

        fixed (byte* p = &array[1].B2)
        {
            return Loads(p, 2);
        }
    }

    // An array's elements are contiguous, so a load that starts in the last bytes of one element
    // ends in the first bytes of the next.
    private static int AcrossArrayElements()
    {
        Sixteen[] array = new Sixteen[3];
        array[0] = Sixteen.Make();
        array[1] = Sixteen.Make();

        fixed (byte* p = &array[0].B14)
        {
            if (*(short*)p != unchecked((short)0x908F)) return 1;
            if (*(int*)p != unchecked((int)0x8281908F)) return 2;
            if (*(long*)p != unchecked((long)0x868584838281908F)) return 3;
        }

        fixed (byte* p = &array[1].B15)
        {
            if (*(short*)p != 0x0090) return 4;
            if (*(long*)p != 0x90) return 5;
        }

        return 0;
    }

    private static int FieldOfABox()
    {
        object box = Sixteen.Make();
        ref Sixteen s = ref Unsafe.Unbox<Sixteen>(box);

        fixed (byte* p = &s.B0)
        {
            int r = Loads(p, 0);
            if (r != 0) return r;
        }

        fixed (byte* p = &s.B2)
        {
            return Loads(p, 2);
        }
    }

    private static int FieldOfANestedStruct()
    {
        Outer o = default;
        o.Value = Sixteen.Make();

        int r = Loads(&o.Value.B0, 0);
        if (r != 0) return r;
        return Loads(&o.Value.B2, 2);
    }

    private static int FieldOfAnArgument(Sixteen s)
    {
        int r = Loads(&s.B0, 0);
        if (r != 0) return r;
        return Loads(&s.B2, 2);
    }

    // Fields wider than a byte, and of several widths: a load wider than the field it starts at
    // covers all of several fields, or all of one and part of the next.
    private static int FieldsOfSeveralWidths()
    {
        Widths w;
        w.A = unchecked((short)Expected(0, 2));
        w.B = unchecked((short)Expected(2, 2));
        w.C = unchecked((int)Expected(4, 4));
        w.D = unchecked((long)Expected(8, 8));

        int r = Loads((byte*)&w.A, 0, 4);
        if (r != 0) return r;
        r = Loads((byte*)&w.B, 2, 4);
        if (r != 0) return r;
        return Loads((byte*)&w.C, 4, 8);
    }

    // Fields that are not integers: a load wider than a `char` or a `float`, through its address,
    // reads its bytes and the ones after them.
    private static int FieldsOfSeveralKinds()
    {
        Kinds k;
        k.X = 0x81;
        k.Y = 0x82;
        k.C = (char)Expected(2, 2);
        k.F = BitConverter.UInt32BitsToSingle((uint)Expected(4, 4));
        k.D = BitConverter.UInt64BitsToDouble(Expected(8, 8));

        int r = Loads(&k.X, 0);
        if (r != 0) return r;
        r = Loads((byte*)&k.C, 2, 4);
        if (r != 0) return r;
        return Loads((byte*)&k.F, 4, 8);
    }

    private static int FieldOverlappingAnother()
    {
        Overlapped o = default;
        o.Whole = unchecked((long)Expected(0, 8));
        o.Next = unchecked((long)Expected(8, 8));

        int r = Loads(&o.B0, 0);
        if (r != 0) return r;
        return Loads(&o.B2, 2);
    }

    private static int ElementOfAFixedBuffer()
    {
        Buffer b;

        for (int i = 0; i < 16; i++)
        {
            b.Bytes[i] = (byte)(0x81 + i);
        }

        int r = Loads(&b.Bytes[0], 0);
        if (r != 0) return r;
        return Loads(&b.Bytes[2], 2);
    }

    public static int Main(string[] args)
    {
        int r = FieldOfALocal();
        if (r != 0) return r;
        r = PointerLocalAndPointerExpression();
        if (r != 0) return 16 + r;
        r = FieldOfAnObjectsField();
        if (r != 0) return 32 + r;
        r = FieldOfAStatic();
        if (r != 0) return 48 + r;
        r = FieldOfAnArrayElement();
        if (r != 0) return 64 + r;
        r = FieldOfABox();
        if (r != 0) return 80 + r;
        r = FieldOfANestedStruct();
        if (r != 0) return 96 + r;
        r = FieldOfAnArgument(Sixteen.Make());
        if (r != 0) return 112 + r;
        r = FieldsOfSeveralWidths();
        if (r != 0) return 128 + r;
        r = FieldsOfSeveralKinds();
        if (r != 0) return 144 + r;
        r = FieldOverlappingAnother();
        if (r != 0) return 160 + r;
        r = ElementOfAFixedBuffer();
        if (r != 0) return 176 + r;
        r = AcrossArrayElements();
        if (r != 0) return 192 + r;
        return 0;
    }
}
