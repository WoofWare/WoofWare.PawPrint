namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `MkDirPrivilegedSeeded.cs`, `MkDirWiringDarwinSeeded.cs` and `MkDirWiringLinuxSeeded.cs`.
[<ImpureGuests>]
module MkDirSeeded =

    /// Shared by the two `mkdir` wiring guests, so that the only thing that
    /// differs between them is the flavour.
    let private mkDirWiringSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        let target (s : string) = SymlinkTarget.parseOrFail "test seed" s

        let mode (raw : int) =
            PermissionBits.parseOrFail "test seed" raw

        Map.ofList
            [
                name "f", SeedEntry.file (Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange)
                name "d", SeedEntry.directory Map.empty
                name "lf", SeedEntry.Symlink (target "f", None)
                name "ld", SeedEntry.Symlink (target "d", None)
                // The link whose target Darwin creates and Linux does not.
                // "nx" is deliberately absent.
                name "dang", SeedEntry.Symlink (target "nx", None)
                name "cyc", SeedEntry.Symlink (target "cyc", None)
                // A parent carrying S_ISGID, which only Linux passes on. Seeded
                // rather than chmod'ed into place, so that this case does not also
                // depend on `chmod`'s own rules for the bit.
                name "sg", SeedEntry.Directory (Map.empty, mode 0o2777, None)
                // Searchable but not writable, and holding a child: the child
                // answers EEXIST while a free name beside it answers EACCES,
                // which is what puts the write check *below* the EEXIST arm.
                name "nowrite",
                SeedEntry.Directory (Map.ofList [ name "kid", SeedEntry.directory Map.empty ], mode 0o555, None)
                // Unsearchable, and holding a child: looking the final name up
                // needs the search bit, so this answers EACCES where "nowrite"
                // — which can be searched but not written — answers EEXIST for
                // the same shape.
                name "nosearch",
                SeedEntry.Directory (Map.ofList [ name "kid", SeedEntry.directory Map.empty ], mode 0o666, None)
            ]

    let registrations () : ImpureRegistration list =
        [
            // `mkdir`'s flavour-dependent facts under a **Linux** kernel:
            // what a trailing separator costs, which mode bits survive, and
            // set-group-ID inheritance. Paired with the Darwin case below,
            // and neither alone can catch a handler that hardcodes one
            // platform's answers.
            //
            // The umask and the uid are set away from `KernelConfig`'s
            // defaults deliberately: a unit test hands the rules in by hand,
            // so only a guest can see that the handler reads
            // `Kernel.Umask` and `Kernel.UserId` rather than a constant.
            ImpureRegistration.runs
                { ImpureCase.make "MkDirWiringLinuxSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            Umask = PermissionBits.parseOrFail "test" 0o027
                            UserId = Some 1000u
                            FileSystem = mkDirWiringSeed
                        }
                }
            // The same checks in the same order under the Darwin flavour,
            // where a trailing separator reaches past the final component --
            // including the row that creates a dangling link's target.
            ImpureRegistration.runs
                { ImpureCase.make "MkDirWiringDarwinSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                            Umask = PermissionBits.parseOrFail "test" 0o027
                            UserId = Some 1000u
                            FileSystem = mkDirWiringSeed
                        }
                }
            // `mkdir`'s permission rule from the other side: uid 0, where
            // the 0o555 directory the two wiring guests are refused by lets
            // root bind a name. Between them the three cases make the
            // `privileged` argument falsifiable in both directions.
            ImpureRegistration.runs
                { ImpureCase.make "MkDirPrivilegedSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UserId = Some 0u
                            FileSystem = mkDirWiringSeed
                        }
                }
        ]
