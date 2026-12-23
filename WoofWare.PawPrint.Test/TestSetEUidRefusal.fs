namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// `SystemNative_SetEUid` on Darwin, whose `seteuid` the emulated kernel does not model. What it
/// answers on Linux is in `sourcesImpure`'s `SetEffectiveUserId.cs`.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestSetEUidRefusal =

    let private source : string =
        """
using System.Runtime.InteropServices;

public class Program
{
    [DllImport("libSystem.Native")] static extern int SystemNative_SetEUid(uint euid);
    public static int Main(string[] args) => SystemNative_SetEUid(501);
}
"""

    [<Test>]
    let ``Darwin's seteuid is refused by name`` () : unit =
        let platform = SimulatedUnixPlatform.macOsArm64
        let name = "SetEUidRefusal.cs"
        let image = Roslyn.compile [ source ]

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

        refusal.Message |> shouldContainText "SystemNative_SetEUid: "
        refusal.Message |> shouldContainText "does not model Darwin's seteuid(2)"
