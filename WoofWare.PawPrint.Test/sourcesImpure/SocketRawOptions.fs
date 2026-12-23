namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// `Socket.GetRawSocketOption` and `SetRawSocketOption` under each flavour, whose option numbers
/// differ. The guest exits 0 on Linux and 100 on Darwin.
[<ImpureGuests>]
module SocketRawOptions =

    let registrations () : ImpureRegistration list =
        [
            for platform, exitCode in [ SimulatedUnixPlatform.linuxX64, 0 ; SimulatedUnixPlatform.macOsArm64, 100 ] do
                ImpureRegistration.runs
                    { ImpureCase.make "SocketRawOptions.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
                        ExpectedReturnCode = exitCode
                        KernelConfig =
                            { KernelConfig.Default with
                                UnixPlatform = platform
                            }
                    }
        ]
