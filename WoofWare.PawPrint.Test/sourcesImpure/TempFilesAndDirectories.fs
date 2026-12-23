namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `TempFilesAndDirectories.cs`.
[<ImpureGuests>]
module TempFilesAndDirectories =

    /// `TempFilesAndDirectories.cs` under `platform`, over an empty directory `/tmp`.
    let private tempFilesAndDirectoriesCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "TempFilesAndDirectories.cs"
            ExpectedReturnCode = 0
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                    FileSystem =
                        Map.ofList
                            [
                                DirectoryEntryName.parseOrFail "test seed" "tmp", SeedEntry.directory Map.empty
                            ]
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (tempFilesAndDirectoriesCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (tempFilesAndDirectoriesCase SimulatedUnixPlatform.macOsArm64)
        ]
