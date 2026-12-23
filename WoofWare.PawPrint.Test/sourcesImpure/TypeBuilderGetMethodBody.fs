namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderGetMethodBody.cs`.
[<ImpureGuests>]
module TypeBuilderGetMethodBody =

    let registrations () : ImpureRegistration list =
        [
            // `RuntimeMethodHandle_GetMethodBody` for the methods of a created type: a body with
            // locals, one pinned, a catch and a finally, and an abstract method's absence of one.
            // Dynamic-code switch overridden to true like its siblings; verified by hand to exit 0
            // on real .NET 10 and 11.
            ImpureRegistration.runs
                { ImpureCase.make "TypeBuilderGetMethodBody.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
