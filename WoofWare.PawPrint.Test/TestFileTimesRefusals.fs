namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// The calls that set a file's times and which PawPrint refuses: `SystemNative_FUTimens` on
/// Darwin, whose `futimens` the emulated kernel does not provide; either entry point given a
/// `times` it would fault reading; and `SystemNative_UTimensat` on Linux given a null path, which
/// glibc's versions answer differently. The calls PawPrint answers are in
/// `sourcesPure/FileTimesSeeded.cs` and in the `sourcesImpure` guests named for each flavour.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestFileTimesRefusals =

    let private source (call : string) : string =
        $$"""
using System;
using System.Runtime.InteropServices;

public unsafe class Program
{
    struct TimeSpec
    {
        public long TvSec;
        public long TvNsec;
    }

    [DllImport("libSystem.Native")] static extern int SystemNative_UTimensat(byte* path, TimeSpec* times);
    [DllImport("libSystem.Native")] static extern int SystemNative_FUTimens(IntPtr fd, TimeSpec* times);

    public static int Main(string[] args)
    {
        byte* path = stackalloc byte[2];
        path[0] = (byte)'f';
        path[1] = 0;
        TimeSpec* times = stackalloc TimeSpec[2];
        times[0] = default;
        times[1] = default;
        return {{call}};
    }
}
"""

    let private refusalOf (platform : SimulatedUnixPlatform) (call : string) : string =
        let name = "FileTimesRefusal.cs"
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
    let ``Darwin's futimens is refused`` () : unit =
        refusalOf SimulatedUnixPlatform.macOsArm64 "SystemNative_FUTimens((IntPtr)0, times)"
        |> shouldContainText "SystemNative_FUTimens: fd 0: the emulated kernel provides no futimens(2) for Darwin"

    [<Test>]
    let ``a null path is refused on Linux`` () : unit =
        refusalOf SimulatedUnixPlatform.linuxX64 "SystemNative_UTimensat(null, times)"
        |> shouldContainText "SystemNative_UTimensat: `path` is null"

    [<TestCase "SystemNative_UTimensat(path, null)">]
    [<TestCase "SystemNative_FUTimens((IntPtr)0, null)">]
    let ``times the shim would fault reading are refused`` (call : string) : unit =
        refusalOf SimulatedUnixPlatform.linuxX64 call
        |> shouldContainText "`times` is RawAddress 0UL, which names no storage"
