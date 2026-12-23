namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `CopyFileWiringDarwinSeeded.cs` and `CopyFileWiringLinuxSeeded.cs`.
[<ImpureGuests>]
module CopyFileWiringSeeded =

    /// What `CopyFileWiringLinuxSeeded.cs` copies from and onto, owned by uid
    /// 1000 unless it says otherwise.
    let copyFileWiringLinuxSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        let bytes (contents : string) =
            Text.Encoding.UTF8.GetBytes contents |> ImmutableArray.CreateRange

        let mode (raw : int) =
            PermissionBits.parseOrFail "test seed" raw

        Map.ofList
            [
                name "src", SeedEntry.file (bytes "hello")
                name "empty", SeedEntry.file (bytes "")
                name "f", SeedEntry.File (bytes "hello", mode 0o640, None)
                name "suid", SeedEntry.File (bytes "hello", mode 0o4755, None)
                name "theirs",
                SeedEntry.File (
                    bytes "previous",
                    mode 0o666,
                    Some
                        {
                            User = UserId.root
                            Group = GroupId.parseOrFail "test seed" 0u
                        }
                )
                name "ro",
                SeedEntry.Directory (
                    Map.ofList [ name "w", SeedEntry.File (bytes "writable inside", mode 0o666, None) ],
                    mode 0o555,
                    None
                )
                name "dang", SeedEntry.Symlink (SymlinkTarget.parseOrFail "test seed" "nowhere", None)
                name "lt", SeedEntry.Symlink (SymlinkTarget.parseOrFail "test seed" "t", None)
                name "t", SeedEntry.file (bytes "target")
            ]

    /// What `CopyFileWiringDarwinSeeded.cs` clones, owned by uid 501.
    let private copyFileWiringDarwinSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        let bytes (contents : string) =
            Text.Encoding.UTF8.GetBytes contents |> ImmutableArray.CreateRange

        let mode (raw : int) =
            PermissionBits.parseOrFail "test seed" raw

        Map.ofList
            [
                name "f", SeedEntry.File (bytes "hello", mode 0o640, None)
                name "suid", SeedEntry.File (bytes "hello", mode 0o4755, None)
                name "g", SeedEntry.file (bytes "other")
                name "ro", SeedEntry.Directory (Map.empty, mode 0o555, None)
                name "dang", SeedEntry.Symlink (SymlinkTarget.parseOrFail "test seed" "nowhere", None)
            ]

    let registrations () : ImpureRegistration list =
        [
            // File.Copy on a Linux kernel with a umask and uid away from
            // the defaults, onto files and links whose answer the oracle's
            // host cannot be made to give, and SystemNative_CopyFile called
            // directly for the errno each copy leaves.
            ImpureRegistration.runs
                { ImpureCase.make "CopyFileWiringLinuxSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            Umask = PermissionBits.parseOrFail "test" 0o077
                            UserId = Some 1000u
                            FileSystem = copyFileWiringLinuxSeed
                        }
                }
            // clonefile on a Darwin kernel, through the guest's own libc
            // P/Invoke, with a umask a clone must not apply.
            ImpureRegistration.runs
                { ImpureCase.make "CopyFileWiringDarwinSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                            Umask = PermissionBits.parseOrFail "test" 0o077
                            UserId = Some 501u
                            FileSystem = copyFileWiringDarwinSeed
                        }
                }
        ]
