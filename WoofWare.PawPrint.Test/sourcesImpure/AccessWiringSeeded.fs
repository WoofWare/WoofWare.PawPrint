namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `AccessWiringDarwinSeeded.cs` and `AccessWiringLinuxSeeded.cs`.
[<ImpureGuests>]
module AccessWiringSeeded =

    /// What the two `access` wiring guests ask about: regular files with no
    /// execute bit, the owner's, and the other triple's, a file and a directory
    /// with no bits at all, and a link to the first file. Every entry is the
    /// configured user's.
    let private accessWiringSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        let file (bits : int) =
            SeedEntry.File (
                Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange,
                PermissionBits.parseOrFail "test seed" bits,
                None
            )

        Map.ofList
            [
                name "f", file 0o644
                name "x", file 0o100
                name "o", file 0o001
                name "z", file 0o000
                name "d", SeedEntry.Directory (Map.empty, PermissionBits.parseOrFail "test seed" 0o000, None)
                name "lf", SeedEntry.Symlink (SymlinkTarget.parseOrFail "test seed" "f", None)
            ]

    /// The kernel the Darwin `access` wiring guest runs under, as uid 1000.
    let private accessWiringDarwinConfig : KernelConfig =
        { KernelConfig.Default with
            UnixPlatform = SimulatedUnixPlatform.macOsArm64
            UserId = Some 1000u
            FileSystem = accessWiringSeed
        }

    let registrations () : ImpureRegistration list =
        [
            // `access` called directly, with what the BCL never passes: a
            // mode word with high bits, X_OK, and an unreadable path. Linux
            // as root, so that the execute rule root is not exempt from is
            // the one asked, and the mode word's EINVAL comes before the
            // path; Darwin as uid 1000, which ignores the high bits.
            ImpureRegistration.runs
                { ImpureCase.make "AccessWiringLinuxSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.linuxX64
                            UserId = Some 0u
                            FileSystem = accessWiringSeed
                        }
                }
            ImpureRegistration.runs
                { ImpureCase.make "AccessWiringDarwinSeeded.cs" OraclePolicy.Never with
                    KernelConfig = accessWiringDarwinConfig
                }
        ]
