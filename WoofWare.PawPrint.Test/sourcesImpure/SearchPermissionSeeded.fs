namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SearchPermissionRootSeeded.cs` and `SearchPermissionSeeded.cs`.
[<ImpureGuests>]
module SearchPermissionSeeded =

    /// Shared by the two search-permission wiring guests, so that the only thing
    /// that differs between them is the uid.
    let private searchPermissionSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        let target (s : string) = SymlinkTarget.parseOrFail "test seed" s

        let mode (raw : int) =
            PermissionBits.parseOrFail "test seed" raw

        let file (contents : string) =
            SeedEntry.file (Text.Encoding.UTF8.GetBytes contents |> ImmutableArray.CreateRange)

        Map.ofList
            [
                // Readable but not searchable, and holding things worth reaching:
                // a directory, a file, and (by absence) a name that is not there.
                name "ns",
                SeedEntry.Directory (
                    Map.ofList [ name "kid", SeedEntry.directory Map.empty ; name "f", file "hello" ],
                    mode 0o666,
                    None
                )
                // The control: the same shape, searchable.
                name "open",
                SeedEntry.Directory (Map.ofList [ name "kid", SeedEntry.directory Map.empty ], mode 0o755, None)
                // A component spliced in from a symlink target is looked up like
                // any other, so this earns the same answer "ns/kid" does.
                name "lns", SeedEntry.Symlink (target "ns", None)
            ]

    let registrations () : ImpureRegistration list =
        [
            // The directory search bit at an unprivileged uid, and its uid-0
            // twin below. Between them the handler's privilege argument is
            // falsifiable in both directions; a unit test hands the walk its
            // privilege directly and so cannot see the wiring at all.
            ImpureRegistration.runs
                { ImpureCase.make "SearchPermissionSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UserId = Some 1000u
                            FileSystem = searchPermissionSeed
                        }
                }
            ImpureRegistration.runs
                { ImpureCase.make "SearchPermissionRootSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UserId = Some 0u
                            FileSystem = searchPermissionSeed
                        }
                }
        ]
