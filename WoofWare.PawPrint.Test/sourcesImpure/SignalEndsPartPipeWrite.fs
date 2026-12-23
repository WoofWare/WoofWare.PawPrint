namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `SignalEndsPartPipeWrite.cs`.
[<ImpureGuests>]
module SignalEndsPartPipeWrite =

    let registrations () : ImpureRegistration list =
        [
            // A signal ends a blocking write with part of it in: the call
            // returns the count put in, restart or not, on both kernels.
            // Compared on every host.
            ImpureRegistration.runs (ImpureCase.make "SignalEndsPartPipeWrite.cs" OraclePolicy.Always)
        ]
