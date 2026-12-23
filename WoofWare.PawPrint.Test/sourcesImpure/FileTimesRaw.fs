namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `FileTimesDarwinRaw.cs` and `FileTimesLinuxRaw.cs`.
[<ImpureGuests>]
module FileTimesRaw =

    /// `fileName`, which sets the times of files `f` and `g` and a link `l` to `f` by calling the shim itself with the
    /// arguments of `platform`'s own numbering, and exits 0. Compared against the real runtime on a
    /// host of the same flavour: the guest checks each errno and time itself, and names only
    /// relative paths.
    let private fileTimesRawCase (fileName : string) (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        let file =
            SeedEntry.file (Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange)

        {
            FileName = fileName
            ExpectedReturnCode = 0
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                    // Far from the epoch, so that a `UTIME_NOW` which stored a
                    // zero time is not taken for the clock's.
                    WallClockEpochMs = 1_700_000_000_000L
                    FileSystem =
                        Map.ofList
                            [
                                DirectoryEntryName.parseOrFail "test seed" "f", file
                                DirectoryEntryName.parseOrFail "test seed" "g", file
                                DirectoryEntryName.parseOrFail "test seed" "l",
                                SeedEntry.Symlink (SymlinkTarget.parseOrFail "test seed" "f", None)
                            ]
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (fileTimesRawCase "FileTimesLinuxRaw.cs" SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (fileTimesRawCase "FileTimesDarwinRaw.cs" SimulatedUnixPlatform.macOsArm64)
        ]
