namespace WoofWare.PawPrint.Test.ImpureGuests

open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `RealPathRaw.cs`.
[<ImpureGuests>]
module RealPathRaw =

    /// `RealPathRaw.cs` under `platform`: 0 for glibc's answers and 100 for Darwin's.
    let private realPathRawCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        let name (s : string) : DirectoryEntryName =
            DirectoryEntryName.parseOrFail "test seed" s

        let link (target : string) : SeedEntry =
            SeedEntry.Symlink (SymlinkTarget.parseOrFail "test seed" target, None)

        {
            FileName = "RealPathRaw.cs"
            ExpectedReturnCode =
                match SimulatedUnixPlatform.flavour platform with
                | SimulatedUnixFlavour.Linux -> 0
                | SimulatedUnixFlavour.Darwin -> 100
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                    // Not root, which may search any directory.
                    UserId = Some 1000u
                    FileSystem =
                        Map.ofList
                            [
                                name "f", SeedEntry.file ImmutableArray.Empty
                                name "d", SeedEntry.directory (Map.ofList [ name "e", SeedEntry.directory Map.empty ])
                                name "l", link "d"
                                name "dl", link "nowhere"
                                name "loop", link "loop"
                                name "nx",
                                SeedEntry.Directory (
                                    Map.ofList [ name "k", SeedEntry.file ImmutableArray.Empty ],
                                    PermissionBits.parseOrFail "test seed" 0o600,
                                    None
                                )
                            ]
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (realPathRawCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (realPathRawCase SimulatedUnixPlatform.macOsArm64)
        ]
