namespace WoofWare.PawPrint.Test

open WoofWare.PawPrint

/// A stand-in `ThreadState` for tests of code that reads a thread's status and never its frames:
/// the scheduler, the monitors, the wait handles.
[<RequireQualifiedAccess>]
module FramelessThread =

    /// A thread in `status` with no frames, whatever `status` is, so that anything under test
    /// which reaches for a frame fails instead of reading a plausible one. The interpreter itself
    /// leaves only a `NotStarted` or `Parked` thread without frames.
    let ofStatus (status : ThreadStatus) : ThreadState =
        {
            _Frames = LiveFrames.empty
            Status = status
            IsBackground = false
            Name = None
            YieldDebt = Set.empty
            IsRaisingForeignException = false
            InWaitSleepJoin = false
        }
