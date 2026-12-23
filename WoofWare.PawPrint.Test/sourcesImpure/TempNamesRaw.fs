namespace WoofWare.PawPrint.Test.ImpureGuests

open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `TempNamesRaw.cs`.
[<ImpureGuests>]
module TempNamesRaw =

    /// `TempNamesRaw.cs` under `platform`: 0 for glibc's answers and 100 for Darwin's.
    let private tempNamesRawCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        let name (s : string) : DirectoryEntryName =
            DirectoryEntryName.parseOrFail "test seed" s

        {
            FileName = "TempNamesRaw.cs"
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
                                name "l", SeedEntry.Symlink (SymlinkTarget.parseOrFail "test seed" "d", None)
                                name "dl", SeedEntry.Symlink (SymlinkTarget.parseOrFail "test seed" "nowhere", None)
                            ]
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (tempNamesRawCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (tempNamesRawCase SimulatedUnixPlatform.macOsArm64)
        ]
