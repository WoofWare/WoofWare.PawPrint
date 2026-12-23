namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicMethodsClassIsVisible.cs`.
[<ImpureGuests>]
module DynamicMethodsClassIsVisible =

    let registrations () : ImpureRegistration list =
        [
            // `RuntimeTypeHandle_IsVisible` of the dynamic-methods class, reached through CoreLib's
            // internals by name, and of its array type. Dynamic-code switch overridden to true like the
            // other `DynamicMethod` guests; measured to exit 0 on real .NET 10 and 11.
            ImpureRegistration.runs
                { ImpureCase.make "DynamicMethodsClassIsVisible.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
