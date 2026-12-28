namespace WoofWare.PawPrint.Test.ImpureGuests

open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketReceiveMessageFrom.cs`.
[<ImpureGuests>]
module SocketReceiveMessageFrom =

    /// `SocketReceiveMessageFrom.cs` under `platform`: where each datagram was
    /// sent and which interface it came by. On Darwin an empty file `darwin` tells the guest so.
    /// Compared against the real runtime on a host of the same flavour.
    let private socketReceiveMessageFromCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        { ImpureCase.make "SocketReceiveMessageFrom.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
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

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (socketReceiveMessageFromCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (socketReceiveMessageFromCase SimulatedUnixPlatform.macOsArm64)
        ]
