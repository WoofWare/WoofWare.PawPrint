namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `KqueueRegistrationDarwin.cs`.
[<ImpureGuests>]
module KqueueRegistrationDarwin =

    let registrations () : ImpureRegistration list =
        [
            // Registrations on a Darwin process's kqueue through the shim:
            // what a listener, a connected socket, a refused one and a peer's
            // close report, converted to SocketEvents, and a removal of what
            // is not registered. Every row measured on Darwin 27.0.0 by
            // kevent-register.c.
            //
            // Compared: it asserts no descriptor number or port, only results,
            // counts, data and SocketEvents. Its send-buffer sizes are the
            // defaults of a macOS host's net.inet.tcp.sendspace and lo0 MTU,
            // which a host that changed either would not report.
            ImpureRegistration.runs
                { ImpureCase.make "KqueueRegistrationDarwin.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        }
                }
        ]
