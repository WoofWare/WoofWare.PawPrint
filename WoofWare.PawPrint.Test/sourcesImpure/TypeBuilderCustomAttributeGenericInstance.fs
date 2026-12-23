namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderCustomAttributeGenericInstance.cs`.
[<ImpureGuests>]
module TypeBuilderCustomAttributeGenericInstance =

    let registrations () : ImpureRegistration list =
        [
            // An emitted attribute whose type is `GenAttribute<int>`, instantiated through `GetCustomAttributes`.
            // Dynamic-code switch overridden to true like its siblings; measured on real .NET 10 and 11 to exit 0,
            // and a control expecting 5 exits 1 on both.
            ImpureRegistration.runs
                { ImpureCase.make "TypeBuilderCustomAttributeGenericInstance.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
