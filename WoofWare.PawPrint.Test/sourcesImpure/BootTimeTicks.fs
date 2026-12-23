namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `BootTimeTicks.cs`.
[<ImpureGuests>]
module BootTimeTicks =

    /// `BootTimeTicks.cs` under `platform`: 0 on Linux and 100 on Darwin.
    let private bootTimeTicksCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        { ImpureCase.make "BootTimeTicks.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
            ExpectedReturnCode =
                match SimulatedUnixPlatform.flavour platform with
                | SimulatedUnixFlavour.Linux -> 0
                | SimulatedUnixFlavour.Darwin -> 100
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                    WallClockEpochMs = 1_699_920_000_123L
                }
        }

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (bootTimeTicksCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (bootTimeTicksCase SimulatedUnixPlatform.macOsArm64)
        ]
