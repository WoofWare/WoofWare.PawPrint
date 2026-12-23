namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `SocketEventWaitSurvivesCloseLinux.cs`.
[<ImpureGuests>]
module SocketEventWaitSurvivesCloseLinux =

    let registrations () : ImpureRegistration list =
        [
            // A blocked epoll_wait holds its port by file reference:
            // closing the fd the wait went through, with a dup keeping
            // the description alive, still delivers when the edge
            // arrives. Linux-flavour because that is measured to be
            // epoll's behaviour and not kevent's — the same guest on
            // real macOS exits 13 (the wait ends with an error), which
            // is why the Darwin-flavoured kernel refuses such a close.
            //
            // Not compared, though it agrees on real Linux when it is run: the
            // waiter sets `AboutToWait` *before* it enters the wait, and the main
            // thread only sleeps 100ms before closing the alias. On a real kernel
            // a waiter descheduled across that gap enters the wait after the close,
            // by which time the fd it was handed has been reused by the next
            // socket -- Linux allocates the lowest free descriptor -- so the wait
            // fails and the guest exits 13. Under PawPrint the sleep yields to the
            // waiter deterministically, which is exactly why this reads as a
            // divergence rather than as the scheduling accident it is. The other
            // compared guests' sleeps wait for a loopback handshake or RST the
            // kernel settles in softirq context, where a late wake only makes the
            // state more settled.
            ImpureRegistration.runs (ImpureCase.make "SocketEventWaitSurvivesCloseLinux.cs" OraclePolicy.Never)
        ]
