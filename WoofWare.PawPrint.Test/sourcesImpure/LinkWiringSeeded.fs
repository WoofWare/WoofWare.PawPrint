namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `LinkWiringDarwinSeeded.cs` and `LinkWiringLinuxSeeded.cs`.
[<ImpureGuests>]
module LinkWiringSeeded =

    /// Shared by the two `link` wiring guests, so that the only thing that
    /// differs between them is the configured flavour.
    let private linkWiringSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        let target (s : string) = SymlinkTarget.parseOrFail "test seed" s

        let mode (raw : int) =
            PermissionBits.parseOrFail "test seed" raw

        let root : InodeOwner option =
            Some
                {
                    User = UserId.root
                    Group = GroupId.parseOrFail "test seed" 0u
                }

        let hello = Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange

        Map.ofList
            [
                name "f", SeedEntry.file hello
                name "g", SeedEntry.file hello
                name "lf", SeedEntry.Symlink (target "f", None)
                // "nx" is deliberately absent.
                name "dang", SeedEntry.Symlink (target "nx", None)
                name "ro", SeedEntry.File (hello, mode 0o644, root)
                name "rw", SeedEntry.File (hello, mode 0o666, root)
                name "su", SeedEntry.File (hello, mode 0o4666, root)
            ]

    let registrations () : ImpureRegistration list =
        [
            // `link`'s flavour-dependent rows under a Linux-configured
            // kernel with protected_hardlinks on, as uid 1000.
            ImpureRegistration.runs
                { ImpureCase.make "LinkWiringLinuxSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UserId = Some 1000u
                            GroupId = Some 1000u
                            ProtectedFiles =
                                { ProtectedFiles.off with
                                    Hardlinks = HardlinkProtection.NonOwnersNeedReadAndWrite
                                }
                            FileSystem = linkWiringSeed
                        }
                }
            // The same checks under the Darwin flavour.
            ImpureRegistration.runs
                { ImpureCase.make "LinkWiringDarwinSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                            UserId = Some 1000u
                            GroupId = Some 1000u
                            FileSystem = linkWiringSeed
                        }
                }
        ]
