using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

public unsafe class Program
{
    // A store writes as many bytes as its opcode, or the type its opcode names, says, at the
    // address it is handed. The pointer's type decides nothing: C# changes a pointer's type without
    // emitting an instruction, so `*(int*)p = v`, with `p` the address of a one-byte field, is
    // `stind.i4` at that address, and it writes four bytes there: the field and the three that
    // follow it in whatever holds it.
    //
    // Every storage below starts out holding the byte 0x81 + i at offset i. Each store writes the
    // low bytes of `Payload`, or zeroes, and then every byte of the storage is read back through
    // the storage's own fields and never through a pointer wider than a byte. The bytes the store
    // covers must be the payload's, and every other byte must be what it was.

    private const ulong Payload = 0xA1A2A3A4A5A6A7A8;

    private struct Pair
    {
        public short X;
        public short Y;
    }

    // `stobj !!T`.
    private static void StoreObject<T>(T* p, T value) where T : unmanaged
    {
        *p = value;
    }

    // `initobj !!T`.
    private static void Clear<T>(T* p) where T : unmanaged
    {
        *p = default;
    }

    private const int StoreCount = 25;

    // Performs store number `store` at `p`. `count` is how many bytes it writes, and the result
    // is the value whose low `count` bytes, least significant first, they are.
    private static ulong Store(int store, byte* p, out int count)
    {
        switch (store)
        {
            // `stind` of each width.
            case 0: *(sbyte*)p = unchecked((sbyte)Payload); count = 1; return Payload;
            case 1: *(short*)p = unchecked((short)Payload); count = 2; return Payload;
            case 2: *(char*)p = unchecked((char)Payload); count = 2; return Payload;
            case 3: *(int*)p = unchecked((int)Payload); count = 4; return Payload;
            case 4: *(long*)p = unchecked((long)Payload); count = 8; return Payload;
            case 5: *(nint*)p = unchecked((nint)(long)Payload); count = 8; return Payload;
            case 6: *(float*)p = BitConverter.UInt32BitsToSingle(unchecked((uint)Payload)); count = 4; return Payload;
            case 7: *(double*)p = BitConverter.UInt64BitsToDouble(Payload); count = 8; return Payload;

            // `stobj` of a type parameter, and of a struct.
            case 8: StoreObject<byte>(p, unchecked((byte)Payload)); count = 1; return Payload;
            case 9: StoreObject<short>((short*)p, unchecked((short)Payload)); count = 2; return Payload;
            case 10: StoreObject<int>((int*)p, unchecked((int)Payload)); count = 4; return Payload;
            case 11: StoreObject<long>((long*)p, unchecked((long)Payload)); count = 8; return Payload;
            case 12: StoreObject<double>((double*)p, BitConverter.UInt64BitsToDouble(Payload)); count = 8; return Payload;
            case 13:
            {
                Pair pair;
                pair.X = unchecked((short)Payload);
                pair.Y = unchecked((short)(Payload >> 16));
                StoreObject<Pair>((Pair*)p, pair);
                count = 4;
                return Payload;
            }
            case 14:
            {
                Pair pair;
                pair.X = unchecked((short)Payload);
                pair.Y = unchecked((short)(Payload >> 16));
                *(Pair*)p = pair;
                count = 4;
                return Payload;
            }

            // `Unsafe.Write<T>`'s body is `stobj !!T`; `WriteUnaligned<T>`'s is the same behind an
            // `unaligned.` prefix.
            case 15: Unsafe.Write<int>(p, unchecked((int)Payload)); count = 4; return Payload;
            case 16: Unsafe.Write<long>(p, unchecked((long)Payload)); count = 8; return Payload;
            case 17: Unsafe.WriteUnaligned<int>(p, unchecked((int)Payload)); count = 4; return Payload;
            case 18: Unsafe.WriteUnaligned<long>(p, unchecked((long)Payload)); count = 8; return Payload;

            // Neither of these changes the address: the store that follows is the same `stind`.
            case 19: Unsafe.AsRef<int>(p) = unchecked((int)Payload); count = 4; return Payload;
            case 20:
            {
                ref long r = ref *(long*)p;
                r = unchecked((long)Payload);
                count = 8;
                return Payload;
            }

            // `initobj` of a type parameter, and of a struct.
            case 21: Clear<short>((short*)p); count = 2; return 0;
            case 22: Clear<int>((int*)p); count = 4; return 0;
            case 23: Clear<long>((long*)p); count = 8; return 0;
            case 24: *(Pair*)p = default; count = 4; return 0;
        }

        throw new InvalidOperationException("no such store");
    }

