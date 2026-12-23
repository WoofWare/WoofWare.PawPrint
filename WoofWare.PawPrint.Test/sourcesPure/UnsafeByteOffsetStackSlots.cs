using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// `Unsafe.ByteOffset` between two local variables or arguments of one thread. Where they are is up to
// the JIT, but they are all on one stack: near one another, and not overlapping.
//
// Every check but those of `SideBySide` holds wherever the JIT puts them. `SideBySide` needs two `long`
// locals of one method to be next to each other, as they are at every tier of .NET 10 and 11, on x64
// and arm64.
static unsafe class Program
{
    // Not a constant, so that the compiler leaves every multiplication in place.
    static uint one = 1;

    struct Big
    {
        public long A, B, C;
    }

    static int SideBySide()
    {
        long a = 0;
        long b = 0;

        nint native = Unsafe.ByteOffset(ref a, ref b);
        if (native != 8 && native != -8)
            return 1;

        long wide = (long)Unsafe.ByteOffset(ref a, ref b);
        if (wide != 8 && wide != -8)
            return 2;

        // One starts where the other ends.
        nint fromEndOfA = Unsafe.ByteOffset(ref Unsafe.Add(ref a, 1), ref b);
        nint fromEndOfB = Unsafe.ByteOffset(ref Unsafe.Add(ref b, 1), ref a);
        if (fromEndOfA != 0 && fromEndOfB != 0)
            return 3;
        if ((long)fromEndOfA != 0 && (long)fromEndOfB != 0)
            return 4;
        if (fromEndOfA == 0 == (fromEndOfB == 0))
            return 5;

        // The number is worked out while the slots exist, and outlives them.
        nint returned = BetweenLocalsOfAMethodThatReturned();
        if (returned != 8 && returned != -8)
            return 6;

        return (int)(a + b);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static nint BetweenLocalsOfAMethodThatReturned()
    {
        long a = 0;
        long b = 0;
        return Unsafe.ByteOffset(ref a, ref b);
    }

    // What holds of the distance between any two slots of one thread, of `size` bytes each.
    static int CheckSlots<T>(ref T x, ref T y)
    {
        int size = Unsafe.SizeOf<T>();
        nint xy = Unsafe.ByteOffset(ref x, ref y);
        nint yx = Unsafe.ByteOffset(ref y, ref x);

        // A stack is not a gibibyte long, so one of the two is small. The other is negative, so it is
        // huge as an unsigned number.
        nuint gibibyte = (nuint)1 << 30;
        if ((nuint)xy > gibibyte == (nuint)yx > gibibyte)
            return 1;
        if ((nuint)xy < gibibyte == (nuint)yx < gibibyte)
            return 2;
        if ((ulong)(long)xy > gibibyte == (ulong)(long)yx > gibibyte)
            return 3;

        // The slots do not overlap.
        if ((nuint)xy < (nuint)size || (nuint)yx < (nuint)size)
            return 4;
        if (xy > -size && xy < size)
            return 5;
        if ((long)xy > -size && (long)xy < size)
            return 6;

        if (xy < 0 == yx < 0)
            return 7;
        if ((long)xy < 0 == (long)yx < 0)
            return 8;
        if (-xy != yx || xy == yx)
            return 9;
        if (-(long)xy != (long)yx || (long)xy == (long)yx)
            return 10;
        if (xy != Unsafe.ByteOffset(ref x, ref y) || xy + yx != 0)
            return 11;
        if ((long)xy == 0 || xy == 0)
            return 12;

        // A checked conversion to an unsigned type overflows for the negative one alone.
        if (IsNegative(xy) != xy < 0 || IsNegative(yx) != yx < 0)
            return 13;

        return 0;
    }

    static bool IsNegative(nint value)
    {
        try
        {
            return checked((nuint)value) == 0 && value != 0;
        }
        catch (OverflowException)
        {
            return true;
        }
    }

    static int Slots(int argument, long wideArgument, Big bigArgument)
    {
        int number = 0;
        long wideNumber = 0;
        Big big = default;
        byte small = 0;
        byte otherSmall = 0;
        object reference = null;
        object otherReference = null;

        int result = CheckSlots(ref number, ref argument);
        if (result != 0)
            return result;

        result = CheckSlots(ref wideNumber, ref wideArgument);
        if (result != 0)
            return 20 + result;

        result = CheckSlots(ref bigArgument, ref big);
        if (result != 0)
            return 40 + result;

        result = CheckSlots(ref small, ref otherSmall);
        if (result != 0)
            return 60 + result;

        result = CheckSlots(ref reference, ref otherReference);
        if (result != 0)
            return 80 + result;

        // A field of a local is as far from another local as its place in the struct says.
        if (Unsafe.ByteOffset(ref big.A, ref wideNumber) <= Unsafe.ByteOffset(ref big.B, ref wideNumber))
            return 100;
        if (Unsafe.ByteOffset(ref wideNumber, ref big.A) >= Unsafe.ByteOffset(ref wideNumber, ref big.B))
            return 101;

        // This method's own slot, or one of the method which called it.
        result = Callee(ref wideNumber);
        if (result != 0)
            return 120 + result;

        return number + argument + (int)(wideNumber + wideArgument + big.A + bigArgument.A) + small + otherSmall;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Callee(ref long callers)
    {
        long mine = 0;
        int result = CheckSlots(ref mine, ref callers);
        return result + (int)mine;
    }

    // The low 32 bits of two addresses are as far apart as `Unsafe.ByteOffset` says that they are.
    static int Addresses(long argument)
    {
        long a = 0;
        long b = 0;

        if ((int)((uint)&b * one - (uint)&a * one) != (long)Unsafe.ByteOffset(ref a, ref b))
            return 1;
        if ((int)((uint)&argument * one - (uint)&a * one) != Unsafe.ByteOffset(ref a, ref argument))
            return 2;

        return CalleeAddresses(&a) + (int)(a + b + argument);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int CalleeAddresses(long* callers)
    {
        Big mine = default;

        if ((int)((uint)&mine * one - (uint)callers * one)
            != (long)Unsafe.ByteOffset(ref *callers, ref Unsafe.As<Big, long>(ref mine)))
            return 3;

        return (int)mine.A;
    }

    // CoreLib compares these offsets with a length, to tell whether what it copies overlaps.
    static int Copies(Big argument)
    {
        Big source = new Big { A = 1, B = 2, C = 3 };
        Big target = default;

        Span<Big> from = MemoryMarshal.CreateSpan(ref source, 1);
        Span<Big> to = MemoryMarshal.CreateSpan(ref target, 1);

        if (from.Overlaps(to) || to.Overlaps(from))
            return 1;
        if (!from.Overlaps(from))
            return 2;
        if (MemoryMarshal.AsBytes(from).Overlaps(MemoryMarshal.AsBytes(to)))
            return 3;

        from.CopyTo(to);
        if (target.A != 1 || target.B != 2 || target.C != 3)
            return 4;

        MemoryMarshal.AsBytes(to).CopyTo(MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref argument, 1)));
        if (argument.A != 1 || argument.B != 2 || argument.C != 3)
            return 5;

        source = default;
        Unsafe.CopyBlock(
            ref Unsafe.As<Big, byte>(ref source),
            ref Unsafe.As<Big, byte>(ref argument),
            (uint)sizeof(Big));
        if (source.A != 1 || source.B != 2 || source.C != 3)
            return 6;

        string text = "text";
        string copied = null;
        MemoryMarshal.CreateSpan(ref text, 1).CopyTo(MemoryMarshal.CreateSpan(ref copied, 1));
        if (copied != "text")
            return 7;

        return 0;
    }

    static int Main()
    {
        int result = SideBySide();
        if (result != 0)
            return result;

        result = Addresses(0);
        if (result != 0)
            return 10 + result;

        result = Copies(default);
        if (result != 0)
            return 20 + result;

        result = Slots(0, 0, default);
        if (result != 0)
            return 100 + result;

        return 0;
    }
}
