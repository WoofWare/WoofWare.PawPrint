namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SetEffectiveUserIdUnchanged.cs`, on both flavours.
[<ImpureGuests>]
module SetEffectiveUserIdUnchanged =

    let private setEffectiveUserIdUnchangedCase
        (platform : SimulatedUnixPlatform)
        (expected : int)
        (oracle : OraclePolicy)
        : ImpureRegistration
        =
        ImpureRegistration.runs
            { ImpureCase.make "SetEffectiveUserIdUnchanged.cs" oracle with
                ExpectedReturnCode = expected
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = platform
                    }
            }

    let registrations () : ImpureRegistration list =
        [
            // Linux answers these calls alike whoever makes them.
            setEffectiveUserIdUnchangedCase SimulatedUnixPlatform.linuxX64 0 OraclePolicy.WhenHostMatchesEmulatedFlavour
            // macOS lets root do what it refuses an ordinary user, and the real runtime runs as whoever
            // runs the tests.
            setEffectiveUserIdUnchangedCase
                SimulatedUnixPlatform.macOsArm64
                100
                (if Environment.IsPrivilegedProcess then
                     OraclePolicy.Never
                 else
                     OraclePolicy.WhenHostMatchesEmulatedFlavour)
        ]