    // The byte at offset `i` of a storage after a store of the low `count` bytes of `value` at
    // `offset`.
    private static byte Expected(int i, int offset, int count, ulong value)
    {
        if (i >= offset && i < offset + count)
        {
            return unchecked((byte)(value >> (8 * (i - offset))));
        }

        return unchecked((byte)(0x81 + i));
    }

    // The `count` bytes that start out at `offset`, as the little-endian number they are.
    private static ulong Initial(int offset, int count)
    {
        ulong result = 0;

        for (int i = count - 1; i >= 0; i--)
        {
            result = (result << 8) | (ulong)(byte)(0x81 + offset + i);
        }

        return result;
    }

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

        public byte At(int i)
        {
            switch (i)
            {
                case 0: return B0;
                case 1: return B1;
                case 2: return B2;
                case 3: return B3;
                case 4: return B4;
                case 5: return B5;
                case 6: return B6;
                case 7: return B7;
                case 8: return B8;
                case 9: return B9;
                case 10: return B10;
                case 11: return B11;
                case 12: return B12;
                case 13: return B13;
                case 14: return B14;
                default: return B15;
            }
        }

        // Whether this is what a `Make()` becomes after a store of the low `count` bytes of
        // `value` at `offset`.
        public bool Is(int offset, int count, ulong value)
        {
            for (int i = 0; i < 16; i++)
            {
                if (At(i) != Expected(i, offset, count, value)) return false;
            }

            return true;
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

        public static Widths Make()
        {
            Widths w;
            w.A = unchecked((short)Initial(0, 2));
            w.B = unchecked((short)Initial(2, 2));
            w.C = unchecked((int)Initial(4, 4));
            w.D = unchecked((long)Initial(8, 8));
            return w;
        }

        public byte At(int i)
        {
            if (i < 2) return unchecked((byte)(A >> (8 * i)));
            if (i < 4) return unchecked((byte)(B >> (8 * (i - 2))));
            if (i < 8) return unchecked((byte)(C >> (8 * (i - 4))));
            return unchecked((byte)(D >> (8 * (i - 8))));
        }
    }

    private struct Kinds
    {
        public byte X;
        public byte Y;
        public char C;
        public float F;
        public double D;

        public static Kinds Make()
        {
            Kinds k;
            k.X = 0x81;
            k.Y = 0x82;
            k.C = (char)Initial(2, 2);
            k.F = BitConverter.UInt32BitsToSingle((uint)Initial(4, 4));
            k.D = BitConverter.UInt64BitsToDouble(Initial(8, 8));
            return k;
        }

        public byte At(int i)
        {
            if (i == 0) return X;
            if (i == 1) return Y;
            if (i < 4) return unchecked((byte)(C >> (8 * (i - 2))));
            if (i < 8) return unchecked((byte)(BitConverter.SingleToUInt32Bits(F) >> (8 * (i - 4))));
            return unchecked((byte)(BitConverter.DoubleToUInt64Bits(D) >> (8 * (i - 8))));
        }
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct Overlapped
    {
        [FieldOffset(0)] public long Whole;
        [FieldOffset(0)] public byte B0;
        [FieldOffset(2)] public byte B2;
        [FieldOffset(8)] public long Next;

        public byte At(int i)
        {
            if (i < 8) return unchecked((byte)(Whole >> (8 * i)));
            return unchecked((byte)(Next >> (8 * (i - 8))));
        }
    }

    private struct Buffer
    {
        public fixed byte Bytes[16];
    }

    private class Bytes
    {
        public byte B0, B1, B2, B3, B4, B5, B6, B7, B8, B9, B10, B11, B12, B13, B14, B15;

