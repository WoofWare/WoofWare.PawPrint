namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `FcntlDescriptorFlags.cs`.
[<ImpureGuests>]
module FcntlDescriptorFlags =

    let registrations () : ImpureRegistration list =
        [
            // FD_CLOEXEC through `SystemNative_FcntlGetFD` and
            // `SystemNative_FcntlSetFD`, and where the descriptors the shim
            // makes get it, under each flavour: the shim reaches it by
            // `SOCK_CLOEXEC` and `accept4` on Linux and by a `fcntl` after
            // the call on Darwin, so each flavour's wiring needs a run.
            //
            // Compared where the host is the flavour run: the answers are
            // the same on both, but the oracle runs the host's shim.
            ImpureRegistration.runs (
                ImpureCase.make "FcntlDescriptorFlags.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour
            )
            // The same program under Darwin.
            ImpureRegistration.runs
                { ImpureCase.make "FcntlDescriptorFlags.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        }
                }
        ]
