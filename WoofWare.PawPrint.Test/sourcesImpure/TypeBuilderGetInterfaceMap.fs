namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderGetInterfaceMap.cs`.
[<ImpureGuests>]
module TypeBuilderGetInterfaceMap =

    let registrations () : ImpureRegistration list =
        [
            // `Type.GetInterfaceMap` over created types: a proxy-shaped MethodImpl naming a private
            // method, an implicit implementation by name, and an abstract class implementing nothing,
            // whose row has no target. Dynamic-code switch overridden to true like its siblings;
            // verified by hand to exit 0 on real .NET 10 and 11.
            ImpureRegistration.runs
                { ImpureCase.make "TypeBuilderGetInterfaceMap.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
