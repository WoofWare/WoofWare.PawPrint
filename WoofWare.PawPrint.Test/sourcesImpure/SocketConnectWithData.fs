namespace WoofWare.PawPrint.Test.ImpureGuests

open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketConnectWithData.cs`.
[<ImpureGuests>]
module SocketConnectWithData =

    /// `SocketConnectWithData.cs` under `platform`: connecting a
    /// socket and sending data in one call, from CoreLib and from hand-rolled
    /// P/Invokes. On Darwin an empty file `darwin` tells the guest so.
    /// Compared against the real runtime on a host of the same flavour.
    let private socketConnectWithDataCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        { ImpureCase.make "SocketConnectWithData.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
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
            ImpureRegistration.runs (socketConnectWithDataCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (socketConnectWithDataCase SimulatedUnixPlatform.macOsArm64)
        ]
