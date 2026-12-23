namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicMethodMintOnDemand.cs`.
[<ImpureGuests>]
module DynamicMethodMintOnDemand =

    let registrations () : ImpureRegistration list =
        [
            // A `call` naming a `DynamicMethod` the guest never minted itself, which real .NET
            // mints from inside `ResolveToken` by running the guest's `GetMethodDescriptor`.
            // Registered with the dynamic-code switch overridden, like its siblings. Every
            // expectation was measured against the host's real .NET, which returns 0 for this
            // program.
            ImpureRegistration.runs
                { ImpureCase.make "DynamicMethodMintOnDemand.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
