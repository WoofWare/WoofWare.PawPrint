namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `NonblockingTransfers.cs`.
[<ImpureGuests>]
module NonblockingTransfers =

    /// `NonblockingTransfers.cs` under `platform`, whose checks are the ones that
    /// the two flavours agree on.
    let private registration (platform : SimulatedUnixPlatform) : ImpureRegistration =
        {
            Case =
                { ImpureCase.make "NonblockingTransfers.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = platform
                        }
                }
            Parking =
                { GuestParking.nowhere with
                    Net10 =
                        Some
                            "The guest calls `SystemNative_ReadFromNonblocking` and `SystemNative_WriteToNonblocking`, which .NET 10's libSystem.Native does not export, so a real process throws `EntryPointNotFoundException` for each. Un-park it only for a runtime whose shim exports them."
                }
        }

    let registrations () : ImpureRegistration list =
        [
            registration SimulatedUnixPlatform.linuxX64
            registration SimulatedUnixPlatform.macOsArm64
        ]