        public Sixteen Copy()
        {
            Sixteen s;
            s.B0 = B0; s.B1 = B1; s.B2 = B2; s.B3 = B3;
            s.B4 = B4; s.B5 = B5; s.B6 = B6; s.B7 = B7;
            s.B8 = B8; s.B9 = B9; s.B10 = B10; s.B11 = B11;
            s.B12 = B12; s.B13 = B13; s.B14 = B14; s.B15 = B15;
            return s;
        }
    }

    private static Sixteen s_static;

    // Each of these returns 0, or one more than the number of the first store that went wrong.

    private static int FieldOfALocal(int offset)
    {
        for (int store = 0; store < StoreCount; store++)
        {
            Sixteen s = Sixteen.Make();
            ulong value = Store(store, offset == 0 ? &s.B0 : &s.B2, out int count);
            if (!s.Is(offset, count, value)) return 1 + store;
        }

        return 0;
    }

    private static int FieldOfAnObjectsField(int offset)
    {
        for (int store = 0; store < StoreCount; store++)
        {
            Holder h = new Holder();
            h.Before = 0x11223344;
            h.Value = Sixteen.Make();
            ulong value;
            int count;

            fixed (byte* p = &(offset == 0 ? ref h.Value.B0 : ref h.Value.B2))
            {
                value = Store(store, p, out count);
            }

            if (!h.Value.Is(offset, count, value)) return 1 + store;
            if (h.Before != 0x11223344) return 1 + store;
        }

        return 0;
    }

    private static int FieldOfAStatic(int offset)
    {
        for (int store = 0; store < StoreCount; store++)
        {
            s_static = Sixteen.Make();
            ulong value;
            int count;

            fixed (byte* p = &(offset == 0 ? ref s_static.B0 : ref s_static.B2))
            {
                value = Store(store, p, out count);
            }

            if (!s_static.Is(offset, count, value)) return 1 + store;
        }

        return 0;
    }

    private static int FieldOfAnArrayElement(int offset)
    {
        for (int store = 0; store < StoreCount; store++)
        {
            Sixteen[] array = new Sixteen[3];
            array[0] = Sixteen.Make();
            array[1] = Sixteen.Make();
            array[2] = Sixteen.Make();
            ulong value;
            int count;

            fixed (byte* p = &(offset == 0 ? ref array[1].B0 : ref array[1].B2))
            {
                value = Store(store, p, out count);
            }

            if (!array[1].Is(offset, count, value)) return 1 + store;
            if (!array[0].Is(0, 0, 0)) return 1 + store;
            if (!array[2].Is(0, 0, 0)) return 1 + store;
        }

        return 0;
    }

    // An array's elements are contiguous, so a store that starts in the last bytes of one element
    // ends in the first bytes of the next.
    private static int AcrossArrayElements()
    {
        for (int store = 0; store < StoreCount; store++)
        {
            Sixteen[] array = new Sixteen[3];
            array[0] = Sixteen.Make();
            array[1] = Sixteen.Make();
            array[2] = Sixteen.Make();
            ulong value;
            int count;

            fixed (byte* p = &array[1].B14)
            {
                value = Store(store, p, out count);
            }

            for (int i = 0; i < 16; i++)
            {
                // Element 2's byte `i` is 16 bytes on from element 1's, and started out the same.
                byte inFirst = i >= 14 && i < 14 + count ? unchecked((byte)(value >> (8 * (i - 14)))) : (byte)(0x81 + i);
                byte inSecond = i + 16 < 14 + count ? unchecked((byte)(value >> (8 * (i + 2)))) : (byte)(0x81 + i);
                if (array[1].At(i) != inFirst) return 1 + store;
                if (array[2].At(i) != inSecond) return 1 + store;
            }

            if (!array[0].Is(0, 0, 0)) return 1 + store;
        }

        return 0;
    }

    private static int FieldOfABox(int offset)
    {
        for (int store = 0; store < StoreCount; store++)
        {
            object box = Sixteen.Make();
            ref Sixteen s = ref Unsafe.Unbox<Sixteen>(box);
            ulong value;
            int count;

            fixed (byte* p = &(offset == 0 ? ref s.B0 : ref s.B2))
            {
                value = Store(store, p, out count);
            }

            if (!((Sixteen)box).Is(offset, count, value)) return 1 + store;
        }

        return 0;
    }

