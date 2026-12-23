namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicCodeSupportedOverride.cs` and `DynamicCodeUnsupportedByDefault.cs`.
[<ImpureGuests>]
module DynamicCodeSupported =

    let registrations () : ImpureRegistration list =
        [
            // PawPrint declares that it does not support dynamic code, which is a fact
            // about this runtime rather than about any guest: it has no JIT and no
            // Reflection.Emit. The BCL routes around Emit when the switch is off, so
            // this turns a class of "unimplemented native primitive" crashes into the
            // documented `PlatformNotSupportedException` a real host raises in the same
            // configuration. Impure because the differential oracle runs on the host
            // runtime, which does support dynamic code.
            //
            // This case declares *no* AppContext properties: the baseline is
            // supplied by the library itself, so a host that expresses no preference
            // still gets it.
            ImpureRegistration.runs (ImpureCase.make "DynamicCodeUnsupportedByDefault.cs" OraclePolicy.Never)
            // The other half of the same contract: the baseline sits *beneath* the
            // host's properties, so a guest whose `runtimeconfig.json` declares the
            // switch true observes true. Pins the precedence direction, which is the
            // part a future edit could silently reverse.
            ImpureRegistration.runs
                { ImpureCase.make "DynamicCodeSupportedOverride.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
