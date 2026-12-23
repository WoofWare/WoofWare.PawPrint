namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SystemNativeGetPlatformSignalNumberDarwin.cs` and
/// `SystemNativeGetPlatformSignalNumberLinux.cs`.
[<ImpureGuests>]
module SystemNativeGetPlatformSignalNumber =

    let registrations () : ImpureRegistration list =
        [
            // The signo table under the Darwin flavour: the three
            // `PosixSignal` members whose number differs from Linux's,
            // and the ceiling (NSIG = 32, since Darwin has no SIGRTMAX).
            // Impure because the answer is a fact about the configured
            // kernel, not the host; the agreeing rows are in
            // `sourcesPure/SystemNativeGetPlatformSignalNumber.cs`.
            ImpureRegistration.runs
                { ImpureCase.make "SystemNativeGetPlatformSignalNumberDarwin.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        }
                }
            // The same entry point under the Linux flavour, set
            // explicitly rather than inherited from the default so that
            // the registration says which column it pins.
            ImpureRegistration.runs
                { ImpureCase.make "SystemNativeGetPlatformSignalNumberLinux.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.linuxX64
                        }
                }
        ]
