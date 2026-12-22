using System;
using System.Runtime.CompilerServices;

// Reads single bytes of storage holding a reference or a pointer, and stores them elsewhere without
// looking at them. What such a byte is depends on where things happen to be in memory, so nothing
// here compares one with a number; what is checked is that taking the bytes succeeds, disturbs
// nothing, and that the bytes which do have fixed values (a null's, and a neighbour's) are right.
//
// Returns 0 on success, or the number of the first check that failed.
public static unsafe class Program
{
    private struct WithReference
    {
        public object Reference;
        public int Tail;
    }

    private struct WithPointer
    {
        public int* Pointer;
        public int Tail;
    }

    private struct WithHandle
    {
        public nint Handle;
    }

    private sealed class ByteField
    {
        public byte Value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Set(ref byte destination, byte value)
    {
        destination = value;
    }

    private static byte ByteAt<T>(ref T storage, int offset)
    {
        return Unsafe.Add(ref Unsafe.As<T, byte>(ref storage), offset);
    }

    private static void Take<T>(ref T storage, byte[] into)
    {
        for (int i = 0; i < into.Length; i++)
        {
            into[i] = ByteAt(ref storage, i);
        }
    }

    public static int Main(string[] args)
    {
        byte[] taken = new byte[sizeof(nint)];
        object target = new object();
        int pointee = 5;

        WithReference reference = new WithReference { Reference = target, Tail = 0x01020304 };
        Take(ref reference, taken);
        if (!ReferenceEquals(reference.Reference, target)) return 1;
        if (ByteAt(ref reference, sizeof(nint)) != 4) return 2;

        // The same field once null: every byte is zero.
        reference.Reference = null;
        Take(ref reference, taken);
        foreach (byte b in taken)
        {
            if (b != 0) return 3;
        }

        WithPointer pointer = new WithPointer { Pointer = &pointee, Tail = 0x01020304 };
        Take(ref pointer, taken);
        if (pointer.Pointer != &pointee || *pointer.Pointer != 5) return 4;
        if (ByteAt(ref pointer, sizeof(nint)) != 4) return 5;

        pointer.Pointer = null;
        Take(ref pointer, taken);
        foreach (byte b in taken)
        {
            if (b != 0) return 6;
        }

        // A pointer of a known bit pattern has the bytes of that pattern.
        pointer.Pointer = (int*)0x1122334455667788;
        Take(ref pointer, taken);
        if (taken[0] != 0x88 || taken[7] != 0x11) return 7;

        // The two integers a pointer converts to.
        nint native = (nint)(&pointee);
        Take(ref native, taken);
        if (native != (nint)(&pointee)) return 8;

        long wide = (long)(&pointee);
        Take(ref wide, taken);
        if (wide != (long)(&pointee)) return 9;

        // The array now holds the bytes of an address, and is an ordinary array still.
        taken[0] = 7;
        if (taken[0] != 7) return 10;

        // A `byte` that has held one is still unsigned: a number stored over it through a byref
        // reads back as it was stored, however large.
        byte local = ByteAt(ref target, 0);
        Set(ref local, 255);
        int widened = local;
        if (widened != 255) return 11;

        WithHandle handle = new WithHandle { Handle = typeof(string).TypeHandle.Value };
        local = ByteAt(ref handle, 0);
        Set(ref local, 254);
        widened = local;
        if (widened != 254) return 12;

        ByteField field = new ByteField { Value = ByteAt(ref target, 1) };
        Set(ref field.Value, 253);
        widened = field.Value;
        if (widened != 253) return 13;

        taken[1] = ByteAt(ref target, 2);
        Set(ref taken[1], 252);
        widened = taken[1];
        if (widened != 252) return 14;

        return 0;
    }
}
