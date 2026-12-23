namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderPseudoCustomAttributes.cs`.
[<ImpureGuests>]
module TypeBuilderPseudoCustomAttributes =

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.parkedEverywhere
                """What CoreCLR's emitter does with each pseudo-attribute and with its two security names: flags, rows of other tables, rows kept after validation, `ArgumentException` for a wrong target or a bad value, and impostors in the module, in another assembly and nested treated as the real attribute. Measured on .NET 10 and 11 to exit 0; a control inverting the first type's `IsSerializable` exits 7 on both. Its first two calls, `Serializable` and `SpecialName` on a type, set their flags (type-builder stage 5z-1); it stops at its third, at the security name's TODO (measured): "TODO: TypeBuilder_DefineCustomAttribute: System.Security.SuppressUnmanagedCodeSecurityAttribute on 0x02000002 sets the owner's HasSecurity flag, as well as storing the row". Un-parked by the rest of the pseudo-attributes and the security names, which later stages of the type-builder plan take in groups."""
                { ImpureCase.make "TypeBuilderPseudoCustomAttributes.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
