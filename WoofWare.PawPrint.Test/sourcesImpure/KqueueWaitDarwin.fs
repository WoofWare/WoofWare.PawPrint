namespace WoofWare.PawPrint.Test.ImpureGuests

open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `KqueueWaitDarwin.cs`.
[<ImpureGuests>]
module KqueueWaitDarwin =

    let registrations () : ImpureRegistration list =
        [
            // A Darwin process's socket event port, which is a kqueue, through
            // the shim: a wait for no events, a wait through a non-kqueue, a
            // close that drains the kqueue under a waiter while a dup keeps it
            // open, the drain outliving the close, and the registration rows
            // a kevent answers without applying a change. Every row measured
            // on Darwin 27.0.0 by kqueue-kevent.c.
            //
            // Compared: it asserts no descriptor number, only errnos, counts
            // and whether a waiter has returned.
            ImpureRegistration.runs
                { ImpureCase.make "KqueueWaitDarwin.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        }
                    AssertTerminalState =
                        Some (fun state ->
                            state.Kernel.Tasks
                            |> Map.forall (fun thread _ ->
                                (UnixThreadState.parkedIn (EmulatedKernel.taskOf thread state.Kernel.Tasks)).IsNone
                            )
                            |> shouldEqual true
                        )
                }
        ]
