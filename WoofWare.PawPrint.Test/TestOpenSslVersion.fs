namespace WoofWare.PawPrint.Test

open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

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

        let terminalState =
            LinuxCoreLibFlavour.runOnLinuxFrameworkWith
                (fun kernel ->
                    { kernel with
                        OpenSslVersion = version
                    }
                )
                "OpenSslVersion.cs"
                (FrameworkUnderTest.requireLinuxFrameworkDirectory ())
                (source.Replace ("NUMBER", number))

        terminalState.LatchedExitCode |> shouldEqual 0
