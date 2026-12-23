namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicMethodStringLiteral.cs`.
[<ImpureGuests>]
module DynamicMethodStringLiteral =

    let registrations () : ImpureRegistration list =
        [
            // `ldstr` whose operand names a `DynamicScope` entry rather than a UserString row,
            // and the object identity that comes with it: interning by value, with the
            // emitting guest's own string as the candidate on a miss, decided at first
            // execution rather than at mint. Registered with the dynamic-code switch
            // overridden, like its siblings. Every expectation was measured against the host's
            // real .NET, which returns 0 for this program.
            ImpureRegistration.runs
                { ImpureCase.make "DynamicMethodStringLiteral.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
