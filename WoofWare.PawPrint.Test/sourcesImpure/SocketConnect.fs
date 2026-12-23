namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketConnectDarwin.cs` and `SocketConnectLinux.cs`.
[<ImpureGuests>]
module SocketConnect =

    let registrations () : ImpureRegistration list =
        [
            // `connect(2)`'s flavour-divergent rows under Linux: EISCONN
            // on the listening socket itself, the retry-after-async
            // semantics (SUCCESS-once after establishment; ECONNREFUSED
            // delivered once then a reset after refusal), the
            // bound-not-listening RST, AF_UNSPEC as no-op and UDP
            // dissolve, the oversized-sockaddr prefix read, the raw errno
            // numbers, the backlog+1 queue capacity, and connect's
            // length check ahead of ENOTSOCK. Expectations confirmed on
            // real Linux .NET before the handler existed (the last on
            // Linux 6.18.5 aarch64, 2026-10-02);
            // the agreement rows live differentially in
            // sourcesPure/SocketConnect.cs.
            //
            // Compared: errnos and connection outcomes on loopback only.
            ImpureRegistration.runs (
                ImpureCase.make "SocketConnectLinux.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour
            )
            // The same divergences under Darwin's answers: EOPNOTSUPP on
            // the listening socket, EISCONN retries after an establishment
            // and after a refusal alike (the refusal is never delivered by
            // connect), AF_UNSPEC refused everywhere, exact-length
            // sockaddr, capacity = backlog. Expectations confirmed on real
            // macOS 27 .NET.
            //
            // Compared, as its Linux sibling is.
            ImpureRegistration.runs
                { ImpureCase.make "SocketConnectDarwin.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        }
                }
        ]
