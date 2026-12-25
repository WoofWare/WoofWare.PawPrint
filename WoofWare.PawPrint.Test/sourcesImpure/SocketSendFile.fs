namespace WoofWare.PawPrint.Test.ImpureGuests

open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketSendFile.cs` and `SocketSendFileInterrupted.cs`.
[<ImpureGuests>]
module SocketSendFile =

    /// The files the guests send: `small`, of ten digits, and `large`, zero but for a byte in each 65521
    /// that says where it is; and on Darwin an empty `darwin`, which tells them so.
    let private files (flavour : SimulatedUnixFlavour) : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) : DirectoryEntryName =
            DirectoryEntryName.parseOrFail "test seed" s

        let stride = 65521

        // More than a connection whose peer reads nothing takes by default, which on Linux can be
        // several megabytes.
        let length =
            match flavour with
            | SimulatedUnixFlavour.Linux -> 12 <<< 20
            | SimulatedUnixFlavour.Darwin -> 3 <<< 20

        let large =
            Array.init length (fun i -> if i % stride = 0 then byte (i / stride % 251 + 1) else 0uy)

        Map.ofList
            [
                match flavour with
                | SimulatedUnixFlavour.Linux -> ()
                | SimulatedUnixFlavour.Darwin -> yield name "darwin", SeedEntry.file ImmutableArray.Empty

                yield name "small", SeedEntry.file (ImmutableArray.CreateRange "0123456789"B)
                yield name "large", SeedEntry.file (ImmutableArray.Create<byte> large)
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

    /// `SocketSendFileInterrupted.cs` under `platform`: 0 on Linux and 100 on Darwin.
    let private interruptedCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        { case platform with
            FileName = "SocketSendFileInterrupted.cs"
            ExpectedReturnCode =
                match SimulatedUnixPlatform.flavour platform with
                | SimulatedUnixFlavour.Linux -> 0
                | SimulatedUnixFlavour.Darwin -> 100
        }

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (case SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (case SimulatedUnixPlatform.macOsArm64)
            ImpureRegistration.runs (interruptedCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (interruptedCase SimulatedUnixPlatform.macOsArm64)
        ]
