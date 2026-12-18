// What `cpblk` (`Unsafe.CopyBlock`, `Unsafe.CopyBlockUnaligned`) does when an
// endpoint is the null address and the length is not zero, as a function of
// what the *other* endpoint is.
//
// A null endpoint raises a NullReferenceException the caller can catch only if
// nothing else faults first, and what else is touched first is not one rule:
//
// * Null source. The copy the JIT does not unroll is `SpanHelpers.Memmove`
//   (`CORINFO_HELP_MEMCPY`, jithelpers.h), whose managed paths read the source
//   first and fault there. Its native path, taken above 2048 bytes on x64 and
//   never for buffers that do not overlap on arm64, reads the destination's
//   first byte before the source's. So against a destination that cannot be
//   read the answer is catchable up to 2048 bytes on x64 and fatal above, and
//   catchable at every length on arm64. Against a destination whose first byte
//   can be read (`edge1`) it is catchable everywhere.
// * Null destination. The managed paths read a first chunk of the source, of
//   up to 64 bytes, before their first write; the native path reads the
//   destination first. So a source that cannot be read, or that stops being
//   readable inside that chunk, is fatal on the managed paths and catchable on
//   the native one. How long the chunk is depends on the length, the platform
//   and, for a length that is a constant to the JIT, on whether the caller was
//   optimised: with `DOTNET_TieredCompilation=0` the JIT unrolls the copy and
//   loads more of the source before the first store. Against a source the whole
//   range of which can be read (`valid`) it is catchable everywhere.
// * Both null: catchable everywhere.
//
// Each case is its own process, because some kill it: `FATAL` is CoreCLR's
// "Fatal error. System.AccessViolationException", after which the process
// aborts. An endpoint is `null`,
// `valid` (the start of 128 KiB of readable memory), `unmapped` (a page that
// cannot be read) or `edgeK` (K readable bytes, then that page).
//
// `measured-darwin-arm64.txt` and `measured-linux-x64.txt` hold the output on
// .NET 10.0.15 under default settings, `DOTNET_TieredCompilation=0` and
// `DOTNET_JITMinOpts=1`, the second from an amd64 container on an arm64 host.
//
//     dotnet build -c Release CpblkNullProbe.csproj -o out
//     sh run.sh dotnet out/CpblkNullProbe.dll
//     DOTNET_TieredCompilation=0 sh run.sh dotnet out/CpblkNullProbe.dll
//     DOTNET_JITMinOpts=1 sh run.sh dotnet out/CpblkNullProbe.dll
//     dotnet publish -r linux-x64 --self-contained -c Release -o pub
//     container run --rm --arch amd64 -e DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 \
//         -v "$PWD:/probe" debian:stable-slim \
//         sh -c 'sh /probe/run.sh /probe/pub/CpblkNullProbe 2>/dev/null'

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

unsafe class CpblkNullProbe
{
    [DllImport("libc", SetLastError = true)]
    static extern void* mmap(void* addr, nuint length, int prot, int flags, int fd, long offset);

    [DllImport("libc", SetLastError = true)]
    static extern int mprotect(void* addr, nuint length, int prot);

    const int Readable = 131072;

    // `Readable` bytes that can be read and written, followed by a page that cannot.
    static byte* MapRegion(out byte* guard)
    {
        int page = Environment.SystemPageSize;
        int mapAnonymous = OperatingSystem.IsMacOS() ? 0x1000 : 0x20;
        byte* region = (byte*)mmap(null, (nuint)(Readable + page), 3, 2 | mapAnonymous, -1, 0);
        if ((nint)region == -1) throw new InvalidOperationException("mmap failed");
        guard = region + Readable;
        if (mprotect(guard, (nuint)page, 0) != 0) throw new InvalidOperationException("mprotect failed");
        return region;
    }

    static byte* Endpoint(string name, byte* region, byte* guard)
    {
        if (name == "null") return null;
        if (name == "valid") return region;
        if (name == "unmapped") return guard;
        // "edgeK": K readable bytes, then the page that cannot be read.
        if (name.StartsWith("edge")) return guard - int.Parse(name.Substring(4));
        throw new ArgumentException(name);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Variable(void* dst, void* src, uint n) => Unsafe.CopyBlock(dst, src, n);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void VariableUnaligned(void* dst, void* src, uint n) => Unsafe.CopyBlockUnaligned(dst, src, n);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Constant1(void* dst, void* src) => Unsafe.CopyBlock(dst, src, 1);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Constant8(void* dst, void* src) => Unsafe.CopyBlock(dst, src, 8);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Constant16(void* dst, void* src) => Unsafe.CopyBlock(dst, src, 16);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Constant32(void* dst, void* src) => Unsafe.CopyBlock(dst, src, 32);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Constant64(void* dst, void* src) => Unsafe.CopyBlock(dst, src, 64);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Constant128(void* dst, void* src) => Unsafe.CopyBlock(dst, src, 128);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Constant256(void* dst, void* src) => Unsafe.CopyBlock(dst, src, 256);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Constant4096(void* dst, void* src) => Unsafe.CopyBlock(dst, src, 4096);

    static void Call(string kind, void* dst, void* src, uint n)
    {
        if (kind == "variable") Variable(dst, src, n);
        else if (kind == "unaligned") VariableUnaligned(dst, src, n);
        else if (kind == "constant")
        {
            switch (n)
            {
                case 1: Constant1(dst, src); break;
                case 8: Constant8(dst, src); break;
                case 16: Constant16(dst, src); break;
                case 32: Constant32(dst, src); break;
                case 64: Constant64(dst, src); break;
                case 128: Constant128(dst, src); break;
                case 256: Constant256(dst, src); break;
                case 4096: Constant4096(dst, src); break;
                default: throw new ArgumentException("no constant " + n);
            }
        }
        else throw new ArgumentException(kind);
    }

    // args: kind dst src length. Prints one word; a fault the process cannot catch prints
    // CoreCLR's own "Fatal error." instead and the process dies.
    static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "header")
        {
            Console.WriteLine(
                $".NET {Environment.Version} {RuntimeInformation.RuntimeIdentifier} " +
                $"TieredCompilation={Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") ?? "(default)"} " +
                $"JITMinOpts={Environment.GetEnvironmentVariable("DOTNET_JITMinOpts") ?? "(default)"} " +
                $"ReadyToRun={Environment.GetEnvironmentVariable("DOTNET_ReadyToRun") ?? "(default)"} " +
                $"page={Environment.SystemPageSize}");
            return 0;
        }

        byte* region = MapRegion(out byte* guard);
        byte* dst = Endpoint(args[1], region, guard);
        byte* src = Endpoint(args[2], region, guard);
        uint n = uint.Parse(args[3]);

        try
        {
            Call(args[0], dst, src, n);
            Console.WriteLine("ok");
        }
        catch (NullReferenceException)
        {
            Console.WriteLine("NRE");
        }

        return 0;
    }
}
