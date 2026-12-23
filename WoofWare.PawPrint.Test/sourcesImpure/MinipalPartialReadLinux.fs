namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `MinipalPartialReadLinux.cs`.
[<ImpureGuests>]
module MinipalPartialReadLinux =

    let registrations () : ImpureRegistration list =
        [
            // A secure read that writes part of the buffer and then fails,
            // under the non-secure entry point, whose mask then goes over the
            // buffer as it stands; the guest's header says how.
            ImpureRegistration.runs (ImpureCase.make "MinipalPartialReadLinux.cs" OraclePolicy.Never)
        ]
