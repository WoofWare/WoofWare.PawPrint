namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderCreateTypeRetry.cs`.
[<ImpureGuests>]
module TypeBuilderCreateTypeRetry =

    let registrations () : ImpureRegistration list =
        [
            // `TypeBuilder.CreateType` called again after it threw partway, once `SetMethodIL` has
            // given the earlier methods their bodies: the retry refuses to bake a released body
            // again, and gives an abstract method its empty one again, which sets none. Dynamic-code
            // switch overridden to true like its siblings; verified by hand to exit 0 on real .NET 10.
            ImpureRegistration.runs
                { ImpureCase.make "TypeBuilderCreateTypeRetry.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
