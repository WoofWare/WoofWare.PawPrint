namespace WoofWare.PawPrint.Test.ImpureGuests

open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketErrorQueue.cs`.
[<ImpureGuests>]
module SocketErrorQueue =

    /// `SocketErrorQueue.cs` under `platform`: whether a socket is at its
    /// out-of-band mark, and what its error queue holds, from CoreLib and from
    /// hand-rolled P/Invokes. On Darwin an empty file `darwin` tells the guest so.
    /// Compared against the real runtime on a host of the same flavour.
    let private socketErrorQueueCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        { ImpureCase.make "SocketErrorQueue.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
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
            ImpureRegistration.runs (socketErrorQueueCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (socketErrorQueueCase SimulatedUnixPlatform.macOsArm64)
        ]
