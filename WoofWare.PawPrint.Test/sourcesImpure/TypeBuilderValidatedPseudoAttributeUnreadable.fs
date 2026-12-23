namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderValidatedPseudoAttributeUnreadable.cs`.
[<ImpureGuests>]
module TypeBuilderValidatedPseudoAttributeUnreadable =

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.parkedEverywhere
                """Rows that the emitter keeps but `GetCustomAttributes` cannot read back (type-builder stage 5z-2), each alone on its owner, measured on .NET 10 and 11 to exit 0; a control expecting the last row read exits 8 on both. Real .NET throws `CustomAttributeFormatException` for each. PawPrint stores each row as real .NET does (`TypeBuilderValidatedPseudoAttributes.cs` checks them, and reads their data), but its attribute reader stops where CoreCLR's throws, on three paths, each measured row by row: a named-argument count with nothing after it ("CustomAttribute.CreatePropertyOrFieldData: failed to parse named arg from CustomAttrib blob: CustomAttrib blob: NamedArg begins at offset 0 but blob has only 0 bytes", the first stop here, and "byte 0xBE at offset 0 is n..." for junk after it); a fixed argument cut short ("CustomAttribute.CreateCustomAttributeInstance: failed to parse fixed args from CustomAttrib blob: CustomAttrib blob: primitive of size 4 ...", and "has 1 byte(s) after fixed args, but the named-arg count requires 2 bytes"); and an `AllowPartiallyTrustedCallers` blob `FF FF` ("TODO: byte-view read past array bounds at cell 2 of length 2 while gathering 4 bytes"). The root cause is `TypeBuilderCustomAttributeMalformedInstance.cs`'s. Un-parked by raising `CustomAttributeFormatException` from PawPrint's attribute reader where CoreCLR's `CustomAttribute_CreateCustomAttribute` and `CustomAttribute_CreatePropertyOrFieldData` throw it."""
                { ImpureCase.make "TypeBuilderValidatedPseudoAttributeUnreadable.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
