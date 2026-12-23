namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketBindDarwin.cs` and `SocketBindLinux.cs`.
[<ImpureGuests>]
module SocketBind =

    let registrations () : ImpureRegistration list =
        [
            // The `bind(2)` rows the flavours answer differently: which
            // addresses are local, which declared lengths are accepted, and
            // -- the subtle one -- which of two simultaneous faults gets
            // reported, since the two check in different orders.
            //
            // Not compared even on Linux: the privileged-port row asserts EACCES,
            // which is the answer for a non-root uid only, and the file says so
            // itself. The oracle runs as whoever runs the suite.
            ImpureRegistration.runs (ImpureCase.make "SocketBindLinux.cs" OraclePolicy.Never)
            // The same rows under Darwin, where every one of them inverts.
            //
            // Not compared, for the privileged-port row its Linux sibling carries.
            ImpureRegistration.runs
                { ImpureCase.make "SocketBindDarwin.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        }
                }
        ]
