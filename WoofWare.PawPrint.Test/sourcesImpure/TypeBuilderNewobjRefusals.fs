namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderNewobjRefusals.cs`.
[<ImpureGuests>]
module TypeBuilderNewobjRefusals =

    let registrations () : ImpureRegistration list =
        [
            // A `newobj` in a `TypeBuilder` method's body, naming a static method, an abstract
            // method and an abstract class's constructor, each of which the JIT refuses, beside a
            // constructor. Dynamic-code switch overridden to true like its siblings; measured to
            // exit 0 on real .NET 10 and 11.
            ImpureRegistration.runs
                { ImpureCase.make "TypeBuilderNewobjRefusals.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
