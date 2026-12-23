namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketEventsWaitDarwin.cs` and `SocketEventsWaitLinux.cs`.
[<ImpureGuests>]
module SocketEventsWait =

    let registrations () : ImpureRegistration list =
        [
            // `SystemNative_WaitForSocketEvents` under the Linux flavour:
            // `epoll_wait`'s four screens, the order they are applied in, and
            // the `*count = 0` sentinel each error row writes.
            //
            // Not differential: five of the eight rows of the entry point's
            // contract differ between the two kernels, so a differential guest
            // would have to agree with whichever kernel the test host is. The
            // rows both kernels agree on are in
            // `sourcesPure/SocketEventsWaitScreening.cs`.
            //
            // Not compared: it asserts the port's descriptor number.
            ImpureRegistration.runs (ImpureCase.make "SocketEventsWaitLinux.cs" OraclePolicy.Never)
            // The wait rows Darwin answers differently: `*count = -1` as the
            // error sentinel, EBADF rather than EINVAL for a live non-port
            // descriptor, and a `*count == 0` that succeeds immediately instead
            // of being rejected. Configured as macOS for the same reason
            // `SocketEventPortDarwin.cs` is.
            //
            // Not compared, for the same reason. Measured: real macOS answers 2.
            ImpureRegistration.runs
                { ImpureCase.make "SocketEventsWaitDarwin.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        }
                }
        ]
