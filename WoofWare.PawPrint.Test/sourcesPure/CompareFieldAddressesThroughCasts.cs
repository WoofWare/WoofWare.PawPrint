using System;
using System.Runtime.CompilerServices;

// Comparing the address of a field, taken through a pointer cast from an element of an array of
// something narrower, with the addresses of the array's elements. The field may lie in a later
// element than the one the cast pointer addresses, so its address equals that element's.
//
// Returns 0 on success, or a number saying which kind of comparison failed.
public struct Pair
{
    public int X;
    public int Y;
}

public struct Chars
{
    public char First;
    public char Second;
}

public class Program
{
    // `left` and `right` address the elements numbered `i` and `j` of one array of ints.
    static unsafe int CompareInts (int* left, int i, int* right, int j)
    {
        if ((left == right) != (i == j) || (left != right) != (i != j))
            return 1;
        if ((left < right) != (i < j) || (left > right) != (i > j))
            return 2;
        if ((left <= right) != (i <= j) || (left >= right) != (i >= j))
            return 3;
        return 0;
    }

    // The address of element `i`: by arithmetic on the pinned array's pointer, or by taking the
    // address of the element itself.
    static unsafe int* ElementAddress (int[] array, int* start, int i, bool byArithmetic) =>
        byArithmetic ? start + i : (int*) Unsafe.AsPointer (ref array[i]);

    // Returns 0 or a number up to 63.
    static unsafe int Exercise (bool fieldsByArithmetic, bool elementsByArithmetic)
    {
        const int Length = 5;

        int[] array = new int[Length];
        for (int i = 0; i < Length; i++)
            array[i] = 100 + i;

        fixed (int* start = array)
        {
            for (int i = 0; i + 1 < Length; i++)
            {
                Pair* pair = (Pair*) ElementAddress (array, start, i, fieldsByArithmetic);
                int* x = &pair->X;
                int* y = &pair->Y;
                int* afterX = &pair->X + 1;

                if (*x != 100 + i || *y != 101 + i || *afterX != 101 + i)
                    return 10;
                if (afterX != y)
                    return 11;

                for (int j = 0; j < Length; j++)
                {
                    int* element = ElementAddress (array, start, j, elementsByArithmetic);

                    int result = CompareInts (x, i, element, j);
                    if (result != 0)
                        return 20 + result;
                    result = CompareInts (y, i + 1, element, j);
                    if (result != 0)
                        return 30 + result;
                    result = CompareInts (element, j, afterX, i + 1);
                    if (result != 0)
                        return 40 + result;

                    if (j + 1 < Length)
                    {
                        Pair* other = (Pair*) element;
                        result = CompareInts (y, i + 1, &other->X, j);
                        if (result != 0)
                            return 50 + result;
                        result = CompareInts (y, i + 1, &other->Y, j + 1);
                        if (result != 0)
                            return 60 + result;
                    }
                }
            }
        }

        return 0;
    }

    public static unsafe int Main (string[] args)
    {
        for (int route = 0; route < 4; route++)
        {
            int result = Exercise ((route & 1) != 0, (route & 2) != 0);
            if (result != 0)
                return 100 * route + result;
        }

        // A cast from partway through an element: `Y` is at the start of the next one.
        long[] longs = new long[3];
        fixed (long* start = longs)
        {
            Pair* pair = (Pair*) ((byte*) start + 4);
            int result = CompareInts (&pair->Y, 2, (int*) (start + 1), 2);
            if (result != 0)
                return 500 + result;
            result = CompareInts (&pair->Y, 2, (int*) (start + 2), 4);
            if (result != 0)
                return 510 + result;
            result = CompareInts ((int*) start, 0, &pair->X, 1);
            if (result != 0)
                return 520 + result;
        }

        string text = "abcde";
        fixed (char* start = text)
        {
            char* second = &((Chars*) (start + 1))->Second;
            if (*second != 'c' || second != start + 2 || second == start + 1)
                return 1000;
        }

        return 0;
    }
}
