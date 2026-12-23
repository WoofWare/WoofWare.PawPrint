namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketBindGroupAddressDarwin.cs`.
[<ImpureGuests>]
module SocketBindGroupAddressDarwin =

    let registrations () : ImpureRegistration list =
        [
            // A managed bind of a multicast and of the broadcast address under
            // Darwin: EAFNOSUPPORT on a stream socket, EADDRNOTAVAIL for the
            // broadcast address on a datagram one (`sockaddr-bind-ladder.c`,
            // M and Z). Linux binds all three, which the kernel library
            // refuses to record, so there is no Linux case.
            ImpureRegistration.runs
                { ImpureCase.make "SocketBindGroupAddressDarwin.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        }
                }
        ]
