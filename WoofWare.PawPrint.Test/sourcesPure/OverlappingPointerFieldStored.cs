using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// Stores to fields of a union of a pointer and a number, by name and through a byref to each. Only
// the stores and the field beside the union are checked: what the union holds after them is read by
// nothing here.
//
// Returns 0 on success, or the number of the first check that failed.
public static unsafe class Program
{
    [StructLayout(LayoutKind.Explicit)]
    private struct Union
    {
        [FieldOffset(0)]
        public int* Pointer;

        [FieldOffset(0)]
        public long Number;

        [FieldOffset(8)]
        public int Beside;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Store(ref Union union, int* pointer, long number)
    {
        union.Pointer = pointer;
        union.Number = number;
        union.Pointer = pointer;
    }

    public static int Main(string[] args)
    {
        int pointee = 5;

        Union local = default;
        local.Beside = 3;
        local.Pointer = &pointee;
        local.Number = 7;
        if (local.Beside != 3) return 1;

        Store(ref local, &pointee, 9);
        if (local.Beside != 3) return 2;

        Union[] array = new Union[2];
        array[1].Beside = 4;
        array[1].Pointer = &pointee;
        array[1].Number = 7;
        Store(ref array[1], &pointee, 9);
        if (array[1].Beside != 4) return 3;

        return pointee == 5 ? 0 : 4;
    }
}
