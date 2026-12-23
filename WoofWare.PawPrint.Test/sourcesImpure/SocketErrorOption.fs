namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketErrorOptionDarwin.cs` and `SocketErrorOptionLinux.cs`.
[<ImpureGuests>]
module SocketErrorOption =

    let registrations () : ImpureRegistration list =
        [
            // `SystemNative_GetSocketErrorOption` under Linux: a pending
            // refusal reads once and the read takes it, the connect after
            // that answers ECONNABORTED and resets, a completed connect
            // reads SUCCESS and keeps its report for the next connect, the
            // shim's NULL screen, and a failed getsockopt's errno.
            // Expectations confirmed on real Linux .NET before the handler
            // existed.
            //
            // Compared: errnos and connection outcomes on loopback only.
            ImpureRegistration.runs (
                ImpureCase.make "SocketErrorOptionLinux.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour
            )
            // `SystemNative_GetSocketErrorOption` under Darwin: as its Linux
            // sibling, except that connect answers EISCONN after a refusal
            // whether or not the read has taken it, and after a completed
            // connect. Expectations confirmed on real macOS 27 .NET.
            //
            // Compared, as its Linux sibling is.
            ImpureRegistration.runs
                { ImpureCase.make "SocketErrorOptionDarwin.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        }
                }
        ]
