namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicMethodInvalidIlAtCreateDelegate.cs`.
[<ImpureGuests>]
module DynamicMethodInvalidIlAtCreateDelegate =

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.parkedEverywhere
                """Invalid IL is never an `InvalidProgramException` under PawPrint (#2278): where the JIT refuses a body (a `pop` of an empty stack, a branch past the end or into an instruction), PawPrint stops the run when the offset executes, for a metadata method and a dynamic one alike, and a restricted-skip-visibility method's `CreateDelegate` returns where real .NET raises. Measured to exit 0 on real .NET 10 and 11, and a control expecting another HResult exits 1 on both. Each check exercises the unrestricted control first, so the run stops at its first invocation: "stack shape: Invalid (Dynamic { RegistryId = 1L }) is executing offset 0, which is invalid IL: StackUnderflow (0, Nullary Pop, 0)" (measured; the registry id is 8 on .NET 11). Un-parked by raising invalid IL as the JIT does, at `CreateDelegate` for the restricted method; no stage of docs/plans/2026-10-24-jit-import-at-method-entry.md does that."""
                { ImpureCase.make "DynamicMethodInvalidIlAtCreateDelegate.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
