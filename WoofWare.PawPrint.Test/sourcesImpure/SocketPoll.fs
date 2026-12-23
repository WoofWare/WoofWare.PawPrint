namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketPollDarwin.cs` and `SocketPollLinux.cs`.
[<ImpureGuests>]
module SocketPoll =

    let registrations () : ImpureRegistration list =
        [
            // Compared. The `triggered` counts it asserts are poll's own answers
            // rather than descriptor numbers, so real Linux can be asked all of them.
            ImpureRegistration.runs (ImpureCase.make "SocketPollLinux.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour)
            // `SystemNative_Poll`'s Darwin-flavour rows: Darwin's poll is built
            // over kqueue, so nothing is reported unasked, a descriptor named
            // twice reports into the later entry, and a reported HUP suppresses
            // OUT. Every row measured on Darwin 27.0.0 by poll-darwin.c.
            //
            // Compared: it asserts revents and counts, and no descriptor number
            // or port.
            ImpureRegistration.runs
                { ImpureCase.make "SocketPollDarwin.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        }
                }
        ]
