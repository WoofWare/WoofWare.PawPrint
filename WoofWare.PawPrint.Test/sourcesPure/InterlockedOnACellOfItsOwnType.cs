using System;
using System.Threading;

// Every `Interlocked` operation at a storage cell of the operation's own type: a local, a
// field of a struct and of an object, a static, and an array element.
//
// PawPrint refuses an operation whose location is a cell of another type, and none of these
// is one.
//
// The exit code is the index of the first check that failed; 0 means all passed.
class Program
{
    enum Small : byte { A = 1, B = 2 }
    enum Medium { A = 1, B = 2 }
    enum Large : long { A = 1, B = 2 }

    struct Cells
    {
        public bool Flag;
        public char Letter;
        public byte U8;
        public sbyte I8;
        public short I16;
        public ushort U16;
        public int I32;
        public uint U32;
        public long I64;
        public ulong U64;
        public nint I;
        public nuint U;
        public float F32;
        public double F64;
        public Small Small;
        public Medium Medium;
        public Large Large;
        public object Reference;
    }

    class Holder
    {
        public Cells Cells;
    }

    static Cells s_cells;

    // Each operation on the cells of `c`, numbering its checks from `first`.
    static int Check(ref Cells c, int first)
    {
        int n = first;

        n++; if (Interlocked.Exchange(ref c.Flag, true) != false || !c.Flag) return n;
        n++; if (Interlocked.CompareExchange(ref c.Flag, false, true) != true || c.Flag) return n;
        n++; if (Interlocked.CompareExchange(ref c.Flag, true, true) != false || c.Flag) return n;

        n++; if (Interlocked.Exchange(ref c.Letter, 'x') != '\0' || c.Letter != 'x') return n;
        n++; if (Interlocked.CompareExchange(ref c.Letter, 'y', 'x') != 'x' || c.Letter != 'y') return n;

        n++; if (Interlocked.Exchange(ref c.U8, (byte)0xF1) != 0 || c.U8 != 0xF1) return n;
        n++; if (Interlocked.CompareExchange(ref c.U8, (byte)2, (byte)0xF1) != 0xF1 || c.U8 != 2) return n;

        n++; if (Interlocked.Exchange(ref c.I8, (sbyte)-3) != 0 || c.I8 != -3) return n;
        n++; if (Interlocked.CompareExchange(ref c.I8, (sbyte)4, (sbyte)-3) != -3 || c.I8 != 4) return n;

        n++; if (Interlocked.Exchange(ref c.I16, (short)-300) != 0 || c.I16 != -300) return n;
        n++; if (Interlocked.CompareExchange(ref c.I16, (short)5, (short)-300) != -300 || c.I16 != 5) return n;

        n++; if (Interlocked.Exchange(ref c.U16, (ushort)0xF00F) != 0 || c.U16 != 0xF00F) return n;
        n++; if (Interlocked.CompareExchange(ref c.U16, (ushort)6, (ushort)0xF00F) != 0xF00F || c.U16 != 6) return n;

        n++; if (Interlocked.Exchange(ref c.I32, -70000) != 0 || c.I32 != -70000) return n;
        n++; if (Interlocked.CompareExchange(ref c.I32, 7, -70000) != -70000 || c.I32 != 7) return n;
        n++; if (Interlocked.Increment(ref c.I32) != 8 || Interlocked.Decrement(ref c.I32) != 7) return n;
        n++; if (Interlocked.Add(ref c.I32, 10) != 17 || c.I32 != 17) return n;
        n++; if (Interlocked.And(ref c.I32, 0x13) != 17 || c.I32 != 0x11) return n;
        n++; if (Interlocked.Or(ref c.I32, 0x100) != 0x11 || c.I32 != 0x111) return n;

        n++; if (Interlocked.Exchange(ref c.U32, 0xF000000Fu) != 0 || c.U32 != 0xF000000Fu) return n;
        n++; if (Interlocked.CompareExchange(ref c.U32, 8u, 0xF000000Fu) != 0xF000000Fu || c.U32 != 8) return n;
        n++; if (Interlocked.Increment(ref c.U32) != 9 || Interlocked.Add(ref c.U32, 3u) != 12) return n;
        n++; if (Interlocked.And(ref c.U32, 0xCu) != 12 || Interlocked.Or(ref c.U32, 1u) != 12 || c.U32 != 13) return n;

        n++; if (Interlocked.Exchange(ref c.I64, -5000000000L) != 0 || c.I64 != -5000000000L) return n;
        n++; if (Interlocked.CompareExchange(ref c.I64, 9L, -5000000000L) != -5000000000L || c.I64 != 9) return n;
        n++; if (Interlocked.Increment(ref c.I64) != 10 || Interlocked.Decrement(ref c.I64) != 9) return n;
        n++; if (Interlocked.Add(ref c.I64, 5000000000L) != 5000000009L || Interlocked.Read(ref c.I64) != 5000000009L) return n;
        n++; if (Interlocked.And(ref c.I64, 0xFL) != 5000000009L || Interlocked.Or(ref c.I64, 0x100L) != 9 || c.I64 != 0x109) return n;

        n++; if (Interlocked.Exchange(ref c.U64, 0xF00000000000000FUL) != 0 || c.U64 != 0xF00000000000000FUL) return n;
        n++; if (Interlocked.CompareExchange(ref c.U64, 10UL, 0xF00000000000000FUL) != 0xF00000000000000FUL || c.U64 != 10) return n;
        n++; if (Interlocked.Increment(ref c.U64) != 11 || Interlocked.Add(ref c.U64, 4UL) != 15 || Interlocked.Read(ref c.U64) != 15) return n;
        n++; if (Interlocked.And(ref c.U64, 0x9UL) != 15 || Interlocked.Or(ref c.U64, 0x20UL) != 9 || c.U64 != 0x29) return n;

        n++; if (Interlocked.Exchange(ref c.I, (nint)(-11)) != 0 || c.I != -11) return n;
        n++; if (Interlocked.CompareExchange(ref c.I, (nint)12, (nint)(-11)) != -11 || c.I != 12) return n;

        n++; if (Interlocked.Exchange(ref c.U, (nuint)13) != 0 || c.U != 13) return n;
        n++; if (Interlocked.CompareExchange(ref c.U, (nuint)14, (nuint)13) != 13 || c.U != 14) return n;

        n++; if (Interlocked.Exchange(ref c.F32, 1.5f) != 0f || c.F32 != 1.5f) return n;
        n++; if (Interlocked.CompareExchange(ref c.F32, 2.5f, 1.5f) != 1.5f || c.F32 != 2.5f) return n;

        n++; if (Interlocked.Exchange(ref c.F64, 1.25) != 0.0 || c.F64 != 1.25) return n;
        n++; if (Interlocked.CompareExchange(ref c.F64, 2.25, 1.25) != 1.25 || c.F64 != 2.25) return n;

        n++; if (Interlocked.Exchange(ref c.Small, Small.A) != 0 || c.Small != Small.A) return n;
        n++; if (Interlocked.CompareExchange(ref c.Small, Small.B, Small.A) != Small.A || c.Small != Small.B) return n;

        n++; if (Interlocked.Exchange(ref c.Medium, Medium.A) != 0 || c.Medium != Medium.A) return n;
        n++; if (Interlocked.CompareExchange(ref c.Medium, Medium.B, Medium.A) != Medium.A || c.Medium != Medium.B) return n;

        n++; if (Interlocked.Exchange(ref c.Large, Large.A) != 0 || c.Large != Large.A) return n;
        n++; if (Interlocked.CompareExchange(ref c.Large, Large.B, Large.A) != Large.A || c.Large != Large.B) return n;

        object first0 = new object();
        object second = "second";
        n++; if (Interlocked.Exchange(ref c.Reference, first0) != null || !ReferenceEquals(c.Reference, first0)) return n;
        n++; if (!ReferenceEquals(Interlocked.CompareExchange(ref c.Reference, second, first0), first0) || !ReferenceEquals(c.Reference, second)) return n;

        return 0;
    }

    static int Main()
    {
        Cells local = default;
        int r = Check(ref local, 0);
        if (r != 0) return r;

        Holder holder = new Holder();
        r = Check(ref holder.Cells, 60);
        if (r != 0) return r;

        r = Check(ref s_cells, 120);
        if (r != 0) return r;

        Cells[] array = new Cells[2];
        r = Check(ref array[1], 180);
        if (r != 0) return r;

        // Cells that are not fields: locals and array elements of the scalar itself.
        bool flag = false;
        if (Interlocked.Exchange(ref flag, true) || !flag) return 241;

        char[] letters = new char[3];
        if (Interlocked.CompareExchange(ref letters[2], 'z', '\0') != '\0' || letters[2] != 'z') return 242;

        long[] longs = new long[3];
        if (Interlocked.Increment(ref longs[1]) != 1 || longs[1] != 1) return 243;

        nint handle = 0;
        if (Interlocked.CompareExchange(ref handle, (nint)5, (nint)0) != 0 || handle != 5) return 244;

        return 0;
    }
}
