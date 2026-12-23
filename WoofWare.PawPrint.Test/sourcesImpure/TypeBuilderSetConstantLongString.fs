namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderSetConstantLongString.cs`.
[<ImpureGuests>]
module TypeBuilderSetConstantLongString =

    let registrations () : ImpureRegistration list =
        [
            // A string constant of 32768 characters, read back. Measured on real .NET 10 and 11 to exit 0, and a
            // control inverting the equality exits 2 on both.
            ImpureRegistration.runs
                { ImpureCase.make "TypeBuilderSetConstantLongString.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
