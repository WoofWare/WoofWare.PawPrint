namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test

/// Registers `DynamicAssemblyHosting.cs`.
[<ImpureGuests>]
module DynamicAssemblyHosting =

    let registrations () : ImpureRegistration list =
        [
            // `AppDomain_CreateDynamicAssembly`: the assembly that anonymously hosts every
            // ownerless `DynamicMethod`, and one a guest defines by name. Dynamic-code switch
            // overridden to true like its siblings; verified by hand to exit 0 on real .NET.
            ImpureRegistration.runs
                { ImpureCase.make "DynamicAssemblyHosting.cs" OraclePolicy.Never with
                    AppContext =
                        AppContextProperties.ofMap (
                            Map.ofList
                                [
                                    "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                                    // PawPrint runs with invariant globalization, which admits no culture
                                    // but the invariant one unless this is off; the guest names `fr-FR`.
                                    "System.Globalization.PredefinedCulturesOnly", "false"
                                ]
                        )
                }
        ]