    private static int FieldOfANestedStruct(int offset)
    {
        for (int store = 0; store < StoreCount; store++)
        {
            Outer o = default;
            o.Before = 0x11223344;
            o.Value = Sixteen.Make();
            o.After = 0x55667788;
            ulong value = Store(store, offset == 0 ? &o.Value.B0 : &o.Value.B2, out int count);
            if (!o.Value.Is(offset, count, value)) return 1 + store;
            if (o.Before != 0x11223344) return 1 + store;
            if (o.After != 0x55667788) return 1 + store;
        }

        return 0;
    }

    // A store that starts in the last bytes of a nested struct ends in the field after it.
    private static int OutOfANestedStructIntoTheFieldAfterIt()
    {
        Outer o = default;
        o.Before = 0x11223344;
        o.Value = Sixteen.Make();
        o.After = 0x55667788;

        *(int*)&o.Value.B14 = unchecked((int)Payload);
        if (!o.Value.Is(14, 2, Payload)) return 1;
        if (o.After != unchecked((int)(0x55660000 | (uint)(ushort)(Payload >> 16)))) return 2;
        if (o.Before != 0x11223344) return 3;

        o.Value = Sixteen.Make();
        o.After = 0x55667788;
        StoreObject<int>((int*)&o.Value.B14, unchecked((int)Payload));
        if (!o.Value.Is(14, 2, Payload)) return 4;
        if (o.After != unchecked((int)(0x55660000 | (uint)(ushort)(Payload >> 16)))) return 5;
        if (o.Before != 0x11223344) return 6;
        return 0;
    }

    private static int OneStoreToAnArgument(Sixteen s, int store, int offset)
    {
        ulong value = Store(store, offset == 0 ? &s.B0 : &s.B2, out int count);
        return s.Is(offset, count, value) ? 0 : 1 + store;
    }

    private static int FieldOfAnArgument(int offset)
    {
        for (int store = 0; store < StoreCount; store++)
        {
            int r = OneStoreToAnArgument(Sixteen.Make(), store, offset);
            if (r != 0) return r;
        }

        return 0;
    }

    // Fields wider than a byte, and of several widths: a store wider than the field it starts at
    // covers all of several fields, or all of one and part of the next, and a store narrower than
    // the field it starts at covers the first bytes of that field alone.
    private static int FieldsOfSeveralWidths(int offset)
    {
        for (int store = 0; store < StoreCount; store++)
        {
            Widths w = Widths.Make();
            byte* p = offset == 0 ? (byte*)&w.A : offset == 2 ? (byte*)&w.B : offset == 4 ? (byte*)&w.C : (byte*)&w.D;
            ulong value = Store(store, p, out int count);

            for (int i = 0; i < 16; i++)
            {
                if (w.At(i) != Expected(i, offset, count, value)) return 1 + store;
            }
        }

        return 0;
    }

    // Fields that are not integers. A store over a `char`, a `float` or a `double`, of any width
    // and kind, leaves the field holding the bytes stored.
    private static int FieldsOfSeveralKinds(int offset)
    {
        for (int store = 0; store < StoreCount; store++)
        {
            Kinds k = Kinds.Make();
            byte* p = offset == 0 ? &k.X : offset == 2 ? (byte*)&k.C : offset == 4 ? (byte*)&k.F : (byte*)&k.D;
            ulong value = Store(store, p, out int count);

            for (int i = 0; i < 16; i++)
            {
                if (k.At(i) != Expected(i, offset, count, value)) return 1 + store;
            }
        }

        return 0;
    }

    private static int FieldOverlappingAnother(int offset)
    {
        for (int store = 0; store < StoreCount; store++)
        {
            Overlapped o = default;
            o.Whole = unchecked((long)Initial(0, 8));
            o.Next = unchecked((long)Initial(8, 8));
            ulong value = Store(store, offset == 0 ? &o.B0 : &o.B2, out int count);

            for (int i = 0; i < 16; i++)
            {
                if (o.At(i) != Expected(i, offset, count, value)) return 1 + store;
            }
        }

        return 0;
    }

