namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// `SystemNative_LChflags` and `SystemNative_FChflags` on Darwin, whose `lchflags` and `fchflags`
/// the emulated kernel does not provide. Linux's answers are in `sourcesImpure/ChflagsLinuxRaw.cs`.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestChflagsRefusals =

    let private source (call : string) : string =
        $$"""
using System;
using System.Runtime.InteropServices;

public unsafe class Program
{
    [DllImport("libSystem.Native")] static extern int SystemNative_LChflags(byte* path, uint flags);
    [DllImport("libSystem.Native")] static extern int SystemNative_FChflags(IntPtr fd, uint flags);

    public static int Main(string[] args)
    {
        byte* path = stackalloc byte[2];
        path[0] = (byte)'f';
        path[1] = 0;
        return {{call}};
    }
}
"""

    let private refusalOf (platform : SimulatedUnixPlatform) (call : string) : string =
        let name = "ChflagsRefusal.cs"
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

    [<TestCase("SystemNative_LChflags(path, 0)", "SystemNative_LChflags: the emulated kernel provides no lchflags(2)")>]
    [<TestCase("SystemNative_FChflags((IntPtr)0, 0)",
               "SystemNative_FChflags: the emulated kernel provides no fchflags(2)")>]
    let ``Darwin's calls are refused`` (call : string, expected : string) : unit =
        refusalOf SimulatedUnixPlatform.macOsArm64 call |> shouldContainText expected
