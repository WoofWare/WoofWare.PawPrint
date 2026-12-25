namespace WoofWare.PawPrint.Test.ImpureGuests

open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketSendFile.cs`.
[<ImpureGuests>]
module SocketSendFile =

    /// The files `SocketSendFile.cs` and `SocketSendFileInterrupted.cs` send: `small`, of ten digits,
    /// and `large`, zero but for a byte in each 65521 that says where it is. `large` is longer than a
    /// real connection whose peer reads nothing takes, which on Linux can be several megabytes.
    let internal files (flavour : SimulatedUnixFlavour) : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) : DirectoryEntryName =
            DirectoryEntryName.parseOrFail "test seed" s

        let stride = 65521

        let length =
            match flavour with
            | SimulatedUnixFlavour.Linux -> 12 <<< 20
            | SimulatedUnixFlavour.Darwin -> 3 <<< 20

        let large =
            Array.init length (fun i -> if i % stride = 0 then byte (i / stride % 251 + 1) else 0uy)

        Map.ofList
            [
                name "small", SeedEntry.file (ImmutableArray.CreateRange "0123456789"B)
                name "large", SeedEntry.file (ImmutableArray.Create<byte> large)
            ]

    /// `SocketSendFile.cs` under `platform`.
    let private case (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        { ImpureCase.make "SocketSendFile.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
            ExpectedReturnCode = 0
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                    FileSystem = files (SimulatedUnixPlatform.flavour platform)
                }
        }

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (case SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (case SimulatedUnixPlatform.macOsArm64)
        ]
