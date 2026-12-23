namespace WoofWare.PawPrint.Test.ImpureGuests

open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `LibcSignalMaskDarwin.cs` and `LibcSignalMaskLinux.cs`.
[<ImpureGuests>]
module LibcSignalMask =

    let registrations () : ImpureRegistration list =
        [
            // libc's pthread_sigmask, sigprocmask and sigpending under the
            // Linux flavour: a raised SIGTERM held back by the main
            // thread's mask, pending, and delivered once unblocked.
            ImpureRegistration.runs
                { ImpureCase.make "LibcSignalMaskLinux.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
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
            // The Darwin column of the same: its numbering of `how`, its
            // 32-bit set, and the bit 31 it keeps, which the main thread
            // still blocks at the end.
            ImpureRegistration.runs
                { ImpureCase.make "LibcSignalMaskDarwin.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        }
                    AssertTerminalState =
                        Some (fun state ->
                            SignalState.pending state.Kernel.Signals |> shouldEqual []

                            SignalState.maskOf state.Kernel.Leader state.Kernel.Signals
                            |> SignalMask.toWord
                            |> shouldEqual 0x80000000UL
                        )
                }
        ]
