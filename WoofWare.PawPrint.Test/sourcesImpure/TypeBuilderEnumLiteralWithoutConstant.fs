namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderEnumLiteralWithoutConstant.cs`.
[<ImpureGuests>]
module TypeBuilderEnumLiteralWithoutConstant =

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.parkedEverywhere
                """An `EnumBuilder` whose second literal `DefineLiteral("B", 2L)` is refused, which leaves the field `B` without a constant, and an `EnumBuilder` over `char` (#2281). Measured on .NET 10 and 11 to exit 0: real .NET lists `B` with the value 0 (`B,A,C`) and reads the `char` enum; a control expecting `EMis`'s values to be `A:1,C:3` exits 3 on both. PawPrint stores each constant as real .NET does, and stops at `EMis`'s first read, in `Enum_GetValuesAndNames` (measured): "Enum.GetValuesAndNames: static literal enum field B had no metadata constant"; the `char` enum after it is not reached, and `NativeEnum` refuses its underlying type (read). Un-parked by #2281: `Enum_GetValuesAndNames` reading a literal without a constant as 0, as CoreCLR's `ReflectionInvocation::GetEnumValuesAndNames` does, and a `char` underlying type."""
                { ImpureCase.make "TypeBuilderEnumLiteralWithoutConstant.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
