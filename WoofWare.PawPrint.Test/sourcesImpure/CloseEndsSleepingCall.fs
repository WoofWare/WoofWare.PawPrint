namespace WoofWare.PawPrint.Test.ImpureGuests

open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `CloseEndsSleepingAccept.cs` and `CloseEndsSleepingPipeTransfer.cs`.
[<ImpureGuests>]
module CloseEndsSleepingCall =

    /// Build one registration of a guest in which one thread closes the only
    /// descriptor another's blocking call was made through, under `platform`:
    /// `CloseEndsSleepingAccept.cs` or `CloseEndsSleepingPipeTransfer.cs`. Each
    /// exits 0 for Linux's answer, the call sleeping on, and 100 for Darwin's,
    /// the call ended at the close (`close-ends-call.c`). The assertion here is
    /// that no task is left asleep and no signal pending, every SIGPIPE raised
    /// having been ignored by the runtime.
    let private closeEndsCallCase (fileName : string) (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = fileName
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
            AssertTerminalState =
                Some (fun state ->
                    SignalState.pending state.Kernel.Signals |> shouldEqual []

                    state.Kernel.Tasks
                    |> Map.forall (fun _ task -> (UnixThreadState.park task).IsNone)
                    |> shouldEqual true
                )
        }

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (closeEndsCallCase "CloseEndsSleepingAccept.cs" SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (closeEndsCallCase "CloseEndsSleepingAccept.cs" SimulatedUnixPlatform.macOsArm64)
            ImpureRegistration.runs (
                closeEndsCallCase "CloseEndsSleepingPipeTransfer.cs" SimulatedUnixPlatform.linuxX64
            )
            ImpureRegistration.runs (
                closeEndsCallCase "CloseEndsSleepingPipeTransfer.cs" SimulatedUnixPlatform.macOsArm64
            )
        ]
