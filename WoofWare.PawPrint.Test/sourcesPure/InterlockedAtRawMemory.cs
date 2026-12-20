using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

// `Interlocked` operations at `stackalloc` and native memory.
//
// Such memory has no declared type: it holds whatever was last stored at each address, so an
// operation there is a load and a store of the operation's own type, whatever kind of store
// last wrote the bytes. Every access here is at an offset that is a multiple of its own size.
//
// A byref that names a field of a struct stored there, or that views the memory as the operation's
// type, is another matter: it says the type itself. Cases 27 and 28 are of those, on a struct one
// of whose fields holds a pointer.
//
// The exit code is the number of the first case that failed; 0 means all passed.
unsafe class Program
{
    enum Small : byte { A = 1, High = 0xF1 }
    enum Wide : ushort { A = 1, High = 0xF123 }
    enum Medium { A = 1, Negative = -7 }
    enum Large : long { A = 1, Negative = -9 }

    struct Pair
    {
        public byte First;
        public byte Second;
        public ushort Third;
        public int Fourth;
    }

    struct Node
    {
        public int Count;
        public nint Next;
        public long Total;
    }

    struct Two
    {
        public nint First;
        public nint Second;
    }

    // An operation at a slot of its own type, written by a plain store of that type.

    static bool ByteSlot()
    {
        byte* p = stackalloc byte[4];
        p[0] = 0x81; p[1] = 0x22; p[2] = 0x33; p[3] = 0x44;
        if (Interlocked.Exchange(ref *p, (byte)0xF1) != 0x81) return false;
        if (Interlocked.CompareExchange(ref *p, (byte)0x90, (byte)0xF1) != 0xF1) return false;
        if (Interlocked.CompareExchange(ref *p, (byte)0x07, (byte)0x01) != 0x90) return false;
        return p[0] == 0x90 && p[1] == 0x22 && p[2] == 0x33 && p[3] == 0x44;
    }

    static bool SByteSlot()
    {
        sbyte* p = stackalloc sbyte[2];
        p[0] = -127; p[1] = 5;
        if (Interlocked.Exchange(ref *p, (sbyte)-3) != -127) return false;
        if (Interlocked.CompareExchange(ref *p, (sbyte)9, (sbyte)-3) != -3) return false;
        return p[0] == 9 && p[1] == 5;
    }

    static bool UInt16Slot()
    {
        ushort* p = stackalloc ushort[2];
        p[0] = 0xF123; p[1] = 0x4455;
        if (Interlocked.Exchange(ref *p, (ushort)0x8001) != 0xF123) return false;
        if (Interlocked.CompareExchange(ref *p, (ushort)0xFFFE, (ushort)0x8001) != 0x8001) return false;
        return p[0] == 0xFFFE && p[1] == 0x4455;
    }

    static bool Int16Slot()
    {
        short* p = stackalloc short[2];
        p[0] = -2; p[1] = 7;
        if (Interlocked.Exchange(ref *p, (short)-300) != -2) return false;
        if (Interlocked.CompareExchange(ref *p, (short)12, (short)-300) != -300) return false;
        return p[0] == 12 && p[1] == 7;
    }

    static bool CharSlot()
    {
        char* p = stackalloc char[2];
        p[0] = ''; p[1] = 'b';
        if (Interlocked.Exchange(ref *p, '老') != '') return false;
        if (Interlocked.CompareExchange(ref *p, '￾', '老') != '老') return false;
        return p[0] == '￾' && p[1] == 'b';
    }

    static bool BoolSlot()
    {
        bool* p = stackalloc bool[2];
        p[0] = true; p[1] = false;
        if (Interlocked.Exchange(ref *p, false) != true) return false;
        if (Interlocked.CompareExchange(ref *p, true, false) != false) return false;
        if (Interlocked.CompareExchange(ref p[1], true, true) != false) return false;
        return p[0] && !p[1];
    }