    private static int ElementOfAFixedBuffer(int offset)
    {
        for (int store = 0; store < StoreCount; store++)
        {
            Buffer b;

            for (int i = 0; i < 16; i++)
            {
                b.Bytes[i] = (byte)(0x81 + i);
            }

            ulong value = Store(store, &b.Bytes[offset], out int count);

            for (int i = 0; i < 16; i++)
            {
                if (b.Bytes[i] != Expected(i, offset, count, value)) return 1 + store;
            }
        }

        return 0;
    }

    // A class's own fields: a store wider than the field it starts at runs on into the fields
    // laid out after it in the object.
    private static int FieldOfAnObject(int offset)
    {
        for (int store = 0; store < StoreCount; store++)
        {
            Bytes o = new Bytes();
            o.B0 = 0x81; o.B1 = 0x82; o.B2 = 0x83; o.B3 = 0x84;
            o.B4 = 0x85; o.B5 = 0x86; o.B6 = 0x87; o.B7 = 0x88;
            o.B8 = 0x89; o.B9 = 0x8A; o.B10 = 0x8B; o.B11 = 0x8C;
            o.B12 = 0x8D; o.B13 = 0x8E; o.B14 = 0x8F; o.B15 = 0x90;
            ulong value;
            int count;

            fixed (byte* p = &(offset == 0 ? ref o.B0 : ref o.B2))
            {
                value = Store(store, p, out count);
            }

            if (!o.Copy().Is(offset, count, value)) return 1 + store;
        }

        return 0;
    }

    private static bool HoldsTheStore(byte* b, int store, int offset)
    {
        for (int i = 0; i < 16; i++)
        {
            b[i] = (byte)(0x81 + i);
        }

        ulong value = Store(store, b + offset, out int count);

        for (int i = 0; i < 16; i++)
        {
            if (b[i] != Expected(i, offset, count, value)) return false;
        }

        return true;
    }

    private static bool StackBytesHoldTheStore(int store, int offset)
    {
        byte* b = stackalloc byte[16];
        return HoldsTheStore(b, store, offset);
    }

    // Memory that has no fields: bytes, each written as a byte, and then stored into at every
    // width.
    private static int BytesOnTheStack(int offset)
    {
        for (int store = 0; store < StoreCount; store++)
        {
            if (!StackBytesHoldTheStore(store, offset)) return 1 + store;
        }

        return 0;
    }

    private static int BytesOnTheNativeHeap(int offset)
    {
        for (int store = 0; store < StoreCount; store++)
        {
            byte* b = (byte*)NativeMemory.Alloc(16);
            bool held = HoldsTheStore(b, store, offset);
            NativeMemory.Free(b);
            if (!held) return 1 + store;
        }

        return 0;
    }

    // The exit code names the storage that went wrong, and at which of its offsets.
    private struct HoldsADouble
    {
        public double D;
    }

    private struct HoldsAPointer
    {
        public int* P;
    }

    private struct AroundAPointer
    {
        public int Before;
        public HoldsAPointer Inner;
        public int After;
    }

    private struct LongThenPointer
    {
        public long L;
        public int* P;
    }

    private struct TwoLongs
    {
        public long A;
        public long B;
    }

    // A pointer has no bytes for a store to write or to keep, so a store over one replaces it whole,
    // and a field that held one holds what it declares again once a value of its own type is stored.

    private static int FieldThatHeldAPointer()
    {
        int x = 5;
        HoldsADouble h;
        h.D = 0;
        *(nint*)&h.D = (nint)(&x);
        *(nint*)&h.D = 0;
        h.D = 1.5;
        return h.D == 1.5 ? 0 : 1;
    }

    // `initobj` of a field that holds a pointer, in a struct a store put on the stack.
    private static int ClearingAFieldThatHoldsAPointer()
    {
        int x = 5;
        AroundAPointer a;
        a.Before = 1;
        a.Inner.P = &x;
        a.After = 2;
        AroundAPointer* p = stackalloc AroundAPointer[1];
        *p = a;
        p->Inner = default;
        if (p->Inner.P != null) return 1;
        if (p->Before != 1) return 2;
        if (p->After != 2) return 3;
        return 0;
    }

