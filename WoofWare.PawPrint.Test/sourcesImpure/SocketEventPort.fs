namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketEventPortDarwin.cs` and `SocketEventPortLinux.cs`.
[<ImpureGuests>]
module SocketEventPort =

    let registrations () : ImpureRegistration list =
        [
            // A socket event port as a descriptor: that
            // `SystemNative_CreateSocketEventPort` allocates one like any
            // other fd, that `dup`/`close` treat it like any other, and what
            // the ordinary file operations answer for one under the Linux
            // flavour.
            //
            // Not differential: the descriptor numbers are unpredictable
            // under the oracle (OpenFdNumbering.cs gives the reason), and
            // every errno row but pread/pwrite is flavour-dependent.
            //
            // Not compared: it asserts descriptor numbers throughout.
            ImpureRegistration.runs (ImpureCase.make "SocketEventPortLinux.cs" OraclePolicy.Never)
            // The port rows Darwin answers differently: ENXIO rather than
            // EINVAL for read/write, and ESPIPE rather than a successful 0
            // for `lseek` — a kqueue is not seekable at all, where an epoll
            // descriptor is seekable-but-inert. Configured as macOS for the
            // same reason `WriteDarwinSeeded.cs` is.
            //
            // Not compared, for the same reason. Measured: real macOS answers 1, at
            // the first such row.
            ImpureRegistration.runs
                { ImpureCase.make "SocketEventPortDarwin.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        }
                }
        ]
