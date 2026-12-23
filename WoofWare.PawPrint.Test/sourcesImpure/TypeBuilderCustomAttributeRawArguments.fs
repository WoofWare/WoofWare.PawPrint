namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderCustomAttributeRawArguments.cs`.
[<ImpureGuests>]
module TypeBuilderCustomAttributeRawArguments =

    let registrations () : ImpureRegistration list =
        [
            // Emitted blobs no compiler writes: booleans of bytes other than 0 and 1, and type names with an embedded
            // NUL or naming no type. Dynamic-code switch overridden to true like its siblings; measured on real .NET
            // 10 and 11 to exit 0.
            ImpureRegistration.runs
                { ImpureCase.make "TypeBuilderCustomAttributeRawArguments.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
