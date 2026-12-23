namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SpliceLengthSeeded.cs`.
[<ImpureGuests>]
module SpliceLengthSeeded =

    let registrations () : ImpureRegistration list =
        [
            // Pins Darwin's symlink-splice length re-check end to end. The
            // unit tests call the resolver directly, so a `resolveGuestPath`
            // passing hardcoded limits would satisfy all of them; only a
            // guest sees that the configured platform reaches the syscall
            // boundary.
            //
            // Configured as **macOS**, unusually for these tests, because
            // Linux performs no such check at any length — on the default
            // kernel every path in this guest would simply resolve. That
            // also makes the raw errno Darwin's 63.
            ImpureRegistration.runs
                { ImpureCase.make "SpliceLengthSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                            FileSystem =
                                /// An absolute path of exactly `bytes` bytes naming
                                /// nothing, in components of 200 so that NAME_MAX
                                /// cannot be what refuses it.
                                let dangling (bytes : int) : SymlinkTarget =
                                    let component_ = "/" + String.replicate 200 "z"

                                    String.replicate (bytes / component_.Length + 1) component_
                                    |> fun s -> s.Substring (0, bytes)
                                    |> SymlinkTarget.parseOrFail "test seed"

                                // Written as literals rather than derived from
                                // `pathLimits`, so that this test disagrees with a
                                // wrong PATH_MAX instead of agreeing with it.
                                [
                                    DirectoryEntryName.parseOrFail "test seed" "atMax",
                                    SeedEntry.Symlink (dangling 1021, None)
                                    DirectoryEntryName.parseOrFail "test seed" "overMax",
                                    SeedEntry.Symlink (dangling 1022, None)
                                ]
                                |> Map.ofList
                        }
                }
        ]
