using System.Runtime.CompilerServices;

// A store of a `byte` over the whole of an `sbyte` leaves an `sbyte`: a negative number assigned to
// it next reads back negative.
//
// Returns 0 on success, or the number of the first check that failed.
public static unsafe class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Set(ref sbyte destination, sbyte value)
    {
        destination = value;
    }

    public static int Main(string[] args)
    {
        sbyte assigned = 1;
        Unsafe.Write<byte>(&assigned, 5);
        assigned = -1;
        int widened = assigned;
        if (widened != -1) return 1;

        sbyte throughByref = 1;
        Unsafe.Write<byte>(&throughByref, 5);
        Set(ref throughByref, -1);
        widened = throughByref;
        if (widened != -1) return 2;

        return 0;
    }
}
