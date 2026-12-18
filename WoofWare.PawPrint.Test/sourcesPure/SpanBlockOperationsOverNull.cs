using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

public unsafe class Program
{
    // A copy or a clear of plain bytes whose endpoint is null, with a nonzero length, raises a
    // NullReferenceException the guest can catch, whatever the length: `SpanHelpers.Memmove` and
    // `SpanHelpers.ClearWithoutReferences` touch the first byte of each endpoint themselves before
    // they hand a long range to native code. `docs/probes/null-block-operations/` has the
    // measurement; the lengths below straddle each place CoreLib changes strategy.
    //
    // `UnsafeCopyBlockNullEndpoint.cs` is the same question asked of `cpblk`.

    private static int[] Lengths()
    {
        return new int[] { 1, 7, 8, 9, 64, 65, 1024, 1025, 2048, 2049, 65536 };
    }

    // The controls: a runtime that faulted on every copy or clear could not pass this file.
    private static int CopiesAndClearsWhenNothingIsNull()
    {
        byte[] src = new byte[4] { 1, 2, 3, 4 };
        byte[] dst = new byte[4];
        src.AsSpan().CopyTo(dst);

        for (int i = 0; i < 4; i++)
        {
            if (dst[i] != i + 1) return 1;
        }

        dst.AsSpan().Clear();

        for (int i = 0; i < 4; i++)
        {
            if (dst[i] != 0) return 2;
        }

        return 0;
    }

    private static int ClearOverNullPointer()
    {
        foreach (int length in Lengths())
        {
            try
            {
                new Span<byte>(null, length).Clear();
                return 10;
            }
            catch (NullReferenceException)
            {
            }
        }

        return 0;
    }

    private static int ClearOverNullByref()
    {
        foreach (int length in Lengths())
        {
            try
            {
                MemoryMarshal.CreateSpan(ref Unsafe.NullRef<byte>(), length).Clear();
                return 11;
            }
            catch (NullReferenceException)
            {
            }
        }

        return 0;
    }

    // `MemoryMarshal.CreateSpan` does not validate its length, and `Clear` reads the length as
    // unsigned, so a negative one is a nonzero count.
    private static int ClearOfNegativeLengthOverNull()
    {
        try
        {
            MemoryMarshal.CreateSpan(ref Unsafe.NullRef<byte>(), -1).Clear();
            return 13;
        }
        catch (NullReferenceException)
        {
            return 0;
        }
    }

    // The byte count the helper sees is the element count scaled by the element size.
    private static int ClearOfWiderElementsOverNull()
    {
        try
        {
            new Span<long>(null, 3).Clear();
            return 12;
        }
        catch (NullReferenceException)
        {
            return 0;
        }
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

        foreach (int length in Lengths())
        {
            try
            {
                new Span<byte>(null, length).CopyTo(dst);
                return 20;
            }
            catch (NullReferenceException)
            {
            }

            // Nothing was written before the fault.
            if (dst[0] != 0xAB || dst[length - 1] != 0xAB) return 21;
        }

        return 0;
    }

    private static int CopyToNull()
    {
        byte[] src = new byte[65536];

        foreach (int length in Lengths())
        {
            try
            {
                src.AsSpan(0, length).CopyTo(new Span<byte>(null, length));
                return 22;
            }
            catch (NullReferenceException)
            {
            }
        }

        return 0;
    }

    // Two null endpoints are the same address, and a copy between identical addresses moves
    // nothing; CoreLib still reads the first byte before returning, so this faults as well.
    private static int CopyFromNullToNull()
    {
        foreach (int length in Lengths())
        {
            try
            {
                new Span<byte>(null, length).CopyTo(new Span<byte>(null, length));
                return 23;
            }
            catch (NullReferenceException)
            {
            }
        }

        return 0;
    }

    private static int CopyOfWiderElementsFromNull()
    {
        int[] dst = new int[3] { 5, 6, 7 };

        try
        {
            new Span<int>(null, 3).CopyTo(dst);
            return 24;
        }
        catch (NullReferenceException)
        {
        }

        if (dst[0] != 5 || dst[1] != 6 || dst[2] != 7) return 25;
        return 0;
    }

    // The same two helpers, reached through pointers rather than spans: `NativeMemory.Copy` and
    // `NativeMemory.Clear` hand their arguments straight to them.
    private static int PointerEntryPoints()
    {
        byte[] live = new byte[4] { 1, 2, 3, 4 };

        fixed (byte* p = live)
        {
            try
            {
                NativeMemory.Copy(null, p, 4);
                return 30;
            }
            catch (NullReferenceException)
            {
            }

            try
            {
                NativeMemory.Copy(p, null, 4);
                return 31;
            }
            catch (NullReferenceException)
            {
            }

            try
            {
                NativeMemory.Copy(null, null, 4);
                return 32;
            }
            catch (NullReferenceException)
            {
            }

            try
            {
                NativeMemory.Clear(null, 4);
                return 33;
            }
            catch (NullReferenceException)
            {
            }
        }

        for (int i = 0; i < 4; i++)
        {
            if (live[i] != i + 1) return 34;
        }

        return 0;
    }

