namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open System.Collections.Immutable
open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `EnumerateClosedFdSeeded.cs`.
[<ImpureGuests>]
module EnumerateClosedFdSeeded =

    /// For the guest that closes a directory stream's descriptor behind its
    /// back: an empty directory to remove, and a file to open so the stream's
    /// descriptor number can be derived rather than assumed.
    let private enumerateClosedFdSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        Map.ofList
            [
                name "gone", SeedEntry.directory Map.empty
                name "f", SeedEntry.file (Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange)
            ]

    /// The guest closed its stream's descriptor, removed the directory, and then
    /// closed the stream. Whatever it did, this kernel's own bookkeeping must be
    /// sound afterwards: the directory's inode had nothing left holding it, so
    /// it must have been reaped rather than left unreachable from the root.
    ///
    /// Not a fact any guest can read. Without it, a `CloseDir` that left the
    /// `DIR*` bound, or a descriptor that kept holding the directory after the
    /// guest closed it, would pass every other assertion in this slice.
    let private assertClosedFdLeftNoOrphan (state : IlMachineState) : unit =
        state.Kernel.DirectoryStreamFds |> shouldEqual Map.empty

        VirtualFileSystem.checkInvariants Set.empty (UnixSystem.fileSystem state.Kernel.System)
        |> shouldEqual []

        EmulatedKernel.checkInvariants state.Kernel |> shouldEqual []

    let registrations () : ImpureRegistration list =
        [
            // The interpreter's own bookkeeping after a guest closed its
            // stream's descriptor behind its back. PawPrint-only: `closedir`
            // on a stream whose fd has gone is undefined behaviour, so there
            // is no oracle and running it for real is unwise.
            ImpureRegistration.runs
                { ImpureCase.make "EnumerateClosedFdSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UserId = Some 1000u
                            FileSystem = enumerateClosedFdSeed
                        }
                    AssertTerminalState = Some assertClosedFdLeftNoOrphan
                }
        ]
