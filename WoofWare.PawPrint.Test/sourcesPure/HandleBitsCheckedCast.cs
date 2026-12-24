using System;

// Checked casts, between signed and unsigned, of a runtime handle and of its complement.
//
// A handle is an address in user space, so its top bit is clear, and its complement's is set. The
// complement is therefore a negative `nint` and a `nuint` of at least 2^63, and neither fits in the
// other type.
class HandleBitsCheckedCast
{
    struct Subject
    {
        public int A;
    }

    static bool ToUnsignedOverflows(nint value)
    {
        try
        {
            nuint _ = checked((nuint)value);
            return false;
        }
        catch (OverflowException)
        {
            return true;
        }
    }

    static bool ToUnsignedOverflows(long value)
    {
        try
        {
            nuint _ = checked((nuint)value);
            return false;
        }
        catch (OverflowException)
        {
            return true;
        }
    }

    static bool ToSignedOverflows(nuint value)
    {
        try
        {
            nint _ = checked((nint)value);
            return false;
        }
        catch (OverflowException)
        {
            return true;
        }
    }

    static bool ToSignedOverflows(ulong value)
    {
        try
        {
            nint _ = checked((nint)value);
            return false;
        }
        catch (OverflowException)
        {
            return true;
        }
    }

    public static int Main(string[] args)
    {
        nint handle = typeof(Subject).TypeHandle.Value;

        if (!ToUnsignedOverflows(~handle))
            return 1;
        if (!ToUnsignedOverflows(~(long)handle))
            return 2;
        if (!ToSignedOverflows(~(nuint)handle))
            return 3;
        if (!ToSignedOverflows(~(ulong)handle))
            return 4;

        // Complementing twice gives the handle's own bits back, and those fit in either type.
        nint signedSame = ~~handle;
        long signedSame64 = ~~(long)handle;
        nuint unsignedSame = ~~(nuint)handle;
        ulong unsignedSame64 = ~~(ulong)handle;

        if (checked((nuint)signedSame) != (nuint)handle)
            return 5;
        if (checked((nuint)signedSame64) != (nuint)handle)
            return 6;
        if (checked((nint)unsignedSame) != handle)
            return 7;
        if (checked((nint)unsignedSame64) != handle)
            return 8;

        return 0;
    }
}