    // The live endpoint need not hold anything a typed read could return: a native block does not,
    // and one that was never written has no values at all.
    private static int NativeMemoryOppositeNull()
    {
        byte* zeroed = (byte*)NativeMemory.AllocZeroed(16);
        byte* unwritten = (byte*)NativeMemory.Alloc(16);

        try
        {
            try
            {
                NativeMemory.Copy(null, zeroed, 4);
                return 60;
            }
            catch (NullReferenceException)
            {
            }

            try
            {
                NativeMemory.Copy(zeroed, null, 4);
                return 61;
            }
            catch (NullReferenceException)
            {
            }

            // The whole block, and its last bytes alone.
            try
            {
                NativeMemory.Copy(zeroed, null, 16);
                return 62;
            }
            catch (NullReferenceException)
            {
            }

            try
            {
                new Span<long>(zeroed + 8, 1).CopyTo(new Span<long>(null, 1));
                return 63;
            }
            catch (NullReferenceException)
            {
            }

            try
            {
                NativeMemory.Copy(null, unwritten, 16);
                return 64;
            }
            catch (NullReferenceException)
            {
            }

            try
            {
                NativeMemory.Copy(unwritten, null, 16);
                return 65;
            }
            catch (NullReferenceException)
            {
            }

            // A null source faults before the destination is written, so only the destination's
            // first byte has to exist: here it is the block's last.
            try
            {
                NativeMemory.Copy(null, zeroed + 15, 4);
                return 66;
            }
            catch (NullReferenceException)
            {
            }

            for (int i = 0; i < 16; i++)
            {
                if (zeroed[i] != 0) return 67;
            }
        }
        finally
        {
            NativeMemory.Free(zeroed);
            NativeMemory.Free(unwritten);
        }

        return 0;
    }

    // A length no buffer could have still faults on the endpoint's first byte, not on the length.
    private static int NullEndpointOutranksAnImpossibleLength()
    {
        byte[] live = new byte[4] { 1, 2, 3, 4 };

        fixed (byte* p = live)
        {
            try
            {
                NativeMemory.Copy(null, p, 0x80000000u);
                return 50;
            }
            catch (NullReferenceException)
            {
            }

            try
            {
                NativeMemory.Copy(null, null, nuint.MaxValue);
                return 52;
            }
            catch (NullReferenceException)
            {
            }

            try
            {
                NativeMemory.Clear(null, 0x80000000u);
                return 53;
            }
            catch (NullReferenceException)
            {
            }

            try
            {
                NativeMemory.Clear(null, nuint.MaxValue);
                return 54;
            }
            catch (NullReferenceException)
            {
            }
        }

        for (int i = 0; i < 4; i++)
        {
            if (live[i] != i + 1) return 55;
        }

        return 0;
    }

    // A zero length must not dereference either endpoint, so none of these faults.
    private static int NullWithZeroLengthIsLegal()
    {
        byte[] arr = new byte[2] { 7, 8 };

        try
        {
            new Span<byte>(null, 0).Clear();
            new Span<byte>(null, 0).CopyTo(arr);
            arr.AsSpan(0, 0).CopyTo(new Span<byte>(null, 0));
            new Span<byte>(null, 0).CopyTo(new Span<byte>(null, 0));
            NativeMemory.Copy(null, null, 0);
            NativeMemory.Clear(null, 0);
        }
        catch (NullReferenceException)
        {
            return 40;
        }

        if (arr[0] != 7 || arr[1] != 8) return 41;
        return 0;
    }

    public static int Main(string[] args)
    {
        int r = CopiesAndClearsWhenNothingIsNull();
        if (r != 0) return r;
        r = ClearOverNullPointer();
        if (r != 0) return r;
        r = ClearOverNullByref();
        if (r != 0) return r;
        r = ClearOfNegativeLengthOverNull();
        if (r != 0) return r;
        r = ClearOfWiderElementsOverNull();
        if (r != 0) return r;
        r = CopyFromNull();
        if (r != 0) return r;
        r = CopyToNull();
        if (r != 0) return r;
        r = CopyFromNullToNull();
        if (r != 0) return r;
        r = CopyOfWiderElementsFromNull();
        if (r != 0) return r;
        r = PointerEntryPoints();
        if (r != 0) return r;
        r = NativeMemoryOppositeNull();
        if (r != 0) return r;
        r = NullEndpointOutranksAnImpossibleLength();
        if (r != 0) return r;
        r = NullWithZeroLengthIsLegal();
        if (r != 0) return r;
        return 0;
    }
}
