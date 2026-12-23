namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketAsyncSendReceiveDarwin.cs`.
[<ImpureGuests>]
module SocketAsyncSendReceiveDarwin =

    let registrations () : ImpureRegistration list =
        [
            // Managed async connect, accept, send and receive over loopback on a
            // Darwin kernel: SystemNative_Send and SystemNative_Receive, with
            // the receive issued before the send, so that it waits for
            // SocketAsyncEngine's kqueue to report the bytes.
            //
            // Compared: it asserts only the bytes.
            ImpureRegistration.runs
                { ImpureCase.make "SocketAsyncSendReceiveDarwin.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        }
                }
        ]
