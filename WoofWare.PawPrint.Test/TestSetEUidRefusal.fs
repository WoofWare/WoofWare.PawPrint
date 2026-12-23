namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// What `SystemNative_SetEUid` refuses, each named by the ID asked for. What it answers is in
/// `sourcesImpure`'s `SetEffectiveUserId.cs`.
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

    /// The refusal of a guest's request to be user 501, on the kernel `config`.
    let private refusalOn (config : KernelConfig) : string =
        let platform = config.UnixPlatform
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
                        Kernel = config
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
    let ``Darwin's seteuid is refused, since the kernel does not model it`` () : unit =
        let refusal =
            refusalOn
                { KernelConfig.Default with
                    UnixPlatform = SimulatedUnixPlatform.macOsArm64
                }

        refusal |> shouldContainText "SystemNative_SetEUid: "
        refusal |> shouldContainText "effective user ID 501"
        refusal |> shouldContainText "does not model Darwin's seteuid(2)"

    [<Test>]
    let ``a Linux process that writes core dumps is refused another user`` () : unit =
        let refusal =
            refusalOn
                { KernelConfig.Default with
                    UnixPlatform = SimulatedUnixPlatform.linuxX64
                    UserId = Some 0u
                    CoreDumps = CoreDumps.Written
                }

        refusal |> shouldContainText "SystemNative_SetEUid: effective user ID 501"
        refusal |> shouldContainText "suid_dumpable"
