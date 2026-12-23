namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicMethodArrayElementToken.cs`.
[<ImpureGuests>]
module DynamicMethodArrayElementToken =

    let registrations () : ImpureRegistration list =
        [
            // `ldelem <type>` and `stelem <type>` with an operand resolved against a
            // `DynamicScope`: element types of every kind, arrays whose element type is not
            // the operand's, the operands the JIT refuses, scope entries rewritten after
            // `CreateDelegate`, and the `System.Linq.Expressions` compiler, which emits both.
            // Registered with the dynamic-code switch overridden, like its siblings. Measured
            // to exit 0 on real .NET 10 and 11, and each check, perturbed on its own, to exit
            // with its own number on both.
            ImpureRegistration.runs
                { ImpureCase.make "DynamicMethodArrayElementToken.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
