using System;

// Storing to a field, and taking a field's address, through a struct pointer that a C# cast made
// from another pointer: `(Stream*) ((byte*) &outer + 8)`. The cast emits no IL, so nothing but the
// field token of the `stfld` or `ldflda` says that the memory there is to be laid out as a `Stream`.
//
// Each piece of storage is written through one route and read back through another, and the memory
// beside the field is checked to be undisturbed.
//
// Returns 0 on success, or the number of the first check that failed.
public unsafe struct Stream
{
    public byte* NextIn;
    public uint AvailIn;
    public short Status;
    public byte Flag;
    public int* State;
    public long Total;
    public double Ratio;
}

public unsafe struct PointerPair
{
    public int* First;
    public int* Second;
}

public struct Pair
{
    public int First;
    public int Second;
}

// As wide as a `Pair`, and divided differently.
public struct Quarters
{
    public ushort Q0;
    public ushort Q1;
    public ushort Q2;
    public ushort Q3;
}

public struct Nest
{
    public long Before;
    public Pair Inner;
}

public struct Outer
{
    public long Leading;
    public Stream Inner;
    public long Trailing;
}

// Starts with the struct the pointers are cast to, so that the cast is at offset 0.
public struct Front
{
    public Stream Inner;
    public long Trailing;
}

public struct Numbers
{
    public long A;
    public long B;
    public long C;
}

public class Holder
{
    public long Before;
    public Outer Value;
    public Front FrontValue;
}

public class NumbersHolder
{
    public long Before;
    public Numbers Value;
}

public class Program
{
    static Outer staticOuter;

    // `stfld` through the cast pointer.
    static unsafe void StoreFields (Stream* s, byte* nextIn, int* state, int seed)
    {
        s->NextIn = nextIn;
        s->AvailIn = (uint) seed;
        s->Status = (short) -seed;
        s->Flag = (byte) (seed + 1);
        s->State = state;
        s->Total = 100000000000L * seed;
        s->Ratio = seed + 0.5;
    }

    // `ldfld` through the cast pointer.
    static unsafe bool FieldsAre (Stream* s, byte* nextIn, int* state, int seed)
    {
        return s->NextIn == nextIn
            && s->AvailIn == (uint) seed
            && s->Status == (short) -seed
            && s->Flag == (byte) (seed + 1)
            && s->State == state
            && s->Total == 100000000000L * seed
            && s->Ratio == seed + 0.5;
    }

    // `ldflda` through the cast pointer, then an indirect load.
    static unsafe bool AddressesHold (Stream* s, byte* nextIn, int* state, int seed)
    {
        byte** pNextIn = &s->NextIn;
        uint* pAvailIn = &s->AvailIn;
        short* pStatus = &s->Status;
        byte* pFlag = &s->Flag;
        int** pState = &s->State;
        long* pTotal = &s->Total;
        double* pRatio = &s->Ratio;

        return *pNextIn == nextIn
            && **pNextIn == *nextIn
            && *pAvailIn == (uint) seed
            && *pStatus == (short) -seed
            && *pFlag == (byte) (seed + 1)
            && *pState == state
            && **pState == *state
            && *pTotal == 100000000000L * seed
            && *pRatio == seed + 0.5;
    }

    // The addresses `ldflda` gives are where the layout puts the fields.
    static unsafe bool AddressesFollowLayout (Stream* s)
    {
        byte* start = (byte*) s;

        return (byte*) &s->NextIn == start
            && (byte*) &s->AvailIn == start + 8
            && (byte*) &s->Status == start + 12
            && &s->Flag == start + 14
            && (byte*) &s->State == start + 16
            && (byte*) &s->Total == start + 24
            && (byte*) &s->Ratio == start + 32
            && (byte*) &s->Ratio != start + 24;
    }

    // `ldflda` through the cast pointer, then an indirect store to each number.
    static unsafe void StoreNumbersThroughAddresses (Stream* s, int seed)
    {
        *(&s->AvailIn) = (uint) seed;
        *(&s->Status) = (short) -seed;
        *(&s->Flag) = (byte) (seed + 1);
        *(&s->Total) = 100000000000L * seed;
        *(&s->Ratio) = seed + 0.5;
    }

