namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `ModuleBuilderNameInMemory.cs`.
[<ImpureGuests>]
module ModuleBuilderNameInMemory =

    let registrations () : ImpureRegistration list =
        [
            // `RuntimeModule_GetFullyQualifiedName` on a Reflection.Emit module, through
            // `ModuleBuilder.Name`: `<In Memory Module>`. Dynamic-code switch overridden to
            // true like its siblings; verified by hand to exit 0 on real .NET 10.
            ImpureRegistration.runs
                { ImpureCase.make "ModuleBuilderNameInMemory.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
