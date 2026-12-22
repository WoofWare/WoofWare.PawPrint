namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open Microsoft.Extensions.Logging
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// A guest's deadlock is something its run returns: a host sweeping thread schedules looks for one
/// by matching on the run's end.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestDeadlock =

    /// Writes one byte to standard output, and then two threads take two locks in opposite orders.
    /// Each waits until the other holds its first lock before it asks for its second, so every
    /// schedule deadlocks.
    let private crossedLocks : string =
        """
using System;
using System.Runtime.InteropServices;
using System.Threading;

static class Program
{
    [DllImport("libSystem.Native", EntryPoint = "SystemNative_Write")]
    static extern unsafe int SystemNative_Write(IntPtr fd, byte* buffer, int bufferSize);

    static readonly object First = new object();
    static readonly object Second = new object();
    static readonly ManualResetEvent FirstHeld = new ManualResetEvent(false);
    static readonly ManualResetEvent SecondHeld = new ManualResetEvent(false);

    static void FirstThenSecond()
    {
        Monitor.Enter(First);
        FirstHeld.Set();
        SecondHeld.WaitOne();
        Monitor.Enter(Second); // WANTS SECOND
    }

    static void SecondThenFirst()
    {
        Monitor.Enter(Second);
        SecondHeld.Set();
        FirstHeld.WaitOne();
        Monitor.Enter(First); // WANTS FIRST
    }

    static unsafe int Main()
    {
        byte output = 42;
        SystemNative_Write((IntPtr)1, &output, 1);

        Thread one = new Thread(FirstThenSecond);
        Thread two = new Thread(SecondThenFirst);
        one.Start();
        two.Start();
        one.Join(); // JOINS
        two.Join();
        return 7;
    }
}
"""

    /// `Main` waits on a lock with a timeout while the worker takes the lock and sleeps for ever, so
    /// the timeout leaves `Main` waiting for a lock that is never let go. On .NET 10 the timeout is
    /// still to come when the last thread blocks, and expires as the driver looks for a thread to
    /// run.
    let private expiredWait : string =
        """
using System.Threading;

static class Program
{
    static readonly object Gate = new object();

    static void Worker()
    {
        lock (Gate)
        {
            Thread.Sleep(Timeout.Infinite);
        }
    }

    static int Main()
    {
        lock (Gate)
        {
            new Thread(Worker).Start();
            Monitor.Wait(Gate, 100000);
        }
        return 0;
    }
}
"""

    let private guestConfig : GuestConfig =
        GuestConfig.Default (
            FrameworkUnderTest.assembliesFor
                (GuestFramework.PinnedPackOf KernelConfig.Default.UnixPlatform)
                GuestApplication.InMemory
        )

    let private run (name : string) (source : string) (pctSeed : uint64 option) : RunEnd =
        let _messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", name ]

        use _loggerFactoryResource = loggerFactory
        use peImage = new MemoryStream (Roslyn.compileWithSymbols [ source ])

        Program.run
            loggerFactory
            (Some name)
            peImage
            {
                Guest = guestConfig
                PctSeed = pctSeed
            }

    let private stdoutOf (state : IlMachineState) : byte list =
        OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput state.Kernel.OutputLog
        |> Seq.toList

    /// What holds of every deadlock a run returns, whatever the guest.
    let private checkDeadlock (state : IlMachineState) (stuck : GuestThreadLocation list) : unit =
        // The account is of the state it comes with.
        stuck |> shouldEqual (GuestLocation.ofState state)
        stuck |> shouldNotEqual []

        // Nothing in that state can go on, now or once some time has passed.
        Scheduler.hasAnyRunnable state |> shouldEqual false
        RunningProgram.pendingDeadlines state |> shouldEqual []
        RunningProgram.syscallDeadlines state.Kernel.System |> shouldEqual []

        // The process has not ended.
        UnixSystem.processIds state.Kernel.System
        |> shouldEqual (Set.singleton state.Kernel.ProcessId)

    /// The line of the guest's own source `thread` is stuck at, or called into the framework from.
    let private guestLine (thread : GuestThreadLocation) : int =
        match thread.Position with
        | GuestThreadPosition.AtSource (_, source)
        | GuestThreadPosition.CalledFrom (_, _, _, source) -> source.StartLine
        | GuestThreadPosition.NoFrame
        | GuestThreadPosition.Unattributed _ ->
            failwith $"no line of the guest's source for %s{GuestLocation.renderThread thread}"

    /// The number, counted from 1, of the one line of `source` holding `marker`.
    let private lineOf (marker : string) (source : string) : int =
        source.Split '\n'
        |> Array.indexed
        |> Array.filter (fun (_, line) -> line.Contains marker)
        |> Array.exactlyOne
        |> fun (index, _) -> index + 1

    [<Test>]
    let ``Program.run returns a deadlock, with where each thread is stuck and what the guest wrote`` () : unit =
        for pctSeed in [ None ; Some 0UL ; Some 1UL ; Some 2UL ] do
            let state, stuck =
                run "CrossedLocks.cs" crossedLocks pctSeed |> ExpectRun.deadlocked

            checkDeadlock state stuck
            stdoutOf state |> shouldEqual [ 42uy ]

            // `Main` is the thread the process began with, and the workers are the other two.
            match stuck |> List.sortBy _.Thread |> List.map guestLine with
            | main :: workers ->
                main |> shouldEqual (lineOf "// JOINS" crossedLocks)

                workers
                |> List.sort
                |> shouldEqual [ lineOf "// WANTS SECOND" crossedLocks ; lineOf "// WANTS FIRST" crossedLocks ]
            | [] -> failwith "unreachable: checkDeadlock found a stuck thread"

    /// The state returned is the one looking for a thread to run left, not the one the last
    /// instruction did.
    [<Test>]
    let ``a deadlock is returned with every timeout expired`` () : unit =
        run "ExpiredWait.cs" expiredWait None |> ExpectRun.deadlocked ||> checkDeadlock

    /// What two runs of one guest are compared by, since a whole machine is neither comparable nor
    /// printable.
    type private Finish =
        {
            /// The exit code, or where the threads were stuck.
            Ending : Result<int, GuestThreadLocation list>
            Statuses : Map<ThreadId, ThreadStatus>
            StepCounter : int64
            ClockTicks : int64
        }

    let private finish (runEnd : RunEnd) : Finish =
        let state = RunEnd.state runEnd

        {
            Ending =
                match runEnd with
                | RunEnd.Ended (RunOutcome.NormalExit (state, _, _)) -> Ok state.LatchedExitCode
                | RunEnd.Ended outcome ->
                    failwith $"expected Main to return, but the process ended: %O{RunOutcome.termination outcome}"
                | RunEnd.Deadlocked (_, stuck) -> Error stuck
            Statuses = state.ThreadState |> Map.map (fun _ thread -> thread.Status)
            StepCounter = state.Kernel.StepCounter
            ClockTicks = state.Kernel.VirtualClockTicks
        }

    /// `Program.pumpPrepared`, written from its description: step until a step says how the run
    /// finished.
    let rec private stepToTheEnd
        (loggerFactory : ILoggerFactory)
        (logger : ILogger)
        (prepared : Program.PreparedProgram)
        : RunEnd
        =
        match Program.stepPrepared loggerFactory logger prepared with
        | Program.ProgramStepOutcome.InstructionStepped (next, _, _, _)
        | Program.ProgramStepOutcome.WorkerTerminated (next, _) -> stepToTheEnd loggerFactory logger next
        | Program.ProgramStepOutcome.Completed outcome -> RunEnd.Ended outcome
        | Program.ProgramStepOutcome.Deadlocked (final, stuck) -> RunEnd.Deadlocked (final.State, stuck)

    [<Test>]
    let ``every seed's run returns what stepping it by hand finds`` () : unit =
        // Two locks taken in opposite orders with nothing to make the threads collide, so which
        // seeds deadlock is up to the schedule.
        let name = "InvertedMonitorDeadlock.cs"

        let _messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", name ]

        use _loggerFactoryResource = loggerFactory
        let logger = loggerFactory.CreateLogger "TestDeadlock"

        use peImage =
            new MemoryStream (Roslyn.compile [ Assembly.getEmbeddedResourceAsString name typeof<RunResult>.Assembly ])

        let snapshot =
            match Program.runToFirstFork loggerFactory (Some name) peImage guestConfig with
            | Program.PrefixOutcome.ForkedAt snapshot -> snapshot
            | Program.PrefixOutcome.NeverForked _ -> failwith $"%s{name} finished before any scheduling choice"

        let endings =
            [ 0UL .. 199UL ]
            |> List.map (fun seed ->
                let prepared = Program.resumeFork loggerFactory (Some seed) snapshot
                let returned = Program.pumpPrepared loggerFactory logger prepared

                finish returned
                |> shouldEqual (finish (stepToTheEnd loggerFactory logger prepared))

                match returned with
                | RunEnd.Deadlocked (state, stuck) ->
                    checkDeadlock state stuck
                    "deadlocked"
                | RunEnd.Ended outcome ->
                    (RunOutcome.state outcome).LatchedExitCode |> shouldEqual 0
                    "ended"
            )

        // Both kinds of end came up, so neither half of the comparison is empty.
        endings |> List.distinct |> List.sort |> shouldEqual [ "deadlocked" ; "ended" ]

    /// `driver` with its program's entry thread asleep for ever, wherever it was.
    let private wedged (driver : MultiProgram) : MultiProgram =
        let program = driver.Current

        let threads =
            program.State.ThreadState
            |> Map.change
                program.EntryThread
                (Option.map (fun thread ->
                    { thread with
                        Status = ThreadStatus.BlockedOnSleep None
                    }
                ))

        driver
        |> MultiProgram.withCurrent
            { program with
                State =
                    { program.State with
                        ThreadState = threads
                    }
            }

    /// Startup runs none of the guest's code, so a deadlock there says nothing about the guest, and
    /// a host sweeping schedules must not count it as the guest's.
    [<Test>]
    let ``a program stuck while it starts up fails the run, where the same thread stuck in Main is returned``
        ()
        : unit
        =
        let _messages, loggerFactory = LoggerFactory.makeTest ()
        use _loggerFactoryResource = loggerFactory
        let logger = loggerFactory.CreateLogger "TestDeadlock"

        let machineConfig, processConfig = KernelConfig.split KernelConfig.Default

        let rec toNextPhase (driver : MultiProgram) : MultiProgram =
            match MultiProgram.step loggerFactory logger driver with
            | MultiStepOutcome.Stepped (next, _, ProgramEvent.PhaseAdvanced) -> next
            | MultiStepOutcome.Stepped (next, _, _) -> toNextPhase next
            | MultiStepOutcome.Finished _
            | MultiStepOutcome.Deadlocked _ -> failwith "the program finished while starting up"

        let seedingAppContext =
            MultiProgram.start
                loggerFactory
                machineConfig
                [
                    {
                        Image = new MemoryStream (Roslyn.compile [ crossedLocks ])
                        OriginalPath = Some "CrossedLocks.cs"
                        DotnetRuntimeDirs = guestConfig.DotnetRuntimeDirs
                        Process = processConfig
                        Argv = []
                        AssemblyPath = None
                        AppContext = AppContextProperties.empty
                        PctSeed = None
                    }
                ]

        let installingCommandLine = toNextPhase seedingAppContext
        let inMain = toNextPhase installingCommandLine

        for driver, call in
            [
                seedingAppContext, "Seeding AppContext"
                installingCommandLine, "Installing the guest's command line"
            ] do
            let exn =
                Assert.Throws<GuestFailureException> (fun () ->
                    MultiProgram.step loggerFactory logger (wedged driver)
                    |> ignore<MultiStepOutcome>
                )

            exn.Message |> shouldContainText $"%s{call} deadlocked"

        match MultiProgram.step loggerFactory logger (wedged inMain) with
        | MultiStepOutcome.Deadlocked (_, [ _, state, stuck ]) -> checkDeadlock state stuck
        | MultiStepOutcome.Deadlocked (_, stuck) ->
            failwith $"expected one stuck program, got:\n%s{ExpectRun.describeStuck stuck}"
        | MultiStepOutcome.Finished _
        | MultiStepOutcome.Stepped _ -> failwith "expected the program to be stuck in Main"
