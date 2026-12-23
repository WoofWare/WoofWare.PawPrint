namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `ModuleBuilderLdtokenOwnGenericMethodDefinition.cs`.
[<ImpureGuests>]
module ModuleBuilderLdtokenOwnGenericMethodDefinition =

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.parkedEverywhere
                """`ldtoken` of a created type's generic method definition, emitted through the created type's `MethodInfo`, measured on .NET 10 to exit 0: the operand is a MemberRef `G` under the type's TypeDef, and the handle names `G`. The emit succeeds (stage 5r); the `ldtoken` then stops at `MethodTokenBinding`'s refusal, which a MemberRef with any parent reaches: "TODO: ldtoken of a bare MemberReference to generic method G names the typical instantiation, which needs open generic RuntimeMethodHandle support". Un-parked by an open generic `RuntimeMethodHandle` for a generic method definition."""
                { ImpureCase.make "ModuleBuilderLdtokenOwnGenericMethodDefinition.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
