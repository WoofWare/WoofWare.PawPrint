namespace WoofWare.PawPrint.Test.ImpureGuests

open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `MkFifo.cs`.
[<ImpureGuests>]
module MkFifo =

    /// `MkFifo.cs` under `platform`: 0 for Linux's answers and 100 for Darwin's.
    /// Compared against the real runtime on a host of the same flavour: the
    /// guest observes no mode that depends on what the umask is.
    let private mkFifoCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "MkFifo.cs"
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
                                DirectoryEntryName.parseOrFail "test seed" "dang",
                                SeedEntry.Symlink (SymlinkTarget.parseOrFail "test seed" "nx", None)
                            ]
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (mkFifoCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (mkFifoCase SimulatedUnixPlatform.macOsArm64)
        ]
