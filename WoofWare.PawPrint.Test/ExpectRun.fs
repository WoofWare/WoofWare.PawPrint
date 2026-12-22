namespace WoofWare.PawPrint.Test

open WoofWare.PawPrint
open WoofWare.PosixKernel

/// For a test that needs its run to finish in one way: reads that way out of the run's end, and
/// fails, saying how the run did finish, on any other.
[<RequireQualifiedAccess>]
module ExpectRun =

    /// How the process ended, for a test whose guest must run until its process ends.
    let ended (runEnd : RunEnd) : RunOutcome =
        match runEnd with
        | RunEnd.Ended outcome -> outcome
        | RunEnd.Deadlocked (_, stuck) ->
            failwith
                $"expected the guest's process to end, but the guest deadlocked. Stuck: %s{GuestLocation.renderThreads stuck}"

    /// The state the guest is stuck in, and where its threads are, for a test whose guest must
    /// deadlock.
    let deadlocked (runEnd : RunEnd) : IlMachineState * GuestThreadLocation list =
        match runEnd with
        | RunEnd.Deadlocked (state, stuck) -> state, stuck
        | RunEnd.Ended outcome ->
            // The termination alone: printing the outcome would print the whole machine.
            failwith $"expected the guest to deadlock, but its process ended: %O{RunOutcome.termination outcome}"

    /// A line for each stuck program, saying where its threads are.
    let describeStuck (stuck : (ProcessId * IlMachineState * GuestThreadLocation list) list) : string =
        stuck
        |> List.map (fun (pid, _, threads) -> $"process %O{pid}: %s{GuestLocation.renderThreads threads}")
        |> String.concat "\n"

    /// How each program's process ended, in launch order, for a test whose programs must all end.
    let allEnded (runEnd : MultiRunEnd) : (ProcessId * RunOutcome) list =
        match runEnd with
        | MultiRunEnd.Finished ends -> ends
        | MultiRunEnd.Deadlocked (_, stuck) ->
            failwith $"expected every program's process to end, but the machine deadlocked:\n%s{describeStuck stuck}"
