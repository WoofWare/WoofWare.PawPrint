namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketTypeReported.cs`, on both flavours.
[<ImpureGuests>]
module SocketTypeReported =

    let registrations () : ImpureRegistration list =
        [ SimulatedUnixPlatform.linuxX64 ; SimulatedUnixPlatform.macOsArm64 ]
        |> List.map (fun platform ->
            ImpureRegistration.runs
                { ImpureCase.make "SocketTypeReported.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
                    ExpectedReturnCode =
                        match SimulatedUnixPlatform.flavour platform with
                        | SimulatedUnixFlavour.Linux -> 0
                        | SimulatedUnixFlavour.Darwin -> 100
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = platform
                        }
                }
        )
