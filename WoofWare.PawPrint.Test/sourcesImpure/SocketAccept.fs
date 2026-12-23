namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketAcceptDarwin.cs` and `SocketAcceptLinux.cs`.
[<ImpureGuests>]
module SocketAccept =

    let registrations () : ImpureRegistration list =
        [
            // The raw errno numbers `accept(2)`'s failures leave, under the
            // Linux flavour. The classification is flavour-independent
            // (SocketAccept.cs carries it differentially); the numbers are
            // not -- EAGAIN 11/35, ENOTSOCK 88/38, EOPNOTSUPP 95/102.
            //
            // Compared: every row is an errno or a returned address, and nothing here
            // names a descriptor number.
            ImpureRegistration.runs (ImpureCase.make "SocketAcceptLinux.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour)
            // The same rows under Darwin's numbering.
            //
            // Compared, as its Linux sibling is.
            ImpureRegistration.runs
                { ImpureCase.make "SocketAcceptDarwin.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        }
                }
        ]
