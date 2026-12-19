using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

public unsafe class Program
{
    // `Buffer.MemoryCopy` with a null endpoint and a nonzero length raises a NullReferenceException
    // the guest can catch, as `Span<T>.CopyTo` does: both hand their endpoints to
    // `Buffer.Memmove<T>`, and from there to `SpanHelpers.Memmove`.
    // `SpanBlockOperationsOverNull.cs` asks the same of the span entry points, and
    // `docs/probes/null-block-operations/` has the measurement of real .NET.

    private static int[] Lengths()
    {
        return new int[] { 1, 7, 8, 9, 64, 65, 1024, 1025, 2048, 2049, 65536 };
    }

    // The control: a runtime that faulted on every copy could not pass this file.
    private static int CopiesWhenNothingIsNull()
    {
        byte[] src = new byte[4] { 1, 2, 3, 4 };
        byte[] dst = new byte[4];

        fixed (byte* s = src)
        fixed (byte* d = dst)
        {
            Buffer.MemoryCopy(s, d, 4, 4);
        }

        for (int i = 0; i < 4; i++)
        {
            if (dst[i] != i + 1) return 1;
        }

        fixed (byte* s = src)
        fixed (byte* d = dst)
        {
            Buffer.MemoryCopy(s + 2, d, 4UL, 2UL);
        }

        if (dst[0] != 3 || dst[1] != 4 || dst[2] != 3 || dst[3] != 4) return 2;
        return 0;
    }

    private static int CopyFromNull()
    {
        byte[] dst = new byte[65536];

        // Only the bytes checked below are seeded: filling the array is most of what this guest
        // would cost under the interpreter.
        foreach (int length in Lengths())
        {
            dst[0] = 0xAB;
            dst[length - 1] = 0xAB;
        }

        fixed (byte* d = dst)
        {
            foreach (int length in Lengths())
            {
                try
                {
                    Buffer.MemoryCopy(null, d, length, length);
                    return 10;
                }
                catch (NullReferenceException)
                {
                }

                try
                {
                    Buffer.MemoryCopy(null, d, (ulong)length, (ulong)length);
                    return 11;
                }
                catch (NullReferenceException)
                {
                }

                // Nothing was written before the fault.
                if (dst[0] != 0xAB || dst[length - 1] != 0xAB) return 12;
            }
        }

        return 0;
    }

    private static int CopyToNull()
    {
        byte[] src = new byte[65536];

        fixed (byte* s = src)
        {
            foreach (int length in Lengths())
            {
                try
                {
                    Buffer.MemoryCopy(s, null, length, length);
                    return 20;
                }
                catch (NullReferenceException)
                {
                }

                try
                {
                    Buffer.MemoryCopy(s, null, (ulong)length, (ulong)length);
                    return 21;
                }
                catch (NullReferenceException)
                {
                }
            }
        }

        return 0;
    }

    private static int CopyFromNullToNull()
    {
        foreach (int length in Lengths())
        {
            try
            {
                Buffer.MemoryCopy(null, null, length, length);
                return 30;
            }
            catch (NullReferenceException)
            {
            }

            try
            {
                Buffer.MemoryCopy(null, null, (ulong)length, (ulong)length);
                return 31;
            }
            catch (NullReferenceException)
            {
            }
        }

        return 0;
    }

    // The same, with a length the compiler can see.
    private static int ConstantLengths()
    {
        byte[] live = new byte[16] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 };

        fixed (byte* p = live)
        {
            try
            {
                Buffer.MemoryCopy(null, p, 16, 16);
                return 40;
            }
            catch (NullReferenceException)
            {
            }

            try
            {
                Buffer.MemoryCopy(p, null, 16, 16);
                return 41;
            }
            catch (NullReferenceException)
            {
            }

            try
            {
                Buffer.MemoryCopy(null, null, 16, 16);
                return 42;
            }
            catch (NullReferenceException)
            {
            }

            // A destination larger than the copy changes nothing.
            try
            {
                Buffer.MemoryCopy(null, p, 16, 1);
                return 43;
            }
            catch (NullReferenceException)
            {
            }
        }

        for (int i = 0; i < 16; i++)
        {
            if (live[i] != i + 1) return 44;
        }

        return 0;
    }

    // The live endpoint need not be managed storage.
    private static int NativeMemoryOppositeNull()
    {
        byte* zeroed = (byte*)NativeMemory.AllocZeroed(16);

        try
        {
            try
            {
                Buffer.MemoryCopy(null, zeroed, 16, 4);
                return 50;
            }
            catch (NullReferenceException)
            {
            }

            try
            {
                Buffer.MemoryCopy(zeroed, null, 16, 16);
                return 51;
            }
            catch (NullReferenceException)
            {
            }

            for (int i = 0; i < 16; i++)
            {
                if (zeroed[i] != 0) return 52;
            }
        }
        finally
        {
            NativeMemory.Free(zeroed);
        }

        return 0;
    }

    // The length is checked against the destination's size before either endpoint is touched.
    private static int SizeCheckOutranksANullEndpoint()
    {
        byte[] live = new byte[4] { 1, 2, 3, 4 };

        fixed (byte* p = live)
        {
            try
            {
                Buffer.MemoryCopy(null, p, 2, 4);
                return 60;
            }
            catch (ArgumentOutOfRangeException)
            {
            }

            try
            {
                Buffer.MemoryCopy(p, null, 2UL, 4UL);
                return 61;
            }
            catch (ArgumentOutOfRangeException)
            {
            }

            try
            {
                Buffer.MemoryCopy(null, null, 0, 1);
                return 62;
            }
            catch (ArgumentOutOfRangeException)
            {
            }
        }

        for (int i = 0; i < 4; i++)
        {
            if (live[i] != i + 1) return 63;
        }

        return 0;
    }

    // A zero length must not dereference either endpoint, so none of these faults.
    private static int NullWithZeroLengthIsLegal()
    {
        byte[] arr = new byte[2] { 7, 8 };

        try
        {
            fixed (byte* p = arr)
            {
                Buffer.MemoryCopy(null, p, 2, 0);
                Buffer.MemoryCopy(p, null, 0, 0);
                Buffer.MemoryCopy(null, null, 0, 0);
                Buffer.MemoryCopy(null, null, 0UL, 0UL);
            }
        }
        catch (NullReferenceException)
        {
            return 70;
        }

        if (arr[0] != 7 || arr[1] != 8) return 71;
        return 0;
    }

    public static int Main(string[] args)
    {
        int r = CopiesWhenNothingIsNull();
        if (r != 0) return r;
        r = CopyFromNull();
        if (r != 0) return r;
        r = CopyToNull();
        if (r != 0) return r;
        r = CopyFromNullToNull();
        if (r != 0) return r;
        r = ConstantLengths();
        if (r != 0) return r;
        r = NativeMemoryOppositeNull();
        if (r != 0) return r;
        r = SizeCheckOutranksANullEndpoint();
        if (r != 0) return r;
        r = NullWithZeroLengthIsLegal();
        if (r != 0) return r;
        return 0;
    }
}
