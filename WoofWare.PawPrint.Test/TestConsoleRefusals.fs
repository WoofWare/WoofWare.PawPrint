namespace WoofWare.PawPrint.Test

open System
open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// What the shim's logging, formatting and terminal functions refuse. What they answer is in `sourcesImpure`'s
/// `ConsoleOutputShim.cs` and `ConsoleTerminalShim.cs`.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestConsoleRefusals =

    let private source (call : string) : string =
        $$"""
using System;
using System.Runtime.InteropServices;

public unsafe class Program
{
    [DllImport("libSystem.Native")] static extern void SystemNative_Log(byte* buffer, int length);
    [DllImport("libSystem.Native")] static extern void SystemNative_LogError(byte* buffer, int length);
    [DllImport("libSystem.Native")] static extern int SystemNative_SNPrintF_1I(byte* str, int size, byte* format, int argument);
    [DllImport("libSystem.Native")] static extern int SystemNative_SNPrintF_1S(byte* str, int size, byte* format, byte* argument);
    [DllImport("libSystem.Native")] static extern void SystemNative_GetControlCharacters(int* names, byte* values, int length, byte* disabled);
    [DllImport("libSystem.Native")] static extern int SystemNative_Close(IntPtr fd);
    [DllImport("libSystem.Native")] static extern IntPtr SystemNative_Dup(IntPtr fd);
    [DllImport("libSystem.Native")] static extern int SystemNative_Pipe(int* fds, int flags);
    [DllImport("libSystem.Native")] static extern int SystemNative_Socket(int family, int type, int protocol, IntPtr* socket);

    // Standard output becomes another descriptor for `source`: 1 is then the lowest number free.
    static void Redirect(IntPtr source)
    {
        if (SystemNative_Close(1) != 0 || SystemNative_Dup(source) != 1) throw new Exception("stdout");
    }

    static void LogToPipe(int length)
    {
        int* pipe = stackalloc int[2];
        if (SystemNative_Pipe(pipe, 0) != 0) throw new Exception("pipe");
        Redirect(pipe[1]);
        fixed (byte* bytes = new byte[length]) SystemNative_Log(bytes, length);
    }

    static void LogToSocket()
    {
        IntPtr socket;
        if (SystemNative_Socket(2, 2, 17, &socket) != 0) throw new Exception("socket");
        Redirect(socket);
        byte one = 1;
        SystemNative_Log(&one, 1);
    }

    public static int Main(string[] args)
    {
        byte* buffer = stackalloc byte[8];
        fixed (byte* format = "%d %d\0"u8, text = "%s\0"u8)
        {
            {{call}};
        }
        return 0;
    }
}
"""

    let private refusalOf (platform : SimulatedUnixPlatform) (call : string) : string =
        let name = "ConsoleRefusal.cs"
        let image = Roslyn.compile [ source call ]

        let _messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", name ]

        use _loggerFactoryResource = loggerFactory
        use peImage = new MemoryStream (image)

        let assemblies =
            FrameworkUnderTest.assembliesFor (GuestFramework.PinnedPackOf platform) GuestApplication.InMemory

        let host =
            { HostConfig.Default assemblies with
                Guest =
                    { GuestConfig.Default assemblies with
                        Kernel =
                            { KernelConfig.Default with
                                UnixPlatform = platform
                            }
                    }
            }

        let refusal =
            Assert.Throws<GuestFailureException> (fun () ->
                BoundedRun.runWith loggerFactory BoundedRun.defaultMaxSteps name (Some name) peImage host
                |> ExpectRun.ended
                |> ignore<RunOutcome>
            )

        refusal.Message

    [<Test>]
    let ``a negative length is refused`` () : unit =
        refusalOf SimulatedUnixPlatform.linuxX64 "SystemNative_LogError(buffer, -1)"
        |> shouldContainText "SystemNative_LogError: the length is -1"

    [<Test>]
    let ``a failure whose bytes Darwin's C library would keep is refused`` () : unit =
        refusalOf SimulatedUnixPlatform.macOsArm64 "SystemNative_Close(1); SystemNative_Log(buffer, 1)"
        |> shouldContainText "SystemNative_Log: fd 1: the write failed with EBADF"

    // Each is a place where the C library's own buffer and lock would show.
    [<TestCase("LogToPipe(70000)", "SystemNative_Log: fd 1 has no room for all 70000 bytes")>]
    [<TestCase("LogToPipe(4097)", "SystemNative_Log: fd 1 is a pipe, and the C library may write 4097 bytes in pieces")>]
    [<TestCase("LogToSocket()", "SystemNative_Log: fd 1 is a socket")>]
    [<TestCase("SystemNative_Log(null, 1)", "`buffer` is ")>]
    [<TestCase("SystemNative_Close(1); SystemNative_Log(buffer, 9)", "SystemNative_Log")>]
    let ``what the C library's stream would do for itself is refused`` (call : string, expected : string) : unit =
        refusalOf SimulatedUnixPlatform.linuxX64 call |> shouldContainText expected

    [<TestCase("SystemNative_SNPrintF_1I(buffer, 8, format, 1)", "\"%d %d\": it has a second conversion")>]
    [<TestCase("SystemNative_SNPrintF_1I(buffer, 8, text, 1)", "\"%s\": it converts a string")>]
    [<TestCase("SystemNative_SNPrintF_1S(buffer, 8, text, null)", "`str` is ")>]
    [<TestCase("SystemNative_SNPrintF_1S(null, 8, text, text)", "`string` is ")>]
    [<TestCase("SystemNative_SNPrintF_1S(buffer, 8, text, buffer)", "overlap the 1 read from `str`")>]
    [<TestCase("SystemNative_SNPrintF_1I(buffer, 8, buffer, 1)", "overlap the 1 read from `format`")>]
    let ``a format or a pointer that C leaves undefined is refused`` (call : string, expected : string) : unit =
        refusalOf SimulatedUnixPlatform.linuxX64 call |> shouldContainText expected

    [<TestCase(-1, "controlCharacterLength is -1")>]
    [<TestCase(9, "would write 9 bytes")>]
    [<TestCase(Int32.MaxValue, "would write 2147483647 bytes")>]
    let ``more control characters than their array holds are refused`` (length : int, expected : string) : unit =
        refusalOf SimulatedUnixPlatform.linuxX64 $"SystemNative_GetControlCharacters(null, buffer, %d{length}, buffer)"
        |> shouldContainText expected
