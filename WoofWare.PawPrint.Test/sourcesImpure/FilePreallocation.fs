namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `FilePreallocation.cs`.
[<ImpureGuests>]
module FilePreallocation =

    /// `FilePreallocation.cs` under `platform`: 0 for Linux's answers and 100 for Darwin's.
    let private filePreallocationCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "FilePreallocation.cs"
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
            ImpureRegistration.runs (filePreallocationCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (filePreallocationCase SimulatedUnixPlatform.macOsArm64)
        ]
