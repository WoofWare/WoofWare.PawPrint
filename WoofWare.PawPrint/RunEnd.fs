namespace WoofWare.PawPrint

/// How a run of one program finished: its process ended, or the guest could go no further.
[<RequireQualifiedAccess>]
type RunEnd =
    /// The process ended, as `RunOutcome` says.
    | Ended of RunOutcome
    /// The guest deadlocked: none of its threads can run, and none is in a wait that will time out.
    /// Real .NET would hang here, so the process has not ended and has no exit code.
    ///
    /// The state is the one the guest is stuck in. `stuck` says where each thread that has not
    /// terminated is, and what it waits for; `GuestLocation.renderThreads` puts that in words.
    | Deadlocked of IlMachineState * stuck : GuestThreadLocation list

[<RequireQualifiedAccess>]
module RunEnd =
    /// The machine as it stood when the run finished.
    ///
    /// Only a run that `RunEnd.Ended` has an exit code. `IlMachineState.LatchedExitCode` can be read
    /// from a deadlocked guest's state too, where it is whatever was last latched: 0, as for a
    /// success, if nothing was.
    let state (runEnd : RunEnd) : IlMachineState =
        match runEnd with
        | RunEnd.Ended outcome -> RunOutcome.state outcome
        | RunEnd.Deadlocked (state, _) -> state
