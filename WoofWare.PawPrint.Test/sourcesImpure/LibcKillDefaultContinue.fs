namespace WoofWare.PawPrint.Test.ImpureGuests

open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `LibcKillDefaultContinueDarwin.cs` and `LibcKillDefaultContinueLinux.cs`.
[<ImpureGuests>]
module LibcKillDefaultContinue =

    let registrations () : ImpureRegistration list =
        [
            // libc's kill(2) sending SIGCONT, at its default, to the
            // process itself under the Linux flavour, and raise(3) raising
            // it at the main thread while that blocks it, which then
            // unblocks it: the process is not stopped, so the signal is
            // consumed as it is taken, and the process carries on to its
            // own exit code.
            ImpureRegistration.runs
                { ImpureCase.make "LibcKillDefaultContinueLinux.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
                    ExpectedReturnCode = 42
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.linuxX64
                        }
                    AssertTerminalState =
                        Some (fun state ->
                            SignalState.pending state.Kernel.Signals |> shouldEqual []

                            SignalState.maskOf state.Kernel.Leader state.Kernel.Signals
                            |> shouldEqual SignalMask.empty
                        )
                }
            // The Darwin column of the same, where SIGCONT is 19, which
            // is SIGSTOP under Linux's numbering.
            ImpureRegistration.runs
                { ImpureCase.make "LibcKillDefaultContinueDarwin.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
                    ExpectedReturnCode = 42
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        }
                    AssertTerminalState =
                        Some (fun state ->
                            SignalState.pending state.Kernel.Signals |> shouldEqual []

                            SignalState.maskOf state.Kernel.Leader state.Kernel.Signals
                            |> shouldEqual SignalMask.empty
                        )
                }
        ]
