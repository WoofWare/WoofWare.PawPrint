// The CLI lets an array be cast between an enum and its underlying integer, and between the two
// signs of an integer, so the element type that `ldelema` names need not be the array's. For a
// value type the JIT makes no check at all: the reference reads and writes the array's bytes as the
// type named. For a reference type the array's element type must be exactly the one named.

using System;
using System.Runtime.CompilerServices;
using System.Threading;

public enum ByteKind : byte { Zero, High = 200 }
public enum ShortKind : short { Zero, Low = -2 }
public enum IntKind : int { Zero, One, Low = -3 }
public enum UIntKind : uint { Zero, High = 0xfffffff0 }
public enum LongKind : long { Zero, Low = -5 }

public struct Pair<T>
{
    public T First;
    public int Second;
}

public class TestLdelemaThroughArrayCast
{
    private static ref T ElementOf<T>(T[] array, int index) => ref array[index];

    private static ref T ElementOf<T>(T[,] array, int i, int j) => ref array[i, j];

    private static void Increment(ref int value) => value++;

    // Takes the element's address with `readonly. ldelema !!T`.
    private static string Describe<T>(T[] array, int index) => array[index].ToString();

    private static int IntAndEnum()
    {
        var kinds = new DayOfWeek[3];
        ref int r = ref ((int[])(object)kinds)[1];
        if (r != 0) return 1;
        r = 4;
        if (kinds[0] != 0 || kinds[1] != DayOfWeek.Thursday || kinds[2] != 0) return 2;
        kinds[1] = DayOfWeek.Friday;
        if (r != 5) return 3;
        r += 1;
        Increment(ref r);
        if ((int)kinds[1] != 7) return 4;
        // The array still holds its own enum.
        if (((object)kinds[1]).GetType() != typeof(DayOfWeek)) return 5;
        if (!((object)kinds.GetValue(1)).Equals((DayOfWeek)7)) return 6;

        var ints = new int[] { 1, -3, 3 };
        ref IntKind k = ref ((IntKind[])(object)ints)[1];
        if (k != IntKind.Low) return 7;
        k = IntKind.One;
        if (ints[0] != 1 || ints[1] != 1 || ints[2] != 3) return 8;
        if (((object)ints.GetValue(1)).GetType() != typeof(int)) return 9;
        return 0;
    }

    private static int OppositeSigns()
    {
        var sbytes = new sbyte[] { 1, -1, 3 };
        ref byte b = ref ((byte[])(object)sbytes)[1];
        if (b != 255) return 1;
        b = 254;
        if (sbytes[1] != -2 || sbytes[0] != 1 || sbytes[2] != 3) return 2;

        var ushorts = new ushort[] { 1, 65535, 3 };
        ref short s = ref ((short[])(object)ushorts)[1];
        if (s != -1) return 3;
        s = -2;
        if (ushorts[1] != 65534 || ushorts[0] != 1 || ushorts[2] != 3) return 4;

        var uints = new uint[] { 1, 0xffffffff, 3 };
        ref int i = ref ((int[])(object)uints)[1];
        if (i != -1 || (long)i != -1L) return 5;
        i = -2;
        if (uints[1] != 0xfffffffe || (long)uints[1] != 0xfffffffeL) return 6;

        var longs = new long[] { 1, -1, 3 };
        ref ulong u = ref ((ulong[])(object)longs)[1];
        if (u != ulong.MaxValue) return 7;
        u = 1UL << 63;
        if (longs[1] != long.MinValue || longs[2] != 3) return 8;

        var nints = new nint[] { 1, -1, 3 };
        ref nuint n = ref ((nuint[])(object)nints)[1];
        if (n != nuint.MaxValue) return 9;
        n = 7;
        if (nints[1] != 7 || nints[2] != 3) return 10;

        // A native int that is a runtime handle, rather than a number.
        nint intHandle = typeof(int).TypeHandle.Value, stringHandle = typeof(string).TypeHandle.Value;
        nints[1] = intHandle;
        if ((nint)n != intHandle) return 11;
        n = (nuint)stringHandle;
        if (nints[1] != stringHandle || nints[0] != 1 || nints[2] != 3) return 12;
        return 0;
    }

    private static int EnumsOfEachWidth()
    {
        var bytes = new ByteKind[] { 0, ByteKind.High, 0 };
        ref sbyte sb = ref ((sbyte[])(object)bytes)[1];
        if (sb != -56) return 1;
        sb = -1;
        if ((int)bytes[1] != 255 || bytes[0] != 0 || bytes[2] != 0) return 2;

        var shorts = new ShortKind[] { 0, ShortKind.Low, 0 };
        ref ushort us = ref ((ushort[])(object)shorts)[1];
        if (us != 65534) return 3;
        us = 65535;
        if ((int)shorts[1] != -1 || shorts[2] != 0) return 4;

        var ints = new IntKind[] { 0, IntKind.Low, 0 };
        ref UIntKind uk = ref ((UIntKind[])(object)ints)[1];
        if ((uint)uk != 0xfffffffd) return 5;
        uk = UIntKind.High;
        if ((int)ints[1] != -16 || ints[2] != 0) return 6;

        var longs = new LongKind[] { 0, LongKind.Low, 0 };
        ref ulong ul = ref ((ulong[])(object)longs)[1];
        if (ul != unchecked((ulong)-5L)) return 7;
        ul = 9;
        if ((long)longs[1] != 9 || longs[2] != 0) return 8;
        return 0;
    }

