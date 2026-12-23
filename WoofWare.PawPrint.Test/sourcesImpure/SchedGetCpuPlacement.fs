namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test

/// Registers `SchedGetCpuPlacement.cs`.
[<ImpureGuests>]
module SchedGetCpuPlacement =

    let registrations () : ImpureRegistration list =
        [
            // PawPrint places guest threads round-robin over the simulated
            // cores, so with four of them the entry thread and its workers
            // observe distinct `Thread.GetCurrentProcessorId()` values. The
            // pure `ThreadGetCurrentProcessorId.cs` cannot pin any of this:
            // it is cross-checked against the real runtime, where the value
            // comes from the host's `sched_getcpu` (or, on macOS, from a
            // managed-thread-id fallback that is not bounded by the core
            // count at all). 4 rather than 1 so that a regression to
            // "always core 0" is a failure rather than a coincidence.
            // `TestCpuPlacement` covers the placement policy itself.
            ImpureRegistration.runs
                { ImpureCase.make "SchedGetCpuPlacement.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            ProcessorCount = 4
                        }
                }
        ]
