namespace WoofWare.PawPrint.Test.ImpureGuests

open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SetEffectiveUserId.cs`.
[<ImpureGuests>]
module SetEffectiveUserId =

    /// `SetEffectiveUserId.cs` as `user`, who owns the file it reads.
    let private setEffectiveUserIdCase (user : uint32) : EndToEndTestCase =
        { ImpureCase.make "SetEffectiveUserId.cs" OraclePolicy.Never with
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = SimulatedUnixPlatform.linuxX64
                    UserId = Some user
                    FileSystem =
                        Map.ofList
                            [
                                DirectoryEntryName.parseOrFail "test seed" "s",
                                SeedEntry.File (
                                    ImmutableArray.CreateRange "secret"B,
                                    PermissionBits.parseOrFail "test seed" 0o600,
                                    None
                                )
                            ]
                }
        }

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (setEffectiveUserIdCase 1000u)
            ImpureRegistration.runs (setEffectiveUserIdCase 0u)
        ]
