using System.Runtime.CompilerServices;

// How far apart two arrays are is up to the allocator. Wherever they are, though, the distance is the same
// between the elements at any one index, and it is never zero.
public static class Program
{
    public static int Main()
    {
        int[] first = new int[4];
        int[] second = new int[4];

        nint offset = Unsafe.ByteOffset(ref first[0], ref second[0]);
        nint alongside = Unsafe.ByteOffset(ref first[1], ref second[1]);
        nint nearer = Unsafe.ByteOffset(ref first[1], ref second[0]);

        if (offset != alongside)
            return 1;
        if ((long)offset != (long)alongside)
            return 2;

        if (offset == nearer)
            return 3;
        if ((long)offset == (long)nearer)
            return 4;

        if (offset == 0)
            return 5;
        if ((long)offset == 0)
            return 6;

        // Neither of these casts can overflow, whichever array is the higher.
        if (checked((nint)(long)offset) != offset)
            return 7;
        if (checked((nuint)unchecked((ulong)offset)) != unchecked((nuint)offset))
            return 8;

        return 0;
    }
}
