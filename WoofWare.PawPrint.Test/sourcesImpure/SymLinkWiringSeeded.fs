namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SymLinkWiringDarwinSeeded.cs` and `SymLinkWiringLinuxSeeded.cs`.
[<ImpureGuests>]
module SymLinkWiringSeeded =

    /// Shared by the two `symlink` wiring guests, so that the only thing that
    /// differs between them is the configured flavour.
    let private symLinkWiringSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        let target (s : string) = SymlinkTarget.parseOrFail "test seed" s

        let mode (raw : int) =
            PermissionBits.parseOrFail "test seed" raw

        // A directory of another group, which the caller may write: a new link
        // in it takes the caller's group on Linux and the directory's on Darwin.
        let otherGroup : InodeOwner option =
            Some
                {
                    User = UserId.root
                    Group = GroupId.parseOrFail "test seed" 4242u
                }

        Map.ofList
            [
                name "f", SeedEntry.file (Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange)
                name "lf", SeedEntry.Symlink (target "f", None)
                // "nx" is deliberately absent.
                name "dang", SeedEntry.Symlink (target "nx", None)
                name "grp", SeedEntry.Directory (Map.empty, mode 0o777, otherGroup)
                name "sg", SeedEntry.Directory (Map.empty, mode 0o2777, otherGroup)
            ]

    let registrations () : ImpureRegistration list =
        [
            // `symlink`'s flavour-dependent rows under a Linux-configured
            // kernel, with the umask, uid and gid away from their defaults
            // so that only a handler reading the process's own can pass.
            ImpureRegistration.runs
                { ImpureCase.make "SymLinkWiringLinuxSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            Umask = PermissionBits.parseOrFail "test" 0o027
                            UserId = Some 1000u
                            GroupId = Some 1000u
                            FileSystem = symLinkWiringSeed
                        }
                }
            // The same checks under the Darwin flavour.
            ImpureRegistration.runs
                { ImpureCase.make "SymLinkWiringDarwinSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                            Umask = PermissionBits.parseOrFail "test" 0o027
                            UserId = Some 1000u
                            GroupId = Some 1000u
                            FileSystem = symLinkWiringSeed
                        }
                }
        ]
