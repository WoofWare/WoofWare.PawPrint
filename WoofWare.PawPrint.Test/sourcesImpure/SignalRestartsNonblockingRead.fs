namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `SignalRestartsNonblockingRead.cs`.
[<ImpureGuests>]
module SignalRestartsNonblockingRead =

    let registrations () : ImpureRegistration list =
        [
            {
                Case = ImpureCase.make "SignalRestartsNonblockingRead.cs" OraclePolicy.Always
                Parking =
                    { GuestParking.nowhere with
                        Net10 =
                            Some
                                "The guest calls `SystemNative_ReadFromNonblocking`, which .NET 10's libSystem.Native does not export, so a real process throws `EntryPointNotFoundException`. Un-park it only for a runtime whose shim exports it."
                    }
            }
        ]
