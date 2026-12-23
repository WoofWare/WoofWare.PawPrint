namespace WoofWare.PawPrint.Test.ImpureGuests

open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `LibcSigsuspendDarwin.cs` and `LibcSigsuspendLinux.cs`.
[<ImpureGuests>]
module LibcSigsuspend =

    let registrations () : ImpureRegistration list =
        [
            // libc's sigsuspend and pause under the Linux flavour: a
            // SIGTERM pending as sigsuspend is called, one sent during it,
            // and one ending a pause. Each call fails with EINTR once the
            // handler has run, and the mask is then what it was before.
            ImpureRegistration.runs
                { ImpureCase.make "LibcSigsuspendLinux.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.linuxX64
                        }
                    AssertTerminalState =
                        Some (fun state ->
                            SignalState.pending state.Kernel.Signals |> shouldEqual []

                            SignalState.threadsWithMasksToRestore state.Kernel.Signals
                            |> shouldEqual Set.empty

                            SignalState.maskOf state.Kernel.Leader state.Kernel.Signals
                            |> SignalMask.toWord
                            |> shouldEqual 0x1UL
                        )
                }
            // The Darwin column of the same: its numbering of `how` and
            // its 32-bit set.
            ImpureRegistration.runs
                { ImpureCase.make "LibcSigsuspendDarwin.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        }
                    AssertTerminalState =
                        Some (fun state ->
                            SignalState.pending state.Kernel.Signals |> shouldEqual []

                            SignalState.threadsWithMasksToRestore state.Kernel.Signals
                            |> shouldEqual Set.empty

                            SignalState.maskOf state.Kernel.Leader state.Kernel.Signals
                            |> SignalMask.toWord
                            |> shouldEqual 0x1UL
                        )
                }
        ]
