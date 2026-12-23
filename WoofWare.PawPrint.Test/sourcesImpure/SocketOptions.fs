namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketOptions.cs`.
[<ImpureGuests>]
module SocketOptions =

    /// `SocketOptions.cs` under `platform`: TCP_NODELAY, IPV6_V6ONLY and
    /// SO_LINGER through the managed `Socket` API, which exits 0 for Linux's
    /// answers where the flavours disagree and 100 for Darwin's
    /// (`https://github.com/Smaug123/WoofWare.PosixKernel/tree/a31630834a56ee717dede659a307c979fe83728e/docs/probes/sockopt-options`).
    let private socketOptionsCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "SocketOptions.cs"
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
            ImpureRegistration.runs (socketOptionsCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (socketOptionsCase SimulatedUnixPlatform.macOsArm64)
        ]
