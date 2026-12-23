namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `GetCwdNoDereferenceErrors.cs`.
[<ImpureGuests>]
module GetCwdNoDereferenceErrors =

    let registrations () : ImpureRegistration list =
        [
            // `SystemNative_GetCwd` must classify its error returns before
            // resolving the caller's buffer to storage, because the C
            // decides them without dereferencing it. Impure because the
            // guest passes a pointer that addresses nothing: safe under
            // PawPrint by construction, but not something to hand the
            // in-process real runtime in the differential harness.
            ImpureRegistration.runs (ImpureCase.make "GetCwdNoDereferenceErrors.cs" OraclePolicy.Never)
        ]