    static int ReadByRef (ref int value) => value;

    // Returns 0 or a number up to 5.
    static unsafe int Exercise (Stream* s, byte* bytes, int* ints, int seed)
    {
        StoreFields (s, bytes, ints, seed);
        if (!FieldsAre (s, bytes, ints, seed))
            return 1;
        if (!AddressesHold (s, bytes, ints, seed))
            return 2;
        if (!AddressesFollowLayout (s))
            return 3;

        StoreNumbersThroughAddresses (s, seed + 1);
        if (!FieldsAre (s, bytes, ints, seed + 1))
            return 4;

        // Replace each pointer by another.
        s->NextIn = s->NextIn + 1;
        s->State = s->State + 1;
        if (!AddressesHold (s, bytes + 1, ints + 1, seed + 1))
            return 5;

        return 0;
    }

    // Fields of a field, whose `ldflda` or `stfld` is through a pointer that `ldflda` made.
    // Returns 0 or a number up to 6.
    static unsafe int ExerciseNest (Nest* n)
    {
        n->Before = 0x0102030405060708L;
        n->Inner.First = 71;
        n->Inner.Second = 72;
        if (n->Before != 0x0102030405060708L || n->Inner.First != 71 || n->Inner.Second != 72)
            return 1;

        int* second = &n->Inner.Second;
        *second = 73;
        if (n->Inner.Second != 73 || n->Inner.First != 71)
            return 2;
        if (second - &n->Inner.First != 1)
            return 3;

        // A cast of a field's address to a pointer to another struct.
        Quarters* quarters = (Quarters*) &n->Inner;
        quarters->Q1 = 0x1234;
        *(&quarters->Q2) = 0x5678;
        if (n->Inner.First != 0x12340047 || n->Inner.Second != 0x5678)
            return 4;
        if (quarters->Q0 != 71 || *(&quarters->Q3) != 0)
            return 5;

        n->Inner = new Pair { First = 81, Second = 82 };
        if (ReadByRef (ref n->Inner.First) != 81 || ReadByRef (ref n->Inner.Second) != 82)
            return 6;

        return 0;
    }

    // Returns 0 or a number up to 8.
    static unsafe int ExerciseOuter (Outer* outer, byte* bytes, int* ints, int seed)
    {
        outer->Leading = 0x1112131415161718L;
        outer->Trailing = 0x2122232425262728L;

        int result = Exercise ((Stream*) ((byte*) outer + 8), bytes, ints, seed);
        if (result != 0)
            return result;

        if (outer->Leading != 0x1112131415161718L || outer->Trailing != 0x2122232425262728L)
            return 6;
        if (outer->Inner.NextIn != bytes + 1 || outer->Inner.State != ints + 1)
            return 7;
        if (outer->Inner.Total != 100000000000L * (seed + 1))
            return 8;
        return 0;
    }

    // Returns 0 or a number up to 8.
    static unsafe int ExerciseFront (Front* front, byte* bytes, int* ints, int seed)
    {
        front->Trailing = 0x3132333435363738L;

        int result = Exercise ((Stream*) (byte*) front, bytes, ints, seed);
        if (result != 0)
            return result;

        if (front->Trailing != 0x3132333435363738L)
            return 6;
        if (front->Inner.NextIn != bytes + 1 || front->Inner.State != ints + 1)
            return 7;
        if (front->Inner.Total != 100000000000L * (seed + 1))
            return 8;
        return 0;
    }

    // A `Nest` over storage that holds no struct of its shape. Returns 0 or a number up to 16.
    static unsafe int ExerciseNumbers (Numbers* numbers)
    {
        // Over `A` and `B`.
        numbers->C = 0x4142434445464748L;
        int result = ExerciseNest ((Nest*) (byte*) numbers);
        if (result != 0)
            return result;
        if (numbers->A != 0x0102030405060708L || numbers->B != (81L | (82L << 32)))
            return 7;
        if (numbers->C != 0x4142434445464748L)
            return 8;

        // Over `B` and `C`.
        numbers->A = 0x5152535455565758L;
        result = ExerciseNest ((Nest*) ((byte*) numbers + 8));
        if (result != 0)
            return 8 + result;
        if (numbers->B != 0x0102030405060708L || numbers->C != (81L | (82L << 32)))
            return 15;
        if (numbers->A != 0x5152535455565758L)
            return 16;
        return 0;
    }

