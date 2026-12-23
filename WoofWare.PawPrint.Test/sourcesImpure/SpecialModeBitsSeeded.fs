namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SpecialModeBitsSeeded.cs`.
[<ImpureGuests>]
module SpecialModeBitsSeeded =

    let registrations () : ImpureRegistration list =
        [
            // The twelve-bit modes the differential oracle refuses, because
            // a host `chmod` may drop them. Pins that the model itself
            // carries them.
            ImpureRegistration.runs
                { ImpureCase.make "SpecialModeBitsSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            FileSystem =
                                let name (s : string) =
                                    DirectoryEntryName.parseOrFail "test seed" s

                                let mode (raw : int) =
                                    PermissionBits.parseOrFail "test seed" raw

                                let bytes (contents : string) =
                                    Text.Encoding.UTF8.GetBytes contents |> ImmutableArray.CreateRange

                                Map.ofList
                                    [
                                        name "setuid", SeedEntry.File (bytes "x", mode 0o4755, None)
                                        name "setgid", SeedEntry.File (bytes "x", mode 0o2755, None)
                                        name "sticky", SeedEntry.Directory (Map.empty, mode 0o1777, None)
                                        name "plain", SeedEntry.file (bytes "x")
                                    ]
                        }
                }
        ]
