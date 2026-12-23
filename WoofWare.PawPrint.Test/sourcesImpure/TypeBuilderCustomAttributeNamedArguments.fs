namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderCustomAttributeNamedArguments.cs`.
[<ImpureGuests>]
module TypeBuilderCustomAttributeNamedArguments =

    let registrations () : ImpureRegistration list =
        [
            // An emitted attribute's named fields of type `Type`, `int[]` and an enum. Dynamic-code switch overridden
            // to true like its siblings; measured on real .NET 10 and 11 to exit 0, and a control expecting another
            // type exits 1 on both.
            ImpureRegistration.runs
                { ImpureCase.make "TypeBuilderCustomAttributeNamedArguments.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
