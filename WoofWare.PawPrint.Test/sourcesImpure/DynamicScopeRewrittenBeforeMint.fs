namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicScopeRewrittenBeforeMint.cs`.
[<ImpureGuests>]
module DynamicScopeRewrittenBeforeMint =

    let registrations () : ImpureRegistration list =
        [
            // The same rewrites made *before* CreateDelegate, which compiles nothing: method,
            // field, type, type-tagged ldtoken, ldstr and catch-clause slots, each broken
            // before minting (raised at the first invocation) or broken and then repaired
            // (runs), and the signature slot, which CreateDelegate itself reads. Dynamic-code
            // switch overridden to true like its siblings; verified by hand to exit 0 on real
            // .NET.
            ImpureRegistration.runs
                { ImpureCase.make "DynamicScopeRewrittenBeforeMint.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
