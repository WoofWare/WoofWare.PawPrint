namespace WoofWare.PawPrint.Test.ImpureGuests

open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Standing in a directory that has been removed, one guest per flavour.
[<ImpureGuests>]
module RmDirOrphanSeeded =

    /// Two nested directories, the inner of which the orphan guests stand in and
    /// then remove.
    let private rmDirOrphanSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        Map.ofList
            [
                name "work", SeedEntry.directory (Map.ofList [ name "inner", SeedEntry.directory Map.empty ])
            ]

    let private rmDirOrphanCurrentDirectory : AbsoluteUnixPath =
        AbsoluteUnixPath.parseOrFail "test seed" "/work/inner"

    /// The `rmdir` orphan guests have removed the directory they stand in, and
    /// then its parent. Both inodes must survive — the current directory holds
    /// the first, and the first's ".." holds the second, which is what both
    /// kernels were measured doing — while the directory the guest went on to
    /// create at the root must be ordinarily reachable.
    ///
    /// Not a fact any guest can read: freeing an inode is not something a
    /// process can watch, and the failure mode of getting it wrong is a
    /// `DirectoryContent.Parent` naming an inode the graph no longer contains.
    let private assertRmDirOrphanChainSurvives (state : IlMachineState) : unit =
        let kernel = state.Kernel
        let filesystem = (UnixSystem.fileSystem kernel.System)
        let root = VirtualFileSystem.root filesystem
        let pinned = ObjectLifetime.pinnedInodes kernel.System

        let survivors =
            VirtualFileSystem.inodes filesystem
            |> Map.toList
            |> List.map fst
            |> List.filter (fun inode -> inode <> root)
            // The device filesystem the kernel mounts at boot is not the guest's.
            |> List.filter (fun inode -> (VirtualFileSystem.mountedRootOf inode filesystem).IsNone)

        let orphaned =
            survivors
            |> List.filter (fun inode -> VirtualFileSystem.bindingCount inode filesystem = 0)

        // The current directory, and the parent it climbs to.
        match orphaned with
        | [ _ ; _ ] -> ()
        | other ->
            failwith
                $"expected exactly two orphaned inodes to survive -- the removed current directory and its removed parent -- but %d{other.Length} did: %A{other}. Freeing the parent would leave the orphan's \"..\" dangling; freeing neither means the cascade never fires."

        List.contains (UnixSystem.currentDirectoryInode kernel.ProcessId kernel.System) orphaned
        |> shouldEqual true

        for inode in orphaned do
            Set.contains inode pinned |> shouldEqual true

        // The directory created at the root afterwards is reachable, so the
        // orphaning did not simply break creation everywhere.
        survivors
        |> List.filter (fun inode -> VirtualFileSystem.bindingCount inode filesystem > 0)
        |> List.length
        |> shouldEqual 1

        VirtualFileSystem.checkInvariants pinned filesystem |> shouldEqual []

        // ...and the pin is what excuses them, rather than the rule having gone
        // quiet: without its pin, each is a defect of its own.
        for inode in orphaned do
            VirtualFileSystem.checkInvariants (Set.remove inode pinned) filesystem
            |> List.length
            |> shouldEqual 1

        EmulatedKernel.checkInvariants kernel |> shouldEqual []

    let registrations () : ImpureRegistration list =
        [
            // Standing in a directory that has been removed: what still
            // works there, what does not, and -- on the terminal state --
            // that its ancestors stay alive while it does.
            ImpureRegistration.runs
                { ImpureCase.make "RmDirOrphanLinuxSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            FileSystem = rmDirOrphanSeed
                            CurrentDirectory = rmDirOrphanCurrentDirectory
                        }
                    AssertTerminalState = Some assertRmDirOrphanChainSurvives
                }
            // The same, under Darwin -- whose `getcwd` reports a too-small
            // buffer where Linux reports the removed directory. Everything
            // else about an orphan is measured identical on the two.
            ImpureRegistration.runs
                { ImpureCase.make "RmDirOrphanDarwinSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                            FileSystem = rmDirOrphanSeed
                            CurrentDirectory = rmDirOrphanCurrentDirectory
                        }
                    AssertTerminalState = Some assertRmDirOrphanChainSurvives
                }
        ]
