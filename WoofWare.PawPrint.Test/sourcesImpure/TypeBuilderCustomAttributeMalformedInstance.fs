namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderCustomAttributeMalformedInstance.cs`.
[<ImpureGuests>]
module TypeBuilderCustomAttributeMalformedInstance =

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.parkedEverywhere
                """Emitted rows whose blobs do not parse (a bad prolog, a truncated string, bytes after the arguments), instantiated through `GetCustomAttributes`, which real .NET refuses with `CustomAttributeFormatException`; measured on .NET 10 and 11 to exit 0, and a control expecting no exception for the third exits 3 on both. It stops at the first instantiation, with no guest exception (measured): "CustomAttribute.CreateCustomAttributeInstance: failed to parse fixed args from CustomAttrib blob: CustomAttrib blob has unexpected prolog 0x0002 (expected 0x0001)". Un-parked by raising `CustomAttributeFormatException` in the guest for a blob that does not parse."""
                { ImpureCase.make "TypeBuilderCustomAttributeMalformedInstance.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
