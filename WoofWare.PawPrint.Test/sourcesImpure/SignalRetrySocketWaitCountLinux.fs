namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `SignalRetrySocketWaitCountLinux.cs`.
[<ImpureGuests>]
module SignalRetrySocketWaitCountLinux =

    let registrations () : ImpureRegistration list =
        [
            // A socket event wait a signal interrupts is made again past the
            // wrapper's screens, so a count rewritten to -1 meanwhile reaches
            // epoll_wait, which answers EINVAL. Linux only: macOS's kevent
            // answers a negative count with no events.
            ImpureRegistration.runs (
                ImpureCase.make "SignalRetrySocketWaitCountLinux.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour
            )
        ]
