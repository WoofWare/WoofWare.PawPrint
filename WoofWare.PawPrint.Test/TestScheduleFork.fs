namespace WoofWare.PawPrint.Test

open System.Collections.Immutable
open System.IO
open System.Text.RegularExpressions
open FsUnitTyped
open Microsoft.Extensions.Logging.Abstractions
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// Pins the contract of the fork-point snapshot: a guest's execution up to its first *contended*
/// scheduling decision is identical under every PCT seed, so it can be computed once and each
/// seed resumed from it.
///
/// The claim is a commuting square. Down the left, `Program.run` with
/// `PctSeed = Some s`; down the right, `Program.runToFirstFork` (no seed, `RoundRobin`) followed
/// by `Program.resumeFork` with `s`. The two must agree — not merely on the exit code, which a
/// resume that explored a *different* schedule could easily match by luck, but on the whole
/// post-fork decision trace: which thread ran at each tick and what it did.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
// Runs guests under the interpreter, which is where essentially all of the suite's
// time goes; `Explicit` keeps it out of a bare `dotnet test` so local iteration is
// quick. CI selects it by category and so runs it. See AGENTS.md.
[<Category("Guest")>]
[<Explicit>]
module TestScheduleFork =

    let private assy = typeof<RunResult>.Assembly

    /// The simulated machine a guest runs on.
    [<RequireQualifiedAccess>]
    type Machine =
        /// `KernelConfig.Default`.
        | Default
        /// The default machine, but with a Darwin kernel, and so with CoreLib's Darwin flavour.
        | Darwin
        /// The default machine, but with four processors.
        | FourProcessors

    /// How a guest on `machine` is run. Where the host has no CoreLib for that machine, the calling
    /// test is ignored.
    let private guestConfigOf (machine : Machine) : GuestConfig =
        let kernel =
            match machine with
            | Machine.Default -> KernelConfig.Default
            | Machine.Darwin ->
                // Outside the Nix devshell, only a Darwin host has a Darwin CoreLib. A Linux one will
                // not do: its thread pool waits on a futex, which a Darwin kernel has not got.
                if HostPlatform.flavour () <> Some SimulatedUnixFlavour.Darwin then
                    FrameworkUnderTest.requireFrameworkPackDirectory SimulatedUnixFlavour.Darwin
                    |> ignore<string>

                { KernelConfig.Default with
                    UnixPlatform = SimulatedUnixPlatform.macOsArm64
                }
            | Machine.FourProcessors ->
                { KernelConfig.Default with
                    ProcessorCount = 4
                }

        let dotnetRuntimes : TrustedPlatformAssemblies =
            FrameworkUnderTest.assembliesFor (GuestFramework.PinnedPackOf kernel.UnixPlatform) GuestApplication.InMemory

        { GuestConfig.Default dotnetRuntimes with
            Kernel = kernel
        }

    let private compile (sourceName : string) : byte[] =
        Assembly.getEmbeddedResourceAsString sourceName assy
        |> List.singleton
        |> Roslyn.compile

    /// One retired step, as an outside observer can see it: when it happened, who ran, and what
    /// the abstract machine reported. This is the granularity at which two runs are "the same
    /// schedule" — a snapshot taken one tick early or late shows up here immediately, where an
    /// exit-code comparison would very often miss it.
    type private Step =
        {
            StepCounter : int64
            Thread : int
            Did : string
        }

    /// The ways a run can end.
    [<RequireQualifiedAccess>]
    type EndingKind =
        | Exit
        | Aborted
        | SignalTerminated
        | UnhandledException
        | Deadlock

    /// How a run ended. Not the `RunEnd` itself, because every one of those carries an entire
    /// `IlMachineState`, which is neither comparable nor printable at any sane size.
    type private Ending =
        {
            Kind : EndingKind
            /// What there is to say beyond the kind, such as the exit code, or where each thread
            /// is stuck.
            Detail : string
        }

    /// A run's whole observable identity. Deliberately excludes `IlMachineState.Scheduling`:
    /// that is interpreter-internal, not guest-visible, and for a never-forking guest it
    /// legitimately differs between a `RoundRobin` prefix run and a seeded from-scratch run.
    type private RunTrace =
        {
            Steps : Step list
            Ending : Ending
            FinalStepCounter : int64
            FinalClockTicks : int64
            Stdout : byte list
            Stderr : byte list
        }

    let private describeWhatWeDid (what : WhatWeDid) : string =
        match what with
        | WhatWeDid.Executed -> "executed"
        | WhatWeDid.VoluntaryYield reportsSwitch -> $"yield(%b{reportsSwitch})"
        | WhatWeDid.SuspendedForClassInit -> "suspendedForClassInit"
        | WhatWeDid.SuspendedForManagedCall -> "suspendedForManagedCall"
        | WhatWeDid.BlockedOnClassInit (ThreadId blocker) -> $"blockedOnClassInit(%d{blocker})"
        | WhatWeDid.ThrowingTypeInitializationException -> "throwingTypeInit"
        | WhatWeDid.Aborted fatal -> $"aborted(%O{fatal.Code})"
        | WhatWeDid.UnhandledException exn -> $"unhandledException(%O{exn.ExceptionObject})"

    let private describeOutcome (runEnd : RunEnd) : Ending =
        let ending (kind : EndingKind) (detail : string) : Ending =
            {
                Kind = kind
                Detail = detail
            }

        match runEnd with
        | RunEnd.Ended (RunOutcome.NormalExit (state, _, _))
        | RunEnd.Ended (RunOutcome.ProcessExit (state, _, _)) -> ending EndingKind.Exit $"%d{state.LatchedExitCode}"
        | RunEnd.Ended (RunOutcome.Aborted (_, _, fatal, _)) ->
            let message = fatal.Message |> Option.defaultValue "<none>"
            ending EndingKind.Aborted $"%O{fatal.Code} %s{message}"
        | RunEnd.Ended (RunOutcome.SignalTerminated (_, signal, _)) -> ending EndingKind.SignalTerminated $"%O{signal}"
        | RunEnd.Ended (RunOutcome.GuestUnhandledException (state, _, exn, _)) ->
            ending EndingKind.UnhandledException (UnhandledExceptionReport.describe state exn)
        | RunEnd.Deadlocked (_, stuck) -> ending EndingKind.Deadlock (GuestLocation.renderThreads stuck)

    let private bytesOf (role : FileDescriptorRole) (state : IlMachineState) : byte list =
        OutputLogEntry.bytesFor role state.Kernel.OutputLog |> List.ofSeq

    /// A run's end alone, as a trace of no steps.
    let private endOf (runEnd : RunEnd) : RunTrace =
        let state = RunEnd.state runEnd

        {
            Steps = []
            Ending = describeOutcome runEnd
            FinalStepCounter = state.Kernel.StepCounter
            FinalClockTicks = state.Kernel.VirtualClockTicks
            Stdout = bytesOf FileDescriptorRole.StandardOutput state
            Stderr = bytesOf FileDescriptorRole.StandardError state
        }

    /// Drive `prepared` until its run finishes, recording every retired step, which is what
    /// `pumpPrepared` would not give.
    let private traceFrom
        (loggerFactory : Microsoft.Extensions.Logging.ILoggerFactory)
        (prepared : Program.PreparedProgram)
        : RunTrace
        =
        let logger = loggerFactory.CreateLogger "TestScheduleFork"

        let finish (steps : Step list) (runEnd : RunEnd) : RunTrace =
            { endOf runEnd with
                Steps = List.rev steps
            }

        let rec go (prepared : Program.PreparedProgram) (steps : Step list) : RunTrace =
            match Program.stepPrepared loggerFactory logger prepared with
            | Program.ProgramStepOutcome.Completed outcome -> finish steps (RunEnd.Ended outcome)
            | Program.ProgramStepOutcome.Deadlocked (p, stuck) -> finish steps (RunEnd.Deadlocked (p.State, stuck))
            | Program.ProgramStepOutcome.InstructionStepped (p, ThreadId ran, what, _) ->
                let step =
                    {
                        StepCounter = p.State.Kernel.StepCounter
                        Thread = ran
                        Did = describeWhatWeDid what
                    }

                go p (step :: steps)
            | Program.ProgramStepOutcome.WorkerTerminated (p, ThreadId terminated) ->
                let step =
                    {
                        StepCounter = p.State.Kernel.StepCounter
                        Thread = terminated
                        Did = "terminated"
                    }

                go p (step :: steps)

        go prepared []

    /// The left-hand side of the square: an ordinary whole-program run under `seed`.
    let private fromScratch
        (loggerFactory : Microsoft.Extensions.Logging.ILoggerFactory)
        (machine : Machine)
        (sourceName : string)
        (image : byte[])
        (seed : uint64 option)
        : RunTrace
        =
        use peImage = new MemoryStream (image)

        let hostConfig =
            {
                Guest = guestConfigOf machine
                PctSeed = seed
            }

        match Program.prepare loggerFactory (Some sourceName) peImage hostConfig with
        | Program.ProgramStartResult.Ready prepared -> traceFrom loggerFactory prepared

    /// Compute the shared prefix once, failing the test if the guest does not actually fork —
    /// which would make every commuting-square assertion below vacuously true.
    let private forkOf
        (loggerFactory : Microsoft.Extensions.Logging.ILoggerFactory)
        (machine : Machine)
        (sourceName : string)
        (image : byte[])
        : Program.ForkSnapshot
        =
        use peImage = new MemoryStream (image)

        match Program.runToFirstFork loggerFactory (Some sourceName) peImage (guestConfigOf machine) with
        | Program.PrefixOutcome.ForkedAt snapshot -> snapshot
        | Program.PrefixOutcome.NeverForked runEnd ->
            let ending = describeOutcome runEnd

            failwith
                $"%s{sourceName} on Machine.%O{machine} finished (%O{ending.Kind}: %s{ending.Detail}) without ever having two threads Runnable at the same tick, so every seed gives this same run, and a sweep of it explores nothing. It must start a thread whose lifetime overlaps another's."

    /// A guest that reaches a fork point.
    type ForkingGuest =
        {
            SourceName : string
            Machine : Machine
            /// The ending this guest is in the corpus to bring, if it is one that a run reaches only
            /// under some schedules. A sweep of the guest must reach it.
            Brings : EndingKind option
        }

        override this.ToString () : string =
            match this.Machine with
            | Machine.Default -> this.SourceName
            | Machine.Darwin -> $"%s{this.SourceName} on Darwin"
            | Machine.FourProcessors -> $"%s{this.SourceName} on four processors"

    /// Guests that reach a fork point. Some are here for a distinct shape of prefix each. The rest
    /// are guests that other fixtures sweep, fanning the seeds out from a fork snapshot rather than
    /// re-running the guest per seed. Those sweeps cannot check the fanout themselves: one that
    /// asserts only that *some* seed finds a bug, say, would still pass if a resume explored a
    /// subtly different schedule space. So the commuting square has to be pinned here, over every
    /// guest they sweep, on the machine they sweep it on. `firstFork`, which gives them their
    /// snapshots, refuses any other.
    let private forkingGuests : ForkingGuest list =
        let guest (sourceName : string) : ForkingGuest =
            {
                SourceName = sourceName
                Machine = Machine.Default
                Brings = None
            }

        [
            // Two threads racing on a shared int: the plainest fork there is.
            guest "ReadWriteRace.cs"
            // Contends on a type initialiser, so the prefix ends inside class-init machinery.
            guest "NewobjCctorRace.cs"
            // The entry type's static constructor starts the second thread, so the fork is in
            // `Main`'s prologue, before any of `Main`'s body.
            guest "ForkInCctor.cs"
            // Yields while single-threaded. If `chargeYieldDebt` ever draws with nobody else
            // Runnable, this is the guest whose traces diverge.
            guest "ForkAfterSoloYield.cs"
            // Sleeps while single-threaded, so the prefix contains a jump-to-deadline inside a
            // tick preamble — the phase a fork detector probing the inter-tick state would miss.
            guest "ForkAfterSoloSleep.cs"

            // Swept by `TestConcurrencyBugs`. Two of these are also here for an ending other than
            // "exit n", so that between them they pin that a resumed run reproduces an *ending*,
            // not merely a matching exit code.
            guest "LostUpdate.cs"
            guest "JustABoolNotAMutex.cs"
            guest "TwoCountersSeparated.cs"
            { guest "SimultaneousCounter.cs" with
                Brings = Some EndingKind.UnhandledException
            }
            { guest "InvertedMonitorDeadlock.cs" with
                Brings = Some EndingKind.Deadlock
            }
            guest "QueueIsNotThreadSafe.cs"
            guest "StolenWakeup.cs"

            // Swept by `TestRaces`, as `ReadWriteRace.cs` and `NewobjCctorRace.cs` are.
            guest "CyclicCctorAcrossThreads.cs"
            guest "PipeWriteMeetsSigtermAndClosedReader.cs"
            guest "AcceptMeetsSigterm.cs"
            { guest "AcceptMeetsSigterm.cs" with
                Machine = Machine.Darwin
            }
            { guest "ContendedMonitor.cs" with
                Machine = Machine.FourProcessors
            }
            { guest "ContendedThreadPool.cs" with
                Machine = Machine.FourProcessors
            }
            guest "LockRetakenByItsOwner.cs"
            guest "PulsedThreadAgainstQueuedThread.cs"
            guest "QueueForALock.cs"
            guest "PulseAsAWaitTimesOut.cs"

            // Swept by `TestClockJitterFindsBugs`, whose negative half — that no
            // schedule reaches its bug — is a claim about the whole schedule space and so rests
            // on the fanout being faithful.
            guest "JoinTimeoutIgnored.cs"
            guest "LeaseOutlivedByWait.cs"
        ]

    /// The snapshot from which a sweep resumes each of its seeds: the guest `sourceName`, run on
    /// `machine` up to its first scheduling choice. `loggerFactory` must outlive every run resumed
    /// from it.
    ///
    /// Fails unless this fixture checks that guest on that machine: a sweep cannot itself tell that
    /// its resumed runs are the runs from scratch. Fails too if the guest finishes with no scheduling
    /// choice ever made, because a sweep of it would explore nothing.
    let firstFork
        (loggerFactory : Microsoft.Extensions.Logging.ILoggerFactory)
        (machine : Machine)
        (sourceName : string)
        : Program.ForkSnapshot
        =
        let isChecked =
            forkingGuests
            |> List.exists (fun guest -> guest.SourceName = sourceName && guest.Machine = machine)

        if not isChecked then
            failwith
                $"TestScheduleFork.forkingGuests does not list %s{sourceName} on Machine.%O{machine}, so nothing checks that a run of it resumed from a fork snapshot is the run from scratch, and no test may rely on that. Add it there."

        // Compiled here rather than by the caller, so that what is swept is the guest that is checked.
        forkOf loggerFactory machine sourceName (compile sourceName)

    /// Fixed rather than randomly generated, so a failure is reproducible without a shrink
    /// report, but drawn from across the whole `uint64` range rather than from 0..n: the RNG is
    /// splitmix64 over a 64-bit state, and small seeds exercise only one corner of it.
    ///
    /// None of these is here for the ending it gives: which seeds reach a rare ending changes
    /// whenever anything alters how many steps the guest takes. A sweep that must reach one looks
    /// for a seed that does, with `tryFindSeedEndingIn`.
    let private seeds : uint64 list =
        [
            0UL
            1UL
            7UL
            0xC0FFEEUL
            0xDEADBEEFCAFEBABEUL
            0xFFFFFFFFFFFFFFFFUL
            0x8000000000000000UL
            0x5555555555555555UL
        ]

    /// The seeds that a sweep looks through for one that reaches a rare ending. If one seed in a
    /// hundred reaches it, the chance that none of these does is about one in thirty thousand.
    let private searchedSeeds : uint64 list = [ 0UL .. 1023UL ]

    /// The first of `searchedSeeds` under which the run resumed from `snapshot` ends in `kind`, or
    /// `None` if it does under none of them.
    let private tryFindSeedEndingIn
        (loggerFactory : Microsoft.Extensions.Logging.ILoggerFactory)
        (kind : EndingKind)
        (snapshot : Program.ForkSnapshot)
        : uint64 option
        =
        let logger = loggerFactory.CreateLogger "TestScheduleFork"

        searchedSeeds
        |> List.tryFind (fun seed ->
            let ending =
                Program.resumeFork loggerFactory (Some seed) snapshot
                |> Program.pumpPrepared loggerFactory logger
                |> describeOutcome

            ending.Kind = kind
        )

    [<TestCaseSource(nameof forkingGuests)>]
    let ``resuming a fork point reproduces the from-scratch run exactly`` (guest : ForkingGuest) : unit =
        let sourceName = guest.SourceName

        let _messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", sourceName ]

        use _loggerFactoryResource = loggerFactory

        let image = compile sourceName
        let snapshot = forkOf loggerFactory guest.Machine sourceName image
        let forkAt = snapshot.State.Kernel.StepCounter

        // A fork point is a choice, so at least two threads contend for it — and the list
        // is checked against something other than itself, because both sides of every other
        // assertion about it come from the same evaluation. Ascending order is required:
        // `PctState.ensurePriorityFor` samples in list order, so a shuffle would silently change
        // which seed produces which schedule.
        snapshot.Contenders |> List.length |> shouldBeGreaterThan 1

        snapshot.Contenders
        |> shouldEqual (snapshot.Contenders |> List.distinct |> List.sort)

        // For a fork reached organically the contenders really are Runnable in the snapshot's own
        // state, because the second thread got there via the guest's `Thread.Start`. That is *not*
        // true in general — see the preamble-contention test below — so it is asserted here,
        // where it holds, rather than promised by `ForkSnapshot`.
        for contender in snapshot.Contenders do
            snapshot.State.ThreadState.[contender].Status
            |> shouldEqual ThreadStatus.Runnable

        // The search costs little, because it runs only what comes after the fork. It need not be
        // trusted: the sweep compares the run it finds with one from scratch, like any other.
        let sweep =
            match guest.Brings with
            | None -> seeds
            | Some kind ->
                let found = tryFindSeedEndingIn loggerFactory kind snapshot
                TestContext.Out.WriteLine $"%s{sourceName}: the first seed to end in %O{kind}: %A{found}"
                seeds @ Option.toList found |> List.distinct

        let endings =
            sweep
            |> List.map (fun seed ->
                let expected = fromScratch loggerFactory guest.Machine sourceName image (Some seed)

                let resumed =
                    traceFrom loggerFactory (Program.resumeFork loggerFactory (Some seed) snapshot)

                // The resumed run starts at the fork, so compare it against the corresponding suffix
                // of the from-scratch run. Everything before `forkAt` is the shared prefix, and the
                // prefix's own equality is what P2 in the scheduler fixture pins.
                let expectedSuffix =
                    expected.Steps |> List.filter (fun step -> step.StepCounter > forkAt)

                resumed.Steps |> shouldEqual expectedSuffix
                resumed.Ending |> shouldEqual expected.Ending
                resumed.FinalStepCounter |> shouldEqual expected.FinalStepCounter
                resumed.FinalClockTicks |> shouldEqual expected.FinalClockTicks
                resumed.Stdout |> shouldEqual expected.Stdout
                resumed.Stderr |> shouldEqual expected.Stderr

                // `pumpPrepared` finds the end that stepping by hand does, a deadlock's state included.
                Program.resumeFork loggerFactory (Some seed) snapshot
                |> Program.pumpPrepared loggerFactory (loggerFactory.CreateLogger "TestScheduleFork")
                |> endOf
                |> shouldEqual
                    { resumed with
                        Steps = []
                    }

                // Not redundant with the trace comparison: it pins that the *first* resumed tick is
                // the contended one, so a snapshot taken a tick early or late — which would still
                // produce matching suffixes if the surrounding ticks happened to be forced — fails.
                match resumed.Steps with
                | first :: _ -> first.StepCounter |> shouldEqual (forkAt + 1L)
                | [] -> failwith "resumed run retired no steps at all"

                expected.Ending
            )

        match guest.Brings with
        | None -> ()
        | Some kind ->
            if endings |> List.forall (fun ending -> ending.Kind <> kind) then
                failwith
                    $"No run of %s{sourceName} in this sweep ended in %O{kind}, so nothing checked that a resumed run reproduces such an ending, which is what the guest is here for. The search for a seed that reaches one tried %d{List.length searchedSeeds} and found none. The sweep's endings: %A{List.distinct endings}"

    [<TestCaseSource(nameof forkingGuests)>]
    let ``resuming with no seed reproduces the round-robin run`` (guest : ForkingGuest) : unit =
        // The degenerate case, and the one that checks `LastRan` survived the snapshot: round
        // robin's whole choice is "lowest id above `LastRan`", so a snapshot that dropped it
        // would pick a different thread at the fork and diverge immediately.
        let sourceName = guest.SourceName

        let _messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", sourceName ]

        use _loggerFactoryResource = loggerFactory

        let image = compile sourceName
        let snapshot = forkOf loggerFactory guest.Machine sourceName image
        let forkAt = snapshot.State.Kernel.StepCounter

        let expected = fromScratch loggerFactory guest.Machine sourceName image None

        let resumed =
            traceFrom loggerFactory (Program.resumeFork loggerFactory None snapshot)

        resumed.Steps
        |> shouldEqual (expected.Steps |> List.filter (fun step -> step.StepCounter > forkAt))

        resumed.Ending |> shouldEqual expected.Ending

    [<Test>]
    let ``a snapshot may be resumed concurrently`` () : unit =
        // The sweeps this feature exists for run their seeds through `Array.Parallel`, so one
        // snapshot gets stepped by several threads at once. Everything reachable from it is
        // persistent F# data or `ImmutableDictionary` — except the `MetadataReader`-backed
        // assemblies, which are shared rather than copied. This is the machine check on that:
        // resume the same snapshot serially and concurrently and require identical answers.
        let sourceName = "ReadWriteRace.cs"

        let _messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", sourceName ]

        use _loggerFactoryResource = loggerFactory

        let image = compile sourceName
        let snapshot = forkOf loggerFactory Machine.Default sourceName image

        // Compare whole traces rather than just how each run ended. Corruption of shared state
        // under concurrent reads would most likely show up as a schedule that diverges and then
        // reconverges on the same exit code, which an ending-only comparison would miss.
        let traceFor (seed : uint64) : RunTrace =
            traceFrom loggerFactory (Program.resumeFork loggerFactory (Some seed) snapshot)

        let serial = seeds |> List.map traceFor

        let concurrent =
            seeds |> Array.ofList |> Array.Parallel.map traceFor |> List.ofArray

        concurrent |> shouldEqual serial

    [<Test>]
    let ``a guest that never forks answers every seed at once`` () : unit =
        // The freebie, and it needs pinning in both directions. `NeverForked` must be *reported*
        // for a single-threaded guest — otherwise the sweep pointlessly re-runs it per seed — and
        // it must be *true*: the outcome it carries has to be the outcome every seed produces.
        let sourceName = "ArithmeticOperations.cs"

        let _messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", sourceName ]

        use _loggerFactoryResource = loggerFactory

        let image = compile sourceName
        use peImage = new MemoryStream (image)

        let ending =
            match Program.runToFirstFork loggerFactory (Some sourceName) peImage (guestConfigOf Machine.Default) with
            | Program.PrefixOutcome.NeverForked runEnd -> endOf runEnd
            | other -> failwith $"%s{sourceName} is single-threaded and must never fork, but: %A{other}"

        // Whole traces, not just endings: "every seed gets the same answer" is the claim, and a
        // guest whose schedule diverged mid-run but reconverged on the same exit code would
        // satisfy an ending-only check while falsifying it.
        let reference =
            fromScratch loggerFactory Machine.Default sourceName image (Some (List.head seeds))

        { reference with
            Steps = []
        }
        |> shouldEqual ending

        for seed in List.tail seeds do
            fromScratch loggerFactory Machine.Default sourceName image (Some seed)
            |> shouldEqual reference

    /// One guest wedges in `Main`'s body and one in the entry type's static constructor, which
    /// `Main`'s prologue runs.
    let private wedgingGuests : string list =
        [ "DeadlockBeforeFork.cs" ; "DeadlockInCctor.cs" ]

    [<TestCaseSource(nameof wedgingGuests)>]
    let ``a guest that wedges before forking is reported as deadlocked, not as a fork`` (sourceName : string) : unit =
        // A deadlock with nothing chosen before it is every seed's answer, as an exit would be:
        // every seed wedges identically.
        let _messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", sourceName ]

        use _loggerFactoryResource = loggerFactory

        let image = compile sourceName
        use peImage = new MemoryStream (image)

        match Program.runToFirstFork loggerFactory (Some sourceName) peImage (guestConfigOf Machine.Default) with
        | Program.PrefixOutcome.NeverForked (RunEnd.Deadlocked (_, stuck) as runEnd) ->
            // The one thread there is, stuck exactly as a seeded run from scratch gets stuck.
            stuck |> List.map _.Thread |> shouldEqual [ ThreadId 0 ]

            { fromScratch loggerFactory Machine.Default sourceName image (Some (List.head seeds)) with
                Steps = []
            }
            |> shouldEqual (endOf runEnd)
        | other -> failwith $"%s{sourceName} wedges while single-threaded, but: %A{other}"

    [<Test>]
    let ``contention created inside a tick's preamble is a fork point`` () : unit =
        // The detector probes *after* the tick preamble — clock advance, deadline firing, signal
        // dispatch, deadline jump — because any of those can turn a forced tick into a contended
        // one. Nothing in the guest corpus above reaches that: for a *first* fork, the second
        // Runnable thread always arrives via the guest's own `Thread.Start`, which is a retired
        // instruction and so is already visible on the inter-tick state. Only the kernel's signal
        // dispatcher can make a thread Runnable without a guest instruction, and only a mid-run
        // fork can be created by a deadline expiring.
        //
        // So the case is constructed rather than found: take a real fork point, park one of its
        // two contenders in an already-expired sleep, and hand the result back to
        // `runToNextFork`. Before the preamble exactly one thread is Runnable; after it, two. A
        // detector that probed the inter-tick state would step straight past this fork.
        let sourceName = "ReadWriteRace.cs"

        let _messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", sourceName ]

        use _loggerFactoryResource = loggerFactory
        let logger = loggerFactory.CreateLogger "TestScheduleFork"

        let snapshot = forkOf loggerFactory Machine.Default sourceName (compile sourceName)

        let prepared = Program.resumeFork loggerFactory None snapshot

        // Park the higher-numbered contender on a deadline the virtual clock is already past, so
        // the preamble's `fireExpiredDeadlines` wakes it during the very next tick.
        let sleeper = snapshot.Contenders |> List.max

        let state =
            { prepared.State with
                ThreadState =
                    prepared.State.ThreadState
                    |> Map.change
                        sleeper
                        (Option.map (fun ts ->
                            { ts with
                                Status = ThreadStatus.BlockedOnSleep (Some 0L)
                            }
                        ))
            }

        // Precondition, asserted rather than assumed: this is the whole point of the test, and if
        // parking the thread left two Runnable anyway then the mutation this guards against would
        // pass for the wrong reason. Counted directly rather than asked of
        // `Scheduler.tryContenders`, which is internal precisely because the only state worth
        // asking it about is one this test cannot build — the post-preamble state.
        state.ThreadState
        |> Map.filter (fun _ ts -> ts.Status = ThreadStatus.Runnable)
        |> Map.count
        |> shouldEqual 1

        let prepared = prepared.WithState state

        match Program.runToNextFork loggerFactory logger prepared with
        | Program.PrefixOutcome.ForkedAt found ->
            // Immediately, at the very tick whose preamble does the waking: no guest instruction
            // was retired in between.
            found.State.Kernel.StepCounter |> shouldEqual state.Kernel.StepCounter
            found.Contenders |> shouldEqual snapshot.Contenders

            // And the shape `ForkSnapshot`'s docstring warns about: the contenders are Runnable at
            // the *decision point*, not in `State`. The sleeper is still parked here.
            found.State.ThreadState.[sleeper].Status
            |> shouldEqual (ThreadStatus.BlockedOnSleep (Some 0L))
        | other -> failwith $"expected the woken sleeper to make the next decision contended, but: %A{other}"

    [<Test>]
    let ``the shared prefix is most of the run`` () : unit =
        // Not a correctness property — a guard on the premise. If the fork point ever moved to
        // the very end of a run, every test above would still pass while the feature saved
        // nothing at all, and nobody would notice. Measured at ~93% when this was written.
        let sourceName = "ReadWriteRace.cs"

        let _messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", sourceName ]

        use _loggerFactoryResource = loggerFactory

        let image = compile sourceName
        let snapshot = forkOf loggerFactory Machine.Default sourceName image

        let total =
            (fromScratch loggerFactory Machine.Default sourceName image (Some 0UL)).FinalStepCounter

        let sharedFraction = double snapshot.State.Kernel.StepCounter / double total
        (sharedFraction > 0.5) |> shouldEqual true

