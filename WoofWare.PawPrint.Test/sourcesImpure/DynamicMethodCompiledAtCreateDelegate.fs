namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicMethodCompiledAtCreateDelegate.cs`.
[<ImpureGuests>]
module DynamicMethodCompiledAtCreateDelegate =

    let registrations () : ImpureRegistration list =
        [
            // `RuntimeHelpers.CompileMethod`, which `CreateDelegate` calls for an ownerless
            // method built with `restrictedSkipVisibility: true`: the method's `catch` clause
            // types and `InitLocals` are latched there, and a clause the JIT refuses is raised
            // from `CreateDelegate`, each check paired with the unrestricted control. Measured to
            // exit 0 on real .NET 10 and 11, with four controls exiting 7, 7, 13 and 15 on both.
            ImpureRegistration.runs
                { ImpureCase.make "DynamicMethodCompiledAtCreateDelegate.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
