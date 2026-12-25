namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketSendFileInterrupted.cs`.
[<ImpureGuests>]
module SocketSendFileInterrupted =

    /// `SocketSendFileInterrupted.cs` under `platform`: 0 on Linux and 100 on Darwin.
    let private case (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        { ImpureCase.make "SocketSendFileInterrupted.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
            ExpectedReturnCode =
                match SimulatedUnixPlatform.flavour platform with
                | SimulatedUnixFlavour.Linux -> 0
                | SimulatedUnixFlavour.Darwin -> 100
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                    FileSystem = SocketSendFile.files (SimulatedUnixPlatform.flavour platform)
                }
        }

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (case SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (case SimulatedUnixPlatform.macOsArm64)
        ]
