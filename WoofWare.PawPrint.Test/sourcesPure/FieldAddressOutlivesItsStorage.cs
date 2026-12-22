using System;

// A field's address, taken while the storage under it holds a value of another type than the
// field's struct, and used once the storage holds the struct. The address is a number of bytes from
// the start of the storage, so what the storage held when it was taken makes no difference to it.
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

public class Holder
{
    public Whole Value;
}

public class Program
{
    // `whole` addresses a `Whole`. Returns 0 or a number up to 3.
    static unsafe int Exercise (Whole* whole)
    {
        Pair* inner = &whole->Inner;
        *(Longs*) whole = new Longs { A = 1, B = 2L | (3L << 32) };

        int* y = &inner->Y;
        if (((Longs*) whole)->A != 1 || ((Longs*) whole)->B != (2L | (3L << 32)))
            return 1;

        *whole = new Whole { Before = 5, Inner = new Pair { X = 6, Y = 7 } };
        if (*y != 7 || inner->X != 6 || inner->Y != 7)
            return 2;

        *y = 8;
        if (whole->Inner.Y != 8 || whole->Inner.X != 6 || whole->Before != 5)
            return 3;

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
        long slot = 0;
        PointingWhole* pointing = (PointingWhole*) &slot;
        Pointing* pointingInner = &pointing->Inner;
        *pointing = new PointingWhole { Inner = new Pointing { P = &target } };
        if (pointingInner->P != &target || *pointingInner->P != 9)
            return 41;

        return 0;
    }
}
