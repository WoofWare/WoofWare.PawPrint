namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketCreateDarwin.cs` and `SocketCreateLinux.cs`.
[<ImpureGuests>]
module SocketCreate =

    let registrations () : ImpureRegistration list =
        [
            // The `SystemNative_Socket` rows true only under the Linux
            // flavour — the Unix-domain sockets Darwin refuses — together
            // with the two descriptor-level rows a differential guest cannot
            // reach: `flock` on a socket, and `lseek`'s screen order.
            //
            // Not compared: it asserts the descriptor numbers 3 and 4. The emulated fd
            // table starts at 3 with nothing else open; a real process has already
            // opened files by the time `Main` runs.
            ImpureRegistration.runs (ImpureCase.make "SocketCreateLinux.cs" OraclePolicy.Never)
            // The two address families the shim's own `#ifdef`s compile out
            // on Darwin, so that the wrapper refuses them before any kernel
            // sees them. Configured as macOS for the same reason
            // `SocketEventPortDarwin.cs` is.
            //
            // Not compared, for the descriptor-number row its Linux sibling carries.
            // Measured: real macOS answers 5.
            ImpureRegistration.runs
                { ImpureCase.make "SocketCreateDarwin.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        }
                }
        ]
