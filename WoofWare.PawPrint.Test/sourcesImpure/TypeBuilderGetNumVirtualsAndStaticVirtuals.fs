namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderGetNumVirtualsAndStaticVirtuals.cs`.
[<ImpureGuests>]
module TypeBuilderGetNumVirtualsAndStaticVirtuals =

    let registrations () : ImpureRegistration list =
        [
            // `RuntimeTypeHandle_GetNumVirtualsAndStaticVirtuals` over created `TypeBuilder` types: an
            // interface counted through the QCall's wrapper, and a class through `GetInterfaceMap`.
            // Dynamic-code switch overridden to true like the other `TypeBuilder` guests; measured to
            // exit 0 on real .NET 10 and 11.
            ImpureRegistration.runs
                { ImpureCase.make "TypeBuilderGetNumVirtualsAndStaticVirtuals.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
