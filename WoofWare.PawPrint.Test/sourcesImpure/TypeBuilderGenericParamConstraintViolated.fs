namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderGenericParamConstraintViolated.cs`.
[<ImpureGuests>]
module TypeBuilderGenericParamConstraintViolated =

    let registrations () : ImpureRegistration list =
        [
            // `MakeGenericType` refuses an instantiation of a created dynamic type whose arguments
            // break its parameters' constraints, as for any other type. Dynamic-code switch
            // overridden to true like its siblings; verified by hand to exit 0 on real .NET 10.
            ImpureRegistration.runs
                { ImpureCase.make "TypeBuilderGenericParamConstraintViolated.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
