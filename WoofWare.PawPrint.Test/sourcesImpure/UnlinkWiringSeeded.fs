namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `UnlinkWiringDarwinSeeded.cs` and `UnlinkWiringLinuxSeeded.cs`.
[<ImpureGuests>]
module UnlinkWiringSeeded =

    /// Shared by the two `unlink` wiring guests, so that the only thing that
    /// differs between them is the configured flavour and the constants each
    /// expects.
    let private unlinkWiringSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        let target (s : string) = SymlinkTarget.parseOrFail "test seed" s

        let mode (raw : int) =
            PermissionBits.parseOrFail "test seed" raw

        Map.ofList
            [
                name "f", SeedEntry.file (Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange)
                name "d", SeedEntry.directory Map.empty
                name "ld", SeedEntry.Symlink (target "d", None)
                name "dang", SeedEntry.Symlink (target "nx", None)
                name "cyc", SeedEntry.Symlink (target "cyc", None)
                // The row that separates the two walks: with a trailing
                // separator, Darwin follows this to the root and answers EISDIR
                // where Linux never looks and answers ENOTDIR.
                name "lroot", SeedEntry.Symlink (target "/", None)
                // Searchable but not writable, holding one of each kind: the
                // directory is EACCES on Linux and EPERM on Darwin, which is the
                // pair of orderings the two guests exist to tell apart.
                name "nowrite",
                SeedEntry.Directory (
                    Map.ofList
                        [
                            name "kdir", SeedEntry.directory Map.empty
                            name "kid",
                            SeedEntry.file (Text.Encoding.UTF8.GetBytes "inside" |> ImmutableArray.CreateRange)
                        ],
                    mode 0o555,
                    None
                )
            ]

    let registrations () : ImpureRegistration list =
        [
            // `unlink`'s flavour-dependent facts under a **Linux** kernel:
            // which errno each refusal carries, and whether a trailing
            // separator reaches past a final symlink. Paired with the Darwin
            // case below, and neither alone can catch a handler that
            // hardcodes one platform's answers.
            //
            // The uid is set away from privileged deliberately: the two
            // orderings only differ on a directory whose parent the caller
            // may not write, so a privileged guest could not tell them apart.
            ImpureRegistration.runs
                { ImpureCase.make "UnlinkWiringLinuxSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UserId = Some 1000u
                            FileSystem = unlinkWiringSeed
                        }
                }
            // The same checks in the same order under the Darwin flavour,
            // where a trailing separator resolves the final symlink --
            // including the row that follows a link to the root and answers
            // EISDIR where Linux says ENOTDIR.
            ImpureRegistration.runs
                { ImpureCase.make "UnlinkWiringDarwinSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                            UserId = Some 1000u
                            FileSystem = unlinkWiringSeed
                        }
                }
        ]
