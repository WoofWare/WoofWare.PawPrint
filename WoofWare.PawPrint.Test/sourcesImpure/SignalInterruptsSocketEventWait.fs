namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `SignalInterruptsSocketEventWait.cs`.
[<ImpureGuests>]
module SignalInterruptsSocketEventWait =

    let registrations () : ImpureRegistration list =
        [
            // A signal interrupts the main thread's socket event wait, and
            // the shim's EINTR loop leaves errno at EINTR when the wait then
            // succeeds. Compared on every host: epoll_wait and kevent both
            // fail with EINTR under SA_RESTART, and EINTR is 4 on both
            // kernels, so the real runtime reports the same errno whichever
            // kernel the host runs. The guest's comment says how it makes
            // sure the wait is interrupted on the real runtime.
            ImpureRegistration.runs (ImpureCase.make "SignalInterruptsSocketEventWait.cs" OraclePolicy.Always)
        ]
