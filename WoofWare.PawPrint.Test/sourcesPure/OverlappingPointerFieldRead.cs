using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// Fields that explicit layout puts over one another, read after a store to another of them. A
// pointer or a reference has bytes like anything else, so each field reads as whatever its own type
// makes of the bytes last stored there.
//
// Returns 0 on success, or the number of the first check that failed.
public static unsafe class Program
{
    private sealed class Box
    {
        public int V;
    }

    private struct Pair
    {
        public Box Reference;
        public long Number;
    }

    private struct Wrapped
    {
        public int* Pointer;
        public int Beside;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct PointerUnion
    {
        [FieldOffset(0)]
        public int* Pointer;

        [FieldOffset(0)]
        public byte* BytePointer;

        [FieldOffset(0)]
        public nint Native;

        [FieldOffset(0)]
        public nuint Unsigned;

        [FieldOffset(0)]
        public long Number;

        [FieldOffset(8)]
        public int Beside;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct ReferenceUnion
    {
        [FieldOffset(0)]
        public object Any;

        [FieldOffset(0)]
        public string Text;

        [FieldOffset(0)]
        public Box Boxed;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct StructUnion
    {
        [FieldOffset(0)]
        public Pair Whole;

        [FieldOffset(8)]
        public long Tail;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct WrappedUnion
    {
        [FieldOffset(0)]
        public Wrapped Whole;

        [FieldOffset(0)]
        public nint First;

        [FieldOffset(8)]
        public int Second;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct ByteUnion
    {
        [FieldOffset(0)]
        public byte A;

        [FieldOffset(0)]
        public byte B;

        [FieldOffset(0)]
        public int* Pointer;
    }

    private enum Signed : sbyte
    {
        MinusOne = -1,
    }

    private struct Halves
    {
        public short Low;
        public short High;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct IntUnion
    {
        [FieldOffset(0)]
        public int I;

        [FieldOffset(0)]
        public int J;
    }

    private struct PointerAndByte
    {
        public int* Pointer;
        public byte B;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct NestedByteUnion
    {
        [FieldOffset(0)]
        public PointerAndByte Whole;

        [FieldOffset(8)]
        public byte Alias;
    }

    private sealed class Holder
    {
        public PointerUnion Pointers;
        public ReferenceUnion References;
    }

    private static int Pointers()
    {
        int pointee = 5;
        PointerUnion union = default;
        if (union.Pointer != null) return 1;

        union.Pointer = &pointee;
        if (union.Native != (nint) (&pointee)) return 2;
        if (union.Unsigned != (nuint) (&pointee)) return 3;
        if (union.Number != (long) (&pointee)) return 4;
        if (*(int*) union.BytePointer != 5) return 5;
        if (*(int*) union.Number != 5) return 6;

        int other = 6;
        union.Number = (long) (&other);
        if (*union.Pointer != 6) return 7;
        if (*(int*) union.Native != 6) return 8;

        union.Native = (nint) (&pointee);
        *union.Pointer = 7;
        if (pointee != 7) return 9;

        // Numbers that are nobody's address.
        union.Number = 0x1234;
        if (union.Pointer != (int*) 0x1234) return 10;
        if (union.Native != 0x1234) return 11;

        union.Pointer = null;
        if (union.Number != 0) return 12;

        union.Pointer = &pointee;
        union.Beside = 3;
        PointerUnion copy = union;
        if (copy.Beside != 3 || *(int*) copy.Native != 7) return 13;

        return 0;
    }

    private static int References()
    {
        ReferenceUnion union = default;
        if (union.Any != null || union.Text != null || union.Boxed != null) return 20;

        Box box = new Box { V = 8 };
        union.Boxed = box;
        if (!ReferenceEquals(union.Any, box)) return 21;
        if (union.Boxed.V != 8) return 22;

        union.Any = "text";
        if (union.Text != "text") return 23;

        union.Text = null;
        if (union.Any != null) return 24;

        return 0;
    }

    private static int Structs()
    {
        StructUnion union = default;
        if (union.Whole.Reference != null) return 30;

        Box box = new Box { V = 9 };
        union.Whole.Reference = box;
        union.Whole.Number = 99;
        if (union.Tail != 99) return 31;

        union.Tail = 100;
        if (union.Whole.Number != 100) return 32;
        if (!ReferenceEquals(union.Whole.Reference, box)) return 33;

        Pair pair = union.Whole;
        if (!ReferenceEquals(pair.Reference, box) || pair.Number != 100) return 34;

        int pointee = 10;
        WrappedUnion wrapped = default;
        wrapped.First = (nint) (&pointee);
        wrapped.Second = 11;
        if (*wrapped.Whole.Pointer != 10 || wrapped.Whole.Beside != 11) return 35;

        Wrapped whole = wrapped.Whole;
        if (*whole.Pointer != 10 || whole.Beside != 11) return 36;

        return 0;
    }

    // A number of another type stored over one field does not change the type of the other.
    private static int StoredAsAnotherType()
    {
        ByteUnion union = default;
        Unsafe.Write<sbyte>(&union.A, -1);
        if (union.B != 255) return 50;
        if (union.A != 255) return 51;

        union.B = 254;
        if (union.A != 254) return 52;
        if (union.Pointer != (int*) 254) return 53;

        // Nor does one of an enum.
        Unsafe.Write(&union.A, Signed.MinusOne);
        if (union.A != 255) return 54;

        // A struct stored over a number can be used as one in place.
        IntUnion number = default;
        *(Halves*) &number.I = new Halves { Low = 1, High = 2 };
        if (number.J != 0x00020001) return 55;
        if (((Halves*) &number.I)->High != 2) return 56;
        ((Halves*) &number.I)->Low = 5;
        if (number.J != 0x00020005) return 57;
        number.J = 0x00050002;
        if (((Halves*) &number.I)->High != 5) return 62;

        // The same, for a field of a struct which another field overlaps.
        int pointee = 13;
        NestedByteUnion nested = default;
        Unsafe.Write<sbyte>(&nested.Whole.B, -1);
        if (nested.Whole.B != 255) return 58;

        nested.Alias = 254;
        if (nested.Whole.B != 254) return 59;

        nested.Whole.Pointer = &pointee;
        Unsafe.Write<sbyte>(&nested.Whole.B, -3);
        if (nested.Alias != 253) return 60;
        if (nested.Whole.B != 253 || *nested.Whole.Pointer != 13) return 61;

        return 0;
    }

    private static int OnTheHeap()
    {
        int pointee = 12;
        Holder holder = new Holder();
        holder.Pointers.Pointer = &pointee;
        if (*(int*) holder.Pointers.Number != 12) return 40;

        holder.References.Any = "heap";
        if (holder.References.Text != "heap") return 41;

        PointerUnion[] array = new PointerUnion[2];
        array[1].Number = (long) (&pointee);
        if (*array[1].Pointer != 12) return 42;

        object boxed = array[1];
        if (*((PointerUnion) boxed).Pointer != 12) return 43;

        return 0;
    }

    public static int Main(string[] args)
    {
        int result = Pointers();
        if (result != 0) return result;

        result = References();
        if (result != 0) return result;

        result = Structs();
        if (result != 0) return result;

        result = StoredAsAnotherType();
        if (result != 0) return result;

        return OnTheHeap();
    }
}
