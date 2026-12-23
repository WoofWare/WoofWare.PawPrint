namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicMethodCompileFailureTiming.cs`.
[<ImpureGuests>]
module DynamicMethodCompileFailureTiming =

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.parkedEverywhere
                """Where an instruction operand the JIT refuses is raised for a restricted-skip-visibility `DynamicMethod`: from its `CreateDelegate` on real .NET, which compiles it there, and from its first invocation under PawPrint, which binds each operand when its instruction executes (docs/divergences.md, "What a restricted-skip-visibility method's `CreateDelegate` compiles"). Measured to exit 0 on real .NET 10 and 11, and a control expecting the restricted method to hear a rewritten literal exits 7 on both. It exits 1 under PawPrint (measured): the unrestricted control of every check behaves as on real .NET, and the restricted method of every check does not, each raising at its first invocation, or hearing the rewrite. The checks are ordered by the stage of docs/plans/2026-10-24-jit-import-at-method-entry.md that would retire each, so the exit code moves forward as those stages land. Un-parked when the last of them, Stage 8, binds a restricted method's operands at `CreateDelegate`."""
                { ImpureCase.make "DynamicMethodCompileFailureTiming.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
