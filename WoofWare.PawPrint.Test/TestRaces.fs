namespace WoofWare.Pawprint.Test

open System.Collections.Immutable
open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestRaces =
    let private assy = typeof<RunResult>.Assembly

    /// Compile a guest source once. PCT sweeps reuse the resulting image
    /// across many seeds; recompiling per seed would dominate the test
    /// duration without changing semantics.
    let private compileImage (sourceName : string) : byte[] =
        let source = Assembly.getEmbeddedResourceAsString sourceName assy
        Roslyn.compile [ source ]

    let private dotnetRuntimes : ImmutableArray<string> =
        FrameworkUnderTest.assembliesFor
            (GuestFramework.PinnedPackOf KernelConfig.Default.UnixPlatform)
            GuestApplication.InMemory

    /// Everything about the simulated process except which of its schedules we
    /// are exploring. Naming it separately from `HostConfig` is what lets the
    /// seed-independent prefix of a sweep be computed without a seed in scope.
    let private guestConfig : GuestConfig = GuestConfig.Default dotnetRuntimes

    /// Extract the guest's exit code from a completed run. Fails the test
    /// loudly on any non-normal exit: FailFast / signal / unhandled exception
    /// under a race test would indicate either a corrupted interpreter state
    /// or a guest assumption the test was not designed to handle, and
    /// silently folding them into the observed set would muddle the legality
    /// claim.
    let private exitCodeOfOutcome (sourceName : string) (seed : uint64 option) (outcome : RunOutcome) : int =
        match outcome with
        | RunOutcome.NormalExit (terminalState, _, _)
        | RunOutcome.ProcessExit (terminalState, _, _) -> terminalState.LatchedExitCode
        | RunOutcome.Aborted (_, _, fatal, _) ->
            let m = fatal.Message |> Option.defaultValue "<no message>"
            failwith $"%s{sourceName} (seed=%A{seed}) aborted (%O{fatal.Code}): %s{m}"
        | RunOutcome.SignalTerminated (_, signal, _) ->
            failwith $"%s{sourceName} (seed=%A{seed}) was terminated by POSIX signal %O{signal}"
        | RunOutcome.GuestUnhandledException (finalState, _, exn, _) ->
            failwith
                $"%s{sourceName} (seed=%A{seed}) threw unhandled exception:\n%s{UnhandledExceptionReport.describe finalState exn}"

    /// Run `image` through the real .NET runtime once. Fails the test on
    /// unhandled exception. The host's threading and memory ordering pin
    /// the schedule, so this is not a coverage probe — it's a sanity that
    /// the spec we hand-derived for the race is at least non-empty under
    /// a real CLR.
    let private runRealRuntime (sourceName : string) (image : byte[]) : int =
        match RealRuntime.executeWithRealRuntime [||] image with
        | RealRuntimeResult.NormalExit exitCode -> exitCode
        | RealRuntimeResult.UnhandledException report ->
            failwith $"%s{sourceName} terminated with an unhandled exception under the real runtime:\n%s{report}"
        | RealRuntimeResult.Aborted (observed, report) ->
            failwith $"%s{sourceName} aborted (%O{observed}) under the real runtime:\n%s{report}"
        | RealRuntimeResult.SignalTerminated signal ->
            failwith $"%s{sourceName} was killed by %O{signal} under the real runtime"

    // Seed sweep used to characterise PCT coverage. The first 30 splitmix64
    // outputs already hit both interleavings of ReadWriteRace; running 64
    // gives a generous margin for future races whose rarer interleavings
    // might land deeper in the seed stream. Widening it is cheap: the seeds
    // share their prefix (see `sweepPctExitCodes`), so an extra seed costs
    // only the post-fork suffix of a run.
    let private pctSeedSweep : uint64 list = [ 0UL .. 63UL ]

    /// The snapshot at `image`'s first contended scheduling decision under `config`, from which
    /// each seed of a sweep resumes (see `sweepPctEndings`). `prefixLoggerFactory` must outlive
    /// every resume.
    let private firstFork
        (prefixLoggerFactory : Microsoft.Extensions.Logging.ILoggerFactory)
        (config : GuestConfig)
        (sourceName : string)
        (image : byte[])
        : Program.ForkSnapshot
        =
        use peImage = new MemoryStream (image)

        match Program.runToFirstFork prefixLoggerFactory (Some sourceName) peImage config with
        | Program.PrefixOutcome.ForkedAt snapshot -> snapshot
        | Program.PrefixOutcome.NeverForked (RunEnd.Ended _) ->
            failwith
                $"%s{sourceName} ran to completion without ever having two threads Runnable at the same tick, so every seed produces the same execution and the sweep characterises nothing."
        | Program.PrefixOutcome.NeverForked (RunEnd.Deadlocked (_, stuck)) ->
            failwith
                $"%s{sourceName} wedged before any scheduling choice arose; stuck threads: %s{GuestLocation.renderThreads stuck}"

    /// Sweep `pctSeedSweep` over one guest under `config`, and return how each seed's run
    /// ended: its exit code, or what it failed with.
    ///
    /// Everything up to the guest's first *contended* scheduling decision is
    /// forced — no policy has a choice there, so every seed executes it
    /// identically — so it is computed once under the randomness-free
    /// round-robin policy and each seed resumes from the snapshot.
    /// `Program.resumeFork` makes such a run bit-identical to the from-scratch
    /// `PctSeed = Some s` run it replaces, which `TestScheduleFork` pins
    /// directly for both guests swept here; the exact-coverage assertions below
    /// are a second, independent check, since they are sensitive to the whole
    /// seed-to-schedule mapping.
    ///
    /// A guest that never forks fails rather than answering the sweep in one
    /// run: these tests characterise the outcomes a *race* can produce, and a
    /// guest with no schedule space has no race left to characterise.
    let private sweepPctEndings
        (config : GuestConfig)
        (sourceName : string)
        (image : byte[])
        : (uint64 * Result<int, exn>) list
        =
        // Scoped to the whole sweep: `Program.resumeFork` documents that the
        // prefix's factory must outlive every resume, since the loaded
        // assemblies and `BaseClassTypes` were built against it. See
        // `TestConcurrencyBugs.demonstrate` for why that is a precondition kept
        // rather than a crash avoided.
        let _prefixMessages, prefixLoggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", sourceName ; "run_phase", "shared-prefix" ]

        use _prefixLoggerFactoryResource = prefixLoggerFactory

        let snapshot = firstFork prefixLoggerFactory config sourceName image

        pctSeedSweep
        |> List.map (fun seed ->
            let _messages, loggerFactory =
                LoggerFactory.makeTestWithProperties [ "source_file", sourceName ; "pct_seed", string seed ]

            use _loggerFactoryResource = loggerFactory
            let logger = loggerFactory.CreateLogger "TestRaces"

            let ending =
                try
                    Program.resumeFork loggerFactory (Some seed) snapshot
                    |> Program.pumpPrepared loggerFactory logger
                    |> ExpectRun.ended
                    |> exitCodeOfOutcome sourceName (Some seed)
                    |> Ok
                with e ->
                    Error e

            seed, ending
        )

    /// The exit codes `sweepPctEndings` observes under `guestConfig`, failing on any run that
    /// does not exit.
    let private sweepPctExitCodes (sourceName : string) (image : byte[]) : Set<int> =
        sweepPctEndings guestConfig sourceName image
        |> List.map (fun (_, ending) ->
            match ending with
            | Ok exitCode -> exitCode
            | Error e -> raise e
        )
        |> Set.ofList

    /// The complete set of legal exit codes for ReadWriteRace.cs:
    ///   * 0 — Main reads `x` before the worker's `x = 1` runs (the
    ///     interleaving round-robin never reaches, since the worker thread
    ///     starts running immediately upon `Thread.Start` and the read in
    ///     Main is several IL ops downstream of `Start`).
    ///   * 1 — Main reads `x` after the worker has written. The PawPrint
    ///     default round-robin schedule produces this outcome.
    /// Any other value (negative, > 1, etc.) is an interpreter bug: the
    /// shared int has no other reachable value across the program's
    /// happens-before graph.
    let private readWriteRaceLegalOutcomes : Set<int> = Set.ofList [ 0 ; 1 ]

    [<Test>]
    let ``ReadWriteRace under the real runtime produces a legal outcome`` () : unit =
        // Sanity oracle: the spec for legal outcomes is a hand-derived
        // ECMA-335 claim and could be wrong. A real CLR run won't enumerate
        // all interleavings (host memory model and JIT bias the schedule),
        // but if a real run produces a value *outside* the spec, the spec
        // is wrong, not the runtime — and we'd want a loud failure here
        // before trusting it as the oracle for the PCT-coverage test.
        let image = compileImage "ReadWriteRace.cs"
        let exitCode = runRealRuntime "ReadWriteRace.cs" image
        readWriteRaceLegalOutcomes |> Set.contains exitCode |> shouldEqual true

    [<Test>]
    let ``ReadWriteRace under PCT covers every legal outcome`` () : unit =
        // The headline schedule-fuzzing claim: PCT, swept across a fixed
        // seed range, must enumerate *exactly* the legal outcome set —
        // neither missing one (we'd lose a class of real-world bugs) nor
        // inventing one (we'd flag false positives as legal). Equality
        // instead of `⊇` so a future PCT regression that produces a value
        // outside `readWriteRaceLegalOutcomes` (e.g. an uninitialised int
        // due to a memory-model bug in the interpreter) is caught here
        // rather than passing silently.
        let image = compileImage "ReadWriteRace.cs"
        let observed = sweepPctExitCodes "ReadWriteRace.cs" image

        if observed <> readWriteRaceLegalOutcomes then
            let missing = Set.difference readWriteRaceLegalOutcomes observed
            let extra = Set.difference observed readWriteRaceLegalOutcomes

            failwith
                $"ReadWriteRace.cs PCT sweep over %d{List.length pctSeedSweep} seeds observed %A{Set.toList observed}; expected %A{Set.toList readWriteRaceLegalOutcomes}. Missing: %A{Set.toList missing}; Unexpected: %A{Set.toList extra}."

    [<Test>]
    let ``a pipe write that meets a caught SIGTERM and a closed reader ends cleanly under every PCT seed`` () : unit =
        // Under some schedules the writer finishes its write as the only thread that could make
        // a call, owing the SIGTERM's delivery, and the SIGPIPE the write raises must still be
        // screened.
        let sourceName = "PipeWriteMeetsSigtermAndClosedReader.cs"
        let image = compileImage sourceName
        runRealRuntime sourceName image |> shouldEqual 0
        sweepPctExitCodes sourceName image |> shouldEqual (Set.singleton 0)

    /// `AcceptMeetsSigterm.cs`: the connection and the SIGTERM both reach the sleeping accept
    /// before it finishes under some schedules.
    let private acceptMeetsSigterm : string = "AcceptMeetsSigterm.cs"

    [<Test>]
    let ``an accept that meets a caught SIGTERM and a connection is interrupted and restarted cleanly under every PCT seed on Darwin``
        ()
        : unit
        =
        // This needs a Darwin CoreLib, which outside the Nix devshell only a Darwin host has: a
        // Linux CoreLib's thread pool waits on a futex, which a Darwin kernel has not got.
        if HostPlatform.flavour () <> Some SimulatedUnixFlavour.Darwin then
            FrameworkUnderTest.requireFrameworkPackDirectory SimulatedUnixFlavour.Darwin
            |> ignore<string>

        // Under Darwin the signal beats the connection: the accept is interrupted, the handler
        // runs, and the accept restarts and takes the connection.
        let image = compileImage acceptMeetsSigterm
        runRealRuntime acceptMeetsSigterm image |> shouldEqual 0

        let darwin =
            { guestConfig with
                DotnetRuntimeDirs =
                    FrameworkUnderTest.assembliesFor
                        (GuestFramework.PinnedPackOf SimulatedUnixPlatform.macOsArm64)
                        GuestApplication.InMemory
                Kernel =
                    { guestConfig.Kernel with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    }
            }

        sweepPctEndings darwin acceptMeetsSigterm image
        |> List.map (fun (seed, ending) ->
            match ending with
            | Ok exitCode -> exitCode
            | Error e -> failwith $"%s{acceptMeetsSigterm} (seed=%d{seed}) failed: %s{e.Message}"
        )
        |> Set.ofList
        |> shouldEqual (Set.singleton 0)

    /// Whether the leader, parked in an accept before a step, finished it in that step owing a
    /// return to user mode: the accept took a connection with a signal still to deliver.
    let private finishedAcceptOwingReturn (before : IlMachineState) (after : IlMachineState) : bool =
        let leader = after.Kernel.Leader

        let parkedInAccept (state : IlMachineState) : bool =
            match UnixThreadState.parkedIn (EmulatedKernel.taskOf leader state.Kernel.Tasks) with
            | Some (ParkedSyscall.Accept _) -> true
            | Some _
            | None -> false

        parkedInAccept before
        && not (parkedInAccept after)
        && UnixSignal.owesReturn (after.Kernel.Caller leader) after.Kernel.System

    /// As `sweepPctEndings` but over `seeds`, stepping each seed's run so as to say, beside its exit
    /// code, whether `noticed before thread after` held of any step, which `thread` took from
    /// `before` to `after`.
    let private sweepPctNoticing
        (noticed : IlMachineState -> ThreadId -> IlMachineState -> bool)
        (seeds : uint64 list)
        (config : GuestConfig)
        (sourceName : string)
        (image : byte[])
        : (uint64 * int * bool) list
        =
        let _prefixMessages, prefixLoggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", sourceName ; "run_phase", "shared-prefix" ]

        use _prefixLoggerFactoryResource = prefixLoggerFactory

        let snapshot = firstFork prefixLoggerFactory config sourceName image

        seeds
        |> List.map (fun seed ->
            let _messages, loggerFactory =
                LoggerFactory.makeTestWithProperties [ "source_file", sourceName ; "pct_seed", string seed ]

            use _loggerFactoryResource = loggerFactory
            let logger = loggerFactory.CreateLogger "TestRaces"

            let rec loop (prepared : Program.PreparedProgram) (everNoticed : bool) : int * bool =
                match Program.stepPrepared loggerFactory logger prepared with
                | Program.ProgramStepOutcome.Completed outcome ->
                    exitCodeOfOutcome sourceName (Some seed) outcome, everNoticed
                | Program.ProgramStepOutcome.Deadlocked (_, stuck) ->
                    failwith
                        $"%s{sourceName} (seed=%d{seed}) deadlocked; stuck threads: %s{GuestLocation.renderThreads stuck}"
                | Program.ProgramStepOutcome.WorkerTerminated (next, thread)
                | Program.ProgramStepOutcome.InstructionStepped (next, thread, _, _) ->
                    loop next (everNoticed || noticed prepared.State thread next.State)

            let exitCode, everNoticed =
                loop (Program.resumeFork loggerFactory (Some seed) snapshot) false

            seed, exitCode, everNoticed
        )

    [<Test>]
    let ``an accept that meets a caught SIGTERM and a connection takes both cleanly under every PCT seed on Linux``
        ()
        : unit
        =
        // Under Linux the connection beats the signal: the accept takes the connection, which
        // `accept4` made with FD_CLOEXEC, and the thread takes the signal as the call returns.
        // Every schedule exits cleanly, and some schedule must finish the accept owing that
        // return, or this checks nothing.
        let image = compileImage acceptMeetsSigterm

        let runs =
            sweepPctNoticing
                (fun before _ after -> finishedAcceptOwingReturn before after)
                pctSeedSweep
                guestConfig
                acceptMeetsSigterm
                image

        for seed, exitCode, _ in runs do
            (seed, exitCode) |> shouldEqual (seed, 0)

        runs |> List.exists (fun (_, _, owed) -> owed) |> shouldEqual true

    /// Whether `thread`'s step from `before` was the multiplication by which CoreLib's
    /// `System.Threading.Backoff.Exponential` turns the address of its argument into a number.
    let private multipliedToBackOff (before : IlMachineState) (thread : ThreadId) : bool =
        let frame = before.ThreadState.[thread].MethodState

        match frame.ExecutingMethod.TryDeclaringType with
        | Some ty when
            ty.Namespace = "System.Threading"
            && ty.Name = "Backoff"
            && frame.ExecutingMethod.Name = "Exponential"
            ->
            match MethodBody.tryIl frame.ExecutingMethod.Body with
            | Some body ->
                match body.Instructions.TryAtOffset frame.IlOpIndex with
                | ValueSome (IlOp.Nullary NullaryIlOp.Mul) -> true
                | ValueSome _
                | ValueNone -> false
            | None -> false
        | Some _
        | None -> false

    /// Threads that contend for the BCL's own locks. A waiting thread spins before it parks only if
    /// the machine has another processor, on which the thread it waits for might be running, and on
    /// .NET 11 it backs off between tries. With one processor, the default, a thread backs off only
    /// when it loses the same compare-and-swap twice running.
    [<TestCase "ContendedMonitor.cs">]
    [<TestCase "ContendedThreadPool.cs">]
    let ``threads contending on several processors finish correctly`` (sourceName : string) : unit =
        let image = compileImage sourceName
        runRealRuntime sourceName image |> shouldEqual 0

        let config =
            { guestConfig with
                Kernel =
                    { guestConfig.Kernel with
                        ProcessorCount = 4
                    }
            }

        // Waiting threads spin for thousands of steps, so a seed costs far more here than in the other
        // sweeps.
        let seeds = List.take 4 pctSeedSweep

        let runs =
            sweepPctNoticing (fun before thread _ -> multipliedToBackOff before thread) seeds config sourceName image

        for seed, exitCode, _ in runs do
            (seed, exitCode) |> shouldEqual (seed, 0)

        let backedOff = runs |> List.exists (fun (_, _, multiplied) -> multiplied)

        match FrameworkUnderTest.runtime () with
        // Its CoreLib has no `Backoff`: it spins for a number of iterations that no address decides.
        | EmulatedRuntime.Net10 -> backedOff |> shouldEqual false
        // Some schedule must back off, or this checks nothing.
        | EmulatedRuntime.Net11 -> backedOff |> shouldEqual true

    /// The exit codes `sourceName` can give on `runtime`, which say who got a contended lock first, or
    /// whether anyone learned of a pulse; the guest's own comment gives their meanings.
    ///
    /// .NET 10's `Monitor` is native code, whose protocol PawPrint copies. .NET 11's is CoreLib's,
    /// which PawPrint interprets, so there these outcomes check the guests.
    let private lockOutcomes (runtime : EmulatedRuntime) (sourceName : string) : Set<int> =
        match sourceName, runtime with
        | "LockRetakenByItsOwner.cs", _
        | "PulsedThreadAgainstQueuedThread.cs", _ -> Set.ofList [ 1 ; 2 ]
        | "QueueForALock.cs", _ -> Set.singleton 0
        | "PulseAsAWaitTimesOut.cs", EmulatedRuntime.Net10 -> Set.ofList [ 0 ; 1 ]
        | "PulseAsAWaitTimesOut.cs", EmulatedRuntime.Net11 -> Set.singleton 0
        | other, _ -> failwith $"no outcomes are recorded for %s{other}"

    /// What `PulseAsAWaitTimesOut.cs` exits with when it ran too slowly to show anything, as it can only
    /// by a real clock.
    [<Literal>]
    let private TooSlowToTell : int = 3

    [<TestCase "LockRetakenByItsOwner.cs">]
    [<TestCase "PulsedThreadAgainstQueuedThread.cs">]
    [<TestCase "QueueForALock.cs">]
    [<TestCase "PulseAsAWaitTimesOut.cs">]
    let ``a contended lock passes to every thread it can pass to and no other`` (sourceName : string) : unit =
        let image = compileImage sourceName
        let runtime = FrameworkUnderTest.runtime ()
        let possible = lockOutcomes runtime sourceName

        match sourceName with
        // A real thread reports that it is asleep just before it joins the queue, so on a busy machine
        // the next thread can join ahead of it.
        | "QueueForALock.cs" -> ()
        | _ ->
            match runRealRuntime sourceName image with
            | TooSlowToTell -> ()
            // One run shows one outcome, so all this can show is that the outcome is expected.
            | exitCode -> possible |> Set.contains exitCode |> shouldEqual true

        let seeds =
            match runtime with
            | EmulatedRuntime.Net10 -> pctSeedSweep
            // Each outcome is common here, and a seed costs tens of thousands of steps.
            | EmulatedRuntime.Net11 -> List.take 16 pctSeedSweep

        sweepPctNoticing (fun _ _ _ -> false) seeds guestConfig sourceName image
        |> List.map (fun (_, exitCode, _) -> exitCode)
        |> Set.ofList
        |> shouldEqual possible

    /// Step `image` instruction by instruction under the given scheduler seed,
    /// returning the guest's exit code and how many steps reported
    /// `WhatWeDid.BlockedOnClassInit` — i.e. how many times a thread found a
    /// type's initialiser already in progress on a *different* thread.
    ///
    /// Drives `Program.stepPrepared` rather than `Program.run` purely for that
    /// count: the outcome of each step is otherwise invisible from the terminal
    /// state, and a contention test that cannot see whether it contended is not
    /// a test.
    let private runCountingClassInitBlocks (sourceName : string) (image : byte[]) (seed : uint64 option) : int * int =
        let _messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", sourceName ]

        use _loggerFactoryResource = loggerFactory
        use peImage = new MemoryStream (image)
        let logger = loggerFactory.CreateLogger "TestRaces"

        match
            Program.prepare
                loggerFactory
                (Some sourceName)
                peImage
                { HostConfig.Default dotnetRuntimes with
                    PctSeed = seed
                }
        with
        | Program.ProgramStartResult.Ready prepared ->
            let rec loop (prepared : Program.PreparedProgram) (blocked : int) : int * int =
                match Program.stepPrepared loggerFactory logger prepared with
                | Program.ProgramStepOutcome.Completed outcome -> exitCodeOfOutcome sourceName seed outcome, blocked
                | Program.ProgramStepOutcome.Deadlocked (_, stuck) ->
                    failwith
                        $"%s{sourceName} (seed=%A{seed}) deadlocked with threads stuck: %s{GuestLocation.renderThreads stuck}"
                | Program.ProgramStepOutcome.InstructionStepped (p, _, whatWeDid, _) ->
                    match whatWeDid with
                    | WhatWeDid.BlockedOnClassInit _ -> loop p (blocked + 1)
                    | _ -> loop p blocked
                | Program.ProgramStepOutcome.WorkerTerminated (p, _) -> loop p blocked

            loop prepared 0

    /// ECMA-335 II.10.5.3.2 leaves no latitude here, unlike ReadWriteRace: a
    /// thread that finds a type initialiser running on another thread blocks
    /// until it completes, so both threads necessarily observe the fully
    /// initialised static. The one legal exit code is 0; 1 or 2 would mean a
    /// thread read `SlowCctor.Value` while the `.cctor` was still counting.
    let private newobjCctorRaceLegalOutcomes : Set<int> = Set.ofList [ 0 ]

    [<Test>]
    let ``NewobjCctorRace under the real runtime produces a legal outcome`` () : unit =
        let image = compileImage "NewobjCctorRace.cs"
        let exitCode = runRealRuntime "NewobjCctorRace.cs" image
        newobjCctorRaceLegalOutcomes |> Set.contains exitCode |> shouldEqual true

    [<Test>]
    let ``NewobjCctorRace under PCT covers every legal outcome`` () : unit =
        // Unlike the ReadWriteRace sweep this is a single-element set, so the
        // equality is really "no seed ever sees a partially-initialised type".
        // The sweep is what makes that a claim about the blocking *and* the
        // resumption: a thread parked on the initialiser has to be woken and
        // has to re-execute its `newobj` correctly, under every interleaving
        // PCT reaches, not merely under the default round-robin.
        let image = compileImage "NewobjCctorRace.cs"
        let observed = sweepPctExitCodes "NewobjCctorRace.cs" image

        if observed <> newobjCctorRaceLegalOutcomes then
            let missing = Set.difference newobjCctorRaceLegalOutcomes observed
            let extra = Set.difference observed newobjCctorRaceLegalOutcomes

            failwith
                $"NewobjCctorRace.cs PCT sweep over %d{List.length pctSeedSweep} seeds observed %A{Set.toList observed}; expected %A{Set.toList newobjCctorRaceLegalOutcomes}. Missing: %A{Set.toList missing}; Unexpected: %A{Set.toList extra}."

    [<Test>]
    let ``NewobjCctorRace really does contend on the type initialiser`` () : unit =
        // Guards the tests above against silently ceasing to test anything.
        // Every assertion they make is also satisfied by a schedule in which
        // the two `newobj`s never overlap — the losing thread would simply
        // find the type already initialised and sail through. If a future
        // scheduler change, or a change to the cctor's cost, stops the threads
        // overlapping, this fails and says so, rather than leaving a
        // contention test that contends with nothing.
        let image = compileImage "NewobjCctorRace.cs"
        let exitCode, blocked = runCountingClassInitBlocks "NewobjCctorRace.cs" image None

        exitCode |> shouldEqual 0

        if blocked = 0 then
            failwith
                "NewobjCctorRace.cs ran to completion under the default schedule without either thread ever blocking on the other's type initialiser, so it no longer exercises the contended `newobj` path. Lengthen SlowCctor's initialiser, or pick a seed that interleaves the two `newobj`s."

    /// ECMA-335 II.10.5.3.3 step 2.2.2: when each of two threads holds a type initialiser the
    /// other needs, the second to arrive proceeds and sees a partially-initialised type rather
    /// than blocking. The guest asserts only what holds whichever thread that is, so the one
    /// legal exit code is 0; anything else means a `.cctor` ran twice, a value was left
    /// uninitialised, or both threads saw the other's partial state. A deadlock is not an exit
    /// code at all and fails the sweep on its own.
    let private cyclicCctorAcrossThreadsLegalOutcomes : Set<int> = Set.ofList [ 0 ]

    [<Test>]
    let ``CyclicCctorAcrossThreads under the real runtime produces a legal outcome`` () : unit =
        let image = compileImage "CyclicCctorAcrossThreads.cs"
        let exitCode = runRealRuntime "CyclicCctorAcrossThreads.cs" image

        cyclicCctorAcrossThreadsLegalOutcomes
        |> Set.contains exitCode
        |> shouldEqual true

    [<Test>]
    let ``CyclicCctorAcrossThreads under PCT covers every legal outcome`` () : unit =
        // The sweep is what turns "does not deadlock under round-robin" into "does not deadlock
        // under any interleaving PCT reaches": which thread closes the wait cycle, and whether
        // the other was speculatively woken in between, both depend on the schedule.
        let image = compileImage "CyclicCctorAcrossThreads.cs"
        let observed = sweepPctExitCodes "CyclicCctorAcrossThreads.cs" image

        if observed <> cyclicCctorAcrossThreadsLegalOutcomes then
            let missing = Set.difference cyclicCctorAcrossThreadsLegalOutcomes observed
            let extra = Set.difference observed cyclicCctorAcrossThreadsLegalOutcomes

            failwith
                $"CyclicCctorAcrossThreads.cs PCT sweep over %d{List.length pctSeedSweep} seeds observed %A{Set.toList observed}; expected %A{Set.toList cyclicCctorAcrossThreadsLegalOutcomes}. Missing: %A{Set.toList missing}; Unexpected: %A{Set.toList extra}."

    [<Test>]
    let ``CyclicCctorAcrossThreads really does close a wait cycle`` () : unit =
        // Each thread's `.cctor` touches the other type only from inside its own initialiser,
        // so a thread that blocks does so while holding its own type's lock, and the holder it
        // blocks on can finish only by reaching the blocked thread's type in turn. A run that
        // both blocked at least once and terminated therefore went through the cycle rule; one
        // that never blocked would pass the tests above while exercising nothing.
        let image = compileImage "CyclicCctorAcrossThreads.cs"

        let exitCode, blocked =
            runCountingClassInitBlocks "CyclicCctorAcrossThreads.cs" image None

        exitCode |> shouldEqual 0

        if blocked = 0 then
            failwith
                "CyclicCctorAcrossThreads.cs ran to completion under the default schedule without either thread ever blocking on the other's type initialiser, so the wait cycle never formed. Lengthen the initialisers' counting loops, or pick a seed that interleaves them."
