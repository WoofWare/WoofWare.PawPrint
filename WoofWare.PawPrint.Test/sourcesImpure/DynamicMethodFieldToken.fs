namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicMethodFieldToken.cs`.
[<ImpureGuests>]
module DynamicMethodFieldToken =

    let registrations () : ImpureRegistration list =
        [
            // Field-shaped operands resolved against a `DynamicScope` rather than against
            // metadata: all six of `ldfld`/`ldflda`/`stfld`/`ldsfld`/`ldsflda`/`stsfld`, over
            // static and instance fields, a corelib field, a closed generic instantiation, and
            // the two `InvalidProgramException`s an operand that names an open generic
            // definition or the wrong staticness produces. Registered with the dynamic-code
            // switch overridden, like its siblings. Every expectation was measured against the
            // host's real .NET, which returns 0 for this program.
            ImpureRegistration.runs
                { ImpureCase.make "DynamicMethodFieldToken.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
