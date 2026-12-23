namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderDuplicateStaticVirtualOverride.cs`.
[<ImpureGuests>]
module TypeBuilderDuplicateStaticVirtualOverride =

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.parkedEverywhere
                """PawPrint does not verify a dynamic type's MethodImpl rows at `CreateType`. Two `DefineMethodOverride` rows name one static abstract interface method, each with its own body; on real .NET 10 and 11, `CreateType` throws `TypeLoadException` (message "Undefined resource string ID:0x80004005"), and the guest exits 0 (measured; a control with the second row removed exits 1). PawPrint creates the type and the guest exits 1, "CreateType threw nothing" (measured, on both runtimes). Un-parked by verifying the rows at `CreateType`."""
                { ImpureCase.make "TypeBuilderDuplicateStaticVirtualOverride.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
