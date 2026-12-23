namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SchedGetCpuDarwin.cs`.
[<ImpureGuests>]
module SchedGetCpuDarwin =

    let registrations () : ImpureRegistration list =
        [
            // `SchedGetCpuPlacement.cs`'s entry point under the Darwin flavour, whose libc has
            // no `sched_getcpu`: the shim answers -1, and CoreLib falls back
            // to the managed thread id. Four processors, as there, so that a
            // placement leaking through is a processor index the guest can
            // tell apart from a managed thread id. Compared against the real
            // runtime on a Darwin host, which asserts the fallback too.
            ImpureRegistration.runs
                { ImpureCase.make "SchedGetCpuDarwin.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                            ProcessorCount = 4
                        }
                }
        ]
