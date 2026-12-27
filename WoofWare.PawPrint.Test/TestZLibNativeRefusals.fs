namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// Calls of the zlib natives that PawPrint refuses, each because what real .NET would do is undefined or not
/// implemented.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestZLibNativeRefusals =

    /// A program that initialises `s`, a stream whose `Buffer` holds a valid zlib stream, and then runs `body`.
    let private source (body : string) : string =
        $$"""
using System;
using System.Runtime.InteropServices;

public static unsafe class Program
{
    private const string Lib = "libSystem.IO.Compression.Native";

    private struct Stream
    {
        public byte* NextIn;
        public byte* NextOut;
        public IntPtr Msg;
        public IntPtr InternalState;
        public uint AvailIn;
        public uint AvailOut;
    }

    [DllImport(Lib, EntryPoint = "CompressionNative_InflateInit2_")]
    private static extern int Init(Stream* stream, int windowBits);

    [DllImport(Lib, EntryPoint = "CompressionNative_Inflate")]
    private static extern int Inflate(Stream* stream, int flush);

    [DllImport(Lib, EntryPoint = "CompressionNative_InflateEnd")]
    private static extern int End(Stream* stream);

    [DllImport(Lib, EntryPoint = "CompressionNative_InflateReset2_")]
    private static extern int Reset(Stream* stream, int windowBits);

    [DllImport(Lib, EntryPoint = "CompressionNative_DeflateInit2_")]
    private static extern int DeflateInit(Stream* stream, int level, int method, int windowBits, int memLevel, int strategy);

    [DllImport(Lib, EntryPoint = "CompressionNative_Deflate")]
    private static extern int Deflate(Stream* stream, int flush);

    [DllImport(Lib, EntryPoint = "CompressionNative_DeflateEnd")]
    private static extern int DeflateEnd(Stream* stream);

    [DllImport(Lib, EntryPoint = "CompressionNative_DeflateReset")]
    private static extern int DeflateReset(Stream* stream);

    // `s`, as a stream that stores without a header, so that its output is five bytes and then its input.
    private static void Store(Stream* s)
    {
        if (DeflateInit(s, 0, 8, -15, 8, 0) != 0) throw new Exception("DeflateInit");
    }

    // Named as `System.IO.Compression` names its enums, but one is not over int, and the other is a struct.
    private enum ErrorCode : long { }
    private struct FlushCode { public int value__; }

    [DllImport(Lib, EntryPoint = "CompressionNative_InflateInit2_")]
    private static extern ErrorCode InitLong(Stream* stream, int windowBits);

    [DllImport(Lib, EntryPoint = "CompressionNative_Inflate")]
    private static extern int InflateStruct(Stream* stream, FlushCode flush);

    private static readonly byte[] Buffer =
        { 0x78, 0x9c, 0xcb, 0x48, 0xcd, 0xc9, 0xc9, 0x57, 0xc8, 0x40, 0x27, 0xb9, 0x00, 0x70, 0xbe, 0x08, 0xbb, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };

    public static int Main(string[] args)
    {
        Stream stream = default;
        Stream* s = &stream;
        byte* output = stackalloc byte[64];
        if (Init(s, 15) != 0) return 1;

        fixed (byte* input = Buffer)
        {
            s->NextIn = input;
            s->AvailIn = 17;
            s->NextOut = output;
            s->AvailOut = 64;
            {{body}}
        }
    }
}
"""

    let private runOn (platform : SimulatedUnixPlatform) (body : string) : RunEnd =
        let _messages, loggerFactory = LoggerFactory.makeTest ()
        use _loggerFactoryResource = loggerFactory
        use peImage = new MemoryStream (Roslyn.compile [ source body ])

        let host =
            HostConfig.Default (
                FrameworkUnderTest.assembliesFor (GuestFramework.PinnedPackOf platform) GuestApplication.InMemory
            )

        let host =
            { host with
                Guest =
                    { host.Guest with
                        Kernel =
                            { host.Guest.Kernel with
                                UnixPlatform = platform
                            }
                    }
            }

        let name = "ZLibNativeRefusal.cs"
        BoundedRun.runWith loggerFactory BoundedRun.defaultMaxSteps name (Some name) peImage host

    let private run (body : string) : RunEnd =
        runOn KernelConfig.Default.UnixPlatform body

    [<TestCase("return Inflate(s, 5);", "refusing flush 5")>]
    [<TestCase("return Inflate(s, 6);", "refusing flush 6")>]
    // The output buffer's last byte is the input's first, though only 24 bytes would be written to it.
    [<TestCase("byte* p = (byte*)NativeMemory.Alloc(64); for (int i = 0; i < 17; i++) p[40 + i] = input[i]; s->NextIn = p + 40; s->NextOut = p; s->AvailOut = 41; return Inflate(s, 0);",
               "refusing input that the output overwrites")>]
    // The same of the stream.
    [<TestCase("byte* p = (byte*)NativeMemory.Alloc(88); Stream* t = (Stream*)(p + 40); *t = *s; t->NextOut = p; t->AvailOut = 41; return Inflate(t, 0);",
               "refusing output that overwrites the stream")>]
    // The output's first byte is the input's last.
    [<TestCase("s->NextOut = input + 16; s->AvailOut = 24; return Inflate(s, 0);",
               "refusing input that the output overwrites")>]
    // The output's last byte is the input's first.
    [<TestCase("for (int i = 16; i >= 0; i--) input[23 + i] = input[i]; s->NextIn = input + 23; s->NextOut = input; s->AvailOut = 24; return Inflate(s, 0);",
               "refusing input that the output overwrites")>]
    // `AvailOut` promises more room than there is. Inflating stops at the first byte with nowhere to go, though the
    // stream has 24.
    [<TestCase("s->NextOut = (byte*)NativeMemory.Alloc(4); s->AvailOut = uint.MaxValue; return Inflate(s, 0);",
               "the call would write 5 bytes")>]
    // The output is a field that the shim stores to after it.
    [<TestCase("s->AvailOut = 8; if (Inflate(s, 0) != 0) return 3; s->NextOut = (byte*)&s->AvailIn; s->AvailOut = 4; return Inflate(s, 0);",
               "refusing output that overwrites the stream")>]
    [<TestCase("return (int)InitLong(s, 15);", "which implements only int (ZStream*, int)")>]
    [<TestCase("return InflateStruct(s, default);", "which implements only int (ZStream*, int)")>]
    // What is in zlib's own `z_stream` is not modelled.
    [<TestCase("return ((byte*)s->InternalState)[40];", "of size 0")>]
    [<TestCase("((byte*)s->InternalState)[0] = 1; return 0;", "of length 0")>]
    [<TestCase("s->InternalState = (IntPtr)output; return Inflate(s, 0);",
               "which is not the address of a live allocation")>]
    [<TestCase("s->InternalState = (IntPtr)NativeMemory.Alloc(200); return Inflate(s, 0);",
               "which is not one this library allocated")>]
    [<TestCase("s->InternalState = IntPtr.Zero; return Inflate(s, 0);", "refusing a stream whose internalState is")>]
    [<TestCase("Stream copy = stream; End(s); return Inflate(&copy, 0);",
               "which is not the address of a live allocation")>]
    // The output's first byte is the input's last.
    [<TestCase("Store(s); s->NextOut = input + 16; s->AvailOut = 24; return Deflate(s, 4);",
               "refusing input that the output overwrites")>]
    // The output's last byte is the input's first.
    [<TestCase("Store(s); s->NextIn = input + 21; s->NextOut = input; s->AvailOut = 24; return Deflate(s, 4);",
               "refusing input that the output overwrites")>]
    // The output's last byte is the stream's first.
    [<TestCase("Store(s); byte* p = (byte*)NativeMemory.Alloc(88); Stream* t = (Stream*)(p + 24); *t = *s; t->AvailIn = 20; t->NextOut = p; return Deflate(t, 4);",
               "refusing output that overwrites the stream")>]
    // `AvailIn` promises more input than there is, and zlib would read it all.
    [<TestCase("Store(s); s->NextIn = (byte*)NativeMemory.Alloc(4); s->AvailIn = 5; return Deflate(s, 0);",
               "the call would read 5 bytes")>]
    [<TestCase("Store(s); s->NextOut = (byte*)NativeMemory.Alloc(21); return Deflate(s, 4);",
               "the call would write 22 bytes")>]
    // Each function on a stream of the other kind.
    [<TestCase("return Deflate(s, 4);", "refusing a stream that decompresses")>]
    [<TestCase("return DeflateEnd(s);", "refusing a stream that decompresses")>]
    [<TestCase("Store(s); return Inflate(s, 0);", "refusing a stream that compresses")>]
    [<TestCase("Store(s); return Reset(s, 15);", "refusing a stream that compresses")>]
    [<TestCase("Store(s); return End(s);", "refusing a stream that compresses")>]
    // The level that searches hardest for matches.
    [<TestCase("return DeflateInit(s, 9, 8, -15, 8, 0);", "zlib's compressor at level 9 with strategy 0")>]
    [<TestCase("return DeflateInit(s, 9, 8, 15, 8, 4);", "zlib's compressor at level 9 with strategy 4")>]
    let ``a call is refused`` (body : string, expected : string) : unit =
        let exc =
            Assert.Throws<GuestFailureException> (fun () -> run body |> ignore<RunEnd>)

        exc.Message |> shouldContainText expected

    /// *Measured* on .NET 11: the shim clears the message, and moves nothing else in the stream. .NET 10 exports no such
    /// function.
    [<TestCase("Store(s); s->AvailIn = 0; if (Deflate(s, 2) != 0 || Deflate(s, 2) != -5 || s->Msg == 0) return 2; byte* p = s->NextOut; if (DeflateReset(s) != 0 || s->Msg != 0 || s->NextOut != p || s->AvailOut != 59) return 3; s->AvailIn = 17; return Deflate(s, 4) == 1 && s->AvailOut == 37 && s->Msg == 0 && DeflateEnd(s) == 0 ? 0 : 4;")>]
    [<TestCase("return DeflateInit(s, 99, 8, 15, 8, 0) == -2 && DeflateReset(s) == -2 && s->Msg == 0 && DeflateEnd(s) == -2 ? 0 : 2;")>]
    let ``a reset answers as zlib does, where it is exported`` (body : string) : unit =
        match FrameworkUnderTest.runtime () with
        | EmulatedRuntime.Net10 ->
            let exc =
                Assert.Throws<GuestFailureException> (fun () -> run body |> ignore<RunEnd>)

            exc.Message |> shouldContainText "CompressionNative_DeflateReset"
            exc.Message |> shouldContainText "exports no such function"
        | EmulatedRuntime.Net11 ->
            match run body |> ExpectRun.ended with
            | RunOutcome.NormalExit (state, _, _) -> state.LatchedExitCode |> shouldEqual 0
            | other -> failwith $"expected a normal exit, got %O{other}"

    [<Test>]
    let ``a reset of a stream that decompresses is refused`` () : unit =
        let exc =
            Assert.Throws<GuestFailureException> (fun () -> run "return DeflateReset(s);" |> ignore<RunEnd>)

        match FrameworkUnderTest.runtime () with
        | EmulatedRuntime.Net10 -> exc.Message |> shouldContainText "exports no such function"
        | EmulatedRuntime.Net11 -> exc.Message |> shouldContainText "refusing a stream that decompresses"

    /// `AvailOut` may promise more room than there is, if the stream does not need it.
    [<Test>]
    let ``output that fits is not refused, whatever room was promised`` () : unit =
        let body =
            "byte* p = (byte*)NativeMemory.Alloc(24); s->NextOut = p; s->AvailOut = uint.MaxValue; return Inflate(s, 0) == 1 && p[23] == '\\n' && s->AvailOut == uint.MaxValue - 24 ? 0 : 2;"

        match run body |> ExpectRun.ended with
        | RunOutcome.NormalExit (state, _, _) -> state.LatchedExitCode |> shouldEqual 0
        | other -> failwith $"expected a normal exit, got %O{other}"

    /// The tenth byte of a gzip header is the operating system that the compressor was built for: *measured* as 3 from a
    /// build of zlib-ng 2.2.5 on Linux, and 19 on macOS.
    [<Test>]
    let ``a gzip header names the emulated operating system`` () : unit =
        let body =
            "return DeflateInit(s, 0, 8, 31, 8, 0) == 0 && Deflate(s, 4) == 1 ? output[9] : 0;"

        for platform, expected in [ SimulatedUnixPlatform.linuxX64, 3 ; SimulatedUnixPlatform.macOsArm64, 19 ] do
            match runOn platform body |> ExpectRun.ended with
            | RunOutcome.NormalExit (state, _, _) -> state.LatchedExitCode |> shouldEqual expected
            | other -> failwith $"expected a normal exit, got %O{other}"

    /// The refusal of an overlap must let through ranges that only touch. Each call reads all 17 bytes of input, and
    /// fills an output buffer of 24.
    [<TestCase("s->NextOut = input + 17; s->AvailOut = 24; return Inflate(s, 0) == 1 && input[17] == 'h' ? 0 : 2;")>]
    [<TestCase("for (int i = 16; i >= 0; i--) input[24 + i] = input[i]; s->NextIn = input + 24; s->NextOut = input; s->AvailOut = 24; return Inflate(s, 0) == 1 && input[23] == '\\n' ? 0 : 2;")>]
    // The same of the stream, which is after the output and then before it.
    [<TestCase("byte* p = (byte*)NativeMemory.Alloc(64); Stream* t = (Stream*)(p + 24); *t = *s; t->NextOut = p; t->AvailOut = 24; return Inflate(t, 0) == 1 && p[23] == '\\n' && t->AvailOut == 0 ? 0 : 2;")>]
    [<TestCase("byte* p = (byte*)NativeMemory.Alloc(64); Stream* t = (Stream*)p; *t = *s; t->NextOut = p + 40; t->AvailOut = 24; return Inflate(t, 0) == 1 && p[40] == 'h' && t->AvailOut == 0 ? 0 : 2;")>]
    [<TestCase("Store(s); s->NextOut = input + 17; return Deflate(s, 4) == 1 && s->AvailOut == 42 ? 0 : 2;")>]
    [<TestCase("Store(s); s->AvailIn = 10; s->NextIn = input + 15; s->NextOut = input; s->AvailOut = 24; return Deflate(s, 4) == 1 && s->NextOut == input + 15 ? 0 : 2;")>]
    let ``output beside the input or the stream is not refused`` (body : string) : unit =
        match run body |> ExpectRun.ended with
        | RunOutcome.NormalExit (state, _, _) -> state.LatchedExitCode |> shouldEqual 0
        | other -> failwith $"expected a normal exit, got %O{other}"
