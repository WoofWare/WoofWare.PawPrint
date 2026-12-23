namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `SignalCallbackLocalsAnnounced.cs`.
[<ImpureGuests>]
module SignalCallbackLocalsAnnounced =

    let registrations () : ImpureRegistration list =
        [
            // A callback installed with SystemNative_SetPosixSignalHandler
            // names System.Collections only in a local, which is loaded,
            // and announced to an AssemblyLoad handler, when the callback
            // is compiled. Compared on every host.
            ImpureRegistration.runs (ImpureCase.make "SignalCallbackLocalsAnnounced.cs" OraclePolicy.Always)
        ]
