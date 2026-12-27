namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `SignalRetryKeepsShimCopies.cs`.
[<ImpureGuests>]
module SignalRetryKeepsShimCopies =

    let registrations () : ImpureRegistration list =
        [
            // A shim function a signal interrupts calls again with what it
            // copied from the caller's memory before its loop: accept's
            // length, poll's descriptors and a receive's message header,
            // rewritten by another thread while the call slept. Compared on
            // every host: both shims copy, on both kernels.
            ImpureRegistration.runs (ImpureCase.make "SignalRetryKeepsShimCopies.cs" OraclePolicy.Always)
        ]
