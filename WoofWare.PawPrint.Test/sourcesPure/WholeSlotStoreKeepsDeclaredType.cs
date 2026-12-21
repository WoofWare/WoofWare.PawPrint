// A store through a pointer or a reinterpreting `ref` that covers the whole of a typed location —
// a local, an argument, an object's field, an array element, a static, a boxed value, a field of
// a local struct — writes bytes into that location; the location keeps its declared type. Each
// check stores a value of another type of the same size, then reads the location as its own type,
// boxes it (whose runtime type is the location's type, not the stored value's), and stores to it
// again normally.
//
// Returns 0 on success, or the number of the first check that failed.
using System;
using System.Runtime.CompilerServices;
using System.Threading;

unsafe class Program
{
    struct S
    {
        public int Value;
    }

    struct Pair
    {
        public int A;
        public int B;
    }

    class Holder
    {
        public int Field;
    }

    static int Static;

    static int Argument(int x)
    {
        *(S*)&x = new S { Value = 42 };
        object boxed = x;
        if (boxed.GetType() != typeof(int)) return -1;
        return x;
    }

    static int Main(string[] args)
    {
        // A local, through a pointer.
        int local = 0;
        *(S*)&local = new S { Value = 42 };
        object boxedLocal = local;
        if (boxedLocal.GetType() != typeof(int)) return 1;
        if (local != 42) return 2;
        local = 7;
        if (local != 7) return 3;
        if (local + 1 != 8) return 4;

        // A local, through `Unsafe.As`.
        int viaAs = 0;
        Unsafe.As<int, S>(ref viaAs) = new S { Value = 43 };
        object boxedViaAs = viaAs;
        if (boxedViaAs.GetType() != typeof(int)) return 5;
        if (viaAs != 43) return 6;

        // An argument.
        if (Argument(0) != 42) return 7;

        // An object's field.
        Holder holder = new Holder();
        fixed (int* field = &holder.Field)
        {
            *(S*)field = new S { Value = 44 };
        }
        object boxedField = holder.Field;
        if (boxedField.GetType() != typeof(int)) return 8;
        if (holder.Field != 44) return 9;

        // An array element.
        int[] array = new int[1];
        fixed (int* element = &array[0])
        {
            *(S*)element = new S { Value = 45 };
        }
        object boxedElement = array[0];
        if (boxedElement.GetType() != typeof(int)) return 10;
        if (array[0] != 45) return 11;

        // A static.
        fixed (int* staticField = &Static)
        {
            *(S*)staticField = new S { Value = 46 };
        }
        object boxedStatic = Static;
        if (boxedStatic.GetType() != typeof(int)) return 12;
        if (Static != 46) return 13;

        // A boxed value.
        object box = 0;
        Unsafe.As<int, S>(ref Unsafe.Unbox<int>(box)) = new S { Value = 47 };
        if (box.GetType() != typeof(int)) return 14;
        if ((int)box != 47) return 15;

        // A field of a local struct.
        Pair pair = new Pair { A = 1, B = 2 };
        *(S*)&pair.A = new S { Value = 48 };
        object boxedPairField = pair.A;
        if (boxedPairField.GetType() != typeof(int)) return 16;
        if (pair.A != 48 || pair.B != 2) return 17;

        // A struct local, overwritten with an int.
        S s = default;
        *(int*)&s = 49;
        object boxedS = s;
        if (boxedS.GetType() != typeof(S)) return 18;
        if (s.Value != 49) return 19;

        // A long local, overwritten with a double.
        long bits = 0;
        *(double*)&bits = 1.5;
        object boxedBits = bits;
        if (boxedBits.GetType() != typeof(long)) return 20;
        if (bits != BitConverter.DoubleToInt64Bits(1.5)) return 21;

        // A pointer-sized local, overwritten with a pointer.
        int target = 50;
        nint address = 0;
        *(int**)&address = &target;
        object boxedAddress = address;
        if (boxedAddress.GetType() != typeof(nint)) return 22;
        if (*(int*)address != 50) return 23;

        // A `bool` local a `byte` was stored in is still a `bool` to an atomic operation.
        bool flag = false;
        Unsafe.Write<byte>(&flag, 0);
        flag = true;
        if (!Interlocked.Exchange(ref flag, false)) return 24;
        if (flag) return 25;

        return 0;
    }
}
