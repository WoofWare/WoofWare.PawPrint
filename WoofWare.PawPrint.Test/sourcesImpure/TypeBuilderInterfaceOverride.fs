namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderInterfaceOverride.cs`.
[<ImpureGuests>]
module TypeBuilderInterfaceOverride =

    let registrations () : ImpureRegistration list =
        [
            // Issue #2091's guest, the acceptance case of `docs/plans/2026-11-04-type-builder.md`: it
            // defines a type with `TypeBuilder`, creates it, instantiates it with
            // `Activator.CreateInstance` and calls it through an interface. Dynamic-code switch
            // overridden to true like its siblings; verified by hand to exit 0 on real .NET 10.
            ImpureRegistration.runs
                { ImpureCase.make "TypeBuilderInterfaceOverride.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
