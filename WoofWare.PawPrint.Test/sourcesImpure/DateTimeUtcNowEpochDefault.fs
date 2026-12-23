namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DateTimeUtcNowEpochDefault.cs`.
[<ImpureGuests>]
module DateTimeUtcNowEpochDefault =

    let registrations () : ImpureRegistration list =
        [
            // The wall clock the guest observes through `DateTime.UtcNow`
            // boots at the Unix epoch by default. That is a replay-contract
            // value rather than an implementation detail, and the pure test
            // cannot pin it: pure cases are cross-checked against the real
            // runtime, which reports today's date.
            ImpureRegistration.runs (ImpureCase.make "DateTimeUtcNowEpochDefault.cs" OraclePolicy.Never)
        ]
