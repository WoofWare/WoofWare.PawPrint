namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicMethodLdtoken.cs`.
[<ImpureGuests>]
module DynamicMethodLdtoken =

    let registrations () : ImpureRegistration list =
        [
            // `ldtoken` with a type-shaped operand resolved against a `DynamicScope`. Unlike
            // every other type-shaped opcode, `ldtoken` accepts a type of any shape, so the
            // guest pins an open generic definition, a bare generic parameter and `System.Void`
            // — all three of which `DynamicScopeOperand.closedType` refuses on behalf of the
            // opcodes that do demand a closed type. Registered with the dynamic-code switch
            // overridden, like its siblings. Every expectation was measured against the host's
            // real .NET, which returns 0 for this program.
            ImpureRegistration.runs
                { ImpureCase.make "DynamicMethodLdtoken.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
