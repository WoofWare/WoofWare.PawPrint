namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test

/// Registers `NonblockingWriteAwaitsPort.cs`.
[<ImpureGuests>]
module NonblockingWriteAwaitsPort =

    let registrations () : ImpureRegistration list =
        [
            {
                // No host has one ephemeral port, so nothing can be compared.
                Case =
                    { ImpureCase.make "NonblockingWriteAwaitsPort.cs" OraclePolicy.Never with
                        KernelConfig =
                            { KernelConfig.Default with
                                EphemeralPortRange = Some (40000us, 40000us)
                            }
                    }
                Parking =
                    { GuestParking.nowhere with
                        Net10 =
                            Some
                                "The guest calls `SystemNative_WriteToNonblocking`, which .NET 10's libSystem.Native does not export, so a real process throws `EntryPointNotFoundException`. Un-park it only for a runtime whose shim exports it."
                    }
            }
        ]
