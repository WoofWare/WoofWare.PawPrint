namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `AssemblyLocationEmpty.cs`.
[<ImpureGuests>]
module AssemblyLocationEmpty =

    let registrations () : ImpureRegistration list =
        [
            // `Assembly.Location` is empty for every assembly, because under
            // PawPrint no assembly has a file the guest could reach — the
            // same state CoreCLR reports for a byte-array load or a
            // single-file-published app. Deliberately not a differential
            // case: the real runtime is launched from a real .dll and
            // reports its path, so there is no cross-runtime fact here.
            // Recorded in docs/divergences.md.
            ImpureRegistration.runs (ImpureCase.make "AssemblyLocationEmpty.cs" OraclePolicy.Never)
        ]
