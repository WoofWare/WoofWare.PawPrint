namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderDuplicateRuntimeAttributes.cs`.
[<ImpureGuests>]
module TypeBuilderDuplicateRuntimeAttributes =

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.parkedEverywhere
                """Two `InlineArray` attributes on one struct in modules of 25 CustomAttribute rows or more, of which CoreCLR's type loader takes the last added, counted when the type is created (#2258). Measured on .NET 10 and 11 to exit 0; a control expecting the first added exits 1 on both. PawPrint answers wrongly and does not stop: it takes the first added, and exits 1 (measured). Un-parked by modelling the 25-row rule in the readers that look an attribute up by name."""
                { ImpureCase.make "TypeBuilderDuplicateRuntimeAttributes.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
