namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketShutdown.cs`.
[<ImpureGuests>]
module SocketShutdown =

    /// `SocketShutdown.cs` under `platform`: `Socket.Shutdown`, reaching
    /// `SystemNative_Shutdown`, on loopback connections, and the shim's own
    /// screen of the `SocketShutdown` value. Compared against the real runtime
    /// on a host of the same flavour: it asserts only what both flavours'
    /// runtimes agree on (end of file after the peer's FIN or the end's own
    /// shut receive side, `SocketError.Shutdown` from a send after the end's
    /// own, and no exception from a shutdown Darwin answers ENOTCONN to).
    let private socketShutdownCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "SocketShutdown.cs"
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
            ImpureRegistration.runs (socketShutdownCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (socketShutdownCase SimulatedUnixPlatform.macOsArm64)
        ]