    static bool Int32Slot()
    {
        int* p = stackalloc int[2];
        p[0] = -5; p[1] = 6;
        if (Interlocked.Exchange(ref *p, 10) != -5) return false;
        if (Interlocked.CompareExchange(ref *p, -20, 10) != 10) return false;
        if (Interlocked.Add(ref *p, 3) != -17) return false;
        if (Interlocked.Increment(ref *p) != -16) return false;
        if (Interlocked.Decrement(ref p[1]) != 5) return false;
        if (Interlocked.And(ref *p, 0x7F) != -16) return false;
        if (Interlocked.Or(ref *p, 0x100) != 0x70) return false;
        return p[0] == 0x170 && p[1] == 5;
    }

    static bool UInt32Slot()
    {
        uint* p = stackalloc uint[2];
        p[0] = 0xF000000F; p[1] = 6;
        if (Interlocked.Exchange(ref *p, 0x80000001u) != 0xF000000F) return false;
        if (Interlocked.CompareExchange(ref *p, 0xFFFFFFF0u, 0x80000001u) != 0x80000001u) return false;
        if (Interlocked.Add(ref *p, 0x10u) != 0) return false;
        if (Interlocked.Or(ref *p, 0x80000000u) != 0) return false;
        if (Interlocked.And(ref *p, 0xC0000000u) != 0x80000000u) return false;
        return p[0] == 0x80000000u && p[1] == 6;
    }

    static bool Int64Slot()
    {
        long* p = stackalloc long[2];
        p[0] = -6; p[1] = 7;
        if (Interlocked.Exchange(ref *p, 0x1122334455667788L) != -6) return false;
        if (Interlocked.CompareExchange(ref *p, -40L, 0x1122334455667788L) != 0x1122334455667788L) return false;
        if (Interlocked.Add(ref *p, 4L) != -36) return false;
        if (Interlocked.Increment(ref *p) != -35) return false;
        if (Interlocked.Read(ref p[1]) != 7) return false;
        if (Interlocked.And(ref *p, 0xFFL) != -35) return false;
        if (Interlocked.Or(ref *p, 0x100000000L) != 0xDD) return false;
        return p[0] == 0x1000000DDL && p[1] == 7;
    }

    static bool UInt64Slot()
    {
        ulong* p = stackalloc ulong[2];
        p[0] = 0xF00000000000000FUL; p[1] = 7;
        if (Interlocked.Exchange(ref *p, 0x8000000000000001UL) != 0xF00000000000000FUL) return false;
        if (Interlocked.CompareExchange(ref *p, 0xFFFFFFFFFFFFFFF0UL, 0x8000000000000001UL) != 0x8000000000000001UL) return false;
        if (Interlocked.Add(ref *p, 0x10UL) != 0) return false;
        return p[0] == 0 && p[1] == 7;
    }

    static bool NativeIntSlot()
    {
        nint* p = stackalloc nint[2];
        p[0] = -3; p[1] = 8;
        if (Interlocked.Exchange(ref *p, (nint)12) != -3) return false;
        if (Interlocked.CompareExchange(ref *p, (nint)(-13), (nint)12) != 12) return false;
        nuint* q = (nuint*)p;
        if (Interlocked.Exchange(ref q[1], (nuint)9) != 8) return false;
        if (Interlocked.CompareExchange(ref q[1], (nuint)10, (nuint)9) != 9) return false;
        return p[0] == -13 && p[1] == 10;
    }

    static bool FloatingSlots()
    {
        float* f = stackalloc float[2];
        f[0] = -1.5f; f[1] = 2.5f;
        if (Interlocked.Exchange(ref *f, 3.25f) != -1.5f) return false;
        if (Interlocked.CompareExchange(ref *f, -4.5f, 3.25f) != 3.25f) return false;
        double* d = stackalloc double[2];
        d[0] = -1.5; d[1] = 2.5;
        if (Interlocked.Exchange(ref *d, 3.25) != -1.5) return false;
        if (Interlocked.CompareExchange(ref *d, -4.5, 3.25) != 3.25) return false;
        return f[0] == -4.5f && f[1] == 2.5f && d[0] == -4.5 && d[1] == 2.5;
    }

