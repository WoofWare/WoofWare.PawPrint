namespace WoofWare.PawPrint.Test.ImpureGuests

open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `PipeReaderLeavesDuringWrite.cs`.
[<ImpureGuests>]
module PipeReaderLeavesDuringWrite =

    /// Build one registration of `PipeReaderLeavesDuringWrite.cs` under
    /// `platform`, whose exit code is the flavour's answer to the reader of a
    /// pipe leaving while a write into it sleeps with part of it in: 0 for the
    /// count on Linux, 100 for EPIPE on Darwin (`pipe-blocking.c` section E).
    /// The assertion here is that the SIGPIPE it raised was not left pending,
    /// the runtime ignoring it, and that no task is left asleep.
    let private pipeReaderLeavesCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "PipeReaderLeavesDuringWrite.cs"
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
                    |> Map.forall (fun thread _ ->
                        (UnixThreadState.parkedIn (EmulatedKernel.taskOf thread state.Kernel.Tasks)).IsNone
                    )
                    |> shouldEqual true
                )
        }

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (pipeReaderLeavesCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (pipeReaderLeavesCase SimulatedUnixPlatform.macOsArm64)
        ]
