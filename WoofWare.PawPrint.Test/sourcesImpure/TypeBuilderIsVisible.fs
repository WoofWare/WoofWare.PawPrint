namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderIsVisible.cs`.
[<ImpureGuests>]
module TypeBuilderIsVisible =

    let registrations () : ImpureRegistration list =
        [
            // `RuntimeTypeHandle_IsVisible` of a dynamic module's created types, and the managed
            // walk of their `TypeBuilder`s. Dynamic-code switch overridden to true like its siblings;
            // measured to exit 0 on real .NET 10 and 11.
            ImpureRegistration.runs
                { ImpureCase.make "TypeBuilderIsVisible.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
