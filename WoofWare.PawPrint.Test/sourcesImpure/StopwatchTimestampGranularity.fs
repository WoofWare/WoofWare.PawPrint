namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `StopwatchTimestampGranularity.cs`.
[<ImpureGuests>]
module StopwatchTimestampGranularity =

    let registrations () : ImpureRegistration list =
        [
            // The monotonic clock the guest observes through `Stopwatch`
            // boots at zero, and is the same clock `Environment.TickCount64`
            // reads. It moves in whole milliseconds at the current
            // instruction cost — a property of the rate rather than of the
            // clock's 100 ns unit; see the guest for what that means for
            // these assertions. Those are
            // replay-contract facts the pure `StopwatchElapsed.cs` cannot
            // pin: it is cross-checked against the real runtime, whose
            // CLOCK_MONOTONIC counts from an unspecified origin at
            // nanosecond resolution. `TestMonotonicTimestamp` covers the
            // scaling arithmetic itself; this covers the chain from
            // `SystemNative_GetTimestamp` out to guest-visible `Stopwatch`.
            ImpureRegistration.runs (ImpureCase.make "StopwatchTimestampGranularity.cs" OraclePolicy.Never)
        ]
