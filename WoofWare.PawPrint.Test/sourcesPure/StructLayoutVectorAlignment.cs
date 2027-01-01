using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

// CoreCLR gives the fixed-width vectors an alignment by name, because their fields are only `ulong`s.
// For `Vector256` and `Vector512` that alignment is the vector's own width on x64, and 16 on Arm64, so
// the expected sizes below depend on the architecture CoreLib was compiled for.
public class TestStructLayoutVectorAlignment
{
    private struct Probe<T> { public byte Pre; public T Value; }

    private struct Nested<T> { public byte Pre; public Probe<T> Value; }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct Packed<T> { public byte Pre; public T Value; }

    [StructLayout(LayoutKind.Auto)]
    private struct Auto<T> { public byte Pre; public T Value; }

    // The reference makes this auto layout, and caps the alignment it demands at 8.
    private struct WithReference<T> { public object O; public T Value; }

    private interface IProbeSize { int Get(); }

    private sealed class ProbeSize<T> : IProbeSize
    {
        public int Get() => Unsafe.SizeOf<Probe<T>>();
    }

    private static int RoundUp(int value, int alignment) => (value + alignment - 1) / alignment * alignment;

    private static int Check<T>(int size, int alignment, int code) where T : struct
    {
        if (Unsafe.SizeOf<T>() != size) return code;
        if (Unsafe.SizeOf<Probe<T>>() != alignment + size) return code + 1;
        if (Unsafe.SizeOf<Nested<T>>() != 2 * alignment + size) return code + 2;
        if (Unsafe.SizeOf<Packed<T>>() != 8 + size) return code + 3;
        if (Unsafe.SizeOf<Auto<T>>() != alignment + size) return code + 4;
        if (Unsafe.SizeOf<WithReference<T>>() != RoundUp(8, alignment) + size) return code + 5;
        if (Unsafe.SizeOf<Probe<WithReference<T>>>() != 8 + RoundUp(8, alignment) + size) return code + 6;
        if (Unsafe.SizeOf<KeyValuePair<byte, T>>() != alignment + size) return code + 7;

        Probe<T> probe = default;
        if ((int)Unsafe.ByteOffset(ref probe.Pre, ref Unsafe.As<T, byte>(ref probe.Value)) != alignment) return code + 8;

        return 0;
    }

    public static int Main(string[] argv)
    {
        int vector256, vector512;

        switch (RuntimeInformation.ProcessArchitecture)
        {
            case Architecture.X64: vector256 = 32; vector512 = 64; break;
            case Architecture.Arm64: vector256 = 16; vector512 = 16; break;
            default: return 1;
        }

        int r;
        if ((r = Check<Vector64<byte>>(8, 8, 10)) != 0) return r;
        if ((r = Check<Vector128<byte>>(16, 16, 20)) != 0) return r;
        if ((r = Check<Vector256<byte>>(32, vector256, 30)) != 0) return r;
        if ((r = Check<Vector512<byte>>(64, vector512, 40)) != 0) return r;
        // The element type makes no difference.
        if ((r = Check<Vector128<double>>(16, 16, 50)) != 0) return r;
        if ((r = Check<Vector256<long>>(32, vector256, 60)) != 0) return r;
        // These hold vectors without being vectors, and take the alignment of their widest field.
        if ((r = Check<(Vector128<int>, Vector128<int>)>(32, 16, 70)) != 0) return r;

        // .NET 11 adds `Decimal128`, which is 16-aligned like `Int128`. This is compiled against an
        // older framework, so it has to ask for the type by name.
        Type decimal128 = typeof(object).Assembly.GetType("System.Numerics.Decimal128");
        if ((decimal128 is null) != (Environment.Version.Major < 11)) return 80;
        if (decimal128 is not null)
        {
            var size = (IProbeSize)Activator.CreateInstance(typeof(ProbeSize<>).MakeGenericType(decimal128));
            if (size.Get() != 32) return 81;
        }

        return 0;
    }
}
