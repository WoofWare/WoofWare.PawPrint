namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicMethodMethodToken.cs`.
[<ImpureGuests>]
module DynamicMethodMethodToken =

    let registrations () : ImpureRegistration list =
        [
            // Method-shaped operands resolved against a `DynamicScope` rather than against
            // metadata: `call` naming a scope entry that is itself a `DynamicMethod`, including
            // a method naming *itself*. Registered with the dynamic-code switch overridden, like
            // its siblings. Every expectation was measured against the host's real .NET, which
            // returns 0 for this program.
            ImpureRegistration.runs
                { ImpureCase.make "DynamicMethodMethodToken.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
