namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketEventBufferDarwin.cs` and `SocketEventBufferLinux.cs`.
[<ImpureGuests>]
module SocketEventBuffer =

    let registrations () : ImpureRegistration list =
        [
            // The event-buffer stride under the epoll backend, seen through the
            // count at which PawPrint can no longer address the block. Not
            // differential: a real libc succeeds at every count here.
            //
            // Not compared, as the file's own header explains: the boundary it
            // measures is PawPrint's int32 block offset, and a real 64-bit libc
            // succeeds at both counts by overcommit.
            ImpureRegistration.runs (ImpureCase.make "SocketEventBufferLinux.cs" OraclePolicy.Never)
            // The same rows under kqueue, whose 32-byte stride halves the
            // largest representable count. The last row of each file is the pair
            // that disagrees.
            //
            // Not compared, for the reason its Linux sibling gives. Measured: real
            // macOS answers 4.
            ImpureRegistration.runs
                { ImpureCase.make "SocketEventBufferDarwin.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        }
                }
        ]