    private static int SharedGenericCode()
    {
        var kinds = new DayOfWeek[3];
        ElementOf<int>((int[])(object)kinds, 2) = 6;
        ElementOf<uint>((uint[])(object)kinds, 0) = 1;
        if (kinds[2] != DayOfWeek.Saturday || kinds[1] != 0 || kinds[0] != DayOfWeek.Monday) return 1;
        var uints = new uint[2];
        ElementOf((DayOfWeek[])(object)uints, 1) = DayOfWeek.Friday;
        if (uints[1] != 5 || uints[0] != 0) return 2;

        // The type named decides what a constrained call on the element runs.
        if (Describe((int[])(object)kinds, 2) != "6") return 3;
        if (Describe(kinds, 2) != "Saturday") return 4;
        if (Describe((DayOfWeek[])(object)uints, 1) != "Friday") return 5;

        // Instantiated over a reference type, and over a value type that holds one.
        var strings = new string[2];
        ElementOf(strings, 1) = "x";
        if (strings[1] != "x" || strings[0] != null) return 6;
        var pairs = new Pair<string>[2];
        ElementOf(pairs, 1).First = "y";
        ElementOf(pairs, 1).Second = 3;
        if (pairs[1].First != "y" || pairs[1].Second != 3 || pairs[0].First != null) return 7;
        return 0;
    }

    private static int AddressArithmetic()
    {
        var kinds = new DayOfWeek[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday };
        var ints = (int[])(object)kinds;
        ref int r = ref ints[1];
        if (!Unsafe.AreSame(ref r, ref Unsafe.As<DayOfWeek, int>(ref kinds[1]))) return 1;
        if (Unsafe.AreSame(ref r, ref ints[2])) return 2;
        if (Unsafe.Add(ref r, 1) != 3 || Unsafe.Add(ref r, -1) != 1) return 3;
        if ((int)Unsafe.ByteOffset(ref ints[0], ref ints[2]) != 8) return 4;
        if (Interlocked.Add(ref r, 2) != 4 || kinds[1] != DayOfWeek.Thursday) return 5;
        Volatile.Write(ref r, 5);
        if (Volatile.Read(ref r) != 5 || kinds[1] != DayOfWeek.Friday) return 6;
        unsafe
        {
            fixed (int* p = &ints[1])
            {
                p[1] = 0;
                if (*p != 5 || kinds[2] != DayOfWeek.Sunday) return 7;
            }
        }
        return 0;
    }

    private static int MultiDimensional()
    {
        var kinds = new DayOfWeek[2, 3];
        ref int r = ref ((int[,])(object)kinds)[1, 2];
        r = 4;
        if (r != 4 || kinds[1, 2] != DayOfWeek.Thursday || kinds[1, 1] != 0) return 1;
        ElementOf((uint[,])(object)kinds, 1, 0) = 2;
        if (kinds[1, 0] != DayOfWeek.Tuesday || kinds[0, 2] != 0) return 2;
        try
        {
            ElementOf<object>(new string[2, 2], 1, 1) = "z";
            return 3;
        }
        catch (ArrayTypeMismatchException) { }
        return 0;
    }

    private static int References()
    {
        try
        {
            ElementOf<object>(new string[2], 1) = "z";
            return 1;
        }
        catch (ArrayTypeMismatchException) { }

        // `DayOfWeek[]` casts to `int[]`, but it is not `int[]`.
        var nested = new DayOfWeek[2][];
        try
        {
            ElementOf((int[][])(object)nested, 1) = new int[1];
            return 2;
        }
        catch (ArrayTypeMismatchException) { }

        // The bounds check comes first.
        try
        {
            ElementOf<object>(new string[2], 2) = "z";
            return 3;
        }
        catch (IndexOutOfRangeException) { }

        try
        {
            ElementOf((int[])(object)new DayOfWeek[2], 2) = 1;
            return 4;
        }
        catch (IndexOutOfRangeException) { }
        return 0;
    }

    public static int Main(string[] argv)
    {
        int result = IntAndEnum();
        if (result != 0) return 10 + result;
        result = OppositeSigns();
        if (result != 0) return 30 + result;
        result = EnumsOfEachWidth();
        if (result != 0) return 50 + result;
        result = SharedGenericCode();
        if (result != 0) return 70 + result;
        result = AddressArithmetic();
        if (result != 0) return 90 + result;
        result = MultiDimensional();
        if (result != 0) return 110 + result;
        result = References();
        if (result != 0) return 130 + result;
        return 0;
    }
}
