namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderGenericGetInterfaces.cs`.
[<ImpureGuests>]
module TypeBuilderGenericGetInterfaces =

    let registrations () : ImpureRegistration list =
        [
            // `Type.GetInterfaces()` on a generic definition `TypeBuilder` made, whose two
            // InterfaceImpl rows leave `IC<T>`'s parents to expansion, and on an instantiation of
            // it. Dynamic-code switch overridden to true like its siblings; verified by hand to exit
            // 0 on real .NET 10 and 11.
            ImpureRegistration.runs
                { ImpureCase.make "TypeBuilderGenericGetInterfaces.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
