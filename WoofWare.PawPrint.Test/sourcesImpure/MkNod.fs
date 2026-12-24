namespace WoofWare.PawPrint.Test.ImpureGuests

open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `MkNod.cs`.
[<ImpureGuests>]
module MkNod =

    /// `MkNod.cs` under `platform`: 0 for Linux's answers and 100 for Darwin's.
    /// Compared against the real runtime on a host of the same flavour: the
    /// guest observes no mode that depends on what the umask is.
    let private mkNodCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "MkNod.cs"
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
                                DirectoryEntryName.parseOrFail "test seed" "g",
                                SeedEntry.file (ImmutableArray.CreateRange "hello"B)
                            ]
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (mkNodCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (mkNodCase SimulatedUnixPlatform.macOsArm64)
        ]
