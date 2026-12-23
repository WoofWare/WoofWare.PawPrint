namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `TruncateWiringDarwinSeeded.cs` and `TruncateWiringLinuxSeeded.cs`.
[<ImpureGuests>]
module TruncateWiringSeeded =

    /// The seed both truncation-wiring guests read: one file per mode shape, each
    /// holding the same five bytes, so a row's answer turns on its mode alone.
    let private truncationModeSeed : Map<DirectoryEntryName, SeedEntry> =
        let hello =
            Text.Encoding.UTF8.GetBytes "hello"
            |> System.Collections.Immutable.ImmutableArray.CreateRange

        let entry (name : string) (mode : int) : DirectoryEntryName * SeedEntry =
            DirectoryEntryName.parseOrFail "test seed" name,
            SeedEntry.File (hello, PermissionBits.parseOrFail "test seed" mode, None)

        Map.ofList
            [
                entry "suid" 0o4755
                entry "sgid" 0o2755
                // Set-group-ID without group-execute: the row that separates the
                // real rule from "clear both bits whenever either is set".
                entry "sgnox" 0o2644
                entry "sticky" 0o1755
                // Truncated to the length it already has.
                entry "noop" 0o4755
                // Not writable by its owner, which is what makes `O_TRUNC`'s
                // extra permission demand observable.
                entry "readonly" 0o444
                entry "otrunc" 0o4755
            ]

    let registrations () : ImpureRegistration list =
        [
            // Truncation's set-ID rule, one guest per flavour. The pair is
            // what closes the wiring: a handler that hardcoded either answer
            // instead of reading
            // `SimulatedUnixPlatform.setIdBitsOnTruncation` would still
            // satisfy every unit test (they pass the rule in by hand), the
            // host oracle (it compares the pure function) *and* one of these
            // two.
            ImpureRegistration.runs
                { ImpureCase.make "TruncateWiringLinuxSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            // The default already, stated explicitly because this
                            // case's whole subject is which flavour is configured.
                            UnixPlatform = SimulatedUnixPlatform.linuxX64
                            FileSystem = truncationModeSeed
                        }
                }
            ImpureRegistration.runs
                { ImpureCase.make "TruncateWiringDarwinSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                            FileSystem = truncationModeSeed
                        }
                }
        ]