    static bool EnumSlots()
    {
        Small* s = stackalloc Small[2];
        s[0] = Small.High; s[1] = Small.A;
        if (Interlocked.Exchange(ref *s, Small.A) != Small.High) return false;
        if (Interlocked.CompareExchange(ref *s, Small.High, Small.A) != Small.A) return false;
        Wide* w = stackalloc Wide[2];
        w[0] = Wide.High; w[1] = Wide.A;
        if (Interlocked.Exchange(ref *w, Wide.A) != Wide.High) return false;
        if (Interlocked.CompareExchange(ref *w, Wide.High, Wide.A) != Wide.A) return false;
        Medium* m = stackalloc Medium[2];
        m[0] = Medium.Negative; m[1] = Medium.A;
        if (Interlocked.Exchange(ref *m, Medium.A) != Medium.Negative) return false;
        if (Interlocked.CompareExchange(ref *m, Medium.Negative, Medium.A) != Medium.A) return false;
        Large* l = stackalloc Large[2];
        l[0] = Large.Negative; l[1] = Large.A;
        if (Interlocked.Exchange(ref *l, Large.A) != Large.Negative) return false;
        if (Interlocked.CompareExchange(ref *l, Large.Negative, Large.A) != Large.A) return false;
        return s[0] == Small.High && s[1] == Small.A && w[0] == Wide.High && w[1] == Wide.A
            && m[0] == Medium.Negative && m[1] == Medium.A && l[0] == Large.Negative && l[1] == Large.A;
    }

    // The same at native memory.

    static bool NativeMemorySlots()
    {
        byte* p = (byte*)NativeMemory.AllocZeroed(32);
        p[0] = 0x81;
        bool ok = Interlocked.Exchange(ref *p, (byte)0xF1) == 0x81 && p[0] == 0xF1;
        ushort* u = (ushort*)(p + 2);
        *u = 0xF123;
        ok = ok && Interlocked.CompareExchange(ref *u, (ushort)0x8001, (ushort)0xF123) == 0xF123 && *u == 0x8001;
        char* c = (char*)(p + 4);
        *c = '';
        ok = ok && Interlocked.Exchange(ref *c, '老') == '' && *c == '老';
        int* i = (int*)(p + 8);
        *i = -5;
        ok = ok && Interlocked.Add(ref *i, 7) == 2 && *i == 2;
        long* l = (long*)(p + 16);
        *l = -5;
        ok = ok && Interlocked.Increment(ref *l) == -4 && *l == -4;
        ok = ok && p[0] == 0xF1 && p[1] == 0 && p[6] == 0 && p[12] == 0 && p[24] == 0;
        NativeMemory.Free(p);
        return ok;
    }

    // An operation wider than the stores that wrote the memory.

    static bool Int32OverBytes()
    {
        byte* p = stackalloc byte[12];
        for (int i = 0; i < 12; i++) p[i] = (byte)(0x81 + i);
        int* q = (int*)(p + 4);
        if (Interlocked.Exchange(ref *q, 0x11223344) != unchecked((int)0x88878685)) return false;
        if (Interlocked.CompareExchange(ref *q, -2, 0x11223344) != 0x11223344) return false;
        if (Interlocked.Add(ref *q, 3) != 1) return false;
        return p[3] == 0x84 && p[4] == 1 && p[5] == 0 && p[6] == 0 && p[7] == 0 && p[8] == 0x89;
    }

    static bool Int64OverInt32s()
    {
        int* p = stackalloc int[4];
        p[0] = 0x11111111; p[1] = unchecked((int)0x88776655); p[2] = 0x44332211; p[3] = 0x22222222;
        long* q = (long*)(p + 1);
        // Offset 4 of the block is not a multiple of eight; offset 8 is.
        long* r = (long*)(p + 2);
        if (Interlocked.Exchange(ref *r, -2L) != 0x2222222244332211L) return false;
        if (Interlocked.Add(ref *r, 1L) != -1) return false;
        return p[0] == 0x11111111 && p[1] == unchecked((int)0x88776655) && p[2] == -1 && p[3] == -1 && q != r;
    }

    static bool UInt16OverBytes()
    {
        byte* p = stackalloc byte[6];
        for (int i = 0; i < 6; i++) p[i] = (byte)(0x81 + i);
        ushort* q = (ushort*)(p + 2);
        if (Interlocked.Exchange(ref *q, (ushort)0xF00F) != 0x8483) return false;
        if (Interlocked.CompareExchange(ref *q, (ushort)0x1234, (ushort)0xF00F) != 0xF00F) return false;
        return p[1] == 0x82 && p[2] == 0x34 && p[3] == 0x12 && p[4] == 0x85;
    }

