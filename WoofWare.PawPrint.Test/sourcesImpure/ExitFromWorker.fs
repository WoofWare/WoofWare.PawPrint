namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `ExitFromWorker.cs`.
[<ImpureGuests>]
module ExitFromWorker =

    let registrations () : ImpureRegistration list =
        [
            // Exercises Environment.Exit called from a worker thread: the whole process
            // must terminate with the worker's exit code, not just that worker thread.
            ImpureRegistration.runs
                { ImpureCase.make "ExitFromWorker.cs" OraclePolicy.Never with
                    ExpectedReturnCode = 7
                }
        ]
