namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// Calls of the Zstandard decoder's natives that PawPrint refuses, each because what real .NET would do is undefined or
/// not implemented.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestZstandardNativeRefusals =

    /// A program that makes `dctx`, a decoder, and offers it a frame of 20 bytes, whose content is the 11 bytes "hello
    /// world", and then runs `body`.
    let private source (body : string) : string =
        $$"""
using System;
using System.Runtime.InteropServices;

public static unsafe class Program
{
    private const string Lib = "libSystem.IO.Compression.Native";

    private struct Buffer { public byte* Start; public nuint Size; public nuint Position; }

    private struct Halves { public byte* Start; public int Low; public int High; public nuint Position; }

    private struct Short { public byte* Start; public nuint Size; }

    [DllImport(Lib, EntryPoint = "ZSTD_createDCtx")]
    private static extern IntPtr Create();

    [DllImport(Lib, EntryPoint = "ZSTD_freeDCtx")]
    private static extern nuint Free(IntPtr dctx);

    [DllImport(Lib, EntryPoint = "ZSTD_DCtx_reset")]
    private static extern nuint Reset(IntPtr dctx, int directive);

    [DllImport(Lib, EntryPoint = "ZSTD_DCtx_setParameter")]
    private static extern nuint SetParameter(IntPtr dctx, int parameter, int value);

    [DllImport(Lib, EntryPoint = "ZSTD_DCtx_refPrefix")]
    private static extern nuint RefPrefix(IntPtr dctx, byte* prefix, nuint size);

    [DllImport(Lib, EntryPoint = "ZSTD_decompressStream")]
    private static extern nuint Stream(IntPtr dctx, Buffer* output, Buffer* input);

    [DllImport(Lib, EntryPoint = "ZSTD_decompressStream")]
    private static extern nuint StreamHalves(IntPtr dctx, Halves* output, Buffer* input);

    [DllImport(Lib, EntryPoint = "ZSTD_decompressStream")]
    private static extern nuint StreamShort(IntPtr dctx, Buffer* output, Short* input);

    [DllImport(Lib, EntryPoint = "ZSTD_decompress")]
    private static extern nuint Whole(byte* output, nuint room, byte* input, nuint size);

    [DllImport(Lib, EntryPoint = "ZSTD_isError")]
    private static extern int IsErrorSigned(nuint result);

    private static readonly byte[] Frame =
        { 0x28, 0xB5, 0x2F, 0xFD, 0x20, 0x0B, 0x59, 0, 0, (byte)'h', (byte)'e', (byte)'l', (byte)'l', (byte)'o', (byte)' ', (byte)'w', (byte)'o', (byte)'r', (byte)'l', (byte)'d', 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };

    public static int Main(string[] args)
    {
        IntPtr dctx = Create();
        byte* room = stackalloc byte[64];

        fixed (byte* frame = Frame)
        {
            Buffer input = new Buffer { Start = frame, Size = 20 };
            Buffer output = new Buffer { Start = room, Size = 64 };
            {{body}}
        }
    }
}
"""

    let private park () : unit =
        ParkedOn.check
            [ EmulatedRuntime.Net10 ]
            ".NET 10's libSystem.IO.Compression.Native has no Zstandard, and PawPrint raises no EntryPointNotFoundException for a missing export. Nothing here is to be un-parked."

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

        let name = "ZstandardNativeRefusal.cs"
        BoundedRun.runWith loggerFactory BoundedRun.defaultMaxSteps name (Some name) peImage host

    // The output's first byte is the input's last, and then the other way about.
    [<TestCase("output.Start = frame + 19; output.Size = 11; return (int)Stream(dctx, &output, &input);",
               "whose the input it read (20 bytes")>]
    [<TestCase("for (int i = 19; i >= 0; i--) frame[10 + i] = frame[i]; input.Start = frame + 10; output.Start = frame; output.Size = 11; return (int)Stream(dctx, &output, &input);",
               "overlaps the room for output (11 bytes")>]
    // Only the room overlaps, and not what is output.
    [<TestCase("for (int i = 19; i >= 0; i--) frame[12 + i] = frame[i]; return (int)Whole(frame, 13, frame + 12, 20);",
               "overlaps the room for output (13 bytes")>]
    // The output goes over one of the structs, or one struct is both.
    [<TestCase("output.Start = (byte*)&input; output.Size = 24; return (int)Stream(dctx, &output, &input);",
               "overlaps the room for output (24 bytes")>]
    [<TestCase("return (int)Stream(dctx, &input, &input);", "whose the ZSTD_outBuffer (24 bytes")>]
    // More room promised than there is, and more input.
    [<TestCase("output.Start = (byte*)NativeMemory.Alloc(4); return (int)Stream(dctx, &output, &input);",
               "the call would write 11 bytes")>]
    [<TestCase("byte* p = (byte*)NativeMemory.Alloc(10); for (int i = 0; i < 10; i++) p[i] = frame[i]; return (int)Whole(room, 64, p, 20);",
               "the call would read 11 bytes")>]
    // Nowhere to put output that is there before the end of the frame.
    [<TestCase("output.Start = null; input.Size = 19; return (int)Stream(dctx, &output, &input);", "the output")>]
    // Laid out as neither struct is.
    [<TestCase("Halves halves = new Halves { Start = room, Low = 64 }; return (int)StreamHalves(dctx, &halves, &input);",
               "refusing a output declared with 0 fields of 8 bytes at offset 8, where ZSTD_outBuffer has one")>]
    [<TestCase("Short s = new Short { Start = frame, Size = 20 }; return (int)StreamShort(dctx, &output, &s);",
               "refusing a input declared as something of 16 bytes, where ZSTD_inBuffer is a struct of 24")>]
    [<TestCase("return IsErrorSigned(0);", "which implements only uint (nuint)")>]
    // Not implemented.
    [<TestCase("return (int)RefPrefix(dctx, frame, 5);", "does not implement a prefix")>]
    [<TestCase("return (int)SetParameter(dctx, 1002, 1);", "refusing to set parameter 1002 to 1")>]
    // What is in Zstandard's own state is not modelled.
    [<TestCase("return ((byte*)dctx)[0];", "of size 0")>]
    [<TestCase("return (int)Reset(IntPtr.Zero, 1);", "which is not a decoder")>]
    [<TestCase("return (int)Reset((IntPtr)room, 1);", "which is not a decoder")>]
    [<TestCase("return (int)Reset((IntPtr)NativeMemory.Alloc(200), 1);", "which is not a decoder")>]
    [<TestCase("Free(dctx); return (int)Reset(dctx, 1);", "which is not a decoder")>]
    [<TestCase("Free(dctx); Free(dctx); return 0;", "which is not a decoder")>]
    let ``a call is refused`` (body : string, expected : string) : unit =
        park ()

        let exc =
            Assert.Throws<GuestFailureException> (fun () -> run body |> ignore<RunEnd>)

        exc.Message |> shouldContainText expected

    /// Ranges that only touch, more room promised than there is but not needed, more input promised than there is after
    /// a frame that is not decoded at once, and output with nowhere to go, which Zstandard notices only if it decodes a
    /// whole frame at once.
    [<TestCase("output.Start = frame + 20; output.Size = 11; return Stream(dctx, &output, &input) == 0 && frame[20] == 'h' && output.Position == 11 ? 0 : 2;")>]
    [<TestCase("for (int i = 19; i >= 0; i--) frame[11 + i] = frame[i]; input.Start = frame + 11; output.Start = frame; output.Size = 11; return Stream(dctx, &output, &input) == 0 && frame[10] == 'd' ? 0 : 2;")>]
    [<TestCase("byte* p = (byte*)NativeMemory.Alloc(11); output.Start = p; output.Size = nuint.MaxValue; return Stream(dctx, &output, &input) == 0 && p[10] == 'd' && output.Position == 11 ? 0 : 2;")>]
    [<TestCase("output.Size = 5; input.Size = nuint.MaxValue; return Stream(dctx, &output, &input) == 1 && input.Position == 19 && output.Position == 5 ? 0 : 2;")>]
    [<TestCase("output.Start = null; output.Size = 0; return Stream(dctx, &output, &input) == 1 && input.Position == 19 ? 0 : 2;")>]
    [<TestCase("output.Start = null; return Stream(dctx, &output, &input) == nuint.MaxValue - 73 ? 0 : 2;")>]
    [<TestCase("input.Start = null; input.Size = 0; return Stream(dctx, &output, &input) == 9 ? 0 : 2;")>]
    let ``a call that is only unusual is not refused`` (body : string) : unit =
        park ()

        match run body |> ExpectRun.ended with
        | RunOutcome.NormalExit (state, _, _) -> state.LatchedExitCode |> shouldEqual 0
        | other -> failwith $"expected a normal exit, got %O{other}"
