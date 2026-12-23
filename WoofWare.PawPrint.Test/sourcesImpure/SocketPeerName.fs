namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketPeerName.cs`.
[<ImpureGuests>]
module SocketPeerName =

    /// `SocketPeerName.cs` under `platform`: `getpeername(2)` through the
    /// managed `RemoteEndPoint` and by hand, which exits 0 for Linux's ENOTCONN
    /// on a refused socket and 100 for Darwin's EINVAL
    /// (`https://github.com/Smaug123/WoofWare.PosixKernel/blob/a31630834a56ee717dede659a307c979fe83728e/docs/probes/getpeername/getpeername.c`).
    let private socketPeerNameCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "SocketPeerName.cs"
            ExpectedReturnCode =
                match SimulatedUnixPlatform.flavour platform with
                | SimulatedUnixFlavour.Linux -> 0
                | SimulatedUnixFlavour.Darwin -> 100
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (socketPeerNameCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (socketPeerNameCase SimulatedUnixPlatform.macOsArm64)
        ]
