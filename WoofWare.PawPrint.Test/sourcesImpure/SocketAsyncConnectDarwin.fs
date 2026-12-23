namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketAsyncConnectDarwin.cs`.
[<ImpureGuests>]
module SocketAsyncConnectDarwin =

    let registrations () : ImpureRegistration list =
        [
            // Managed ConnectAsync and AcceptAsync over loopback on a Darwin
            // kernel, one connect completing and one refused, with no data
            // carried. Each completes through SocketPal.TryCompleteConnect,
            // which polls the socket for POLLOUT before reading SO_ERROR.
            //
            // Compared: it asserts no port number, only that the ends agree and
            // which SocketError the refusal raises.
            ImpureRegistration.runs
                { ImpureCase.make "SocketAsyncConnectDarwin.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        }
                }
        ]
