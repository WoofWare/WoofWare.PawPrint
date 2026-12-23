namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `SocketEventRegistrationLinux.cs`.
[<ImpureGuests>]
module SocketEventRegistrationLinux =

    let registrations () : ImpureRegistration list =
        [
            // The epoll-only rows of
            // `SystemNative_TryChangeSocketEventRegistration`: EEXIST, the
            // (fd, description) registration key, EPERM for a file target,
            // EINVAL for a non-epoll port, and the check orderings —
            // everything kqueue answers differently, measured with a C
            // probe on Linux 6.18.5 and the guest itself on real Linux
            // .NET. The flavour-agreement rows live differentially in
            // sourcesPure/SocketEventRegistration.cs. No Darwin twin: the
            // Darwin arm is a refusal, which no exit-code guest can
            // observe.
            //
            // Not compared: it registers fd 0 with the port and expects success, which
            // holds because PawPrint models the standard streams as pipes. A real
            // process's stdin is whatever its parent handed it, and `epoll_ctl`
            // refuses a /dev/null with EPERM. Measured on ext4; the
            // EPERM-for-a-regular-file rows do hold there, but not on a virtiofs bind
            // mount, where such a file is pollable.
            ImpureRegistration.runs (ImpureCase.make "SocketEventRegistrationLinux.cs" OraclePolicy.Never)
        ]
