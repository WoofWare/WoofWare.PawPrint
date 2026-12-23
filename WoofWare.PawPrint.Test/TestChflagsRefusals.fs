namespace WoofWare.PawPrint.Test

open System.Collections.Immutable
open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// What the emulated kernel refuses of Darwin's `lchflags` and `fchflags`, each named by the call that
/// reached it. What the calls answer is in `sourcesImpure`'s `ChflagsDarwin.cs` and `ChflagsLinuxRaw.cs`.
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
    [DllImport("libSystem.Native")] static extern IntPtr SystemNative_Open(byte* path, int flags, int mode);

    public static int Main(string[] args)
    {
        byte* path = stackalloc byte[2];
        path[0] = (byte)'f';
        path[1] = 0;
        IntPtr fd = SystemNative_Open(path, 0, 0);
        return {{call}};
    }
}
"""

    /// The refusal of `call`, made by `user` of a file `f` which that user owns.
    let private refusalOf (user : uint32) (call : string) : string =
        let platform = SimulatedUnixPlatform.macOsArm64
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
                                UserId = Some user
                                FileSystem =
                                    Map.ofList
                                        [
                                            DirectoryEntryName.parseOrFail "test seed" "f",
                                            SeedEntry.file (ImmutableArray.CreateRange "hello"B)
                                        ]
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

    // 1 is UF_NODUMP.
    [<TestCase("SystemNative_LChflags(path, 1)", "SystemNative_LChflags: ")>]
    [<TestCase("SystemNative_FChflags(fd, 1)", "SystemNative_FChflags: fd ")>]
    let ``a flag other than UF_HIDDEN is refused`` (call : string, prefix : string) : unit =
        let refusal = refusalOf 1000u call
        refusal |> shouldContainText prefix
        refusal |> shouldContainText "hold flags other than UF_HIDDEN"

    [<TestCase "SystemNative_LChflags(path, 0x8000)">]
    [<TestCase "SystemNative_FChflags(fd, 0x8000)">]
    let ``a privileged caller is refused, and told to be another`` (call : string) : unit =
        refusalOf 0u call
        |> shouldContainText "Configure a user other than root (KernelConfig.UserId)"
