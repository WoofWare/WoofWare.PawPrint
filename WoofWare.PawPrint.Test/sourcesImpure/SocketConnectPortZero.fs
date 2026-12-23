namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketConnectPortZero.cs`.
[<ImpureGuests>]
module SocketConnectPortZero =

    /// `SocketConnectPortZero.cs` under `platform`: a managed `Socket.Connect`
    /// to port 0, which exits 0 for Linux's ECONNREFUSED and 100 for Darwin's
    /// EADDRNOTAVAIL (`sockaddr-connect-ladder.c`, section Z).
    let private socketConnectPortZeroCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "SocketConnectPortZero.cs"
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
            ImpureRegistration.runs (socketConnectPortZeroCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (socketConnectPortZeroCase SimulatedUnixPlatform.macOsArm64)
        ]
