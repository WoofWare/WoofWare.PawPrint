// What the block operations of `Span<byte>` do when an endpoint is the null
// address and the length is not zero.
//
// `Clear`, `Fill` and `CopyTo` raise a NullReferenceException the caller can
// catch, at every length. `SpanHelpers.Memmove` and `ClearWithoutReferences`
// hand a long block to native code (above 2048 and 1024 bytes on x64; `Memmove`
// never does on arm64), but read their endpoints first, so the lengths here
// straddle those thresholds and the answer does not change.
//
// `SequenceEqual` is different when *both* endpoints are null. CoreLib's body
// reads both for a length below `sizeof(nuint)`, and above that returns true
// from `Unsafe.AreSame` without reading either. But the method is an intrinsic
// the JIT expands for a length it knows to be constant, and the expansion
// reads: at a constant length of 8 the answer is `true` from the caller's
// first, unoptimised, compilation and a NullReferenceException from its
// optimised one. So for two null endpoints the answer is a property of how the
// caller was compiled, and one process can give both: with tiered PGO off, the
// same call answers `true` a few hundred times and then raises.
//
// Which constant lengths the JIT expands depends on the widest vector it may
// use (`Lowering::LowerCallMemcmp`, lower.cpp): 16 bytes with none, 32 with a
// 128-bit vector, 64 with a 256-bit one, 128 with a 512-bit one. So a constant
// length of 64 is not expanded on arm64, and on x64 is expanded only where AVX2
// is available; the first line of the output says what the process had.
//
// `measured-darwin-arm64.txt` and `measured-linux-x64.txt` hold the output on
// .NET 10.0.15, the second from an amd64 container on an arm64 host.
//
// Run it under each setting; the constant-length rows are called repeatedly,
// with pauses, so that a tiered runtime has the chance to replace the code
// under them.
//
//     dotnet run -c Release --project NullBlockProbe.csproj
//     DOTNET_TieredCompilation=0 dotnet run -c Release --project NullBlockProbe.csproj
//     DOTNET_TieredPGO=0 dotnet run -c Release --project NullBlockProbe.csproj
//     DOTNET_JITMinOpts=1 dotnet run -c Release --project NullBlockProbe.csproj
//     dotnet publish -r linux-x64 --self-contained -c Release -o pub
//     container run --rm --arch amd64 -e DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 \
//         -v "$PWD/pub:/probe" debian:stable-slim /probe/NullBlockProbe

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Threading;

unsafe class NullBlockProbe
{
    static string Run(Action action)
    {
        try { action(); return "ok"; }
        catch (Exception e) { return e.GetType().Name; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool SequenceEqualVariable(byte* left, byte* right, int length) =>
        new ReadOnlySpan<byte>(left, length).SequenceEqual(new ReadOnlySpan<byte>(right, length));

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool SequenceEqualConstant8(byte* left, byte* right) =>
        new ReadOnlySpan<byte>(left, 8).SequenceEqual(new ReadOnlySpan<byte>(right, 8));

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool SequenceEqualConstant7(byte* left, byte* right) =>
        new ReadOnlySpan<byte>(left, 7).SequenceEqual(new ReadOnlySpan<byte>(right, 7));

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool SequenceEqualConstant64(byte* left, byte* right) =>
        new ReadOnlySpan<byte>(left, 64).SequenceEqual(new ReadOnlySpan<byte>(right, 64));

    static string Answer(Func<bool> f)
    {
        try { return f() ? "true" : "false"; }
        catch (Exception e) { return e.GetType().Name; }
    }

    static void NullBlocks()
    {
        Console.WriteLine("## Block operations over a null address");
        int[] lengths = { 1, 7, 8, 9, 64, 65, 1024, 1025, 2048, 2049, 65536 };
        byte* buffer = (byte*)NativeMemory.AllocZeroed(65536);
        string Over(Func<int, string> f)
        {
            string all = null; bool same = true; string detail = "";
            foreach (int n in lengths)
            {
                string r = f(n);
                detail += $" {n}:{r}";
                if (all == null) all = r; else if (all != r) same = false;
            }
            return same ? $"{all} at every length in [{string.Join(",", lengths)}]" : detail;
        }
        Console.WriteLine("Span.Clear over null:            " + Over(n => Run(() => new Span<byte>((void*)0, n).Clear())));
        Console.WriteLine("Span.Fill(1) over null:          " + Over(n => Run(() => new Span<byte>((void*)0, n).Fill(1))));
        Console.WriteLine("Span.CopyTo, null source:        " + Over(n => Run(() => new Span<byte>((void*)0, n).CopyTo(new Span<byte>(buffer, n)))));
        Console.WriteLine("Span.CopyTo, null destination:   " + Over(n => Run(() => new Span<byte>(buffer, n).CopyTo(new Span<byte>((void*)0, n)))));
        Console.WriteLine("Span.CopyTo, null to null:       " + Over(n => Run(() => new Span<byte>((void*)0, n).CopyTo(new Span<byte>((void*)0, n)))));

        Console.WriteLine("## SequenceEqual over null addresses, length not a constant to the JIT");
        foreach (int n in new[] { 1, 3, 4, 7, 8, 9, 16, 64, 65536 })
        {
            Console.WriteLine($"length {n,5}: null/null={Answer(() => SequenceEqualVariable(null, null, n))} null/valid={Answer(() => SequenceEqualVariable(null, buffer, n))} valid/null={Answer(() => SequenceEqualVariable(buffer, null, n))}");
        }
        Console.WriteLine("## SequenceEqual over null/null, length a constant to the JIT");
        // Called repeatedly, with pauses, so that a tiered runtime can replace the code; the answer
        // is reported for the first call and the last, with the call at which it first differed.
        foreach (var (name, f) in new (string, Func<bool>)[] {
            ("constant 7", () => SequenceEqualConstant7(null, null)),
            ("constant 8", () => SequenceEqualConstant8(null, null)),
            ("constant 64", () => SequenceEqualConstant64(null, null)) })
        {
            // `call` is the one-based number of the invocation whose answer is being read.
            string first = Answer(f);
            string last = first;
            int changedAt = -1;
            for (int call = 2; call <= 3000; call++)
            {
                string answer = Answer(f);
                if (answer != last && changedAt < 0) changedAt = call;
                last = answer;
                if (call % 100 == 0) Thread.Sleep(120);
            }
            Console.WriteLine($"{name,-12}: call 1={first}, call 3000={last}{(changedAt < 0 ? "" : $" (first differed at call {changedAt})")}");
        }
    }

    static void Main()
    {
        Console.WriteLine($"{RuntimeInformation.FrameworkDescription} {RuntimeInformation.RuntimeIdentifier} TieredCompilation={Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") ?? "(default)"} JITMinOpts={Environment.GetEnvironmentVariable("DOTNET_JITMinOpts") ?? "(default)"} TieredPGO={Environment.GetEnvironmentVariable("DOTNET_TieredPGO") ?? "(default)"} widest accelerated vector={(Vector512.IsHardwareAccelerated ? 512 : Vector256.IsHardwareAccelerated ? 256 : Vector128.IsHardwareAccelerated ? 128 : 0)} bits");
        NullBlocks();
    }
}
