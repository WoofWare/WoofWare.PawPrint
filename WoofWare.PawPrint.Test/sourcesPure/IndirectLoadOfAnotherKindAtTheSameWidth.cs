using System;
using System.Runtime.CompilerServices;

public unsafe class Program
{
    // An indirect load reads the bytes at the address it is handed as the type its opcode names.
    // What the field there was declared as decides nothing: C# changes a pointer's type without
    // emitting an instruction, so `*(int*)p`, with `p` the address of a `float`, is `ldind.i4` at
    // that address, and real .NET answers with the float's bits read as an `int`.
    //
    // Every load below is as wide as the field it is aimed at and of another kind. Each is made
    // twice in a method that cannot see the field: through a pointer parameter, and through a
    // `ref` parameter of the load's type.
    //
    // An `int64` and a native int are the same eight bytes, so a pointer stored as one and loaded
    // as the other is still that pointer: the provenance checks dereference what they loaded.

    private enum IntEnum : int { A = unchecked((int)0xC0200000) }
    private enum LongEnum : long { A = 0x3FF8000000000000 }

    private struct WrapFloat { public float F; }
    private struct WrapDouble { public double D; }
    private struct WrapNint { public nint N; }
    private struct TwoShorts { public short A; public short B; }
    private struct FourBytes { public byte A, B, C, D; }
    private struct TwoInts { public int A; public int B; }
    private struct TwoFloats { public float A; public float B; }

    private struct Cells
    {
        public long Before;
        public sbyte I8;
        public byte U8;
        public bool Flag;
        public short I16;
        public ushort U16;
        public char C;
        public int I32;
        public uint U32;
        public float F32;
        public IntEnum E32;
        public WrapFloat WF;
        public TwoShorts SS;
        public FourBytes B4;
        public long I64;
        public ulong U64;
        public double F64;
        public nint NI;
        public nuint NU;
        public LongEnum E64;
        public WrapDouble WD;
        public WrapNint WN;
        public TwoInts II;
        public TwoFloats FF;
        public long After;
    }

    private sealed class Holder { public long Before; public Cells C; }

    private static Cells s_cells;
    private static int s_target = 77;
    private static int s_disagreements;

    [MethodImpl(MethodImplOptions.NoInlining)] private static sbyte RefI1(ref sbyte r) => r;
    [MethodImpl(MethodImplOptions.NoInlining)] private static byte RefU1(ref byte r) => r;
    [MethodImpl(MethodImplOptions.NoInlining)] private static short RefI2(ref short r) => r;
    [MethodImpl(MethodImplOptions.NoInlining)] private static ushort RefU2(ref ushort r) => r;
    [MethodImpl(MethodImplOptions.NoInlining)] private static int RefI4(ref int r) => r;
    [MethodImpl(MethodImplOptions.NoInlining)] private static uint RefU4(ref uint r) => r;
    [MethodImpl(MethodImplOptions.NoInlining)] private static float RefR4(ref float r) => r;
    [MethodImpl(MethodImplOptions.NoInlining)] private static long RefI8(ref long r) => r;
    [MethodImpl(MethodImplOptions.NoInlining)] private static nint RefI(ref nint r) => r;
    [MethodImpl(MethodImplOptions.NoInlining)] private static double RefR8(ref double r) => r;

    // Each loads through the pointer it is given and through a `ref` to the same address, and
    // counts a disagreement between the two. The floats are compared by their bits, a NaN not
    // being equal to itself.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static sbyte LoadI1(byte* p) { sbyte v = *(sbyte*)p; if (RefI1(ref *(sbyte*)p) != v) s_disagreements++; return v; }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte LoadU1(byte* p) { byte v = *p; if (RefU1(ref *p) != v) s_disagreements++; return v; }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static short LoadI2(byte* p) { short v = *(short*)p; if (RefI2(ref *(short*)p) != v) s_disagreements++; return v; }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ushort LoadU2(byte* p) { ushort v = *(ushort*)p; if (RefU2(ref *(ushort*)p) != v) s_disagreements++; return v; }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int LoadI4(byte* p) { int v = *(int*)p; if (RefI4(ref *(int*)p) != v) s_disagreements++; return v; }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint LoadU4(byte* p) { uint v = *(uint*)p; if (RefU4(ref *(uint*)p) != v) s_disagreements++; return v; }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static float LoadR4(byte* p) { float v = *(float*)p; float w = RefR4(ref *(float*)p); if (*(int*)&w != *(int*)&v) s_disagreements++; return v; }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long LoadI8(byte* p) { long v = *(long*)p; if (RefI8(ref *(long*)p) != v) s_disagreements++; return v; }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static nint LoadI(byte* p) { nint v = *(nint*)p; if (RefI(ref *(nint*)p) != v) s_disagreements++; return v; }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double LoadR8(byte* p) { double v = *(double*)p; double w = RefR8(ref *(double*)p); if (*(long*)&w != *(long*)&v) s_disagreements++; return v; }

