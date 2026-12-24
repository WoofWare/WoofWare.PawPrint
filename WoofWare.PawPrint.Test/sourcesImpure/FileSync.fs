namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `FileSync.cs`.
[<ImpureGuests>]
module FileSync =

    /// `FileSync.cs` under `platform`: 0 for Linux's answers and 100 for Darwin's.
    let private fileSyncCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "FileSync.cs"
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
            ImpureRegistration.runs (fileSyncCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (fileSyncCase SimulatedUnixPlatform.macOsArm64)
        ]
