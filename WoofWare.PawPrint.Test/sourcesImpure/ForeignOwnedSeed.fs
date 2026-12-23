namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open System.Collections.Immutable
open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `ForeignOwnedSeed.cs`.
[<ImpureGuests>]
module ForeignOwnedSeed =

    /// The seed `ForeignOwnedSeed.cs` reads: a root-owned `etc/` holding a
    /// root-owned `passwd`, and three files of root's in the process's
    /// effective group (1500), one of its supplementary groups (3000), and a
    /// group it is not in (5000). Every mode is one of the probe-measured shapes
    /// the permission rules already answer; what is new is only who owns them.
    let private foreignOwnedSeed : Map<DirectoryEntryName, SeedEntry> =
        let owner (user : uint32) (group : uint32) : InodeOwner option =
            Some
                {
                    User = UserId.parseOrFail "test seed" user
                    Group = GroupId.parseOrFail "test seed" group
                }

        let bytes (text : string) : ImmutableArray<byte> =
            Text.Encoding.UTF8.GetBytes text |> ImmutableArray.CreateRange

        let entry (name : string) (mode : int) (group : uint32) (contents : string) : DirectoryEntryName * SeedEntry =
            DirectoryEntryName.parseOrFail "test seed" name,
            SeedEntry.File (bytes contents, PermissionBits.parseOrFail "test seed" mode, owner 0u group)

        Map.ofList
            [
                DirectoryEntryName.parseOrFail "test seed" "etc",
                SeedEntry.Directory (
                    Map.ofList
                        [
                            entry "passwd" 0o644 0u "root:x:0:0::/root:/bin/sh\n"
                            entry "egid-group" 0o464 1500u "g"
                            entry "extra-group" 0o464 3000u "g"
                            entry "other-group" 0o464 5000u "g"
                        ],
                    PermissionBits.parseOrFail "test seed" 0o755,
                    owner 0u 0u
                )
            ]

    /// The configuration `ForeignOwnedSeed.cs` runs under on `platform`: uid
    /// 1000 in group 1500 (distinct, so that an effective group read from the
    /// user ID shows), with supplementary groups given out of order, and the
    /// root directory root's.
    let private foreignOwnedConfig (platform : SimulatedUnixPlatform) : KernelConfig =
        { KernelConfig.Default with
            UnixPlatform = platform
            UserId = Some 1000u
            GroupId = Some 1500u
            SupplementaryGroups = [ 4000u ; 3000u ; 2000u ]
            FileSystem = foreignOwnedSeed
            FileSystemRootOwner =
                Some
                    {
                        User = UserId.root
                        Group = GroupId.parseOrFail "test seed" 0u
                    }
        }

    /// The registration of `ForeignOwnedSeed.cs` on `platform`, whose guest
    /// echoes the effective group 1500 and `groups`, the list `getgroups(2)`
    /// reports.
    let private foreignOwnedCase (platform : SimulatedUnixPlatform) (groups : uint32 list) : EndToEndTestCase =
        {
            FileName = "ForeignOwnedSeed.cs"
            ExpectedReturnCode = 0
            KernelConfig = foreignOwnedConfig platform
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.Never
            ExpectsUnhandledException = false
            AssertTerminalState =
                Some (fun state ->
                    OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput state.Kernel.OutputLog
                    |> Seq.toArray
                    |> shouldEqual (
                        Array.ofList (1500u :: uint32 groups.Length :: groups)
                        |> Array.collect (fun value ->
                            [|
                                byte (value &&& 0xFFu)
                                byte ((value >>> 8) &&& 0xFFu)
                                byte ((value >>> 16) &&& 0xFFu)
                                byte ((value >>> 24) &&& 0xFFu)
                            |]
                        )
                    )
                )
        }

    let registrations () : ImpureRegistration list =
        [
            // A Linux process on a filesystem it does not own: EACCES on
            // writing and on creating, and CoreLib's read-only check through
            // `GetEGid` and `GetGroups`. The guest echoes the effective group
            // and the reported groups, which Linux sorts although they were
            // configured out of order.
            ImpureRegistration.runs (foreignOwnedCase SimulatedUnixPlatform.linuxX64 [ 2000u ; 3000u ; 4000u ])
            // The same on Darwin, whose group list is the effective group
            // followed by the supplementary groups as they were configured.
            ImpureRegistration.runs (
                foreignOwnedCase SimulatedUnixPlatform.macOsArm64 [ 1500u ; 4000u ; 3000u ; 2000u ]
            )
        ]
