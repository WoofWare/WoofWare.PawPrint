namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `ProcessPathAbsent.cs`.
[<ImpureGuests>]
module ProcessPathAbsent =

    let registrations () : ImpureRegistration list =
        [
            // PawPrint's *default*: a process with no executable path at
            // all, which the entry point reports as NULL with errno ENOENT.
            // That default is part of the replay contract, so it is
            // registered explicitly rather than left implicit in
            // `ProcessPathConfigured.cs`'s — a change to
            // `defaultProcessPath` must fail a test that says so.
            ImpureRegistration.runs (ImpureCase.make "ProcessPathAbsent.cs" OraclePolicy.Never)
        ]
