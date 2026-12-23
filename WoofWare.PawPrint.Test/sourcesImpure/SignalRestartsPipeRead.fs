namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `SignalRestartsPipeRead.cs`.
[<ImpureGuests>]
module SignalRestartsPipeRead =

    let registrations () : ImpureRegistration list =
        [
            // A signal interrupts a blocking read of an empty pipe, which
            // SA_RESTART restarts on both kernels, so the read returns the
            // byte the handler writes and errno is left at 0. Compared on
            // every host.
            ImpureRegistration.runs (ImpureCase.make "SignalRestartsPipeRead.cs" OraclePolicy.Always)
        ]
