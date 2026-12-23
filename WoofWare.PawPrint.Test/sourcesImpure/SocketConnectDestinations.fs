namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketConnectDestinations.cs`.
[<ImpureGuests>]
module SocketConnectDestinations =

    /// `SocketConnectDestinations.cs` under `platform`: managed connects to the
    /// wildcard and to port 0 on a datagram socket and to a multicast group on
    /// a stream socket, which exit 0 for Linux's answers and 100 for Darwin's
    /// (`sockaddr-dgram-connect.c`, section D).
    let private socketConnectDestinationsCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "SocketConnectDestinations.cs"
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
            ImpureRegistration.runs (socketConnectDestinationsCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (socketConnectDestinationsCase SimulatedUnixPlatform.macOsArm64)
        ]
