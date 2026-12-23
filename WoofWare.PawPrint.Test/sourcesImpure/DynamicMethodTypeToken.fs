namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicMethodTypeToken.cs`.
[<ImpureGuests>]
module DynamicMethodTypeToken =

    let registrations () : ImpureRegistration list =
        [
            // Type-shaped operands resolved against a `DynamicScope` rather than against
            // metadata: `newarr`, `sizeof`, `isinst`, `castclass`, `box`/`unbox`/`unbox.any`,
            // `initobj`, `ldobj`/`stobj` and `ldelema`, plus the `InvalidProgramException` an
            // operand that does not name a closed type produces. Registered with the
            // dynamic-code switch overridden, like its siblings. Every expectation was measured
            // against the host's real .NET, which returns 0 for this program.
            ImpureRegistration.runs
                { ImpureCase.make "DynamicMethodTypeToken.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
