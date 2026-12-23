namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketAbortiveClose.cs`.
[<ImpureGuests>]
module SocketAbortiveClose =

    /// `SocketAbortiveClose.cs` under `platform`: a client's close lingering
    /// for no time, by `LingerState` {1, 0} and by `Close(0)`, resets the
    /// connection: the server reads what was sent, then `ConnectionReset`, then
    /// end of file, and the client's endpoint binds at once. Compared against
    /// the real runtime on a host of the same flavour.
    let private socketAbortiveCloseCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "SocketAbortiveClose.cs"
            ExpectedReturnCode = 0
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
            ImpureRegistration.runs (socketAbortiveCloseCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (socketAbortiveCloseCase SimulatedUnixPlatform.macOsArm64)
        ]
