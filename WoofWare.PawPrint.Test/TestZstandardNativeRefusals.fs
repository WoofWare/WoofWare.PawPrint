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

    [DllImport(Lib, EntryPoint = "ZSTD_DCtx_refDDict")]
    private static extern nuint RefDictionary(IntPtr dctx, IntPtr ddict);

    [DllImport(Lib, EntryPoint = "ZSTD_createDDict_byReference")]
    private static extern IntPtr CreateDictionary(byte* content, nuint size);

    [DllImport(Lib, EntryPoint = "ZSTD_freeDDict")]
    private static extern nuint FreeDictionary(IntPtr ddict);

    [DllImport(Lib, EntryPoint = "ZSTD_createCDict_byReference")]
    private static extern IntPtr CreateToCompress(byte* content, nuint size, int level);

    [DllImport(Lib, EntryPoint = "ZSTD_freeCDict")]
    private static extern nuint FreeToCompress(IntPtr cdict);

    [DllImport(Lib, EntryPoint = "ZSTD_decompress_usingDDict")]
    private static extern nuint WholeUsing(IntPtr dctx, byte* output, nuint room, byte* input, nuint size, IntPtr ddict);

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

    // The byte 1, and then the three from the 4th to the 2nd before it. The window is 1 KiB, and the frame does not say how
    // much there is.
    private static readonly byte[] Referring =
        { 0x28, 0xB5, 0x2F, 0xFD, 0, 0, 0x45, 0, 0, 0x08, 1, 1, 0x54, 1, 3, 0, 0x08 };

    // 20 zeros, and then a block of four sequences, each of one literal and three bytes, with more bits than they need.
    private static readonly byte[] TooManyBits =
    {
        0x28, 0xB5, 0x2F, 0xFD, 0, 0, 0xA0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0xAD, 0, 0, 0x60, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 4, 0x54, 1, 3, 0, 0, 0, 1,
    };

    // Three blocks of 1 KiB, and then a match from 3,000 bytes back. The window is 1 KiB, and Zstandard's buffer has begun
    // again at its start after the third block.
    private static readonly byte[] TooFar =
        { 0x28, 0xB5, 0x2F, 0xFD, 0, 0, 0x02, 0x20, 0, 0x05, 0x02, 0x20, 0, 0x05, 0x02, 0x20, 0, 0x05, 0x4D, 0, 0, 0x08, 0x01, 0x01, 0x54, 0x01, 0x0B, 0, 0xBB, 0x0B };

    // A block of 100,000 literals and a match of 40,000 bytes, which is more than the 128 KiB that a block may output.
    private static readonly byte[] TooLong =
        { 0x28, 0xB5, 0x2F, 0xFD, 0, 0x38, 0x6D, 0, 0, 0x0D, 0x6A, 0x18, 0x07, 0x01, 0x54, 0x23, 0, 0x33, 0xA0, 0x86, 0x3D, 0x9C };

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
    [<TestCase("return (int)SetParameter(dctx, 1002, 1);", "refusing to set parameter 1002 to 1")>]
    [<TestCase("return (int)RefPrefix(dctx, frame, nuint.MaxValue);",
               "refusing a `prefix` of 18446744073709551615 bytes")>]
    [<TestCase("byte* p = (byte*)NativeMemory.AllocZeroed(10); CreateDictionary(p, 11); CreateToCompress(p, 10, 3); return (int)CreateToCompress(p, 11, 3);",
               "refusing a dictionary of 11 bytes")>]
    // The output goes over what is read of the prefix, or one byte of it.
    [<TestCase("RefPrefix(dctx, room, 10); fixed (byte* referring = Referring) { input.Start = referring; input.Size = 17; return (int)Stream(dctx, &output, &input); }",
               "whose the dictionary it read (3 bytes")>]
    [<TestCase("output.Start = room + 8; output.Size = 56; RefPrefix(dctx, room, 10); fixed (byte* referring = Referring) { input.Start = referring; input.Size = 17; return (int)Stream(dctx, &output, &input); }",
               "overlaps the room for output (56 bytes")>]
    [<TestCase("IntPtr d = CreateDictionary(room, 10); fixed (byte* referring = Referring) return (int)WholeUsing(dctx, room, 64, referring, 17, d);",
               "whose the dictionary it read (3 bytes")>]
    // The frame needs what is past the end of the prefix's memory.
    [<TestCase("byte* p = (byte*)NativeMemory.Alloc(6); RefPrefix(dctx, p, 10); fixed (byte* referring = Referring) { input.Start = referring; input.Size = 17; return (int)Stream(dctx, &output, &input); }",
               "ZSTD_decompressStream")>]
    // Zstandard refers to a dictionary until it is told not to.
    [<TestCase("IntPtr d = CreateDictionary(room, 10); RefDictionary(dctx, d); FreeDictionary(d); return (int)Stream(dctx, &output, &input);",
               "refusing a decoder whose dictionary has been freed")>]
    [<TestCase("IntPtr d = CreateDictionary(room, 10); FreeDictionary(d); return (int)RefDictionary(dctx, d);",
               "which is not a dictionary that ZSTD_createDDict_byReference returned")>]
    [<TestCase("return (int)RefDictionary(dctx, dctx);",
               "which is not a dictionary that ZSTD_createDDict_byReference returned")>]
    [<TestCase("IntPtr d = CreateToCompress(room, 10, 3); return (int)RefDictionary(dctx, d);",
               "which is not a dictionary that ZSTD_createDDict_byReference returned")>]
    [<TestCase("IntPtr d = CreateToCompress(room, 10, 3); return (int)FreeDictionary(d);",
               "which is not a dictionary that ZSTD_createDDict_byReference returned")>]
    [<TestCase("IntPtr d = CreateDictionary(room, 10); return (int)FreeToCompress(d);",
               "which is not a dictionary that ZSTD_createCDict_byReference returned")>]
    [<TestCase("IntPtr d = CreateDictionary(room, 10); FreeDictionary(d); return (int)FreeDictionary(d);",
               "which is not a dictionary that ZSTD_createDDict_byReference returned")>]
    [<TestCase("return (int)WholeUsing(IntPtr.Zero, room, 64, frame, 20, IntPtr.Zero);", "which is not a decoder")>]
    // The answer depends on whether the two dictionaries end at the same address. They are alike in everything else.
    [<TestCase("byte* c = stackalloc byte[200]; IntPtr a = CreateDictionary(c, 50); IntPtr b = CreateDictionary(c + 100, 50); fixed (byte* bits = TooManyBits) { WholeUsing(dctx, room, 64, bits, 53, a); WholeUsing(dctx, room, 64, bits, 53, b); return (int)WholeUsing(dctx, room, 32, bits, 53, a); }",
               "refusing a corrupted block, which is the first compressed one since the decoder turned to a dictionary")>]
    // What the match refers to may have been written over.
    [<TestCase("fixed (byte* far = TooFar) { input.Start = far; input.Size = 30; output.Start = (byte*)NativeMemory.Alloc(4000); output.Size = 4000; return (int)Stream(dctx, &output, &input); }",
               "ZSTD_decompressStream: refusing a match that refers 3000 bytes back, which is further than any encoder writes")>]
    // The literals may have been, before they were read.
    [<TestCase("fixed (byte* tooLong = TooLong) return (int)Whole((byte*)NativeMemory.Alloc(150000), 150000, tooLong, 22);",
               "ZSTD_decompress: refusing a block that outputs 140000 bytes, where the frame allows no more than 131072")>]
    // It would write over what the decoder knows of the other frame.
    [<TestCase("input.Size = 10; Stream(dctx, &output, &input); return (int)WholeUsing(dctx, room, 64, frame, 20, IntPtr.Zero);",
               "ZSTD_decompress_usingDDict: refusing whole frames with a decoder that is within another")>]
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

    /// A prefix that ends where the output begins, or that is the input, or of which too few bytes or some that are
    /// overwritten are not needed; and a dictionary that is freed when nothing refers to it. Then:
    /// ranges that only touch, more room promised than there is but not needed, more input promised than there is after
    /// a frame that is not decoded at once, and output with nowhere to go, which Zstandard notices only if it decodes a
    /// whole frame at once.
    [<TestCase("for (int i = 0; i < 10; i++) room[i] = (byte)(i + 1); output.Start = room + 9; output.Size = 55; RefPrefix(dctx, room, 9); fixed (byte* referring = Referring) { input.Start = referring; input.Size = 17; return Stream(dctx, &output, &input) == 0 && room[9] == 1 && room[10] == 6 && room[12] == 8 ? 0 : 2; }")>]
    [<TestCase("fixed (byte* referring = Referring) { RefPrefix(dctx, referring, 17); input.Start = referring; input.Size = 17; return Stream(dctx, &output, &input) == 0 && room[1] == 1 && room[2] == 3 && room[3] == 0 ? 0 : 2; }")>]
    [<TestCase("byte* p = (byte*)NativeMemory.Alloc(6); return RefPrefix(dctx, p, 1000) == 0 && Stream(dctx, &output, &input) == 0 ? 0 : 2;")>]
    [<TestCase("RefPrefix(dctx, room, 10); return Stream(dctx, &output, &input) == 0 && room[0] == 'h' ? 0 : 2;")>]
    [<TestCase("IntPtr d = CreateDictionary(room, 10); RefDictionary(dctx, d); RefDictionary(dctx, IntPtr.Zero); FreeDictionary(d); return Stream(dctx, &output, &input) == 0 ? 0 : 2;")>]
    [<TestCase("IntPtr d = CreateDictionary(room, 10); RefDictionary(dctx, d); Reset(dctx, 2); FreeDictionary(d); return Stream(dctx, &output, &input) == 0 ? 0 : 2;")>]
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
