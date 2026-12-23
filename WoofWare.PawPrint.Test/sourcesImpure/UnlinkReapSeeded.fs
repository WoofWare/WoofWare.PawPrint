namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open System.Collections.Immutable
open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `UnlinkReapSeeded.cs`.
[<ImpureGuests>]
module UnlinkReapSeeded =

    /// The two files `UnlinkReapSeeded.cs` opens, one of which it closes.
    let private unlinkReapSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        let file (contents : string) =
            SeedEntry.file (Text.Encoding.UTF8.GetBytes contents |> ImmutableArray.CreateRange)

        Map.ofList
            [
                name "held", file "payload"
                name "kept", file "kept-bytes"
                // Never opened, so the `unlink` itself has to free it.
                name "plain", file "never opened"
            ]

    /// `UnlinkReapSeeded.cs` has removed the last name of three inodes: one it
    /// never opened, one it opened and closed, and one it still holds. The first
    /// two must be gone — freed by the `unlink` and by the `close` respectively,
    /// which are the two halves of the rule — and the third must not be, excused
    /// its unreachability by being pinned.
    ///
    /// This is the only place either half of `ObjectLifetime.forgetIfUnheld` is
    /// visible: freeing an inode is not something a guest can observe, and
    /// failing to free one shows up only as a filesystem that grows without
    /// bound.
    let private assertUnlinkReapedExactlyOne (state : IlMachineState) : unit =
        let kernel = state.Kernel
        let filesystem = (UnixSystem.fileSystem kernel.System)
        let pinned = ObjectLifetime.pinnedInodes kernel.System

        let survivors =
            VirtualFileSystem.inodes filesystem
            |> Map.toList
            |> List.map fst
            |> List.filter (fun inode -> inode <> VirtualFileSystem.root filesystem)
            // The device filesystem the kernel mounts at boot is not the guest's.
            |> List.filter (fun inode -> (VirtualFileSystem.mountedRootOf inode filesystem).IsNone)

        match survivors with
        | [ kept ] ->
            // Held open, so unreachable and legitimately so.
            VirtualFileSystem.bindingCount kept filesystem |> shouldEqual 0
            Set.contains kept pinned |> shouldEqual true

            VirtualFileSystem.checkInvariants pinned filesystem |> shouldEqual []

            // ...and the pin is what excuses it, rather than the rule having
            // gone quiet: without it, this is a defect.
            VirtualFileSystem.checkInvariants (Set.remove kept pinned) filesystem
            |> List.length
            |> shouldEqual 1

            EmulatedKernel.checkInvariants kernel |> shouldEqual []
        | other ->
            failwith
                $"expected exactly one inode besides the root to survive the run -- the one the guest still holds open -- but %d{other.Length} did: %A{other}. The guest unlinks three files: one it never opened (so the unlink must free it), one it opened and closed (so the close must), and one it still holds. A survivor beyond the third means one of those two halves did not reap; none means something reaped an inode a descriptor still names."

    let registrations () : ImpureRegistration list =
        [
            // What becomes of an inode whose last name has gone: freed if
            // nothing holds it, kept if something does. Not a fact any guest
            // can read, so the assertion is on the terminal state.
            ImpureRegistration.runs
                { ImpureCase.make "UnlinkReapSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            FileSystem = unlinkReapSeed
                        }
                    AssertTerminalState = Some assertUnlinkReapedExactlyOne
                }
        ]
