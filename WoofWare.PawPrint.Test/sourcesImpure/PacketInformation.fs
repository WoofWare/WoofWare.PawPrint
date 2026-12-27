namespace WoofWare.PawPrint.Test.ImpureGuests

open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `PacketInformation.cs`.
[<ImpureGuests>]
module PacketInformation =

    /// `PacketInformation.cs` under `platform`:
    /// `SystemNative_TryGetIPPacketInformation` from hand-rolled P/Invokes, over
    /// control buffers in the flavour's layout. On Darwin an empty file `darwin`
    /// tells the guest so. Compared against the real runtime on a host of the same
    /// flavour.
    let private packetInformationCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        { ImpureCase.make "PacketInformation.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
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
            ImpureRegistration.runs (packetInformationCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (packetInformationCase SimulatedUnixPlatform.macOsArm64)
        ]
