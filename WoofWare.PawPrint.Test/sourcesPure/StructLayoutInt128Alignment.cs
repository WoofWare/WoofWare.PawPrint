using System;
using System.Runtime.CompilerServices;

// `Int128`/`UInt128` demand 16-byte alignment of whatever contains them, although their fields are
// two `ulong`s. CoreCLR gives them that alignment by name.
public class TestStructLayoutInt128Alignment
{
    private sealed class Box { public int V; }

    // No GC reference anywhere: plain sequential layout.
    private struct NoGcWide { public long L; public Int128 I; }

    // With a reference, so the auto-layout path: the by-value `Int128` should land at 16.
    private struct GcWide { public Box O; public Int128 I; }
    private struct GcWideOuter { public byte Pre; public GcWide Nested; }

    private static int Check<T>(int expected, int code) where T : struct
        => Unsafe.SizeOf<T>() == expected ? 0 : code;

    public static int Main(string[] argv)
    {
        int r;
        if ((r = Check<NoGcWide>(32, 1)) != 0) return r;
        if ((r = Check<GcWide>(32, 2)) != 0) return r;
        // The reported alignment of a GC-containing type is capped at the pointer size even when
        // it holds a 16-aligned field, so the enclosing type places it at 8, not 16.
        if ((r = Check<GcWideOuter>(40, 3)) != 0) return r;
        return 0;
    }
}
