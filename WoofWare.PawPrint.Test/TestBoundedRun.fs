namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// The end-to-end harness runs guests in-process, so a guest that never terminates does not
/// fail its test — it wedges the whole suite, and CI reports a timeout with nothing in it.
/// `BoundedRun` is the guard against that.
///
/// The bound is a step count rather than a wall clock, so these tests can assert on it
/// exactly: a livelocked guest fails at a known number of steps on every machine.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestBoundedRun =

    let private runEndOf (maxSteps : int64) (name : string) (source : string) : RunEnd =
        let image = Roslyn.compile [ source ]

        let _messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", name ]

        use _loggerFactoryResource = loggerFactory

        let dotnetRuntimes =
            FrameworkUnderTest.assembliesFor
                (GuestFramework.PinnedPackOf KernelConfig.Default.UnixPlatform)
                GuestApplication.InMemory

        use peImage = new MemoryStream (image)

        BoundedRun.runWith loggerFactory maxSteps name (Some name) peImage (HostConfig.Default dotnetRuntimes)

    let private runSource (maxSteps : int64) (name : string) (source : string) : RunOutcome =
        runEndOf maxSteps name source |> ExpectRun.ended

    /// The guard fires, and says enough to diagnose the guest rather than merely that it gave
    /// up: the budget it was given, and what each live thread was executing.
    [<Test>]
    let ``a guest that never terminates fails instead of running for ever`` () : unit =
        let source =
            """
class SpinsForEver
{
    static int Main(string[] args)
    {
        // No BCL involved: this is a bare IL loop, so what the harness is bounding is
        // unambiguously the interpreter stepping guest instructions.
        while (true) { }
    }
}
"""

        // Small enough to trip in well under a second.
        let exn =
            Assert.Throws (fun () -> runSource 50_000L "SpinsForEver.cs" source |> ignore<RunOutcome>)

        let message = exn.Message

        message |> shouldContainText "SpinsForEver.cs"
        message |> shouldContainText "50000"
        message |> shouldContainText "did not terminate"
        // The thread summary is what makes the failure actionable.
        message |> shouldContainText "Main"

    /// A deadlocked guest is a different shape: no step is possible, so it never uses up its
    /// budget. The run returns the deadlock, and a test that needs the process to end then fails
    /// naming the threads that are stuck.
    [<Test>]
    let ``a deadlocked guest is returned, and fails a test that needs its process to end`` () : unit =
        let source =
            """
using System.Threading;

class Deadlocks
{
    static int Main(string[] args)
    {
        // Nothing will ever set this, and there is no other thread to do so.
        new ManualResetEventSlim(false).Wait();
        return 0;
    }
}
"""

        let runEnd = runEndOf BoundedRun.defaultMaxSteps "Deadlocks.cs" source
        let _, stuck = ExpectRun.deadlocked runEnd

        let exn = Assert.Throws (fun () -> ExpectRun.ended runEnd |> ignore<RunOutcome>)

        exn.Message |> shouldContainText "deadlocked"
        exn.Message |> shouldContainText (GuestLocation.renderThreads stuck)

    /// The bound must not be reachable by ordinary work: a guest that terminates does so
    /// unaffected, and its outcome is exactly what an unbounded run would have produced.
    [<Test>]
    let ``a terminating guest is unaffected by the bound`` () : unit =
        let source =
            """
class Terminates
{
    static int Main(string[] args)
    {
        int total = 0;
        for (int i = 0; i < 1000; i++) { total += i; }
        return total == 499500 ? 0 : 1;
    }
}
"""

        match runSource BoundedRun.defaultMaxSteps "Terminates.cs" source with
        | RunOutcome.NormalExit (state, _, _) -> state.LatchedExitCode |> shouldEqual 0
        | other -> failwith $"expected a normal exit, got %O{other}"

    let private spinsForEver =
        """
class SpinsForEver
{
    static int Main(string[] args)
    {
        while (true) { }
    }
}
"""

    let private budgetFailure (maxSteps : int64) : string =
        let exn =
            Assert.Throws (fun () -> runSource maxSteps "Determinism.cs" spinsForEver |> ignore<RunOutcome>)

        exn.Message

    /// The budget counts *steps*, not time, so the same guest gives up in the same machine
    /// state every run.
    ///
    /// Pairs with the test below: equality here says the stopping point is reproducible; that
    /// test says the message can tell stopping points apart, without which this one would hold
    /// for a wall-clock bound too.
    [<Test>]
    let ``the budget is deterministic: the same guest gives up in the same state every time`` () : unit =
        budgetFailure 50_000L |> shouldEqual (budgetFailure 50_000L)

    /// One extra step of budget must move the stopping point: the kernel's step counter
    /// differs, and for this guest — a bare loop of more than one instruction — so does the
    /// IL offset. A message reporting only the thread's status and method would be identical
    /// across both.
    [<Test>]
    let ``the diagnostic distinguishes different stopping points`` () : unit =
        let atBudget = budgetFailure 50_000L
        let oneStepLater = budgetFailure 50_001L

        atBudget |> shouldNotEqual oneStepLater

        // Specifically: it is the stopping point that differs, not merely the budget echoed
        // back into the text.
        let stateOf (message : string) : string =
            match message.IndexOf "Threads: " with
            | -1 -> failwith $"diagnostic carried no thread summary, so it cannot locate the guest: %s{message}"
            | i -> message.Substring i

        stateOf atBudget |> shouldNotEqual (stateOf oneStepLater)

    /// The diagnostic must survive threads that have no active frame.
    ///
    /// `ThreadStatus.hasNoActiveFrame` names two such states, `NotStarted` and `Parked`, and
    /// `ThreadState.MethodState` throws on both — it resolves the active frame, and there
    /// isn't one. A summary that reached for the executing method unconditionally would crash
    /// with "Frame ... is not live" instead of reporting the stuck guest. A guest holding a
    /// constructed but unstarted thread is an ordinary way to be in that state.
    [<Test>]
    let ``the diagnostic survives threads with no active frame`` () : unit =
        let source =
            """
using System.Threading;

class SpinsWithUnstartedThread
{
    static int Main(string[] args)
    {
        // Constructed, never started: a machine thread in `NotStarted`, with no frame.
        Thread t = new Thread(() => { });
        while (true) { }
    }
}
"""

        let exn =
            Assert.Throws (fun () -> runSource 200_000L "SpinsWithUnstartedThread.cs" source |> ignore<RunOutcome>)

        // The budget diagnostic, not a frame-resolution failure from building it.
        exn.Message |> shouldContainText "did not terminate"
        exn.Message |> shouldNotContainText "is not live"

    /// The entry type's static initialiser runs from `Main`'s prologue, as CoreCLR's does, so a
    /// wedge in it is a wedge of `Main`'s run, bounded like any other.
    let private wedgesInStaticInitialiser =
        """
class WedgesInCctor
{
    static readonly int X;

    static WedgesInCctor()
    {
        // Runs from Main's prologue.
        while (true) { }
    }

    static int Main(string[] args)
    {
        return X;
    }
}
"""

    [<Test>]
    let ``a guest that wedges in a static initialiser fails instead of running for ever`` () : unit =
        let exn =
            Assert.Throws (fun () ->
                runSource 50_000L "WedgesInCctor.cs" wedgesInStaticInitialiser
                |> ignore<RunOutcome>
            )

        let message = exn.Message

        message |> shouldContainText "WedgesInCctor.cs"
        message |> shouldContainText "50000"

        // Said to be `Main`'s run, not startup, which runs none of the guest's code.
        message |> shouldContainText "did not terminate"
        message |> shouldNotContainText "did not finish starting up"

        // And it locates the guest: the thread summary names the initialiser itself.
        message |> shouldContainText ".cctor"

    /// Startup runs managed code before `Main` (the AppContext seed and the command line), so it
    /// is bounded by the same budget: one smaller than startup gives up before `Main` is ever
    /// installed, and says so.
    [<Test>]
    let ``a budget smaller than startup gives up in startup`` () : unit =
        let source =
            """
class Trivial
{
    static int Main(string[] args)
    {
        return 0;
    }
}
"""

        let exn =
            Assert.Throws (fun () -> runSource 100L "Trivial.cs" source |> ignore<RunOutcome>)

        exn.Message |> shouldContainText "Trivial.cs"
        exn.Message |> shouldContainText "did not finish starting up"
        exn.Message |> shouldNotContainText "did not terminate"

    /// Startup and `Main` share one budget: `Main` resumes the count startup left off at, rather
    /// than each phase getting its own allowance.
    ///
    /// Not observable from any single-phase guest — a guest that wedges in startup fails under
    /// either design. What separates them is a guest that *completes*: give it a budget a
    /// little short of its whole run, and only the shared design fails it.
    ///
    /// Calibrated against the guest's own measured cost rather than hardcoded numbers. The slack
    /// below must be smaller than startup, which is what makes the two designs disagree:
    ///
    ///   * shared:    the run needs `total` steps and is given `total - slack`, so it fails.
    ///   * per-phase: `Main` alone needs `total - startup` steps, and since `startup > slack`
    ///                that is *less* than `total - slack`, so it would pass.
    [<Test>]
    let ``startup and Main share one budget`` () : unit =
        let source =
            """
class CompletesButNotCheaply
{
    static int Main(string[] args)
    {
        int total = 0;
        for (int i = 0; i < 5000; i++) { total += i; }
        return total == 12497500 ? 0 : 1;
    }
}
"""

        // Measure the whole run, startup included: `StepCounter` is the kernel's own count of
        // retired steps, so this is the guest's cost rather than an assumption about it.
        let total =
            match runSource BoundedRun.defaultMaxSteps "CompletesButNotCheaply.cs" source with
            | RunOutcome.NormalExit (state, _, _) -> state.Kernel.StepCounter
            | other -> failwith $"expected a normal exit, got %O{other}"

        // The slack must be smaller than startup (~3,300 steps) for the two designs to disagree
        // at all; 1,000 leaves a wide margin either side of that.
        let slack = 1_000L

        // ...and the resulting budget must still be larger than startup, or the run would give
        // up before reaching `Main` and this would be testing the startup bound instead. Both
        // facts are asserted rather than assumed.
        (total - slack) |> shouldBeGreaterThan 5_000L

        let exn =
            Assert.Throws (fun () ->
                runSource (total - slack) "CompletesButNotCheaply.cs" source
                |> ignore<RunOutcome>
            )

        // It ran out in `Main`, not in startup — so startup did fit inside the budget, and what
        // exhausted it was the two phases' costs *added together*.
        exn.Message |> shouldContainText "did not terminate"
        exn.Message |> shouldNotContainText "did not finish starting up"

    /// A static initialiser can deadlock as easily as it can spin. It runs from `Main`'s prologue,
    /// after startup, so its deadlock is the guest's own and is returned like any other.
    [<Test>]
    let ``a guest that deadlocks in a static initialiser is returned, stuck in the initialiser`` () : unit =
        let source =
            """
using System.Threading;

class DeadlocksInCctor
{
    static readonly int X;

    static DeadlocksInCctor()
    {
        // Nothing will ever set this, and there is no other thread to do so.
        new ManualResetEventSlim(false).Wait();
    }

    static int Main(string[] args)
    {
        return X;
    }
}
"""

        let state, stuck =
            runEndOf BoundedRun.defaultMaxSteps "DeadlocksInCctor.cs" source
            |> ExpectRun.deadlocked

        let thread = List.exactlyOne stuck

        ThreadState.liveFrames state.ThreadState.[thread.Thread]
        |> Array.map (fun (_, frame) -> frame.ExecutingMethod)
        |> Array.exists (fun method -> method.Name = ".cctor" && method.RequiredDeclaringType.Name = "DeadlocksInCctor")
        |> shouldEqual true

    /// The budget is *exact*, in both phases: a guest given N steps retires N, not N+1.
    ///
    /// Observable because every `stepPrepared` call bumps the kernel's own step counter by one,
    /// and the diagnostic reports it — so "counter equals budget" says the harness counted every
    /// step it took. The off-by-one this guards against: handing the step count across the
    /// startup-to-`Main` handoff unchanged drops the tick that retired the startup frame's
    /// final `ret`, and only the `Main`-phase half of this test can see it (no handoff happens
    /// when the guest never leaves startup).
    [<Test>]
    let ``the budget is exact: a guest given N steps retires N`` () : unit =
        let budget = 40_000L

        let mainPhase =
            Assert.Throws (fun () -> runSource budget "ExactMain.cs" spinsForEver |> ignore<RunOutcome>)

        mainPhase.Message |> shouldContainText $"kernel step counter %d{budget}"

        let startupPhase =
            Assert.Throws (fun () ->
                runSource budget "ExactStartup.cs" wedgesInStaticInitialiser
                |> ignore<RunOutcome>
            )

        startupPhase.Message |> shouldContainText $"kernel step counter %d{budget}"

    let private startupBudgetFailure (maxSteps : int64) : string =
        let exn =
            Assert.Throws (fun () ->
                runSource maxSteps "StartupDeterminism.cs" wedgesInStaticInitialiser
                |> ignore<RunOutcome>
            )

        exn.Message

    /// Same pair of claims as for the `Main` diagnostic: equality alone would hold for a
    /// message too coarse to distinguish anything, so this pairs with the discrimination test
    /// below.
    [<Test>]
    let ``the startup budget is deterministic: the same guest gives up in the same state every time`` () : unit =
        startupBudgetFailure 20_000L |> shouldEqual (startupBudgetFailure 20_000L)

    /// One extra step of startup budget must move the reported stopping point. Without this, the
    /// determinism test above would pass for a startup diagnostic that said nothing about where
    /// the guest was.
    [<Test>]
    let ``the startup diagnostic distinguishes different stopping points`` () : unit =
        let atBudget = startupBudgetFailure 20_000L
        let oneStepLater = startupBudgetFailure 20_001L

        atBudget |> shouldNotEqual oneStepLater

        let stateOf (message : string) : string =
            match message.IndexOf "Threads: " with
            | -1 -> failwith $"diagnostic carried no thread summary, so it cannot locate the guest: %s{message}"
            | i -> message.Substring i

        stateOf atBudget |> shouldNotEqual (stateOf oneStepLater)
