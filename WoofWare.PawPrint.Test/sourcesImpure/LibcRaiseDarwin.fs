namespace WoofWare.PawPrint.Test.ImpureGuests

open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `LibcRaiseDarwin.cs`.
[<ImpureGuests>]
module LibcRaiseDarwin =

    let registrations () : ImpureRegistration list =
        [
            // libc's raise(3) under the Darwin flavour, from the main
            // thread and another, on numbers that would end the run under
            // Linux's numbering: the handler must read the signal under
            // the configured platform's.
            ImpureRegistration.runs
                { ImpureCase.make "LibcRaiseDarwin.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        }
                    AssertTerminalState =
                        Some (fun state ->
                            // Discarded when they were raised.
                            SignalState.pending state.Kernel.Signals |> shouldEqual []
                        )
                }
        ]
