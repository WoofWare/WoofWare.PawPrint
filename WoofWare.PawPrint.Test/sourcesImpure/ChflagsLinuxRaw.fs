namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `ChflagsLinuxRaw.cs`.
[<ImpureGuests>]
module ChflagsLinuxRaw =

    let registrations () : ImpureRegistration list =
        [
            // Darwin's answers are in `ChflagsDarwin.cs`.
            ImpureRegistration.runs (ImpureCase.make "ChflagsLinuxRaw.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour)
        ]
