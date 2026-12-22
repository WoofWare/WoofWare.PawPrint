using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// Field addresses kept while the storage under them is overwritten through a pointer to a struct of
// another type. The address is a number of bytes from the start of the storage, so what the storage
// holds when it is taken, or when it is used, makes no difference to it.
//
// Returns 0 on success, or the number of the first check that failed.
public struct Pair
{
    public int X;
    public int Y;
}

public struct Whole
{
    public long Before;
    public Pair Inner;
}

public struct Longs
{
    public long A;
    public long B;
}

public unsafe struct Pointing
{
    public int* P;
}

public struct PointingWhole
{
    public Pointing Inner;
}

[StructLayout (LayoutKind.Explicit)]
public unsafe struct Union
{
    [FieldOffset (0)] public int* P;
    [FieldOffset (0)] public long N;
}

public class Holder
{
    public Whole Value;
}

public class Program
{
    // `whole` addresses a `Whole`. Returns 0 or a number up to 5.
    static unsafe int Exercise (Whole* whole)
    {
        Pair* inner = &whole->Inner;
        *(Longs*) whole = new Longs { A = 1, B = 2L | (3L << 32) };

        // Taken from `inner`, and used, while the storage holds a `Longs`.
        int* y = &inner->Y;
        if (*y != 3 || inner->X != 2)
            return 1;
        inner->X = 4;
        *y = 5;
        if (((Longs*) whole)->A != 1 || ((Longs*) whole)->B != (4L | (5L << 32)))
            return 2;

        *whole = new Whole { Before = 5, Inner = new Pair { X = 6, Y = 7 } };
        if (*y != 7 || inner->X != 6 || inner->Y != 7)
            return 3;

        *y = 8;
        if (whole->Inner.Y != 8 || whole->Inner.X != 6 || whole->Before != 5)
            return 4;

        if (y != &whole->Inner.Y || y == &inner->X)
            return 5;

        return 0;
    }

    public static unsafe int Main (string[] args)
    {
        Whole local = default;
        int result = Exercise (&local);
        if (result != 0)
            return result;

        Whole[] array = new Whole[2];
        fixed (Whole* p = &array[1])
        {
            result = Exercise (p);
            if (result != 0)
                return 10 + result;
        }

        Holder holder = new Holder ();
        fixed (Whole* p = &holder.Value)
        {
            result = Exercise (p);
            if (result != 0)
                return 20 + result;
        }

        byte* raw = stackalloc byte[16];
        result = Exercise ((Whole*) raw);
        if (result != 0)
            return 30 + result;

        // An address taken while the storage holds a number, and used once it holds the struct.
        int target = 9;
        int other = 10;
        long slot = 0;
        PointingWhole* pointing = (PointingWhole*) &slot;
        Pointing* pointingInner = &pointing->Inner;
        *pointing = new PointingWhole { Inner = new Pointing { P = &target } };
        if (pointingInner->P != &target || *pointingInner->P != 9)
            return 41;

        // The same, in an element of an array of numbers.
        long[] numbers = new long[2];
        fixed (long* pinned = numbers)
        {
            PointingWhole* element = (PointingWhole*) Unsafe.AsPointer (ref numbers[1]);
            *element = new PointingWhole { Inner = new Pointing { P = &target } };
            if (element->Inner.P != &target)
                return 51;
            element->Inner.P = &other;
            if (*element->Inner.P != 10 || numbers[0] != 0)
                return 52;
        }

        // A store to a field holding a struct whose own fields overlap, one of them a pointer. The
        // pointer is not read back: PawPrint does not read a pointer that shares its bytes.
        Longs longs = default;
        Union* union = (Union*) &longs.B;
        *union = new Union { P = &target };
        union->P = &other;
        if (longs.A != 0)
            return 61;

        // Fields of two different pieces of storage, each through a cast.
        long first = 1L << 32;
        long second = 2L << 32;
        int* firstY = &((Pair*) &first)->Y;
        int* secondY = &((Pair*) &second)->Y;
        if (firstY == secondY || *firstY != 1 || *secondY != 2)
            return 71;

        return 0;
    }
}