    // `initobj` over stack memory a pointer was stored in: of the struct that holds the pointer, and
    // of one that has two longs where that has a long and the pointer.
    private static int ClearingOverAPointer()
    {
        int x = 5;
        LongThenPointer* p = stackalloc LongThenPointer[1];
        p->P = &x;
        *p = default;
        if (p->L != 0) return 1;
        if (p->P != null) return 2;

        p->P = &x;
        TwoLongs* q = (TwoLongs*)p;
        *q = default;
        if (q->A != 0) return 3;
        if (q->B != 0) return 4;
        return 0;
    }

    private struct IntThenPointer
    {
        public int A;
        public int* B;
    }

    private static void ClearThrough<T>(ref T location)
    {
        location = default;
    }

    // A store of the field's width and another type, over a pointer the field held.
    private static int StoreOverAPointerAFieldHeld()
    {
        int x = 5;
        HoldsADouble h;
        h.D = 0;
        *(nint*)&h.D = (nint)(&x);
        *(long*)&h.D = 77;
        if (*(long*)&h.D != 77) return 1;
        if (BitConverter.DoubleToInt64Bits(h.D) != 77) return 2;
        return 0;
    }

    private struct HoldsANativeInt
    {
        public nint Value;
    }

    // The same over a pointer in a field that is declared a native int.
    private static int StoreOverAPointerInANativeIntField()
    {
        int x = 5;
        HoldsANativeInt h;
        h.Value = 0;
        nint* p = &h.Value;
        *p = (nint)(&x);
        *(long*)p = 77;
        if (h.Value != 77) return 1;
        return 0;
    }

    // `initobj` of fresh stack memory leaves a location `Interlocked` can exchange.
    private static int ClearingFreshMemory()
    {
        int* p = stackalloc int[1];
        ClearThrough<int>(ref *p);
        if (System.Threading.Interlocked.Exchange(ref *p, 42) != 0) return 1;
        if (*p != 42) return 2;
        return 0;
    }

    // `initobj` of an `int` at the address of a struct on the stack whose other field is a pointer.
    private static int ClearingBesideAPointer()
    {
        int x = 5;
        IntThenPointer v;
        v.A = 9;
        v.B = &x;
        IntThenPointer* p = stackalloc IntThenPointer[1];
        *p = v;
        ClearThrough<int>(ref Unsafe.As<IntThenPointer, int>(ref *p));
        if (p->A != 0) return 1;
        if (p->B != &x) return 2;
        return 0;
    }

    private sealed class HoldsADoubleOnTheHeap
    {
        public HoldsADouble H;
    }

    private static HoldsADouble StaticDouble;

    private const long NaNBits = unchecked((long)0x7ff8000000000000L);

    private static bool EqualToItself(double d)
    {
        double other = d;
        return d == other;
    }

    // A native int stored over a pointer that `Unsafe.Write` left in a `double` field. The field
    // is a `double` again: a NaN in it is unequal to itself, where the same bits held as an
    // integer would compare equal.
    private static int NativeIntOverAPointerInADoubleField()
    {
        int x = 5;

        HoldsADouble h;
        h.D = 0;
        Unsafe.Write<nint>(&h.D, (nint)(&x));
        *(nint*)&h.D = unchecked((nint)NaNBits);
        if (EqualToItself(h.D)) return 1;
        if (BitConverter.DoubleToInt64Bits(h.D) != NaNBits) return 2;

        Unsafe.Write<nint>(&h.D, (nint)(&x));
        Unsafe.WriteUnaligned<nint>(&h.D, unchecked((nint)NaNBits));
        if (EqualToItself(h.D)) return 3;

        Unsafe.Write<nint>(&h.D, (nint)(&x));
        *(long*)&h.D = NaNBits;
        if (EqualToItself(h.D)) return 4;

        HoldsADoubleOnTheHeap c = new HoldsADoubleOnTheHeap();
        fixed (double* pd = &c.H.D)
        {
            Unsafe.Write<nint>(pd, (nint)(&x));
            *(nint*)pd = unchecked((nint)NaNBits);
        }

        if (EqualToItself(c.H.D)) return 5;

        fixed (double* pd = &StaticDouble.D)
        {
            Unsafe.Write<nint>(pd, (nint)(&x));
            *(nint*)pd = unchecked((nint)NaNBits);
        }

        if (EqualToItself(StaticDouble.D)) return 6;
        return 0;
    }

