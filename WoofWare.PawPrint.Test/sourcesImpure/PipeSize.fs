namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `PipeSize.cs`.
[<ImpureGuests>]
module PipeSize =

    /// `PipeSize.cs` under `platform`: 0 for Linux's answers and 100 for Darwin's.
    /// Only Darwin's are compared against the real runtime: a Linux host may give
    /// this user's pipes less than the usual 65536 bytes, and refuse to enlarge
    /// them, depending on how many others the user has open.
    let private pipeSizeCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "PipeSize.cs"
            ExpectedReturnCode =
                match SimulatedUnixPlatform.flavour platform with
                | SimulatedUnixFlavour.Linux -> 0
                | SimulatedUnixFlavour.Darwin -> 100
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                }
            AppContext = AppContextProperties.empty
            Oracle =
                match SimulatedUnixPlatform.flavour platform with
                | SimulatedUnixFlavour.Linux -> OraclePolicy.Never
                | SimulatedUnixFlavour.Darwin -> OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (pipeSizeCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (pipeSizeCase SimulatedUnixPlatform.macOsArm64)
        ]
