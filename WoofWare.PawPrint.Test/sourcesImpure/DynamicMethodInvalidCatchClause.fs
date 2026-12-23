namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicMethodInvalidCatchClause.cs`.
[<ImpureGuests>]
module DynamicMethodInvalidCatchClause =

    let registrations () : ImpureRegistration list =
        [
            // The other side of clause resolution from `DynamicMethodExceptionRegions.cs`: a clause naming a type that cannot be one.
            // `BeginCatchBlock` accepts any `RuntimeType`, so this is emittable, and real .NET
            // refuses it when it compiles the method -- at the first invocation, and whether or
            // not anything ever throws. That last part is what rules out resolving clause types
            // lazily during dispatch, which would let the quiet case run.
            ImpureRegistration.runs
                { ImpureCase.make "DynamicMethodInvalidCatchClause.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
