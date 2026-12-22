using System;

// Loading a pointer-typed field with `ldfld` through a pointer that views its storage as the
// field's struct: a pointer into a pinned array of the struct, as `s->NextIn` does for zlib's
// `z_stream`, and views of storage declared as something else.
//
// The load must hand over the pointer the field holds, so each check dereferences what it loaded
// or compares it with the pointer that was stored.
//
// Returns 0 on success, or the number of the first check that failed.
public unsafe struct Stream
{
    public byte* NextIn;
    public uint AvailIn;
    public int Status;
    public void* State;
    public long Total;
    public byte* NextOut;
}

// The same shape as the first pointer of `Stream`, declared separately.
public unsafe struct Lone
{
    public byte* P;
}

public unsafe struct Outer
{
    public long Leading;
    public Stream Inner;
}

public class Program
{
    static unsafe void Fill (Stream* s, byte* nextIn, void* state, byte* nextOut, uint seed)
    {
        s->NextIn = nextIn;
        s->AvailIn = seed;
        s->Status = -(int) seed;
        s->State = state;
        s->Total = 1000L * seed;
        s->NextOut = nextOut;
    }

    static unsafe int Check (Stream* s, byte nextIn, int state, byte nextOut, uint seed, int baseCode)
    {
        if (*s->NextIn != nextIn)
            return baseCode + 1;
        if (*(int*) s->State != state)
            return baseCode + 2;
        if (*s->NextOut != nextOut)
            return baseCode + 3;

        // The numbers around the pointers.
        if (s->AvailIn != seed || s->Status != -(int) seed || s->Total != 1000L * seed)
            return baseCode + 4;

        return 0;
    }

    public static unsafe int Main (string[] args)
    {
        byte* bytes = stackalloc byte[4];
        bytes[0] = 10;
        bytes[1] = 20;
        bytes[2] = 30;
        bytes[3] = 40;
        int x = 111;
        int y = 222;
        int result;

        Stream[] streams = new Stream[3];

        fixed (Stream* s = streams)
        {
            // 1x: every pointer field of a fresh array is null.
            if (s->NextIn != null)
                return 11;
            if (s->State != null)
                return 12;
            if (s[2].NextOut != null)
                return 13;

            Fill (s, bytes, &x, bytes + 1, 5);
            Fill (s + 2, bytes + 2, &y, bytes + 3, 6);

            // 2x: the first element.
            result = Check (s, 10, 111, 20, 5, 20);
            if (result != 0)
                return result;

            // 3x: a later element.
            result = Check (s + 2, 30, 222, 40, 6, 30);
            if (result != 0)
                return result;

            // 4x: the element between them, which nothing has written.
            if (s[1].NextIn != null || s[1].State != null || s[1].NextOut != null)
                return 41;

            // 5x: advance a pointer field, as a decompressor consuming input does.
            s->NextIn = s->NextIn + 1;
            s->AvailIn = s->AvailIn - 1;
            if (s->NextIn != bytes + 1 || *s->NextIn != 20 || s->AvailIn != 4)
                return 51;

            // 6x: a pointer field viewed as the only field of another struct, at the start of the
            // element and inside it.
            if (((Lone*) &s[2].NextIn)->P != bytes + 2)
                return 61;
            if (((Lone*) &s[2].NextOut)->P != bytes + 3)
                return 62;
        }

        // 7x: elements of an array of pointers, viewed as that struct.
        byte*[] pointers = new byte*[2];
        pointers[0] = bytes + 1;
        pointers[1] = bytes + 3;
        fixed (byte** p = pointers)
        {
            if (((Lone*) p)->P != bytes + 1)
                return 71;
            if (((Lone*) p)[1].P != bytes + 3)
                return 72;
        }

        // 8x: a struct nested in a local, reached by its offset in the enclosing struct.
        Outer outer = default;
        Fill (&outer.Inner, bytes + 3, &y, bytes, 7);
        result = Check ((Stream*) ((byte*) &outer + 8), 40, 222, 10, 7, 80);
        if (result != 0)
            return result;

        return 0;
    }
}
