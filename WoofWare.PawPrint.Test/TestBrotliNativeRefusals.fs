namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// Calls of the Brotli decoder's natives that PawPrint refuses, each because what real .NET would do is undefined or
/// not implemented.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestBrotliNativeRefusals =

    /// A program that makes `state`, a decoder, and offers it a whole stream of 23 bytes, which is 24 bytes long
    /// decompressed, and then runs `body`.
    let private source (body : string) : string =
        $$"""
using System;
using System.Runtime.InteropServices;

public static unsafe class Program
{
    private const string Lib = "libSystem.IO.Compression.Native";

    [DllImport(Lib, EntryPoint = "BrotliDecoderCreateInstance")]
    private static extern IntPtr Create(IntPtr alloc, IntPtr free, IntPtr opaque);

    [DllImport(Lib, EntryPoint = "BrotliDecoderDecompressStream")]
    private static extern int Decompress(IntPtr state, nuint* availableIn, byte** nextIn, nuint* availableOut, byte** nextOut, nuint* totalOut);

    [DllImport(Lib, EntryPoint = "BrotliDecoderDecompressStream")]
    private static extern int DecompressInts(IntPtr state, int* availableIn, byte** nextIn, nuint* availableOut, byte** nextOut, nuint* totalOut);

    [DllImport(Lib, EntryPoint = "BrotliDecoderDecompress")]
    private static extern int DecompressWhole(nuint size, byte* input, nuint* decodedSize, byte* output);

    [DllImport(Lib, EntryPoint = "BrotliDecoderIsFinished")]
    private static extern int IsFinished(IntPtr state);

    [DllImport(Lib, EntryPoint = "BrotliDecoderDestroyInstance")]
    private static extern void Destroy(IntPtr state);

    private static readonly byte[] Buffer =
        { 0x1b, 0x17, 0x00, 0xf8, 0x8d, 0x94, 0x6e, 0xde, 0x44, 0x55, 0x86, 0xd6, 0x0a, 0x20, 0x6c, 0x6f, 0x4a, 0x11, 0x79, 0xe2, 0x80, 0xae, 0x16, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };

    // 20 bytes, and then a metablock of more literals than the only block of them can hold. Each takes no bits.
    private static readonly byte[] Outlasting =
        { 0x30, 0x01, 0x10, 0x41, 0x41, 0x41, 0x41, 0x41, 0x41, 0x41, 0x41, 0x41, 0x41, 0x41, 0x41, 0x41, 0x41, 0x41, 0x41, 0x41, 0x41, 0x41, 0x41, 0xf9, 0xff, 0xff, 0x0f, 0x00, 0x22, 0x28, 0xf0, 0x0b, 0x80, 0xf6, 0xf4, 0x1f, 0x00, 0x00, 0x00 };

    public static int Main(string[] args)
    {
        IntPtr state = Create(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        byte* output = stackalloc byte[64];
        nuint availableIn = 23;
        nuint availableOut = 64;
        nuint total = 0;

        fixed (byte* input = Buffer)
        {
            byte* nextIn = input;
            byte* nextOut = output;
            {{body}}
        }
    }
}
"""

    let private run (body : string) : RunEnd =
        let _messages, loggerFactory = LoggerFactory.makeTest ()
        use _loggerFactoryResource = loggerFactory
        use peImage = new MemoryStream (Roslyn.compile [ source body ])

        let host =
            HostConfig.Default (
                FrameworkUnderTest.assembliesFor
                    (GuestFramework.PinnedPackOf KernelConfig.Default.UnixPlatform)
                    GuestApplication.InMemory
            )

        let name = "BrotliNativeRefusal.cs"
        BoundedRun.runWith loggerFactory BoundedRun.defaultMaxSteps name (Some name) peImage host

    // The output's first byte is the input's last.
    [<TestCase("nextOut = input + 22; availableOut = 24; return Decompress(state, &availableIn, &nextIn, &availableOut, &nextOut, &total);",
               "the input it read (23 bytes")>]
    // The output's last byte is the input's first.
    [<TestCase("for (int i = 22; i >= 0; i--) input[23 + i] = input[i]; nextIn = input + 23; nextOut = input; return Decompress(state, &availableIn, &nextIn, &availableOut, &nextOut, &total);",
               "overlaps the output (24 bytes")>]
    [<TestCase("nuint size = 64; return DecompressWhole(23, input, &size, input + 22);", "overlaps the output (24 bytes")>]
    // The output goes over one of the sizes.
    [<TestCase("nuint* p = (nuint*)NativeMemory.Alloc(64); p[2] = 64; nextOut = (byte*)p; return Decompress(state, &availableIn, &nextIn, p + 2, &nextOut, &total);",
               "whose availableOut (8 bytes")>]
    // One size for both.
    [<TestCase("availableIn = 23; return Decompress(state, &availableIn, &nextIn, &availableIn, &nextOut, &total);",
               "whose availableIn (8 bytes")>]
    // The total goes where the room is said, which Brotli then finds to be 0, and so needs nowhere to put output.
    [<TestCase("byte* nowhere = null; return Decompress(state, &availableIn, &nextIn, &availableOut, &nowhere, &availableOut);",
               "whose availableOut (8 bytes")>]
    // More room promised than there is, and more input.
    [<TestCase("nextOut = (byte*)NativeMemory.Alloc(4); availableOut = nuint.MaxValue; return Decompress(state, &availableIn, &nextIn, &availableOut, &nextOut, &total);",
               "the call would write 5 bytes")>]
    [<TestCase("byte* p = (byte*)NativeMemory.Alloc(10); for (int i = 0; i < 10; i++) p[i] = input[i]; nextIn = p; return Decompress(state, &availableIn, &nextIn, &availableOut, &nextOut, &total);",
               "the call would read 1 byte")>]
    [<TestCase("return DecompressInts(state, (int*)&availableIn, &nextIn, &availableOut, &nextOut, &total);",
               "which implements only int (nint, nuint*, byte**, nuint*, byte**, nuint*)")>]
    [<TestCase("return Create((IntPtr)1, (IntPtr)1, IntPtr.Zero) == IntPtr.Zero ? 1 : 2;",
               "refusing a guest's own allocator")>]
    // What Brotli does then depends on how much input is left.
    [<TestCase("fixed (byte* outlasting = Outlasting) { nuint size = 17000000; return DecompressWhole(39, outlasting, &size, (byte*)NativeMemory.Alloc(17000000)); }",
               "BrotliDecoderDecompress: refusing a metablock of more than 16777216 literals")>]
    // What is in Brotli's own state is not modelled.
    [<TestCase("return ((byte*)state)[0];", "of size 0")>]
    [<TestCase("return IsFinished(IntPtr.Zero);", "which is not a decoder")>]
    [<TestCase("return IsFinished((IntPtr)output);", "which is not a decoder")>]
    [<TestCase("return IsFinished((IntPtr)NativeMemory.Alloc(200));", "which is not a decoder")>]
    [<TestCase("Destroy(state); return IsFinished(state);", "which is not a decoder")>]
    [<TestCase("Destroy(state); Destroy(state); return 0;", "which is not a decoder")>]
    [<TestCase("NativeMemory.Free((void*)state); return IsFinished(state);", "which is not a decoder")>]
    let ``a call is refused`` (body : string, expected : string) : unit =
        let exc =
            Assert.Throws<GuestFailureException> (fun () -> run body |> ignore<RunEnd>)

        exc.Message |> shouldContainText expected

    /// Ranges that only touch, more room promised than there is but not needed, and more input promised than there is
    /// after the end of the stream.
    [<TestCase("nextOut = input + 23; availableOut = 24; return Decompress(state, &availableIn, &nextIn, &availableOut, &nextOut, &total) == 1 && input[23] == 'h' && availableOut == 0 ? 0 : 2;")>]
    [<TestCase("for (int i = 22; i >= 0; i--) input[24 + i] = input[i]; nextIn = input + 24; nextOut = input; return Decompress(state, &availableIn, &nextIn, &availableOut, &nextOut, &total) == 1 && input[23] == '\\n' ? 0 : 2;")>]
    [<TestCase("nuint* p = (nuint*)NativeMemory.Alloc(64); p[3] = 64; nextOut = (byte*)p; return Decompress(state, &availableIn, &nextIn, p + 3, &nextOut, &total) == 1 && p[3] == 40 ? 0 : 2;")>]
    [<TestCase("byte* p = (byte*)NativeMemory.Alloc(24); nextOut = p; availableOut = nuint.MaxValue; return Decompress(state, &availableIn, &nextIn, &availableOut, &nextOut, &total) == 1 && p[23] == '\\n' && availableOut == nuint.MaxValue - 24 ? 0 : 2;")>]
    [<TestCase("availableIn = nuint.MaxValue; return Decompress(state, &availableIn, &nextIn, &availableOut, &nextOut, &total) == 1 && availableIn == nuint.MaxValue - 23 ? 0 : 2;")>]
    // The size is copied on the way in, and stored last.
    [<TestCase("nuint* p = (nuint*)NativeMemory.Alloc(64); p[2] = 64; return DecompressWhole(23, input, p + 2, (byte*)p) == 1 && p[2] == 24 && *(byte*)p == 'h' ? 0 : 2;")>]
    let ``a call that is only unusual is not refused`` (body : string) : unit =
        match run body |> ExpectRun.ended with
        | RunOutcome.NormalExit (state, _, _) -> state.LatchedExitCode |> shouldEqual 0
        | other -> failwith $"expected a normal exit, got %O{other}"
