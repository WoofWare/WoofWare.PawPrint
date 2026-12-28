namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// The lists and pointers that `SystemNative_Select` refuses on Darwin, where the shim would read or write
/// outside the storage it was given. What the calls answer is in `sourcesImpure`'s `SocketSelect.cs`.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestSelectRefusals =

    let private source (call : string) : string =
        $$"""
using System.Runtime.InteropServices;

public unsafe class Program
{
    [DllImport("libSystem.Native")]
    static extern int SystemNative_Select(int* readFds, int readFdsCount, int* writeFds, int writeFdsCount, int* errorFds, int errorFdsCount, int microseconds, int maxFd, int* triggered);

    public static int Main(string[] args)
    {
        int fd = 1;
        int negative = -1;
        int triggered = 0;
        return {{call}};
    }
}
"""

    let private refusalOf (call : string) : string =
        let platform = SimulatedUnixPlatform.macOsArm64
        let name = "SelectRefusal.cs"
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

    // The kernel reads no set in the first two: it answers EINVAL to a negative `nfds`, and sleeps for one of 0.
    [<TestCase("&fd, 1, null, 0, null, 0, 0, -2", "readFds[0] is 1")>]
    [<TestCase("null, 0, &fd, 1, null, 0, 1000, -1", "writeFds[0] is 1")>]
    [<TestCase("null, 0, null, 0, &fd, 1, 0, 0", "errorFds[0] is 1")>]
    [<TestCase("&negative, 1, null, 0, null, 0, 0, 1", "readFds[0] is -1")>]
    let ``a descriptor outside the set is refused, whatever the call would answer``
        (arguments : string, named : string)
        =
        let refusal = refusalOf $"SystemNative_Select(%s{arguments}, &triggered)"
        refusal |> shouldContainText named
        refusal |> shouldContainText "which is not between 0 and maxFd"

    [<TestCase("null, 1, null, 0, null, 0, 0, -2, &triggered", "readFds")>]
    [<TestCase("&fd, 1, null, 0, null, 0, 0, 1, null", "triggered")>]
    let ``a null pointer that the shim would follow is refused`` (arguments : string, named : string) : unit =
        let refusal = refusalOf $"SystemNative_Select(%s{arguments})"
        refusal |> shouldContainText $"SystemNative_Select: `%s{named}` is "
        refusal |> shouldContainText "names no storage"
