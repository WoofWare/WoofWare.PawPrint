namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicScopeRewrittenEntries.cs`.
[<ImpureGuests>]
module DynamicScopeRewrittenEntries =

    let registrations () : ImpureRegistration list =
        [
            // Scope entries rewritten through private reflection after CreateDelegate: null,
            // truncated and wrong-kind entries in method, field and type position, and the
            // null and open contexts of GenericMethodInfo and GenericFieldInfo, each with the
            // exception and message real .NET raises. Dynamic-code switch overridden to true
            // like its siblings; verified by hand to exit 0 on real .NET.
            ImpureRegistration.runs
                { ImpureCase.make "DynamicScopeRewrittenEntries.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
