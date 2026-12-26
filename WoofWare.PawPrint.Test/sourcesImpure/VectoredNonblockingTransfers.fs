namespace WoofWare.PawPrint.Test.ImpureGuests

open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `VectoredNonblockingTransfers.cs`.
[<ImpureGuests>]
module VectoredNonblockingTransfers =

    /// `VectoredNonblockingTransfers.cs` under `platform`. On Darwin an empty file `darwin` tells the
    /// guest so.
    let private registration (platform : SimulatedUnixPlatform) : ImpureRegistration =
        {
            Case =
                { ImpureCase.make "VectoredNonblockingTransfers.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = platform
                            FileSystem =
                                match SimulatedUnixPlatform.flavour platform with
                                | SimulatedUnixFlavour.Linux -> Map.empty
                                | SimulatedUnixFlavour.Darwin ->
                                    Map.ofList
                                        [
                                            DirectoryEntryName.parseOrFail "test seed" "darwin",
                                            SeedEntry.file ImmutableArray.Empty
                                        ]
                        }
                }
            Parking =
                { GuestParking.nowhere with
                    Net10 =
                        Some
                            "The guest calls `SystemNative_ReadV` and `SystemNative_WriteV`, which .NET 10's libSystem.Native does not export, so a real process throws `EntryPointNotFoundException` for each. Un-park it only for a runtime whose shim exports them."
                }
        }

    let registrations () : ImpureRegistration list =
        [
            registration SimulatedUnixPlatform.linuxX64
            registration SimulatedUnixPlatform.macOsArm64
        ]