    static bool NativeIntOverInt64()
    {
        long* p = stackalloc long[2];
        p[0] = -6; p[1] = 7;
        if (Interlocked.Exchange(ref *(nint*)p, (nint)11) != -6) return false;
        if (Interlocked.CompareExchange(ref *(nint*)(p + 1), (nint)(-8), (nint)7) != 7) return false;
        return p[0] == 11 && p[1] == -8;
    }

    // An operation narrower than the store that wrote the memory.

    static bool ByteInsideInt32()
    {
        int* p = stackalloc int[2];
        p[0] = unchecked((int)0x84838281); p[1] = 0x11111111;
        byte* b = (byte*)p;
        if (Interlocked.Exchange(ref b[2], (byte)0xF1) != 0x83) return false;
        if (Interlocked.CompareExchange(ref b[0], (byte)0x01, (byte)0x81) != 0x81) return false;
        if (Interlocked.CompareExchange(ref b[3], (byte)0x02, (byte)0x00) != 0x84) return false;
        return p[0] == unchecked((int)0x84F18201) && p[1] == 0x11111111;
    }

    static bool Int32InsideInt64()
    {
        long* p = stackalloc long[2];
        p[0] = unchecked((long)0x8877665544332211UL); p[1] = -1;
        int* q = (int*)p;
        if (Interlocked.Exchange(ref q[1], 5) != unchecked((int)0x88776655)) return false;
        if (Interlocked.Add(ref q[0], 1) != 0x44332212) return false;
        return p[0] == 0x0000000544332212L && p[1] == -1;
    }

    static bool UInt16InsideInt64()
    {
        long* p = stackalloc long[1];
        p[0] = unchecked((long)0x8877665544332211UL);
        ushort* q = (ushort*)p;
        if (Interlocked.Exchange(ref q[3], (ushort)0x0102) != 0x8877) return false;
        return p[0] == 0x0102665544332211L;
    }

    // An operation as wide as the store that wrote the memory, and of another type.

    static bool SameWidthAnotherType()
    {
        sbyte* s = stackalloc sbyte[2];
        s[0] = -127; s[1] = 1;
        if (Interlocked.Exchange(ref *(byte*)s, (byte)0xF1) != 0x81) return false;
        if (Interlocked.Exchange(ref *(bool*)(s + 1), false) != true) return false;
        short* h = stackalloc short[2];
        h[0] = -2; h[1] = -3;
        if (Interlocked.Exchange(ref *(char*)h, '老') != '￾') return false;
        if (Interlocked.Exchange(ref *(ushort*)(h + 1), (ushort)0x8002) != 0xFFFD) return false;
        uint* u = stackalloc uint[1];
        u[0] = 0xF000000F;
        if (Interlocked.Add(ref *(int*)u, 1) != unchecked((int)0xF0000010)) return false;
        double* d = stackalloc double[1];
        d[0] = 1.0;
        if (Interlocked.Exchange(ref *(long*)d, 0L) != 0x3FF0000000000000L) return false;
        return s[0] == -15 && s[1] == 0 && h[0] == unchecked((short)0x8001) && h[1] == unchecked((short)0x8002)
            && u[0] == 0xF0000010 && d[0] == 0.0;
    }

    // The ways of reaching raw memory other than a bare pointer.

    static bool ThroughASpan()
    {
        Span<byte> bytes = stackalloc byte[16];
        for (int i = 0; i < 16; i++) bytes[i] = (byte)(0x81 + i);
        if (Interlocked.Exchange(ref bytes[3], (byte)0xF1) != 0x84) return false;
        ref int word = ref Unsafe.As<byte, int>(ref bytes[8]);
        if (Interlocked.Exchange(ref word, 1) != unchecked((int)0x8C8B8A89)) return false;
        Span<int> ints = MemoryMarshal.Cast<byte, int>(bytes);
        if (Interlocked.CompareExchange(ref ints[3], 2, unchecked((int)0x908F8E8D)) != unchecked((int)0x908F8E8D)) return false;
        Span<char> chars = stackalloc char[2];
        chars[0] = ''; chars[1] = 'b';
        if (Interlocked.Exchange(ref chars[0], '老') != '') return false;
        return bytes[2] == 0x83 && bytes[3] == 0xF1 && bytes[4] == 0x85 && ints[2] == 1 && ints[3] == 2
            && chars[0] == '老' && chars[1] == 'b';
    }

