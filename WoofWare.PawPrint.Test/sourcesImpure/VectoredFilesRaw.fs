namespace WoofWare.PawPrint.Test.ImpureGuests

open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `VectoredFilesRaw.cs`.
[<ImpureGuests>]
module VectoredFilesRaw =

    /// `VectoredFilesRaw.cs` under `platform`: 0 for Linux's answers and 100 for Darwin's.
    let private vectoredFilesRawCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        let name (s : string) : DirectoryEntryName =
            DirectoryEntryName.parseOrFail "test seed" s

        {
            FileName = "VectoredFilesRaw.cs"
            ExpectedReturnCode =
                match SimulatedUnixPlatform.flavour platform with
                | SimulatedUnixFlavour.Linux -> 0
                | SimulatedUnixFlavour.Darwin -> 100
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                    FileSystem =
                        Map.ofList
                            [
                                name "f", SeedEntry.file (ImmutableArray.CreateRange "hello"B)
                                name "d", SeedEntry.directory Map.empty
                            ]
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (vectoredFilesRawCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (vectoredFilesRawCase SimulatedUnixPlatform.macOsArm64)
        ]
