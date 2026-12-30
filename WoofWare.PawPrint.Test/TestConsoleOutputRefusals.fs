namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// What `SystemNative_Log`, `SystemNative_LogError` and the `SystemNative_SNPrintF` functions refuse. What
/// they answer is in `sourcesImpure`'s `ConsoleOutputShim.cs`.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestConsoleOutputRefusals =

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
    [DllImport("libSystem.Native")] static extern int SystemNative_Close(IntPtr fd);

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
        let name = "ConsoleOutputRefusal.cs"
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

    [<TestCase("SystemNative_SNPrintF_1I(buffer, 8, format, 1)", "\"%d %d\": it has a second conversion")>]
    [<TestCase("SystemNative_SNPrintF_1I(buffer, 8, text, 1)", "\"%s\": it converts a string")>]
    [<TestCase("SystemNative_SNPrintF_1S(buffer, 8, text, null)", "`str` is ")>]
    [<TestCase("SystemNative_SNPrintF_1S(null, 8, text, text)", "`string` is ")>]
    let ``a format or a pointer that C leaves undefined is refused`` (call : string, expected : string) : unit =
        refusalOf SimulatedUnixPlatform.linuxX64 call |> shouldContainText expected
