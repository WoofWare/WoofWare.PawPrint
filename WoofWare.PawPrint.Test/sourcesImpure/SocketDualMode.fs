namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketDualMode.cs`.
[<ImpureGuests>]
module SocketDualMode =

    /// `SocketDualMode.cs` under `platform`: a dual-mode IPv6 socket talking
    /// to an IPv4 listener through the managed `Socket` API, which exits 0 for
    /// Linux's answers where the flavours disagree and 100 for Darwin's
    /// (`https://github.com/Smaug123/WoofWare.PosixKernel/tree/a31630834a56ee717dede659a307c979fe83728e/docs/probes/dual-mode`).
    let private socketDualModeCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "SocketDualMode.cs"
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
            ImpureRegistration.runs (socketDualModeCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (socketDualModeCase SimulatedUnixPlatform.macOsArm64)
        ]
