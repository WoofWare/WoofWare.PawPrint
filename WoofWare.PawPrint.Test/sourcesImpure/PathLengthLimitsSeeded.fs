namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `PathLengthLimitsSeeded.cs`.
[<ImpureGuests>]
module PathLengthLimitsSeeded =

    let registrations () : ImpureRegistration list =
        [
            // Pins PATH_MAX and NAME_MAX end to end. Needs no seed: every
            // path it passes is refused before anything is looked up, and
            // the controls are ENOENT in an empty filesystem.
            //
            // Impure because the raw errno it reads is the *Linux* one, and
            // ENAMETOOLONG is numbered differently on Darwin (63) — so this
            // is a claim about the kernel PawPrint is configured to be, not
            // a cross-runtime fact.
            ImpureRegistration.runs (ImpureCase.make "PathLengthLimitsSeeded.cs" OraclePolicy.Never)
        ]
