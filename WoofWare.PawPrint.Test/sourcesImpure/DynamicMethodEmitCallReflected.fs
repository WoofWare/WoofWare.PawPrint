namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicMethodEmitCallReflected.cs`.
[<ImpureGuests>]
module DynamicMethodEmitCallReflected =

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.parkedEverywhere
                """`ILGenerator.EmitCall` naming a reflected method, measured on .NET 10 to exit 0. The emit succeeds and stores a `VarArgMethod` whose `m_dynamicMethod` is null; the call then stops when `ResolveToken` reaches that entry: "TODO: Call names DynamicScope entry 2, a VarArgMethod whose m_dynamicMethod is null, so it wraps a reflected method; PawPrint does not yet resolve the reflected method such a wrapper names". Un-parked by resolving such a wrapper through its `m_method`."""
                { ImpureCase.make "DynamicMethodEmitCallReflected.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
