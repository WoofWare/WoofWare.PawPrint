namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test

/// Registers `AppContextSeededBeforeCctor.cs`.
[<ImpureGuests>]
module AppContextSeededBeforeCctor =

    let registrations () : ImpureRegistration list =
        [
            // Seeding must precede the entry type's `.cctor` pump, not merely precede
            // Main: BCL feature switches latch into `static readonly` fields on first
            // read. The guest latches a seeded property the same way, so this fails if
            // the seed ever moves later in `Program.prepare`.
            ImpureRegistration.runs
                { ImpureCase.make "AppContextSeededBeforeCctor.cs" OraclePolicy.Never with
                    AppContext = AppContextProperties.ofMap (Map.ofList [ "Test.Latched", "latched" ])
                }
        ]