    static bool ThroughAStructPointer()
    {
        Pair* p = stackalloc Pair[2];
        p[0].First = 0x81; p[0].Second = 0x82; p[0].Third = 0xF123; p[0].Fourth = -5;
        p[1].First = 0x91; p[1].Second = 0x92; p[1].Third = 0xF456; p[1].Fourth = -6;
        if (Interlocked.Exchange(ref p->Second, (byte)0xF1) != 0x82) return false;
        if (Interlocked.Exchange(ref p[1].Third, (ushort)0x8001) != 0xF456) return false;
        if (Interlocked.Add(ref p[1].Fourth, 10) != 4) return false;
        return p[0].First == 0x81 && p[0].Second == 0xF1 && p[0].Third == 0xF123 && p[0].Fourth == -5
            && p[1].First == 0x91 && p[1].Second == 0x92 && p[1].Third == 0x8001 && p[1].Fourth == 4;
    }

    static bool EveryOperationOverNarrowerStores()
    {
        byte* p = stackalloc byte[16];
        for (int i = 0; i < 16; i++) p[i] = (byte)(0x81 + i);
        int* i32 = (int*)p;
        if (Interlocked.And(ref *i32, 0x0FF00FF0) != unchecked((int)0x84838281)) return false;
        if (Interlocked.Or(ref *i32, 0x10000001) != 0x04800280) return false;
        uint* u32 = (uint*)(p + 4);
        if (Interlocked.And(ref *u32, 0xF0F0F0F0u) != 0x88878685u) return false;
        if (Interlocked.Or(ref *u32, 0x01010101u) != 0x80808080u) return false;
        if (Interlocked.Increment(ref *u32) != 0x81818182u) return false;
        long* i64 = (long*)(p + 8);
        if (Interlocked.And(ref *i64, 0x00FF00FF00FF00FFL) != unchecked((long)0x908F8E8D8C8B8A89UL)) return false;
        if (Interlocked.Or(ref *i64, 0x0100000000000000L) != 0x008F008D008B0089L) return false;
        return *i32 == 0x14800281 && *u32 == 0x81818182u && *i64 == 0x018F008D008B0089L;
    }

    static bool NativeIntOverInt32s()
    {
        int* p = stackalloc int[4];
        p[0] = 0x11111111; p[1] = 0x22222222; p[2] = 0x33333333; p[3] = 0x44444444;
        nint* q = (nint*)p;
        if (Interlocked.Exchange(ref q[0], (nint)5) != unchecked((nint)0x2222222211111111L)) return false;
        if (Interlocked.CompareExchange(ref q[1], (nint)6, unchecked((nint)0x4444444433333333L))
            != unchecked((nint)0x4444444433333333L)) return false;
        nuint* r = (nuint*)p;
        if (Interlocked.CompareExchange(ref r[0], (nuint)7, (nuint)5) != 5) return false;
        if (Interlocked.Exchange(ref r[1], (nuint)8) != 6) return false;
        return p[0] == 7 && p[1] == 0 && p[2] == 8 && p[3] == 0;
    }

    // A struct assigned whole, one of whose fields holds a pointer, which has no bytes to load.

    static bool FieldsOfAStructStoredWhole()
    {
        Node* node = stackalloc Node[2];
        int local = 3;
        node[0] = new Node { Count = 7, Next = 0, Total = -9 };
        node[1] = new Node { Count = 1, Next = (nint)(&local), Total = 2 };
        if (Interlocked.Increment(ref node->Count) != 8) return false;
        if (Interlocked.Exchange(ref node->Next, (nint)(&local)) != 0) return false;
        if (Interlocked.CompareExchange(ref node[1].Next, (nint)0, (nint)(&local)) != (nint)(&local)) return false;
        if (Interlocked.Add(ref node->Total, 10) != 1) return false;
        return node->Count == 8 && *(int*)node->Next == 3 && node->Total == 1
            && node[1].Count == 1 && node[1].Next == 0 && node[1].Total == 2;
    }

