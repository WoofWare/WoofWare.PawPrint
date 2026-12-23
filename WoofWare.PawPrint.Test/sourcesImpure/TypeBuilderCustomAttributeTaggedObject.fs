namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderCustomAttributeTaggedObject.cs`.
[<ImpureGuests>]
module TypeBuilderCustomAttributeTaggedObject =

    let registrations () : ImpureRegistration list =
        [
            // An emitted attribute whose constructor takes `object`, instantiated through `GetCustomAttributes`.
            // Dynamic-code switch overridden to true like its siblings; measured on real .NET 10 and 11 to exit 0,
            // and a control expecting 6 exits 1 on both.
            ImpureRegistration.runs
                { ImpureCase.make "TypeBuilderCustomAttributeTaggedObject.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
