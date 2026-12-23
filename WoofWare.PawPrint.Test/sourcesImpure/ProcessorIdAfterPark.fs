namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test

/// Registers `ProcessorIdAfterPark.cs`.
[<ImpureGuests>]
module ProcessorIdAfterPark =

    let registrations () : ImpureRegistration list =
        [
            // The kernel answers `sched_getcpu` only for a thread it records as
            // running, and a park takes a thread off its processor, so this
            // checks that the driver reports a thread again after it parks:
            // once with another thread stepping before the wake, and once
            // with none. Two processors, so the threads are not all on one.
            ImpureRegistration.runs
                { ImpureCase.make "ProcessorIdAfterPark.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            ProcessorCount = 2
                        }
                }
        ]