    private static void Fill(ref Cells c)
    {
        c.Before = -1;
        c.I8 = -56;
        c.U8 = 200;
        c.Flag = true;
        c.I16 = -2;
        c.U16 = 0xFFFE;
        c.C = '\uFFFE';
        c.I32 = unchecked((int)0xC0200000);
        c.U32 = 0xC0200000u;
        c.F32 = 1.5f;
        c.E32 = IntEnum.A;
        c.WF.F = -2.5f;
        c.SS.A = 0;
        c.SS.B = unchecked((short)0xC020);
        c.B4.A = 0;
        c.B4.B = 0;
        c.B4.C = 0x20;
        c.B4.D = 0xC0;
        c.I64 = 0x3FF8000000000000L;
        c.U64 = 0xBFF8000000000000UL;
        c.F64 = -0.0;
        c.NI = unchecked((nint)0x3FF8000000000000L);
        c.NU = unchecked((nuint)0xBFF8000000000000UL);
        c.E64 = LongEnum.A;
        c.WD.D = -1.5;
        c.WN.N = unchecked((nint)0x3FF8000000000000L);
        c.II.A = 0;
        c.II.B = 0x3FF80000;
        c.FF.A = 0f;
        c.FF.B = -1.9375f;
        c.After = -1;
    }

