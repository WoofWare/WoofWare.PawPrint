namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `SocketEventDeliveryLinux.cs`.
[<ImpureGuests>]
module SocketEventDeliveryLinux =

    let registrations () : ImpureRegistration list =
        [
            // The readiness delivery's Linux-flavour rows: the exact
            // `Events` masks the PAL's EPOLLHUP fold produces (an idle
            // socket delivers READ|WRITE, a pending refusal 0x17 under
            // full interest and 0x13 under READ-only), the refusal
            // reset's re-signal, batch order (edge arrival; re-signal
            // immobility; ADD-of-ready at ADD time; dup ties newest
            // first), interest-filtered entries dropping silently,
            // truncation with the buffer beyond the batch untouched, and
            // MOD's re-arm. Expectations confirmed on real Linux .NET
            // before the delivery existed; the flavour-portable rows
            // live differentially in sourcesPure/SocketEventDelivery.cs.
            //
            // Compared. The `3` it reads out of an event is the user data it
            // registered, not a descriptor number.
            ImpureRegistration.runs (
                ImpureCase.make "SocketEventDeliveryLinux.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour
            )
        ]
