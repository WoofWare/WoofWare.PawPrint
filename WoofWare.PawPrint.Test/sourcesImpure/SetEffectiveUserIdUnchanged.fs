namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `SetEffectiveUserIdUnchanged.cs`.
[<ImpureGuests>]
module SetEffectiveUserIdUnchanged =

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (
                ImpureCase.make "SetEffectiveUserIdUnchanged.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour
            )
        ]