    // `result` is 0 or a number up to 16, so each section's failures have numbers of their own.
    static int Code (int section, int result) => section * 16 + result;

    public static unsafe int Main (string[] args)
    {
        byte* bytes = stackalloc byte[2];
        bytes[0] = 10;
        bytes[1] = 20;
        int* ints = stackalloc int[2];
        ints[0] = 1000;
        ints[1] = 2000;

        // Locals.
        Outer localOuter = default;
        int result = ExerciseOuter (&localOuter, bytes, ints, 3);
        if (result != 0)
            return Code (0, result);

        Front localFront = default;
        result = ExerciseFront (&localFront, bytes, ints, 4);
        if (result != 0)
            return Code (1, result);

        Numbers localNumbers = default;
        result = ExerciseNumbers (&localNumbers);
        if (result != 0)
            return Code (2, result);

        // Array elements: the first, then a later one.
        Outer[] outers = new Outer[3];
        Front[] fronts = new Front[3];
        Numbers[] numbers = new Numbers[3];
        for (int i = 0; i < 2; i++)
        {
            fixed (Outer* p = &outers[2 * i])
            {
                result = ExerciseOuter (p, bytes, ints, 5 + i);
                if (result != 0)
                    return Code (3 + 3 * i, result);
            }

            fixed (Front* p = &fronts[2 * i])
            {
                result = ExerciseFront (p, bytes, ints, 7 + i);
                if (result != 0)
                    return Code (4 + 3 * i, result);
            }

            fixed (Numbers* p = &numbers[2 * i])
            {
                result = ExerciseNumbers (p);
                if (result != 0)
                    return Code (5 + 3 * i, result);
            }
        }

        // An element reached from the start of the array in bytes.
        fixed (Outer* p = outers)
        {
            result = Exercise ((Stream*) ((byte*) p + sizeof (Outer) + 8), bytes, ints, 9);
            if (result != 0)
                return Code (9, result);
            if (outers[1].Inner.Total != 1000000000000L || outers[1].Leading != 0 || outers[1].Trailing != 0)
                return Code (9, 6);
        }

        // Fields of an object.
        Holder holder = new Holder ();
        holder.Before = 0x6162636465666768L;
        fixed (Outer* p = &holder.Value)
        {
            result = ExerciseOuter (p, bytes, ints, 11);
            if (result != 0)
                return Code (10, result);
        }

        fixed (Front* p = &holder.FrontValue)
        {
            result = ExerciseFront (p, bytes, ints, 12);
            if (result != 0)
                return Code (11, result);
        }

        NumbersHolder numbersHolder = new NumbersHolder ();
        numbersHolder.Before = 0x7172737475767778L;
        fixed (Numbers* p = &numbersHolder.Value)
        {
            result = ExerciseNumbers (p);
            if (result != 0)
                return Code (12, result);
        }

        if (holder.Before != 0x6162636465666768L || numbersHolder.Before != 0x7172737475767778L)
            return Code (12, 16);

        // A static.
        fixed (Outer* p = &staticOuter)
        {
            result = ExerciseOuter (p, bytes, ints, 13);
            if (result != 0)
                return Code (14, result);
        }

        // Elements of an array of pointers, two of them viewed as one struct.
        int*[] pointers = new int*[3];
        fixed (int** p = pointers)
        {
            PointerPair* pair = (PointerPair*) p;
            pair->First = ints;
            pair->Second = ints + 1;
            if (pointers[0] != ints || pointers[1] != ints + 1 || pointers[2] != null)
                return Code (15, 1);
            if (pair->First != ints || *pair->Second != 2000)
                return Code (15, 2);

            pair = (PointerPair*) ((byte*) p + sizeof (int*));
            pair->Second = ints;
            if (pointers[1] != ints + 1 || pointers[2] != ints || *(&pair->Second) != ints)
                return Code (15, 3);
        }

        // Raw memory, which holds no struct at all until something is stored.
        byte* raw = stackalloc byte[24];
        result = ExerciseNumbers ((Numbers*) raw);
        if (result != 0)
            return Code (13, result);

        return 0;
    }
}
