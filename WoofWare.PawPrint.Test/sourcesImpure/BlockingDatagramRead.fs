namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `BlockingDatagramRead.cs`.
[<ImpureGuests>]
module BlockingDatagramRead =

    let private registration (platform : SimulatedUnixPlatform) : ImpureRegistration =
        ImpureRegistration.runs
            { ImpureCase.make "BlockingDatagramRead.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = platform
                    }
            }

    let registrations () : ImpureRegistration list =
        [
            registration SimulatedUnixPlatform.linuxX64
            registration SimulatedUnixPlatform.macOsArm64
        ]
