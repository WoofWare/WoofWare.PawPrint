namespace WoofWare.PawPrint.Test.ImpureGuests

open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `LibcKillDarwin.cs`.
[<ImpureGuests>]
module LibcKillDarwin =

    let registrations () : ImpureRegistration list =
        [
            // libc's kill(2) to the process itself under the Darwin
            // flavour, on numbers that would end the run under Linux's
            // numbering: the handler must read the signal under the
            // configured platform's.
            ImpureRegistration.runs
                { ImpureCase.make "LibcKillDarwin.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        }
                    AssertTerminalState =
                        Some (fun state ->
                            // Discarded when they were sent, not left for a
                            // handler to be registered for.
                            SignalState.pending state.Kernel.Signals |> shouldEqual []
                        )
                }
        ]
