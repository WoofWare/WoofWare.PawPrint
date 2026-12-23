namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicMethodFrameMethodBase.cs`.
[<ImpureGuests>]
module DynamicMethodFrameMethodBase =

    let registrations () : ImpureRegistration list =
        [
            // The `MethodBase` of a `Reflection.Emit` method's captured frame is the
            // `DynamicMethod` itself, recovered through `RuntimeMethodHandle.GetResolver`.
            // Verified to exit 0 on real .NET 10 and 11.
            ImpureRegistration.runs
                { ImpureCase.make "DynamicMethodFrameMethodBase.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
