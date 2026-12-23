namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `InstaQuit.cs`.
[<ImpureGuests>]
module InstaQuit =

    let registrations () : ImpureRegistration list =
        [
            // `Environment.Exit` from the entry thread. Exercises the same
            // `ProcessExit` path as `ExitFromWorker.cs`, but with the
            // caller being the thread whose return would otherwise have
            // supplied the exit code: `Main` goes on to `return 100`, so a
            // regression that let the guest keep running past `_Exit` would
            // surface as exit code 100 instead of 1.
            ImpureRegistration.runs
                { ImpureCase.make "InstaQuit.cs" OraclePolicy.Never with
                    ExpectedReturnCode = 1
                }
        ]
