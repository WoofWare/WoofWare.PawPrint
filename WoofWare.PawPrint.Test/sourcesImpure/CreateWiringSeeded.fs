namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `CreateWiringSeeded.cs`.
[<ImpureGuests>]
module CreateWiringSeeded =

    let registrations () : ImpureRegistration list =
        [
            // Pins the *wiring* of the creating open: that the handler reads
            // `Kernel.Umask` and `Kernel.UnixPlatform` rather than
            // hardcoding the defaults. The unit tests pass
            // `CreatingOpenRules` in by hand, so only a guest can see this.
            //
            // Both knobs are set away from their defaults on purpose: macOS
            // because Linux gives the opposite answer for every directory
            // row, and umask 0o077 because 0o022 is what
            // `SeedEntry.defaultPermsForRegularFile` already bakes in.
            ImpureRegistration.runs
                { ImpureCase.make "CreateWiringSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                            Umask = PermissionBits.parseOrFail "test seed" 0o077
                            FileSystem =
                                [
                                    DirectoryEntryName.parseOrFail "test seed" "f",
                                    SeedEntry.file (
                                        Text.Encoding.UTF8.GetBytes "hello"
                                        |> System.Collections.Immutable.ImmutableArray.CreateRange
                                    )
                                    DirectoryEntryName.parseOrFail "test seed" "d", SeedEntry.directory Map.empty
                                ]
                                |> Map.ofList
                        }
                }
        ]
