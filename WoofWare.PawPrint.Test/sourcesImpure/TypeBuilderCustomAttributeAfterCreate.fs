namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderCustomAttributeAfterCreate.cs`.
[<ImpureGuests>]
module TypeBuilderCustomAttributeAfterCreate =

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.parkedEverywhere
                """An ordinary attribute on a created type, on one of its methods and on a parameter of that method, measured on .NET 10 and 11 to exit 0: real .NET writes each row and reflection shows it at once, through the objects obtained before; a control expecting the type's two rows in the other order exits 1 on both. It stops at the first, at the created-owner TODO (measured): "TODO: TypeBuilder_DefineCustomAttribute: the owner 0x02000002 belongs to TypeDef 0x02000002, which is created". Un-parked by admitting a row on a created owner whose attribute the runtime does not read."""
                { ImpureCase.make "TypeBuilderCustomAttributeAfterCreate.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
