namespace WoofWare.PawPrint.Test

open System
open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// What the shim's terminal functions refuse. What they answer is in `sourcesImpure`'s
/// `ConsoleTerminalShim.cs`.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestConsoleTerminalRefusals =

    let private source (call : string) : string =
        $$"""
using System;
using System.Runtime.InteropServices;

public unsafe class Program
{
    [DllImport("libSystem.Native")] static extern void SystemNative_GetControlCharacters(int* names, byte* values, int length, byte* disabled);

    public static int Main(string[] args)
    {
        byte* buffer = stackalloc byte[8];
        {{call}};
        return 0;
    }
}
"""

    let private refusalOf (call : string) : string =
        let platform = SimulatedUnixPlatform.linuxX64
        let name = "ConsoleTerminalRefusal.cs"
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

    [<TestCase(-1, "controlCharacterLength is -1")>]
    [<TestCase(9, "would write 9 bytes")>]
    [<TestCase(Int32.MaxValue, "would write 2147483647 bytes")>]
    let ``more control characters than their array holds are refused`` (length : int, expected : string) : unit =
        refusalOf $"SystemNative_GetControlCharacters(null, buffer, %d{length}, buffer)"
        |> shouldContainText expected