    static bool ThroughAViewOfAStructStoredWhole()
    {
        int local = 3, other = 4;
        Two* two = stackalloc Two[2];
        two[0] = new Two { First = (nint)(&local), Second = (nint)(&local) };
        two[1] = new Two { First = (nint)(&local), Second = 0 };
        Span<nint> slots = new Span<nint>(two, 4);
        if (Interlocked.Exchange(ref slots[1], (nint)(&other)) != (nint)(&local)) return false;
        if (Interlocked.CompareExchange(ref slots[0], (nint)(&other), (nint)(&local)) != (nint)(&local)) return false;
        ref nint third = ref Unsafe.As<Two, nint>(ref two[1]);
        if (Interlocked.Exchange(ref third, (nint)(&other)) != (nint)(&local)) return false;
        return *(int*)two[0].First == 4 && *(int*)two[0].Second == 4 && *(int*)two[1].First == 4 && two[1].Second == 0;
    }

    // A pointer taken from a span of one type and dereferenced as another.

    static bool ThroughAPointerTakenFromASpan()
    {
        Span<byte> bytes = stackalloc byte[16];
        for (int i = 0; i < 16; i++) bytes[i] = (byte)(0x81 + i);
        fixed (byte* p = bytes)
        {
            if (Interlocked.Exchange(ref *(int*)p, 0x11223344) != unchecked((int)0x84838281)) return false;
        }
        void* q = Unsafe.AsPointer(ref bytes[8]);
        if (Interlocked.Exchange(ref *(ushort*)q, (ushort)0x5566) != 0x8A89) return false;
        Span<int> words = stackalloc int[4];
        words[0] = 0x11111111; words[1] = 0x22222222;
        fixed (int* w = words)
        {
            if (Interlocked.Exchange(ref *(long*)w, 5L) != 0x2222222211111111L) return false;
        }
        return bytes[0] == 0x44 && bytes[3] == 0x11 && bytes[4] == 0x85
            && bytes[8] == 0x66 && bytes[9] == 0x55 && bytes[10] == 0x8B
            && words[0] == 5 && words[1] == 0;
    }

    static int Run(int number)
    {
        switch (number)
        {
            case 1: return ByteSlot() ? 0 : number;
            case 2: return SByteSlot() ? 0 : number;
            case 3: return UInt16Slot() ? 0 : number;
            case 4: return Int16Slot() ? 0 : number;
            case 5: return CharSlot() ? 0 : number;
            case 6: return BoolSlot() ? 0 : number;
            case 7: return Int32Slot() ? 0 : number;
            case 8: return UInt32Slot() ? 0 : number;
            case 9: return Int64Slot() ? 0 : number;
            case 10: return UInt64Slot() ? 0 : number;
            case 11: return NativeIntSlot() ? 0 : number;
            case 12: return FloatingSlots() ? 0 : number;
            case 13: return EnumSlots() ? 0 : number;
            case 14: return NativeMemorySlots() ? 0 : number;
            case 15: return Int32OverBytes() ? 0 : number;
            case 16: return Int64OverInt32s() ? 0 : number;
            case 17: return UInt16OverBytes() ? 0 : number;
            case 18: return NativeIntOverInt64() ? 0 : number;
            case 19: return ByteInsideInt32() ? 0 : number;
            case 20: return Int32InsideInt64() ? 0 : number;
            case 21: return UInt16InsideInt64() ? 0 : number;
            case 22: return SameWidthAnotherType() ? 0 : number;
            case 23: return ThroughASpan() ? 0 : number;
            case 24: return ThroughAStructPointer() ? 0 : number;
            case 25: return EveryOperationOverNarrowerStores() ? 0 : number;
            case 26: return NativeIntOverInt32s() ? 0 : number;
            case 27: return FieldsOfAStructStoredWhole() ? 0 : number;
            case 28: return ThroughAViewOfAStructStoredWhole() ? 0 : number;
            case 29: return ThroughAPointerTakenFromASpan() ? 0 : number;
            default: return 99;
        }
    }

    const int Cases = 29;

    static int Main(string[] args)
    {
        for (int number = 1; number <= Cases; number++)
        {
            int result = Run(number);
            if (result != 0) return result;
        }
        return 0;
    }
}
