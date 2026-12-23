namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `MinipalUrandomDescriptorLinux.cs`.
[<ImpureGuests>]
module MinipalUrandomDescriptorLinux =

    let registrations () : ImpureRegistration list =
        [
            // minipal's /dev/urandom descriptor is the guest's to see and to
            // close; the guest's header says what each check reads.
            ImpureRegistration.runs (ImpureCase.make "MinipalUrandomDescriptorLinux.cs" OraclePolicy.Never)
        ]
