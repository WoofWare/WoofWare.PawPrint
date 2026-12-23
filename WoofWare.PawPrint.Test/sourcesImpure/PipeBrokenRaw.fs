namespace WoofWare.PawPrint.Test.ImpureGuests

open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `PipeBrokenRaw.cs`.
[<ImpureGuests>]
module PipeBrokenRaw =

    /// Build one registration of `PipeBrokenRaw.cs` under `platform`, whose
    /// exit code is the flavour's answer to a zero-length write with no reader:
    /// 0 on Linux, 100 (EPIPE) on Darwin. The assertion here is that none of
    /// the SIGPIPEs its writes raised was left pending, the runtime ignoring
    /// it, and that the pipe was freed.
    let private pipeBrokenRawCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "PipeBrokenRaw.cs"
            ExpectedReturnCode =
                match SimulatedUnixPlatform.flavour platform with
                | SimulatedUnixFlavour.Linux -> 0
                | SimulatedUnixFlavour.Darwin -> 100
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.Never
            ExpectsUnhandledException = false
            AssertTerminalState =
                Some (fun state ->
                    SignalState.pending state.Kernel.Signals |> shouldEqual []

                    (UnixSystem.pipes state.Kernel.System)
                    |> Map.forall (fun _ pipe ->
                        match pipe.Origin with
                        | PipeOrigin.Launched _ -> true
                        | PipeOrigin.Made _ -> false
                    )
                    |> shouldEqual true
                )
        }

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (pipeBrokenRawCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (pipeBrokenRawCase SimulatedUnixPlatform.macOsArm64)
        ]
