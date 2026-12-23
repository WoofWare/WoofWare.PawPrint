namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `ReflectionConstructorInvokeShapes.cs`.
[<ImpureGuests>]
module ReflectionConstructorInvokeShapes =

    let registrations () : ImpureRegistration list =
        [
            // Each shape of constructor reflection invokes through that stub, three times each.
            // Dynamic-code switch overridden to true like its siblings; measured to exit 0 on real
            // .NET 10 and 11.
            ImpureRegistration.runs
                { ImpureCase.make "ReflectionConstructorInvokeShapes.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
