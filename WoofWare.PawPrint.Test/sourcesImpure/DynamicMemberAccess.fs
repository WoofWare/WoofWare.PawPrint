namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicMemberAccess.cs`.
[<ImpureGuests>]
module DynamicMemberAccess =

    let registrations () : ImpureRegistration list =
        [
            // C# `dynamic` with dynamic code supported, as real .NET runs it: the runtime binder
            // builds its symbol table and binds a property read, a conversion, an overload
            // resolution and a type inference, and `System.Linq.Expressions` compiles the rules.
            // With the switch false the first call site stops before the binder runs (#2349).
            // Measured to exit 0 on real .NET 10 and 11, and each check's perturbed expectation
            // exits with its number.
            ImpureRegistration.runs
                { ImpureCase.make "DynamicMemberAccess.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
