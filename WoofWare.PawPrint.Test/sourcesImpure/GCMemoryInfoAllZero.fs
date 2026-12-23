namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `GCMemoryInfoAllZero.cs`.
[<ImpureGuests>]
module GCMemoryInfoAllZero =

    let registrations () : ImpureRegistration list =
        [
            // PawPrint reports every GCMemoryInfo field as zero, for every GCKind,
            // because the interpreter never collects. That is emphatically not a
            // property of the real runtime, so it cannot be asserted in a
            // sourcesPure case (which is diffed against the real runtime's exit
            // code); it belongs here, where the expected code is PawPrint's alone.
            // sourcesPure/GCGetMemoryInfo.cs carries the cross-runtime half.
            ImpureRegistration.runs
                { ImpureCase.make "GCMemoryInfoAllZero.cs" OraclePolicy.Never with
                    ExpectedReturnCode = 42
                }
        ]
