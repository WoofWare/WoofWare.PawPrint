namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open System.Collections.Immutable
open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// `rmdir`'s flavour-dependent facts, one guest per flavour.
[<ImpureGuests>]
module RmDirWiringSeeded =

    /// Shared by the two `rmdir` wiring guests, so that the only thing that
    /// differs between them is the configured flavour and the constants each
    /// expects.
    let private rmDirWiringSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        let target (s : string) = SymlinkTarget.parseOrFail "test seed" s

        let mode (raw : int) =
            PermissionBits.parseOrFail "test seed" raw

        Map.ofList
            [
                name "f", SeedEntry.file (Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange)
                // Empty, so that Darwin's walk -- which follows `ld` under a
                // trailing separator -- really can remove it. That row is the
                // destructive divergence, and a non-empty `d` would hide it
                // behind ENOTEMPTY.
                name "d", SeedEntry.directory Map.empty
                name "ld", SeedEntry.Symlink (target "d", None)
                name "dang", SeedEntry.Symlink (target "nx", None)
                name "cyc", SeedEntry.Symlink (target "cyc", None)
                // Followed to the root by Darwin's walk, giving EISDIR where
                // Linux never looks and answers ENOTDIR.
                name "lroot", SeedEntry.Symlink (target "/", None)
                // Opened, removed, and `fstat`ed on either side of the removal:
                // the one guest-readable half of
                // `RmDirRules.RemovedDirectoryEffect`.
                name "stamped", SeedEntry.directory Map.empty
                // Searchable but not writable, holding one of each kind: the
                // file is EACCES on Linux and ENOTDIR on Darwin, which is the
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

    /// The `rmdir` wiring guests each remove a directory nothing is left holding,
    /// so the inode must be gone rather than merely nameless.
    ///
    /// Not a fact any guest can read — freeing an inode is not something a
    /// process can watch — and the orphan guests cannot check it either, since
    /// everything they remove stays pinned. Without this, a handler that never
    /// called `ObjectLifetime.forgetIfUnheld` would pass every other assertion
    /// in this slice.
    let private assertRmDirLeftNoOrphan (state : IlMachineState) : unit =
        VirtualFileSystem.checkInvariants Set.empty (UnixSystem.fileSystem state.Kernel.System)
        |> shouldEqual []

        EmulatedKernel.checkInvariants state.Kernel |> shouldEqual []

    let registrations () : ImpureRegistration list =
        [
            // `rmdir`'s flavour-dependent facts under a **Linux** kernel,
            // paired with the Darwin case below. Neither alone can catch a
            // handler that hardcodes one platform's answers -- and here that
            // would not merely answer wrongly, it would destroy a different
            // object.
            ImpureRegistration.runs
                { ImpureCase.make "RmDirWiringLinuxSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UserId = Some 1000u
                            FileSystem = rmDirWiringSeed
                        }
                    AssertTerminalState = Some assertRmDirLeftNoOrphan
                }
            // The same checks under the Darwin flavour, whose walk resolves
            // a trailing separator -- including the row that follows `ld` to
            // an empty directory and removes *that*, where Linux answers
            // ENOTDIR and removes nothing.
            ImpureRegistration.runs
                { ImpureCase.make "RmDirWiringDarwinSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                            UserId = Some 1000u
                            FileSystem = rmDirWiringSeed
                        }
                    AssertTerminalState = Some assertRmDirLeftNoOrphan
                }
        ]
