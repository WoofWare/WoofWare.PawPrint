namespace WoofWare.PawPrint.Test.ImpureGuests

open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketUnconnectedTransfer.cs`.
[<ImpureGuests>]
module SocketUnconnectedTransfer =

    /// `SocketUnconnectedTransfer.cs` under `platform`: 0 for Linux's answers
    /// and 100 for Darwin's. Compared against the real runtime on a host of the
    /// same flavour, since the guest asserts nothing but errnos.
    let private socketUnconnectedTransferCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "SocketUnconnectedTransfer.cs"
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
            // Linux's TCP writes raised SIGPIPE, which the runtime's startup
            // ignores, so none is left pending.
            AssertTerminalState = Some (fun state -> SignalState.pending state.Kernel.Signals |> shouldEqual [])
        }

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (socketUnconnectedTransferCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (socketUnconnectedTransferCase SimulatedUnixPlatform.macOsArm64)
        ]
