namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicMethodTargetSite.cs`.
[<ImpureGuests>]
module DynamicMethodTargetSite =

    let registrations () : ImpureRegistration list =
        [
            // `Exception.TargetSite` of an exception thrown in a `Reflection.Emit` method is
            // the `DynamicMethod` itself, and `Exception.Source` names its module's assembly.
            // Verified to exit 0 on real .NET 10 and 11.
            ImpureRegistration.runs
                { ImpureCase.make "DynamicMethodTargetSite.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
