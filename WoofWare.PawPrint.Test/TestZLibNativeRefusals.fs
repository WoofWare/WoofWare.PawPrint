namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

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

        let name = "ZLibNativeRefusal.cs"
        BoundedRun.runWith loggerFactory BoundedRun.defaultMaxSteps name (Some name) peImage host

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
    let ``a call is refused`` (body : string, expected : string) : unit =
        let exc =
            Assert.Throws<GuestFailureException> (fun () -> run body |> ignore<RunEnd>)

        exc.Message |> shouldContainText expected

    /// `AvailOut` may promise more room than there is, if the stream does not need it.
    [<Test>]
    let ``output that fits is not refused, whatever room was promised`` () : unit =
        let body =
            "byte* p = (byte*)NativeMemory.Alloc(24); s->NextOut = p; s->AvailOut = uint.MaxValue; return Inflate(s, 0) == 1 && p[23] == '\\n' && s->AvailOut == uint.MaxValue - 24 ? 0 : 2;"

        match run body |> ExpectRun.ended with
        | RunOutcome.NormalExit (state, _, _) -> state.LatchedExitCode |> shouldEqual 0
        | other -> failwith $"expected a normal exit, got %O{other}"

    /// The refusal of an overlap must let through ranges that only touch. Each call reads all 17 bytes of input, and
    /// fills an output buffer of 24.
    [<TestCase("s->NextOut = input + 17; s->AvailOut = 24; return Inflate(s, 0) == 1 && input[17] == 'h' ? 0 : 2;")>]
    [<TestCase("for (int i = 16; i >= 0; i--) input[24 + i] = input[i]; s->NextIn = input + 24; s->NextOut = input; s->AvailOut = 24; return Inflate(s, 0) == 1 && input[23] == '\\n' ? 0 : 2;")>]
    // The same of the stream, which is after the output and then before it.
    [<TestCase("byte* p = (byte*)NativeMemory.Alloc(64); Stream* t = (Stream*)(p + 24); *t = *s; t->NextOut = p; t->AvailOut = 24; return Inflate(t, 0) == 1 && p[23] == '\\n' && t->AvailOut == 0 ? 0 : 2;")>]
    [<TestCase("byte* p = (byte*)NativeMemory.Alloc(64); Stream* t = (Stream*)p; *t = *s; t->NextOut = p + 40; t->AvailOut = 24; return Inflate(t, 0) == 1 && p[40] == 'h' && t->AvailOut == 0 ? 0 : 2;")>]
    let ``output beside the input or the stream is not refused`` (body : string) : unit =
        match run body |> ExpectRun.ended with
        | RunOutcome.NormalExit (state, _, _) -> state.LatchedExitCode |> shouldEqual 0
        | other -> failwith $"expected a normal exit, got %O{other}"
