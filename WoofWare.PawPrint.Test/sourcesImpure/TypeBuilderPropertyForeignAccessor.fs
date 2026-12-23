namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderPropertyForeignAccessor.cs`.
[<ImpureGuests>]
module TypeBuilderPropertyForeignAccessor =

    let registrations () : ImpureRegistration list =
        [
            // A property whose accessor is a method of another type of the module: reflection throws
            // ArgumentException for an unrelated type, and resolves a base type's method. Dynamic-code
            // switch overridden to true like its siblings; verified by hand to exit 0 on real .NET 10.
            ImpureRegistration.runs
                { ImpureCase.make "TypeBuilderPropertyForeignAccessor.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
