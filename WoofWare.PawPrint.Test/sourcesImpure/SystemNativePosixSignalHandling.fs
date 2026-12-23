namespace WoofWare.PawPrint.Test.ImpureGuests

open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SystemNativePosixSignalHandlingDarwin.cs` and `SystemNativePosixSignalHandlingLinux.cs`.
[<ImpureGuests>]
module SystemNativePosixSignalHandling =

    /// The signals whose disposition is System.Native's handler.
    let private caughtBySystemNative (state : IlMachineState) : Set<Signal> =
        KernelSignals.dispositions state.Kernel.System
        |> Map.filter (fun _ disposition ->
            match disposition with
            | SignalDisposition.Catch action -> action.Handler = NativeSignalHandler.SystemNative
            | SignalDisposition.Default
            | SignalDisposition.Ignore -> false
        )
        |> Map.toSeq
        |> Seq.map fst
        |> Set.ofSeq

    let registrations () : ImpureRegistration list =
        [
            // Enable/Disable/HandleNonCanceled under the Darwin flavour,
            // on the signos whose identity differs from Linux's: 17 is
            // SIGSTOP there (uncatchable), 19 is SIGCONT, 29 is SIGINFO
            // and 23 is SIGIO (both discarded by default, and neither
            // named by the PAL's switch), and 32 passes the PAL's
            // ceiling without being a signal Darwin has.
            ImpureRegistration.runs
                { ImpureCase.make "SystemNativePosixSignalHandlingDarwin.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        }
                    AssertTerminalState =
                        Some (fun state ->
                            // SIGINFO and SIGIO took the PAL's default arm, which
                            // restored SIG_DFL: no later occurrence reaches
                            // managed code. SIGURG has an explicit arm and keeps
                            // System.Native's handler.
                            caughtBySystemNative state |> shouldEqual (Set.ofList [ Signal.SIGURG ])
                        )
                }
            // The Linux column of the same rows, including glibc's
            // refusal to install a handler for its reserved 32 and 33.
            ImpureRegistration.runs
                { ImpureCase.make "SystemNativePosixSignalHandlingLinux.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.linuxX64
                        }
                    AssertTerminalState =
                        Some (fun state ->
                            // SIGCHLD and SIGURG both have explicit arms in the
                            // PAL's switch, so handling them leaves their
                            // handlers installed; SIGRTMAX was disabled by the
                            // guest itself.
                            caughtBySystemNative state
                            |> shouldEqual (Set.ofList [ Signal.SIGCHLD ; Signal.SIGURG ])
                        )
                }
        ]
