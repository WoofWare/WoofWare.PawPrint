namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SearchPermissionCwdSeeded.cs`.
[<ImpureGuests>]
module SearchPermissionCwdSeeded =

    /// An unsearchable directory holding the current directory, for the guest
    /// that pins how a relative path is resolved.
    let private searchPermissionCwdSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        let mode (raw : int) =
            PermissionBits.parseOrFail "test seed" raw

        let file (contents : string) =
            SeedEntry.file (Text.Encoding.UTF8.GetBytes contents |> ImmutableArray.CreateRange)

        Map.ofList
            [
                name "outer",
                SeedEntry.Directory (
                    Map.ofList
                        [
                            name "inner",
                            SeedEntry.Directory (
                                Map.ofList [ name "target", file "hello" ; name "sub", SeedEntry.directory Map.empty ],
                                mode 0o755,
                                None
                            )
                        ],
                    mode 0o666,
                    None
                )
            ]

    let registrations () : ImpureRegistration list =
        [
            // How a *relative* path is resolved: from the cwd's inode, not
            // by re-walking the cwd's own path under the guest's privilege.
            // Only a guest can see this; remove the exemption and the
            // interpreter fails loudly rather than answering differently.
            ImpureRegistration.runs
                { ImpureCase.make "SearchPermissionCwdSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UserId = Some 1000u
                            CurrentDirectory = AbsoluteUnixPath.parseOrFail "test" "/outer/inner"
                            FileSystem = searchPermissionCwdSeed
                        }
                }
        ]
