namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeNameReservedCharacters.cs`.
[<ImpureGuests>]
module TypeNameReservedCharacters =

    let registrations () : ImpureRegistration list =
        [
            // `RuntimeTypeHandle_ConstructName` and `RuntimeMethodHandle_ConstructInstantiation`
            // over created types whose names hold characters a type name reserves, which
            // `TypeNameBuilder::EscapeName` escapes. Dynamic-code switch overridden to true like
            // its siblings; verified by hand to exit 0 on real .NET 10.
            ImpureRegistration.runs
                { ImpureCase.make "TypeNameReservedCharacters.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
