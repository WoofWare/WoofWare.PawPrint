namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `FileRegionLock.cs`.
[<ImpureGuests>]
module FileRegionLock =

    /// `FileRegionLock.cs` under `platform`: 0 for Linux's answers and 100 for Darwin's.
    let private fileRegionLockCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "FileRegionLock.cs"
            ExpectedReturnCode =
                match SimulatedUnixPlatform.flavour platform with
                | SimulatedUnixFlavour.Linux -> 0
                | SimulatedUnixFlavour.Darwin -> 100
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (fileRegionLockCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (fileRegionLockCase SimulatedUnixPlatform.macOsArm64)
        ]
