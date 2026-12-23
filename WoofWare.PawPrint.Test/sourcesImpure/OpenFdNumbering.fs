namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `OpenFdNumbering.cs`.
[<ImpureGuests>]
module OpenFdNumbering =

    let registrations () : ImpureRegistration list =
        [
            // Pins `open(2)`'s lowest-free-descriptor rule against the
            // emulated kernel's own table. Impure because the *numbers*
            // are not cross-runtime: the oracle's process holds the
            // runtime's own descriptors, so its first open is not 3, and a
            // differential guest could assert only ">= 0" — which no wrong
            // allocator fails.
            ImpureRegistration.runs
                { ImpureCase.make "OpenFdNumbering.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            FileSystem =
                                let name (s : string) =
                                    DirectoryEntryName.parseOrFail "test seed" s

                                let file (contents : string) =
                                    SeedEntry.file (Text.Encoding.UTF8.GetBytes contents |> ImmutableArray.CreateRange)

                                Map.ofList [ name "f", file "one" ; name "g", file "two" ; name "h", file "three" ]
                        }
                }
        ]
