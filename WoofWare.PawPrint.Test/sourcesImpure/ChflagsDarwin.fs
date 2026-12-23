namespace WoofWare.PawPrint.Test.ImpureGuests

open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `ChflagsDarwin.cs`.
[<ImpureGuests>]
module ChflagsDarwin =

    /// `ChflagsDarwin.cs`, over files `f` and `g`, a link `l` to `f`, and a directory `d` of files `a` and
    /// `b`. The user is not root, whose changes of a file's flags the emulated kernel refuses.
    let private chflagsDarwinCase : EndToEndTestCase =
        let name (s : string) : DirectoryEntryName =
            DirectoryEntryName.parseOrFail "test seed" s

        let file = SeedEntry.file (ImmutableArray.CreateRange "hello"B)

        {
            FileName = "ChflagsDarwin.cs"
            ExpectedReturnCode = 0
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    UserId = Some 1000u
                    FileSystem =
                        Map.ofList
                            [
                                name "f", file
                                name "g", file
                                name "l", SeedEntry.Symlink (SymlinkTarget.parseOrFail "test seed" "f", None)
                                name "d", SeedEntry.directory (Map.ofList [ name "a", file ; name "b", file ])
                            ]
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    let registrations () : ImpureRegistration list =
        [ ImpureRegistration.runs chflagsDarwinCase ]