    private struct HoldsALong
    {
        public long L;
    }

    // The same over a pointer in a `long` field, which is a `long` again and adds as one.
    private static int NativeIntOverAPointerInALongField()
    {
        int x = 5;
        HoldsALong h;
        h.L = 0;
        Unsafe.Write<nint>(&h.L, (nint)(&x));
        *(nint*)&h.L = (nint)(-1);
        if (h.L + 1 != 0) return 1;

        Unsafe.Write<nint>(&h.L, (nint)(&x));
        Unsafe.WriteUnaligned<nint>(&h.L, (nint)(-2));
        if (h.L + 2 != 0) return 2;
        return 0;
    }

    public static int Main(string[] args)
    {
        if (FieldOfALocal(0) != 0) return 1;
        if (FieldOfALocal(2) != 0) return 2;
        if (FieldOfAnObjectsField(0) != 0) return 3;
        if (FieldOfAnObjectsField(2) != 0) return 4;
        if (FieldOfAStatic(0) != 0) return 5;
        if (FieldOfAStatic(2) != 0) return 6;
        if (FieldOfAnArrayElement(0) != 0) return 7;
        if (FieldOfAnArrayElement(2) != 0) return 8;
        if (AcrossArrayElements() != 0) return 9;
        if (FieldOfABox(0) != 0) return 10;
        if (FieldOfABox(2) != 0) return 11;
        if (FieldOfANestedStruct(0) != 0) return 12;
        if (FieldOfANestedStruct(2) != 0) return 13;
        if (OutOfANestedStructIntoTheFieldAfterIt() != 0) return 14;
        if (FieldOfAnArgument(0) != 0) return 15;
        if (FieldOfAnArgument(2) != 0) return 16;
        if (FieldsOfSeveralWidths(0) != 0) return 17;
        if (FieldsOfSeveralWidths(2) != 0) return 18;
        if (FieldsOfSeveralWidths(4) != 0) return 19;
        if (FieldsOfSeveralWidths(8) != 0) return 20;
        if (FieldsOfSeveralKinds(0) != 0) return 21;
        if (FieldsOfSeveralKinds(2) != 0) return 22;
        if (FieldsOfSeveralKinds(4) != 0) return 23;
        if (FieldsOfSeveralKinds(8) != 0) return 24;
        if (FieldOverlappingAnother(0) != 0) return 25;
        if (FieldOverlappingAnother(2) != 0) return 26;
        if (ElementOfAFixedBuffer(0) != 0) return 27;
        if (ElementOfAFixedBuffer(2) != 0) return 28;
        if (FieldOfAnObject(0) != 0) return 29;
        if (FieldOfAnObject(2) != 0) return 30;
        if (BytesOnTheStack(0) != 0) return 31;
        if (BytesOnTheStack(2) != 0) return 32;
        if (BytesOnTheNativeHeap(0) != 0) return 33;
        if (BytesOnTheNativeHeap(2) != 0) return 34;
        if (FieldThatHeldAPointer() != 0) return 35;
        if (ClearingAFieldThatHoldsAPointer() != 0) return 36;
        if (ClearingOverAPointer() != 0) return 37;
        if (StoreOverAPointerAFieldHeld() != 0) return 38;
        if (ClearingFreshMemory() != 0) return 39;
        if (ClearingBesideAPointer() != 0) return 40;
        if (StoreOverAPointerInANativeIntField() != 0) return 41;
        if (NativeIntOverAPointerInADoubleField() != 0) return 42;
        if (NativeIntOverAPointerInALongField() != 0) return 43;
        return 0;
    }
}
