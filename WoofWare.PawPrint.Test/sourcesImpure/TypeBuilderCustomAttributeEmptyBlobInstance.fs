namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderCustomAttributeEmptyBlobInstance.cs`.
[<ImpureGuests>]
module TypeBuilderCustomAttributeEmptyBlobInstance =

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.parkedEverywhere
                """An emitted row with an empty blob, instantiated through `GetCustomAttributes`, which real .NET refuses with `CustomAttributeFormatException`; measured on .NET 10 and 11 to exit 0, and a control expecting `ArgumentException` exits 2 on both. It stops at the instantiation (measured): "TODO: CustomAttribute.CreateCustomAttributeInstance *ppBlob (start) pointer is null". Un-parked by modelling an empty blob in `NativeCustomAttribute`."""
                { ImpureCase.make "TypeBuilderCustomAttributeEmptyBlobInstance.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
