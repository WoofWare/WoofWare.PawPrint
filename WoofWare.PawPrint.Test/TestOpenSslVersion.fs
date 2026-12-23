namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// The OpenSSL a run is configured with, as a guest on the Linux CoreLib sees it.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestOpenSslVersion =

    /// `SafeEvpPKeyHandle.OpenSslVersion` as real .NET reports it with each version installed.
    let private measured : TestCaseData list =
        [
            OpenSslVersion.V1_1_1w, "0x1010117f"
            OpenSslVersion.V3_0_2, "0x30000020"
            OpenSslVersion.V3_0_22, "0x30000160"
            OpenSslVersion.V3_5_10, "0x305000a0"
            OpenSslVersion.V3_6_5, "0x30600050"
        ]
        |> List.map (fun (version, number) -> TestCaseData (version, number))

    [<TestCaseSource(nameof measured)>]
    let ``a guest reads the configured version`` (version : OpenSslVersion, number : string) : unit =
        let source =
            """
using System.Security.Cryptography;

public class Program
{
    public static int Main(string[] args) => SafeEvpPKeyHandle.OpenSslVersion == NUMBER ? 0 : 1;
}
"""

        let image = Roslyn.compile [ source.Replace ("NUMBER", number) ]
        let _, loggerFactory = LoggerFactory.makeTest ()
        use _loggerFactoryResource = loggerFactory
        use peImage = new MemoryStream (image)

        let host =
            FrameworkUnderTest.requireLinuxFrameworkDirectory ()
            |> LinuxCoreLibFlavour.runtimeDirsPreferringLinux
            |> HostConfig.Default

        let host =
            { host with
                Guest =
                    { host.Guest with
                        Kernel =
                            { host.Guest.Kernel with
                                OpenSslVersion = version
                            }
                    }
            }

        match ExpectRun.ended (Program.run loggerFactory (Some "OpenSslVersion.cs") peImage host) with
        | RunOutcome.NormalExit (terminalState, _, _) -> terminalState.LatchedExitCode |> shouldEqual 0
        | other -> failwith $"Expected the guest to exit normally, got %O{other}"
