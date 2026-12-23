namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicMethodGetCurrentMethod.cs`.
[<ImpureGuests>]
module DynamicMethodGetCurrentMethod =

    let registrations () : ImpureRegistration list =
        [
            // `MethodBase.GetCurrentMethod()` called from a `Reflection.Emit` method is the
            // `DynamicMethod` itself. Verified to exit 0 on real .NET 10 and 11.
            ImpureRegistration.runs
                { ImpureCase.make "DynamicMethodGetCurrentMethod.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
