namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `ModuleFullyQualifiedNameUnknown.cs`.
[<ImpureGuests>]
module ModuleFullyQualifiedNameUnknown =

    let registrations () : ImpureRegistration list =
        [
            // A module's fully qualified name and its `Name` are both `<Unknown>`, CoreCLR's
            // answer for an image with no path, for the same reason an assembly's location
            // is empty (`AssemblyLocationEmpty.cs`); the real runtime reports the .dll's path, so there is no
            // cross-runtime fact here. Recorded in docs/divergences.md.
            ImpureRegistration.runs (ImpureCase.make "ModuleFullyQualifiedNameUnknown.cs" OraclePolicy.Never)
        ]
