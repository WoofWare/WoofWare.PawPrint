namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `ModuleBuilderTypeReferences.cs`.
[<ImpureGuests>]
module ModuleBuilderTypeReferences =

    let registrations () : ImpureRegistration list =
        [
            // `ModuleBuilder_GetTypeRef`, through `ModuleBuilder.GetTypeMetadataToken`: the
            // TypeRef and AssemblyRef rows a dynamic module gains for types of other
            // assemblies, each deduplicated as CoreCLR's emitter does. Dynamic-code switch
            // overridden to true like its siblings; verified by hand to exit 0 on real .NET 10.
            ImpureRegistration.runs
                { ImpureCase.make "ModuleBuilderTypeReferences.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
