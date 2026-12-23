namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderVerifyInterfaceIsImplemented.cs`.
[<ImpureGuests>]
module TypeBuilderVerifyInterfaceIsImplemented =

    let registrations () : ImpureRegistration list =
        [
            // `RuntimeTypeHandle_VerifyInterfaceIsImplemented` over a created `TypeBuilder` type
            // and over the dynamic-methods class, on either side. Dynamic-code switch overridden
            // to true like the other `DynamicMethod` guests; measured to exit 0 on real .NET 10
            // and 11.
            ImpureRegistration.runs
                { ImpureCase.make "TypeBuilderVerifyInterfaceIsImplemented.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
