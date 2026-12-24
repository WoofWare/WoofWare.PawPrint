namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `PipeSize.cs`.
[<ImpureGuests>]
module PipeSize =

    /// `PipeSize.cs` under `platform`: 0 for Linux's answers and 100 for Darwin's.
    /// The process has no privilege on either runtime.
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
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (pipeSizeCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (pipeSizeCase SimulatedUnixPlatform.macOsArm64)
        ]
