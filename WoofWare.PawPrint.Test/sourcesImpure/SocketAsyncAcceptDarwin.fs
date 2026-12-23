namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketAsyncAcceptDarwin.cs`.
[<ImpureGuests>]
module SocketAsyncAcceptDarwin =

    let registrations () : ImpureRegistration list =
        [
            // Managed AcceptAsync over loopback on a Darwin kernel:
            // SocketAsyncEngine registers the listener with its kqueue and waits
            // for its READ to report each connection.
            //
            // Compared: it asserts no port number, only that the two ends of
            // each connection agree.
            ImpureRegistration.runs
                { ImpureCase.make "SocketAsyncAcceptDarwin.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        }
                }
        ]