    private static int Check(ref Cells cells, Cells* c, int baseCode)
    {
        // One byte and two: the other signedness of the same bits.
        if (LoadU1((byte*)&c->I8) != 200) return baseCode + 1;
        if (LoadI1((byte*)&c->U8) != -56) return baseCode + 2;
        if (LoadI1((byte*)&c->Flag) != 1) return baseCode + 3;
        if (LoadU2((byte*)&c->I16) != 0xFFFE) return baseCode + 4;
        if (LoadI2((byte*)&c->U16) != -2) return baseCode + 5;
        if (LoadI2((byte*)&c->C) != -2) return baseCode + 6;

        // Four bytes, between the integers and the float.
        if (LoadI4((byte*)&c->F32) != 0x3FC00000) return baseCode + 7;
        if (LoadU4((byte*)&c->F32) != 0x3FC00000u) return baseCode + 8;
        if (LoadR4((byte*)&c->I32) != -2.5f) return baseCode + 9;
        if (LoadR4((byte*)&c->U32) != -2.5f) return baseCode + 10;
        if (LoadR4((byte*)&c->E32) != -2.5f) return baseCode + 11;
        if (LoadI4((byte*)&c->WF) != unchecked((int)0xC0200000)) return baseCode + 12;

        // Four bytes that no one field holds.
        if (LoadI4((byte*)&c->SS) != unchecked((int)0xC0200000)) return baseCode + 13;
        if (LoadR4((byte*)&c->SS) != -2.5f) return baseCode + 14;
        if (LoadU4((byte*)&c->B4) != 0xC0200000u) return baseCode + 15;
        if (LoadR4((byte*)&c->B4) != -2.5f) return baseCode + 16;

        // Eight bytes, between the integer kinds. The load's result is of the load's type, so
        // `int64` arithmetic takes what `ldind.i8` loaded from a native int.
        if (LoadI((byte*)&c->I64) != unchecked((nint)0x3FF8000000000000L)) return baseCode + 17;
        if (LoadI((byte*)&c->U64) != unchecked((nint)(long)0xBFF8000000000000UL)) return baseCode + 18;
        if (LoadI8((byte*)&c->NI) != 0x3FF8000000000000L) return baseCode + 19;
        if (LoadI8((byte*)&c->NI) + 1L != 0x3FF8000000000001L) return baseCode + 20;
        if (LoadI8((byte*)&c->NU) != unchecked((long)0xBFF8000000000000UL)) return baseCode + 21;
        if (LoadI((byte*)&c->E64) != unchecked((nint)0x3FF8000000000000L)) return baseCode + 22;
        if (LoadI((byte*)&c->I64) + (nint)1 != unchecked((nint)0x3FF8000000000001L)) return baseCode + 23;

        // Eight bytes, between the integers and the double. A negative zero read as an integer
        // is its sign bit alone, which no numeric conversion gives.
        if (LoadI8((byte*)&c->F64) != long.MinValue) return baseCode + 24;
        if (LoadI((byte*)&c->F64) != unchecked((nint)long.MinValue)) return baseCode + 25;
        if (LoadR8((byte*)&c->I64) != 1.5) return baseCode + 26;
        if (LoadR8((byte*)&c->U64) != -1.5) return baseCode + 27;
        if (LoadR8((byte*)&c->NI) != 1.5) return baseCode + 28;
        if (LoadR8((byte*)&c->NU) != -1.5) return baseCode + 29;
        if (LoadR8((byte*)&c->E64) != 1.5) return baseCode + 30;

        // Through a struct whose one field is the cell.
        if (LoadI((byte*)&c->WD) != unchecked((nint)(long)0xBFF8000000000000UL)) return baseCode + 31;
        if (LoadI8((byte*)&c->WD) != unchecked((long)0xBFF8000000000000UL)) return baseCode + 32;
        if (LoadI8((byte*)&c->WN) != 0x3FF8000000000000L) return baseCode + 33;
        if (LoadR8((byte*)&c->WN) != 1.5) return baseCode + 34;

        // Eight bytes that no one field holds.
        if (LoadI8((byte*)&c->II) != 0x3FF8000000000000L) return baseCode + 35;
        if (LoadI((byte*)&c->II) != unchecked((nint)0x3FF8000000000000L)) return baseCode + 36;
        if (LoadR8((byte*)&c->II) != 1.5) return baseCode + 37;
        if (LoadI8((byte*)&c->FF) != unchecked((long)0xBFF8000000000000UL)) return baseCode + 38;
        if (LoadR8((byte*)&c->FF) != -1.5) return baseCode + 39;

        // A NaN keeps its payload and a zero its sign, in both directions.
        c->I32 = 0x7FA00001;
        float nan = LoadR4((byte*)&c->I32);
        if (*(int*)&nan != 0x7FA00001) return baseCode + 40;
        *(int*)&c->F32 = 0x7FA00001;
        if (LoadI4((byte*)&c->F32) != 0x7FA00001) return baseCode + 41;
        c->I32 = int.MinValue;
        if (1.0f / LoadR4((byte*)&c->I32) != float.NegativeInfinity) return baseCode + 42;

        // A pointer stored as a native int and loaded as an `int64`, and the other way about.
        // `cells` is the storage `c` points at. The pointer is stored through it because these
        // rows are about the load, and PawPrint refuses to store a pointer through a pointer
        // into an array element.
        fixed (int* target = &s_target)
        {
            cells.NI = (nint)target;
            if (*(int*)LoadI((byte*)&c->NI) != 77) return baseCode + 43;
            if (*(int*)LoadI8((byte*)&c->NI) != 77) return baseCode + 44;
            cells.I64 = (long)target;
            if (*(int*)LoadI8((byte*)&c->I64) != 77) return baseCode + 45;
            if (*(int*)LoadI((byte*)&c->I64) != 77) return baseCode + 46;
            cells.WN.N = (nint)target;
            if (*(int*)LoadI((byte*)&c->WN) != 77) return baseCode + 47;
        }

        // A type handle is a native int that is not a number here either.
        cells.NI = typeof(int).TypeHandle.Value;
        if (LoadI((byte*)&c->NI) != typeof(int).TypeHandle.Value) return baseCode + 48;
        if ((nint)LoadI8((byte*)&c->NI) != typeof(int).TypeHandle.Value) return baseCode + 49;

        // The fields either side were not disturbed, and no load reached them.
        if (c->Before != -1 || c->After != -1) return baseCode + 50;

        return 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int FieldsOfAnArgument(Cells c, int baseCode)
    {
        return Check(ref c, &c, baseCode);
    }

    // The cell is the whole of a local, and the `ref` is made in the method that holds it.
    private static int WholeLocals()
    {
        float f = 1.5f;
        if (RefI4(ref *(int*)&f) != 0x3FC00000) return 1;
        if (LoadI4((byte*)&f) != 0x3FC00000) return 2;

        int i = 0x3FC00000;
        if (RefR4(ref *(float*)&i) != 1.5f) return 3;

        double d = -0.0;
        if (RefI8(ref *(long*)&d) != long.MinValue) return 4;
        if (RefI(ref *(nint*)&d) != unchecked((nint)long.MinValue)) return 5;

        long l = 0x3FF8000000000000L;
        if (RefR8(ref *(double*)&l) != 1.5) return 6;
        if (RefI(ref *(nint*)&l) != unchecked((nint)0x3FF8000000000000L)) return 7;

        nint n = unchecked((nint)0x3FF8000000000000L);
        if (RefI8(ref *(long*)&n) != 0x3FF8000000000000L) return 8;
        if (RefR8(ref *(double*)&n) != 1.5) return 9;

        // A store through the other type first, which leaves the field's own type what it was.
        WrapFloat w = default;
        *(int*)&w.F = 123;
        if (RefI4(ref *(int*)&w.F) != 123) return 10;

        // `Unsafe.AsRef` hands back the address it was given, so the load after it is the same.
        if (RefI4(ref Unsafe.AsRef<int>(&f)) != 0x3FC00000) return 11;
        return 0;
    }

    public static int Main(string[] args)
    {
        int r = WholeLocals();
        if (r != 0) return r;

        Cells local = default;
        Fill(ref local);
        r = Check(ref local, &local, 100);
        if (r != 0) return r;

        Fill(ref local);
        r = FieldsOfAnArgument(local, 200);
        if (r != 0) return r;

        Holder holder = new Holder();
        Fill(ref holder.C);
        fixed (Cells* c = &holder.C) r = Check(ref holder.C, c, 300);
        if (r != 0) return r;

        Fill(ref s_cells);
        fixed (Cells* c = &s_cells) r = Check(ref s_cells, c, 400);
        if (r != 0) return r;

        Cells[] array = new Cells[3];
        Fill(ref array[1]);
        fixed (Cells* c = &array[1]) r = Check(ref array[1], c, 500);
        if (r != 0) return r;

        if (s_disagreements != 0) return 600;
        return 0;
    }
}
