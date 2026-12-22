using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// Storing into a pointer-typed field with `stind.i` through a pointer that views its storage as the
// field's struct: a pointer into a pinned array of the struct, as `s->NextIn++` does for zlib's
// `z_stream`, and views of storage declared as something else.
//
// C# compiles `s->NextIn++` to `ldflda NextIn; dup; ldind.i; ldc.i4.1; add; stind.i`, so the value
// stored is a native int. The field must hold a pointer afterwards: each check dereferences what
// the field holds, or compares it with the pointer it should be.
//
// The fields are read back with an indirect load as well, through `&s->NextIn`.
//
// Returns 0 on success, or the number of the first check that failed.
public unsafe struct Stream
{
    public byte* NextIn;
    public uint AvailIn;
    public int Status;
    public int* Words;
    public void* State;
    public long Total;
}

public unsafe struct Outer
{
    public long Leading;
    public Stream Inner;
}

public unsafe struct One
{
    public byte* P;
}

public unsafe struct Two
{
    public byte* A;
    public byte* B;
}

// Its fields share their bytes, where those of the storage it is a view of do not.
[StructLayout (LayoutKind.Explicit)]
public unsafe struct Overlapping
{
    [FieldOffset (0)]
    public byte* P;

    [FieldOffset (0)]
    public nint N;
}

public struct Wrapped
{
    public One Inner;
}

public class Boxed
{
    public Stream Value;
}

public class Program
{
    static unsafe byte* Load (byte** slot)
    {
        return *slot;
    }

    static unsafe void Store (byte** slot, byte* value)
    {
        *slot = value;
    }

    static unsafe void StoreUntyped (void** slot, void* value)
    {
        *slot = value;
    }

    static unsafe byte* NextIn (Stream* s)
    {
        return Load (&s->NextIn);
    }

    static unsafe int* Words (Stream* s)
    {
        return (int*) Load ((byte**) &s->Words);
    }

    static unsafe int* State (Stream* s)
    {
        return (int*) Load ((byte**) &s->State);
    }

    static unsafe void Fill (Stream* s, byte* bytes, int* words)
    {
        s->NextIn = bytes;
        s->AvailIn = 5;
        s->Status = -6;
        s->Words = words;
        s->State = words;
        s->Total = 7000;
    }

    // Every store here is an indirect one.
    static unsafe int Check (Stream* s, byte* bytes, int* words, int baseCode)
    {
        s->NextIn++;
        if (NextIn (s) != bytes + 1 || *NextIn (s) != 20)
            return baseCode + 1;

        s->NextIn += 2;
        if (NextIn (s) != bytes + 3 || *NextIn (s) != 40)
            return baseCode + 2;

        // The value of the expression is the pointer before the store, or after it.
        if (*s->NextIn-- != 40 || *--s->NextIn != 20)
            return baseCode + 3;

        s->Words++;
        if (Words (s) != words + 1 || *Words (s) != 222)
            return baseCode + 4;

        s->Words += 1;
        if (Words (s) != words + 2 || *Words (s) != 333)
            return baseCode + 5;

        Store (&s->NextIn, bytes + 2);
        if (NextIn (s) != bytes + 2 || *NextIn (s) != 30)
            return baseCode + 6;

        StoreUntyped (&s->State, words + 1);
        if (State (s) != words + 1 || *State (s) != 222)
            return baseCode + 7;

        // A null over a pointer, then a pointer over that null.
        Store (&s->NextIn, null);
        if (NextIn (s) != null)
            return baseCode + 8;

        Store (&s->NextIn, bytes + 3);
        if (NextIn (s) == null || *NextIn (s) != 40)
            return baseCode + 9;

        // The numbers around the pointers.
        if (s->AvailIn != 5 || s->Status != -6 || s->Total != 7000)
            return baseCode + 10;

        return 0;
    }

    public static unsafe int Main (string[] args)
    {
        byte* bytes = stackalloc byte[4];
        bytes[0] = 10;
        bytes[1] = 20;
        bytes[2] = 30;
        bytes[3] = 40;
        int* words = stackalloc int[3];
        words[0] = 111;
        words[1] = 222;
        words[2] = 333;
        int result;

        Stream[] streams = new Stream[3];

        fixed (Stream* s = streams)
        {
            // 2x: the first element.
            Fill (s, bytes, words);
            result = Check (s, bytes, words, 20);
            if (result != 0)
                return result;

            // 4x: a later element.
            Fill (s + 2, bytes, words);
            result = Check (s + 2, bytes, words, 40);
            if (result != 0)
                return result;

            // 6x: the element between them, which nothing has written, then a store over its null.
            if (NextIn (s + 1) != null || Words (s + 1) != null || State (s + 1) != null)
                return 61;

            Store (&s[1].NextIn, bytes + 1);
            if (*NextIn (s + 1) != 20 || Words (s + 1) != null)
                return 62;
        }

        // The array itself holds the pointers, and a copy of an element takes them with it.
        Stream copy = streams[2];
        if (*copy.NextIn != 40 || *copy.Words != 333 || *(int*) copy.State != 222)
            return 72;
        if (*streams[0].NextIn != 40 || *streams[1].NextIn != 20 || *streams[2].Words != 333)
            return 71;

        // 8x: a struct nested in a local, reached by its offset in the enclosing struct.
        Outer outer = default;
        Fill (&outer.Inner, bytes, words);
        ref byte outerBytes = ref Unsafe.As<Outer, byte> (ref outer);
        fixed (Stream* s = &Unsafe.As<byte, Stream> (ref Unsafe.Add (ref outerBytes, 8)))
        {
            result = Check (s, bytes, words, 80);
            if (result != 0)
                return result;
        }

        if (*outer.Inner.NextIn != 40)
            return 92;

        // 10x: a struct which is a field of an object.
        Boxed boxed = new Boxed ();
        fixed (Stream* s = &boxed.Value)
        {
            Fill (s, bytes, words);
            result = Check (s, bytes, words, 100);
            if (result != 0)
                return result;
        }

        if (*boxed.Value.NextIn != 40)
            return 112;

        // 12x: a view wider than the array's element, whose second field is the next element.
        One[] ones = new One[3];
        ones[0].P = bytes;
        ones[1].P = bytes + 1;
        ones[2].P = bytes + 2;
        fixed (Two* t = &Unsafe.As<One, Two> (ref ones[0]))
        {
            Store (&t->B, null);
            Store (&t->A, bytes + 3);
        }

        if (*ones[0].P != 40 || ones[1].P != null || *ones[2].P != 30)
            return 121;

        // 13x: the same, over a field of the element.
        Wrapped[] wrapped = new Wrapped[3];
        wrapped[0].Inner.P = bytes;
        wrapped[1].Inner.P = bytes + 1;
        wrapped[2].Inner.P = bytes + 2;
        fixed (Two* t = &Unsafe.As<One, Two> (ref wrapped[0].Inner))
        {
            Store (&t->B, null);
            Store (&t->A, bytes + 3);
        }

        if (*wrapped[0].Inner.P != 40 || wrapped[1].Inner.P != null || *wrapped[2].Inner.P != 30)
            return 131;

        // 14x: a view whose own fields overlap.
        ones[0].P = bytes;
        ones[1].P = bytes + 1;
        fixed (Overlapping* o = &Unsafe.As<One, Overlapping> (ref ones[0]))
        {
            Store (&o->P, null);
            if (ones[0].P != null || *ones[1].P != 20)
                return 141;

            Store (&o->P, bytes + 2);
            if (*ones[0].P != 30 || *ones[1].P != 20)
                return 142;
        }

        return 0;
    }
}