/// `TestScheduleFork` says of the guests it lists, and of no others, that a run resumed from a fork
/// snapshot is the run from scratch. So a test that relies on that must take its snapshot from
/// `TestScheduleFork.firstFork`, which refuses a guest that is not listed.
///
/// That no test takes one elsewhere, other than where an allowance below says why it may, is checked
/// by a scan of the text of every file the test project compiles, comments included. It sees names,
/// not values.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestForkSweepsAreChecked =

    [<Test>]
    let ``a guest is swept only on a machine that TestScheduleFork checks it on`` () : unit =
        let refused : (TestScheduleFork.Machine * string) list =
            [
                // Never forks, so is not listed at all.
                TestScheduleFork.Machine.Default, "DeadlockBeforeFork.cs"
                // Listed on another machine only.
                TestScheduleFork.Machine.Default, "ContendedMonitor.cs"
                TestScheduleFork.Machine.Darwin, "ReadWriteRace.cs"
            ]

        for machine, sourceName in refused do
            let exn =
                Assert.Throws<exn> (fun () ->
                    TestScheduleFork.firstFork NullLoggerFactory.Instance machine sourceName
                    |> ignore<Program.ForkSnapshot>
                )

            exn.Message
            |> shouldContainText $"TestScheduleFork.forkingGuests does not list %s{sourceName} on Machine.%O{machine}"

    /// The names through which a test could take a fork snapshot for itself: the library's functions, and
    /// the module of the user guide's code, which takes some in an assembly that the scan does not read.
    let private takers : string list =
        [
            nameof Program.runToFirstFork
            nameof Program.runToNextFork
            nameof UserGuide
        ]

    /// Each file of `sources` (file name, text) that has one of `takers`, with the one it has.
    let private usesIn (sources : (string * string) list) : Set<string * string> =
        List.allPairs sources takers
        |> List.filter (fun ((_, text), taker) -> Regex.IsMatch (text, $@"\b%s{taker}\b"))
        |> List.map (fun ((file, _), taker) -> file, taker)
        |> Set.ofList

    /// The uses that are allowed, and why.
    let private allowances : Map<string * string, string> =
        Map.ofList
            [
                for taker in takers do
                    ("TestScheduleFork.fs", taker), "makes the check, and gives the other tests their snapshots"
                ("TestUserGuide.fs", nameof UserGuide), "tests the code that the user guide shows, and sweeps nothing"
                ("TestUserGuideSweeps.fs", nameof UserGuide), "tests the sweep that the user guide shows"
            ]

    [<Test>]
    let ``no other test takes a fork snapshot but from TestScheduleFork.firstFork`` () : unit =
        let uses = TestFrameworkLocatorRatchet.compiledSources () |> usesIn
        let allowed = allowances |> Map.keys |> Set.ofSeq
        let unexpected = Set.difference uses allowed

        if not unexpected.IsEmpty then
            let described =
                unexpected
                |> Seq.map (fun (file, taker) -> $"%s{file} uses %s{taker}")
                |> String.concat ", "

            failwith
                $"%s{described}, so may take a fork snapshot for itself. A test that resumes one must take it from TestScheduleFork.firstFork instead, so that the guest is one whose resumed runs TestScheduleFork checks. If this test does not, allow it here, saying why."

        // An allowance that is not needed would let through a later use that it was not written for.
        Set.difference allowed uses |> shouldBeEmpty

    [<TestCase("match Program.runToFirstFork loggerFactory None peImage config with", "runToFirstFork")>]
    [<TestCase("Program.runToNextFork loggerFactory logger prepared", "runToNextFork")>]
    [<TestCase("let endings = UserGuide.sweep loggerFactory dll guest seeds", "UserGuide")>]
    [<TestCase("open UserGuide", "UserGuide")>]
    [<TestCase("module Guide = UserGuide", "UserGuide")>]
    let ``a snapshot taken elsewhere is caught`` (planted : string, taker : string) : unit =
        let innocent =
            "TestScheduleFork.firstFork loggerFactory machine sourceName ; UserGuideGuest.runtimeDirs platform"

        usesIn [ "TestPlanted.fs", planted ; "TestInnocent.fs", innocent ]
        |> shouldEqual (Set.singleton ("TestPlanted.fs", taker))
