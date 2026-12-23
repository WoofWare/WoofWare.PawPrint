namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderPseudoAttributeGenericParamRetry.cs`.
[<ImpureGuests>]
module TypeBuilderPseudoAttributeGenericParamRetry =

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.parkedEverywhere
                """`CreateType` retried after its bake threw for a pseudo-attribute on the type's generic parameter, measured on .NET 10 and 11 to exit 0; a control expecting the type created after the second call exits 4 on both. Real .NET defines the generic parameter again on the second call and throws again. PawPrint raises the first `ArgumentException` and then stops at the second definition of the parameter: "EmitScope.addGenericParam: parameter 0 of TypeDef (TypeDefRid 2), which has 1; CoreCLR's managed callers create an owner's parameters once each, in position order". Un-parked by modelling a retried `CreateType`'s second GenericParam row."""
                { ImpureCase.make "TypeBuilderPseudoAttributeGenericParamRetry.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
