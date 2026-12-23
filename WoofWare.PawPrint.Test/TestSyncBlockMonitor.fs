namespace WoofWare.PawPrint.Test

open System.Collections.Immutable
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// `SyncBlockMonitor`, the state machine behind .NET 10's `Monitor`. The property that matters holds
/// it against `AwareLockModel`, CoreCLR's own lock transliterated, on random schedules.
///
/// No thread here has a frame: the state machine must not reach for one, and a transition that did
/// would fail. What a sleeping call keeps in its frame, these tests keep for it.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestSyncBlockMonitor =

    let private corelib : DumpedAssembly =
        let corelibPath = HostImage.coreLibPath
        let _, loggerFactory = LoggerFactory.makeTest ()
        Assembly.readFile loggerFactory corelibPath

    let private baseState : Lazy<IlMachineState> =
        lazy
            (let _, loggerFactory = LoggerFactory.makeTest ()
             IlMachineState.initial loggerFactory ImmutableArray.Empty HostImage.nativeRuntime corelib)

    let private withThreads (threads : ThreadId list) (state : IlMachineState) : IlMachineState =
        { state with
            ThreadState =
                threads
                |> List.map (fun tid -> tid, FramelessThread.ofStatus ThreadStatus.Runnable)
                |> Map.ofList
        }

    let private statusOf (thread : ThreadId) (state : IlMachineState) : ThreadStatus = state.ThreadState.[thread].Status

    let private syncBlockOf (addr : ManagedHeapAddress) (state : IlMachineState) : SyncBlock =
        IlMachineState.getSyncBlock addr state

    /// Allocate a placeholder non-array heap object whose `Contents` and
    /// `ConcreteType` are never touched by `SyncBlockMonitor`. We construct
    /// them as `Unchecked.defaultof<_>` because spinning up a real
    /// `CliValueType` requires `BaseClassTypes` plumbing that is irrelevant
    /// to the transitions under test. If a future SyncBlockMonitor change
    /// starts reading either field, those tests will fail loudly with an
    /// NRE rather than silently masking a bug.
    let private allocateHeapObject (state : IlMachineState) : ManagedHeapAddress * IlMachineState =
        let stub : AllocatedNonArrayObject =
            {
                Contents = Unchecked.defaultof<CliValueType>
                ConcreteType = ConcreteTypeHandle.Concrete 0
            }

        let addr, heap = state.ManagedHeap |> ManagedHeap.allocateNonArray stub

        let state =
            { state with
                ManagedHeap = heap
            }

        addr, state

    /// The array counterpart of `allocateHeapObject`. Arrays carry an object header
    /// just like any other heap object, so every `SyncBlockMonitor` transition must
    /// behave identically whichever kind of address it is handed; the tests below
    /// exercise both.
    let private allocateHeapArray (state : IlMachineState) : ManagedHeapAddress * IlMachineState =
        let stub : AllocatedArray =
            {
                Shape =
                    {
                        ConcreteType = ConcreteTypeHandle.OneDimArrayZero (ConcreteTypeHandle.Concrete 0)
                        Length = 0
                        Lengths = ImmutableArray.Create 0
                        ElementStride = sizeof<int32>
                        ElementZero = CliType.Numeric (CliNumericType.Int32 0)
                    }
                Elements = PersistentVector.empty
            }

        let addr, heap = state.ManagedHeap |> ManagedHeap.allocateArray stub

        let state =
            { state with
                ManagedHeap = heap
            }

        addr, state

    // -------------------------------------------------------------------
    // Driving the state machine as threads would
    // -------------------------------------------------------------------

    /// One thing that happens to a monitor. Threads are numbered from 1, as CoreCLR's are.
    [<RequireQualifiedAccess>]
    type private Op =
        /// The fast path of `Monitor.Enter`, or of `TryEnter` with a timeout in milliseconds, which does
        /// not wait.
        | FastPath of thread : int * timeoutMs : int option
        /// What either does when that has failed.
        | Enter of thread : int * timeoutMs : int option
        | Exit of thread : int
        | Wait of thread : int * timeoutMs : int option
        | Pulse of thread : int
        | PulseAll of thread : int
        /// The scheduler runs a thread that has been woken.
        | Run of thread : int
        /// Time passes.
        | Tick of ticks : int64

    /// What managed code sees of an operation.
    [<RequireQualifiedAccess>]
    type private Answer =
        /// The call returned this.
        | Returned of bool
        /// The call threw `SynchronizationLockException`, because its thread does not hold the monitor.
        | Threw
        /// Nothing: the call put its thread to sleep, or has nothing to return, or there was no call.
        | Nothing

    /// The machine under test, with what each sleeping thread's native frame keeps.
    type private Subject =
        {
            State : IlMachineState
            Sleeps : Map<int, MonitorSleep>
        }

    /// A machine of `processors` processors, with one object from `allocate`, and `threads` threads that
    /// have nothing to do with it yet.
    let private subjectOn
        (processors : int)
        (threads : int)
        (allocate : IlMachineState -> ManagedHeapAddress * IlMachineState)
        : ManagedHeapAddress * Subject
        =
        let kernel =
            KernelConfig.toKernel
                { KernelConfig.Default with
                    ProcessorCount = processors
                }

        let addr, state =
            (baseState.Force ()).MapKernel (fun _ -> kernel)
            |> withThreads (List.init threads (fun i -> ThreadId (i + 1)))
            |> allocate

        addr,
        {
            State = state
            Sleeps = Map.empty
        }

    let private subject = subjectOn 1

    /// Do `op`, which makes a call or carries one on, or lets time pass.
    let private apply (addr : ManagedHeapAddress) (op : Op) (subject : Subject) : Subject * Answer =
        let progress (thread : int) (progress : SyncBlockMonitor.Progress) : Subject * Answer =
            match progress with
            | SyncBlockMonitor.Progress.Returns (result, state) ->
                {
                    State = state
                    Sleeps = subject.Sleeps |> Map.remove thread
                },
                Answer.Returned result
            | SyncBlockMonitor.Progress.Sleeps (sleep, state) ->
                {
                    State = state
                    Sleeps = subject.Sleeps |> Map.add thread sleep
                },
                Answer.Nothing

        let withState (state : IlMachineState) : Subject =
            { subject with
                State = state
            }

        // A call which returns nothing, and leaves no state if it throws.
        let returnsNothing (state : IlMachineState option) : Subject * Answer =
            match state with
            | Some state -> withState state, Answer.Nothing
            | None -> subject, Answer.Threw

        match op with
        | Op.FastPath (thread, timeoutMs) ->
            let entered, state =
                SyncBlockMonitor.enterFastPath (ThreadId thread) addr timeoutMs subject.State

            withState state, Answer.Returned entered
        | Op.Enter (thread, timeoutMs) ->
            SyncBlockMonitor.enter (ThreadId thread) addr timeoutMs subject.State
            |> progress thread
        | Op.Wait (thread, timeoutMs) ->
            match SyncBlockMonitor.wait (ThreadId thread) addr timeoutMs subject.State with
            | Some begun -> progress thread begun
            | None -> subject, Answer.Threw
        | Op.Run thread ->
            SyncBlockMonitor.resume (ThreadId thread) addr subject.Sleeps.[thread] subject.State
            |> progress thread
        | Op.Exit thread -> SyncBlockMonitor.exit (ThreadId thread) addr subject.State |> returnsNothing
        | Op.Pulse thread -> SyncBlockMonitor.pulse (ThreadId thread) addr subject.State |> returnsNothing
        | Op.PulseAll thread -> SyncBlockMonitor.pulseAll (ThreadId thread) addr subject.State |> returnsNothing
        | Op.Tick ticks ->
            let now = subject.State.Kernel.VirtualClockTicks + ticks

            subject.State.MapKernel (EmulatedKernel.withVirtualClockTicks now)
            |> RunningProgram.fireExpiredDeadlines now
            |> withState,
            Answer.Nothing

    /// Do each of `ops` in turn on a new object's monitor.
    let private run (threads : int) (ops : Op list) : SyncBlock * Answer list =
        let addr, subject = subject threads allocateHeapObject

        let answers, subject =
            (subject, ops)
            ||> List.mapFold (fun subject op ->
                let subject, answer = apply addr op subject
                answer, subject
            )

        syncBlockOf addr subject.State, answers

    /// The calls that throw if `thread` does not hold the monitor.
    let private callsForTheHolder (thread : int) : Op list =
        [
            Op.Exit thread
            Op.Wait (thread, None)
            Op.Wait (thread, Some 0)
            Op.Pulse thread
            Op.PulseAll thread
        ]

    let private heldBy (thread : int) (depth : int) : SyncBlockLock =
        SyncBlockLock.Held
            {
                LockingThread = ThreadId thread
                ReentrancyCount = depth
            }

    // -------------------------------------------------------------------
    // Against CoreCLR's own lock
    // -------------------------------------------------------------------

    /// Everything of a monitor on which what a guest sees next can depend.
    type private View =
        {
            Holder : (int * int) option
            /// Whether nobody but a queued thread may take the monitor next.
            Reserved : bool
            /// The threads asleep until a release, in the order in which releases wake them.
            Queued : int list
            /// The threads pulses can reach, in order.
            Waiting : int list
            /// The threads which have been woken and have yet to run, with whether their timeouts
            /// woke them.
            Woken : Map<int, bool>
            StarvedSinceMs : uint32 option
            Statuses : Map<int, ThreadStatus>
        }

    let private viewOfSubject (addr : ManagedHeapAddress) (subject : Subject) : View =
        let block = syncBlockOf addr subject.State
        let number (ThreadId thread) : int = thread

        {
            Holder =
                match block.Lock with
                | SyncBlockLock.Held held -> Some (number held.LockingThread, held.ReentrancyCount)
                | SyncBlockLock.Free -> None
            Reserved =
                match block.Starvation with
                | Some starvation -> starvation.MonitorReserved
                | None -> false
            Queued = block.AcquireQueue |> List.map number
            Waiting = block.WaitQueue |> List.map number
            Woken =
                block.Woken
                |> Map.toList
                |> List.map (fun (thread, reason) -> number thread, (reason = MonitorWake.TimedOut))
                |> Map.ofList
            StarvedSinceMs = block.Starvation |> Option.map _.SinceMs
            Statuses =
                subject.State.ThreadState
                |> Map.toList
                |> List.map (fun (thread, threadState) -> number thread, threadState.Status)
                |> Map.ofList
        }

    let private viewOfModel (addr : ManagedHeapAddress) (model : AwareLockModel.State) : View =
        {
            Holder =
                if AwareLockModel.IsLocked model then
                    Some (model.m_HoldingThreadId, model.m_Recursion)
                else
                    None
            Reserved = AwareLockModel.ShouldNotPreemptWaiters model
            Queued = model.SemEventWaiters
            Waiting = model.m_Link
            Woken = model.Ended |> Map.map (fun _ result -> result = AwareLockModel.WAIT_TIMEOUT)
            StarvedSinceMs =
                if AwareLockModel.HasAnyWaiters model then
                    Some model.m_waiterStarvationStartTimeMs
                else
                    None
            Statuses =
                model.Frames
                |> Map.map (fun thread frame ->
                    let deadline = model.Timers |> Map.tryFind thread

                    match frame with
                    | _ when model.Ended |> Map.containsKey thread -> ThreadStatus.Runnable
                    | AwareLockModel.Frame.Managed -> ThreadStatus.Runnable
                    | AwareLockModel.Frame.SemEventWait _ -> ThreadStatus.BlockedOnSyncBlockAcquire (addr, deadline)
                    | AwareLockModel.Frame.EventWait _ -> ThreadStatus.BlockedOnSyncBlockWait (addr, deadline)
                )
        }

    let private applyToModel (op : Op) (model : AwareLockModel.State) : AwareLockModel.State * Answer =
        let answer (model : AwareLockModel.State, returned : bool option) : AwareLockModel.State * Answer =
            match returned with
            | Some result -> model, Answer.Returned result
            | None -> model, Answer.Nothing

        match op with
        | Op.FastPath (thread, timeoutMs) -> AwareLockModel.Monitor_TryEnter_FastPath thread timeoutMs model |> answer
        | Op.Enter (thread, timeoutMs) -> AwareLockModel.Enter thread timeoutMs model |> answer
        | Op.Wait (thread, timeoutMs) -> AwareLockModel.Wait thread timeoutMs model |> answer
        | Op.Run thread -> AwareLockModel.Run thread model |> answer
        | Op.Exit thread ->
            match AwareLockModel.Leave thread model with
            | model, true -> model, Answer.Nothing
            // `Monitor_Exit_Slowpath` then throws.
            | model, false -> model, Answer.Threw
        | Op.Pulse _ -> AwareLockModel.Pulse model, Answer.Nothing
        | Op.PulseAll _ -> AwareLockModel.PulseAll model, Answer.Nothing
        | Op.Tick ticks -> AwareLockModel.Tick ticks model, Answer.Nothing

    /// How often a schedule does each kind of thing, relative to the others.
    type private Weights =
        {
            FastPath : int
            Enter : int
            TryEnter : int
            TimedEnter : int
            Exit : int
            Wait : int
            TimedWait : int
            Pulse : int
            PulseAll : int
            Run : int
            Tick : int
        }

    type private Schedule =
        {
            Processors : int
            Threads : int
            Weights : Weights
            /// The timeouts to choose from, in milliseconds.
            Timeouts : int list
            /// The steps in which time passes, in ticks.
            Ticks : int64 list
            /// How long the machine has been up when the schedule begins, in ticks.
            StartTicks : int64
            /// What happens first.
            Opening : Op list
            /// What happens then, each as an index into whatever can happen next.
            Choices : (int * int) list
        }

    /// Thread 2 asks for the monitor with a timeout, and thread 1 keeps getting it first. Few other
    /// schedules make a thread lose the monitor so often that its `TryEnter` gives up early.
    let private genLosingStreak : Gen<Op list> =
        gen {
            let! timeoutMs = Gen.choose (1, 4)
            let! losses = Gen.choose (1, timeoutMs)
            let! between = Gen.elements [ 0L ; 900L ; 10_000L ; 15_000L ]

            return
                [
                    yield Op.Enter (1, None)
                    yield Op.Enter (2, Some timeoutMs)

                    for _ in 1..losses do
                        yield Op.Exit 1
                        yield Op.Enter (1, None)
                        yield Op.Run 2

                    yield Op.Tick between
                ]
        }

    /// Thread 2 queues for a monitor which thread 1 keeps, perhaps having let go of it for an instant and
    /// so woken thread 2, until the queue has starved or nearly has. Then thread 3 asks for it. Few
    /// other schedules have a thread about to wait for a monitor whose queue has starved.
    let private genStarvedQueue : Gen<Op list> =
        gen {
            let! letGo = Gen.frequency [ 1, Gen.constant false ; 2, Gen.constant true ]
            let! starved = Gen.elements [ 990_000L ; 1_000_000L ; 1_000_000L ; 1_200_000L ]
            let! timeoutMs = Gen.elements [ None ; Some 0 ; Some 1 ; Some 20 ]

            return
                [
                    yield Op.Enter (1, None)
                    yield Op.Enter (2, None)

                    if letGo then
                        yield Op.Exit 1
                        yield Op.Enter (1, None)

                    yield Op.Tick starved
                    yield Op.FastPath (3, timeoutMs)
                    yield Op.Exit 1
                ]
        }

    let private genSchedule : Gen<Schedule> =
        gen {
            // CoreCLR's lock only asks whether there is more than one.
            let! processors = Gen.elements [ 1 ; 2 ]
            let! threads = Gen.choose (2, 5)
            let sometimes = Gen.frequency [ 1, Gen.constant 0 ; 3, Gen.choose (1, 10) ]
            let always = Gen.choose (2, 12)
            let! fastPath = sometimes
            let! enter = always
            let! tryEnter = sometimes
            let! timedEnter = sometimes
            let! exit = always
            let! wait = sometimes
            let! timedWait = sometimes
            let! pulse = sometimes
            let! pulseAll = sometimes
            let! run = always
            // Time can always pass, so that something can happen when every thread is asleep.
            let! tick = Gen.choose (1, 10)

            // Time that passes in steps far shorter than the timeouts, or of about their length.
            let! ticks, timeouts =
                Gen.elements
                    [
                        [ 0L ; 1L ; 900L ; 9_999L ; 10_000L ; 10_001L ], [ 1 ; 2 ; 3 ; 5 ]
                        [ 0L ; 10_000L ; 40_000L ; 200_000L ; 600_000L ], [ 1 ; 5 ; 20 ; 50 ; 90 ]
                        [ 0L ; 400_000L ; 990_000L ; 999_999L ; 1_000_000L ; 1_500_000L ], [ 1 ; 40 ; 100 ; 250 ]
                    ]

            // CoreCLR times the queue by a 32-bit count of milliseconds in which 0 means that there is
            // no time, so begin some schedules when the count is 0, and some just before it wraps round to
            // that, which it then does while the queue of `genStarvedQueue` waits.
            let! startTicks =
                Gen.frequency
                    [
                        2, Gen.choose (0, 5_000_000) |> Gen.map int64<int>
                        1, Gen.choose (0, 9_999) |> Gen.map int64<int>
                        2,
                        Gen.choose (-1_200_000, 9_999)
                        |> Gen.map (fun offset -> 0x1_0000_0000L * 10_000L + int64<int> offset)
                    ]

            let! opening =
                Gen.frequency
                    [
                        3, Gen.constant []
                        1, genLosingStreak
                        // It needs a third thread.
                        (if threads > 2 then 3 else 0), genStarvedQueue
                    ]

            let! length = Gen.choose (1, 120)
            let! choices = Gen.listOfLength length (Gen.zip (Gen.choose (0, 9_999)) (Gen.choose (0, 9_999)))

            return
                {
                    Processors = processors
                    Threads = threads
                    Weights =
                        {
                            FastPath = fastPath
                            Enter = enter
                            TryEnter = tryEnter
                            TimedEnter = timedEnter
                            Exit = exit
                            Wait = wait
                            TimedWait = timedWait
                            Pulse = pulse
                            PulseAll = pulseAll
                            Run = run
                            Tick = tick
                        }
                    Timeouts = timeouts
                    Ticks = ticks
                    StartTicks = startTicks
                    Opening = opening
                    Choices = choices
                }
        }

    let private shrinkSchedule (schedule : Schedule) : Schedule seq =
        let withChoices (choices : (int * int) list) : Schedule =
            { schedule with
                Choices = choices
            }

        let length = schedule.Choices.Length

        seq {
            if length > 1 then
                yield withChoices (schedule.Choices |> List.truncate (length / 2))
                yield withChoices (schedule.Choices |> List.skip (length / 2))

            for i in length - 1 .. -1 .. 0 do
                yield withChoices (schedule.Choices |> List.removeAt i)
        }

    /// What can happen next, each with its weight. A thread that sleeps does nothing until it has been
    /// woken, and only the holder may wait or pulse.
    let private possible (schedule : Schedule) (parameter : int) (model : AwareLockModel.State) : (int * Op) list =
        let weights = schedule.Weights
        let pick (options : 'a list) : 'a = options.[parameter % options.Length]

        [
            yield weights.Tick, Op.Tick (pick schedule.Ticks)

            for KeyValue (thread, frame) in model.Frames do
                match frame with
                | _ when model.Ended |> Map.containsKey thread -> yield weights.Run, Op.Run thread
                | AwareLockModel.Frame.SemEventWait _
                | AwareLockModel.Frame.EventWait _ -> ()
                | AwareLockModel.Frame.Managed ->
                    yield
                        weights.FastPath, Op.FastPath (thread, pick (None :: Some 0 :: List.map Some schedule.Timeouts))

                    yield weights.Enter, Op.Enter (thread, None)
                    yield weights.TryEnter, Op.Enter (thread, Some 0)
                    yield weights.TimedEnter, Op.Enter (thread, Some (pick schedule.Timeouts))

                    if model.m_HoldingThreadId = thread then
                        yield weights.Exit * schedule.Threads, Op.Exit thread
                        yield weights.Wait, Op.Wait (thread, None)
                        yield weights.TimedWait, Op.Wait (thread, Some (pick (0 :: schedule.Timeouts)))
                        yield weights.Pulse * schedule.Threads, Op.Pulse thread
                        yield weights.PulseAll, Op.PulseAll thread
                    else
                        // An exit by a thread that does not hold the monitor, which changes nothing.
                        yield 1, Op.Exit thread
        ]
        |> List.filter (fun (weight, _) -> weight > 0)

    let private choose (choice : int) (options : (int * Op) list) : Op =
        let rec go (remaining : int) (options : (int * Op) list) : Op =
            match options with
            | [] -> failwith "unreachable: the choice is less than the total weight"
            | (weight, op) :: _ when remaining < weight -> op
            | (weight, _) :: options -> go (remaining - weight) options

        go (choice % (options |> List.sumBy fst)) options

    /// The orders of events on which this monitor differs from one that hands itself to the first
    /// thread queued for it, or from one that makes some other plausible mistake.
    [<RequireQualifiedAccess>]
    type private Reached =
        /// A thread took the monitor before the one a release had woken for it.
        | TookItAheadOfAWokenThread
        /// The thread a release woke found the monitor taken, and queued again.
        | WokenThreadLost
        /// ... with others queued, so that where it joins the queue matters.
        | WokenThreadLostToTheBackOfTheQueue
        /// A pulsed thread got the monitor back while others were queued for it.
        | PulsedThreadOvertookTheQueue
        /// A pulsed thread could not have the monitor back, and queued.
        | PulsedThreadQueued
        /// A release reserved the monitor.
        | Reserved
        /// A thread about to spin reserved the monitor, though another held it.
        | ReservedAHeldMonitor
        /// A release left the monitor reserved without waking anybody, because a queued thread was
        /// already awake.
        | StayedReservedForAnAwakeThread
        /// A thread was refused a monitor nobody held, because it was reserved.
        | RefusedAReservedMonitor
        /// A pulse was spent on a wait that had already timed out.
        | PulseSpentOnATimeout
        /// `TryEnter` returned `false` before its timeout had passed.
        | GaveUpEarly
        /// `TryEnter` returned `false` although nobody held the monitor.
        | GaveUpOnAFreeMonitor
        /// A wait gave back a monitor entered more than once.
        | RestoredADeepMonitor
        /// A thread began to queue, or got the monitor with others queued, when CoreCLR's clock read 0.
        | TimedTheQueueFromZero
        /// A release that woke a queued thread found that the clock had wrapped since the queue was timed
        /// from.
        | ReleasedAfterTheClockWrapped

    let private labels
        (startedAt : Map<int, int64 * int>)
        (op : Op)
        (before : AwareLockModel.State)
        (after : AwareLockModel.State)
        (answer : Answer)
        : Reached list
        =
        let somebodyWoken = AwareLockModel.IsWaiterSignaledToWake before
        let othersQueued = not before.SemEventWaiters.IsEmpty
        let clockMs = uint32<int64> (before.NowTicks / 10_000L)

        [
            if
                clockMs = 0u
                && AwareLockModel.HasAnyWaiters after
                && after.m_waiterStarvationStartTimeMs <> before.m_waiterStarvationStartTimeMs
            then
                yield Reached.TimedTheQueueFromZero

            match op with
            | Op.FastPath (thread, _)
            | Op.Enter (thread, _) ->
                if
                    somebodyWoken
                    && answer = Answer.Returned true
                    && not (AwareLockModel.IsLocked before)
                    && after.m_HoldingThreadId = thread
                then
                    yield Reached.TookItAheadOfAWokenThread

                if
                    AwareLockModel.ShouldNotPreemptWaiters before
                    && not (AwareLockModel.IsLocked before)
                then
                    yield Reached.RefusedAReservedMonitor

                if
                    AwareLockModel.IsLocked before
                    && not (AwareLockModel.ShouldNotPreemptWaiters before)
                    && AwareLockModel.ShouldNotPreemptWaiters after
                then
                    yield Reached.ReservedAHeldMonitor
            | Op.Run thread ->
                match before.Frames.[thread], before.Ended.[thread] with
                | AwareLockModel.Frame.SemEventWait (Some _, _, _), AwareLockModel.WAIT_TIMEOUT ->
                    let started, timeoutMs = startedAt.[thread]

                    if before.NowTicks - started < int64<int> timeoutMs * 10_000L then
                        yield Reached.GaveUpEarly

                    if not (AwareLockModel.IsLocked before) then
                        yield Reached.GaveUpOnAFreeMonitor
                | AwareLockModel.Frame.SemEventWait (None, _, _), AwareLockModel.WAIT_TIMEOUT ->
                    failwith $"thread %d{thread} timed out of a wait without a timeout"
                | AwareLockModel.Frame.SemEventWait _, AwareLockModel.WAIT_OBJECT_0 ->
                    if answer = Answer.Nothing then
                        yield Reached.WokenThreadLost

                        if othersQueued then
                            yield Reached.WokenThreadLostToTheBackOfTheQueue
                | AwareLockModel.Frame.EventWait _, AwareLockModel.WAIT_OBJECT_0 ->
                    if answer = Answer.Nothing then
                        yield Reached.PulsedThreadQueued
                    elif othersQueued then
                        yield Reached.PulsedThreadOvertookTheQueue
                | AwareLockModel.Frame.EventWait _, AwareLockModel.WAIT_TIMEOUT
                | AwareLockModel.Frame.Managed, _ -> ()

                if
                    answer <> Answer.Nothing
                    && after.m_HoldingThreadId = thread
                    && after.m_Recursion > 1
                then
                    yield Reached.RestoredADeepMonitor
            | Op.Pulse _ ->
                match before.m_Link with
                | first :: _ when before.Ended |> Map.containsKey first -> yield Reached.PulseSpentOnATimeout
                | _ -> ()
            | Op.Exit _
            | Op.Wait _ ->
                // An exit releases nothing if its thread does not hold the monitor, or has entered it more than
                // once.
                let released = AwareLockModel.IsLocked before && not (AwareLockModel.IsLocked after)

                if released && AwareLockModel.ShouldNotPreemptWaiters after then
                    if not (AwareLockModel.ShouldNotPreemptWaiters before) then
                        yield Reached.Reserved
                    elif somebodyWoken then
                        yield Reached.StayedReservedForAnAwakeThread

                let wokeSomebody =
                    released && AwareLockModel.HasAnyWaiters before && not somebodyWoken

                let timedFrom = before.m_waiterStarvationStartTimeMs

                if
                    wokeSomebody
                    && clockMs < timedFrom
                    // This stands for a clock which read 0, and which then need not have wrapped.
                    && timedFrom <> System.UInt32.MaxValue
                then
                    yield Reached.ReleasedAfterTheClockWrapped
            | Op.PulseAll _
            | Op.Tick _ -> ()
        ]

    [<Test>]
    let ``the monitor does what CoreCLR's does on every schedule`` () : unit =
        let config = Config.QuickThrowOnFailure.WithMaxTest 1000

        let property (cover : Reached -> unit) (schedule : Schedule) : unit =
            let addr, subject =
                subjectOn schedule.Processors schedule.Threads allocateHeapObject

            let subject, _ = apply addr (Op.Tick schedule.StartTicks) subject

            let model =
                AwareLockModel.initial
                    schedule.Processors
                    subject.State.Kernel.VirtualClockTicks
                    (List.init schedule.Threads (fun i -> i + 1))

            let trace = ResizeArray<Op> ()

            let steps =
                (schedule.Opening |> List.map Choice1Of2)
                @ (schedule.Choices |> List.map Choice2Of2)

            ((subject, model, Map.empty), steps)
            ||> List.fold (fun (subject, model, startedAt) step ->
                let op =
                    match step with
                    | Choice1Of2 op -> op
                    | Choice2Of2 (choice, parameter) -> possible schedule parameter model |> choose choice

                trace.Add op

                let expectedModel, expected = applyToModel op model

                let actualSubject, actual =
                    try
                        apply addr op subject
                    with e ->
                        failwith $"%s{e.Message}\nafter %A{Seq.toList trace}"

                let expectedView = viewOfModel addr expectedModel
                let actualView = viewOfSubject addr actualSubject

                if expected <> actual || expectedView <> actualView then
                    failwith
                        $"CoreCLR gives %A{expected} and leaves %A{expectedView}\nbut PawPrint gives %A{actual} and leaves %A{actualView}\nafter %A{Seq.toList trace}"

                // `ObjHeader`'s `Wait`, `Pulse` and `PulseAll`, and `Monitor_Exit_Slowpath`, throw for every thread
                // but the holder, and change nothing. So try them in every state that the schedule reaches.
                for KeyValue (thread, frame) in expectedModel.Frames do
                    if
                        frame = AwareLockModel.Frame.Managed
                        && thread <> expectedModel.m_HoldingThreadId
                    then
                        for call in callsForTheHolder thread do
                            let _, answer = apply addr call actualSubject

                            if answer <> Answer.Threw then
                                failwith
                                    $"%A{call}, by a thread that does not hold the monitor, gives %A{answer}\nafter %A{Seq.toList trace}"

                let startedAt =
                    match op with
                    | Op.Enter (thread, Some timeoutMs) -> startedAt |> Map.add thread (model.NowTicks, timeoutMs)
                    | _ -> startedAt

                labels startedAt op model expectedModel expected |> List.iter cover
                actualSubject, expectedModel, startedAt
            )
            |> ignore

        let coverage =
            CoverageSample.check config (Arb.fromGenShrink (genSchedule, shrinkSchedule)) property

        for reached in
            [
                Reached.TookItAheadOfAWokenThread
                Reached.WokenThreadLost
                Reached.WokenThreadLostToTheBackOfTheQueue
                Reached.PulsedThreadOvertookTheQueue
                Reached.PulsedThreadQueued
                Reached.Reserved
                Reached.ReservedAHeldMonitor
                Reached.StayedReservedForAnAwakeThread
                Reached.RefusedAReservedMonitor
                Reached.PulseSpentOnATimeout
                Reached.GaveUpEarly
                Reached.GaveUpOnAFreeMonitor
                Reached.RestoredADeepMonitor
                Reached.TimedTheQueueFromZero
                Reached.ReleasedAfterTheClockWrapped
            ] do
            coverage.Count reached |> shouldBeGreaterThan 50

    // -------------------------------------------------------------------
    // The orders real .NET 10 shows, one at a time
    // -------------------------------------------------------------------

    [<Test>]
    let ``a thread that releases the monitor can have it back before the thread queued for it`` () : unit =
        let block, answers =
            run
                3
                [
                    Op.Enter (1, None)
                    Op.Enter (2, None)
                    Op.Enter (3, None)
                    Op.Exit 1
                    Op.Enter (1, None)
                    Op.Run 2
                ]

        answers
        |> shouldEqual
            [
                Answer.Returned true
                Answer.Nothing
                Answer.Nothing
                Answer.Nothing
                Answer.Returned true
                Answer.Nothing
            ]

        block.Lock |> shouldEqual (heldBy 1 1)
        // Thread 2 was first, and lost its place by losing the monitor.
        block.AcquireQueue |> shouldEqual [ ThreadId 3 ; ThreadId 2 ]

    [<Test>]
    let ``a pulsed thread can have the monitor back before a thread that was already queued`` () : unit =
        let block, answers =
            run
                3
                [
                    Op.Enter (1, None)
                    Op.Wait (1, None)
                    Op.Enter (2, None)
                    Op.Enter (3, None)
                    Op.Pulse 2
                    Op.Exit 2
                    Op.Run 1
                    Op.Run 3
                ]

        answers
        |> shouldEqual
            [
                Answer.Returned true
                Answer.Nothing
                Answer.Returned true
                Answer.Nothing
                Answer.Nothing
                Answer.Nothing
                Answer.Returned true
                Answer.Nothing
            ]

        block.Lock |> shouldEqual (heldBy 1 1)
        block.AcquireQueue |> shouldEqual [ ThreadId 3 ]

    [<Test>]
    let ``a pulse can be spent on a wait that has already timed out`` () : unit =
        let block, answers =
            run
                3
                [
                    Op.Enter (1, None)
                    Op.Wait (1, Some 5)
                    Op.Enter (2, None)
                    Op.Wait (2, None)
                    Op.Tick 50_000L
                    Op.Enter (3, None)
                    Op.Pulse 3
                    Op.Exit 3
                    Op.Run 1
                ]

        // Thread 1's `Wait` returns `false`, and nothing has woken thread 2.
        answers |> List.last |> shouldEqual (Answer.Returned false)
        block.WaitQueue |> shouldEqual [ ThreadId 2 ]
        block.Woken |> shouldEqual Map.empty

    [<Test>]
    let ``TryEnter gives up before its timeout if it loses the monitor often enough`` () : unit =
        let loseOnce = [ Op.Exit 1 ; Op.Enter (1, None) ; Op.Run 2 ]

        let block, answers =
            run
                2
                [
                    yield Op.Enter (1, None)
                    yield Op.Enter (2, Some 3)
                    yield! loseOnce
                    yield! loseOnce
                    yield! loseOnce
                    // No time has passed.
                    yield Op.Tick 0L
                    yield Op.Run 2
                ]

        answers |> List.last |> shouldEqual (Answer.Returned false)
        block.Lock |> shouldEqual (heldBy 1 1)
        block.AcquireQueue |> shouldEqual []

    [<Test>]
    let ``a release reserves the monitor for a thread that has been queued for 100 ms`` () : unit =
        let releaseAfter (ticks : int64) : Answer list =
            run
                2
                [
                    // CoreCLR's clock runs 1 ms fast for a queue that began in the machine's first ms.
                    Op.Tick 10_000L
                    Op.Enter (1, None)
                    Op.Enter (2, None)
                    Op.Tick ticks
                    Op.Exit 1
                    Op.Enter (1, Some 0)
                ]
            |> snd

        releaseAfter 990_000L |> List.last |> shouldEqual (Answer.Returned true)
        releaseAfter 1_000_000L |> List.last |> shouldEqual (Answer.Returned false)

    [<TestCase(1, System.Threading.Timeout.Infinite, true)>]
    [<TestCase(2, System.Threading.Timeout.Infinite, false)>]
    [<TestCase(2, 1, false)>]
    // A thread that is not going to wait leaves the monitor alone.
    [<TestCase(2, 0, true)>]
    let ``with a second processor, a thread about to wait reserves a starved monitor for its queue``
        (processors : int, timeout : int, ownerGetsItBack : bool)
        : unit
        =
        let addr, subject = subjectOn processors 3 allocateHeapObject
        let timeoutMs = SyncBlockMonitor.timeoutOfMilliseconds "the test" timeout

        let ops : Op list =
            [
                // Thread 1 has the monitor back before thread 2, which it woke, has run.
                Op.Tick 10_000L
                Op.Enter (1, None)
                Op.Enter (2, None)
                Op.Exit 1
                Op.Enter (1, None)
                // Thread 3 arrives once the queue has starved.
                Op.Tick 1_000_000L
                Op.FastPath (3, timeoutMs)
                Op.Exit 1
            ]

        let subject =
            (subject, ops) ||> List.fold (fun subject op -> apply addr op subject |> fst)

        apply addr (Op.FastPath (1, None)) subject
        |> snd
        |> shouldEqual (Answer.Returned ownerGetsItBack)

    // -------------------------------------------------------------------
    // Refusals
    // -------------------------------------------------------------------

    [<Test>]
    let ``Exit, Wait, Pulse and PulseAll throw for a thread that does not hold the monitor`` () : unit =
        for call in callsForTheHolder 2 do
            for ops in [ [ call ] ; [ Op.Enter (1, None) ; call ] ] do
                let answer = run 2 ops |> snd |> List.last

                if answer <> Answer.Threw then
                    failwith $"the last of %A{ops} gives %A{answer}"

    [<Test>]
    let ``a thread nothing has woken cannot carry on its call`` () : unit =
        let exn =
            Assert.Throws<System.Exception> (fun () ->
                run 2 [ Op.Enter (1, None) ; Op.Enter (2, None) ; Op.Run 2 ] |> ignore
            )

        exn.Message |> shouldContainText "nothing has woken it"

    [<Test>]
    let ``fireTimeout fails loudly for a thread that is not asleep on the monitor`` () : unit =
        let addr, awake = subject 2 allocateHeapObject

        let exn =
            Assert.Throws<System.Exception> (fun () ->
                SyncBlockMonitor.fireTimeout (ThreadId 1) addr awake.State |> ignore
            )

        exn.Message |> shouldContainText "in neither of its queues"

        let timedOut =
            (awake, [ Op.Enter (1, None) ; Op.Wait (1, Some 1) ; Op.Tick 10_000L ])
            ||> List.fold (fun subject op -> apply addr op subject |> fst)

        let exn =
            Assert.Throws<System.Exception> (fun () ->
                SyncBlockMonitor.fireTimeout (ThreadId 1) addr timedOut.State |> ignore
            )

        exn.Message |> shouldContainText "already been woken"

    // -------------------------------------------------------------------
    // Allocation kind is irrelevant to monitors
    //
    // An array is a heap object with an object header like any other (CoreCLR:
    // `ArrayBase` derives from `Object`, and `EnterObjMonitor`/`Wait`/`Pulse`
    // are defined once on `Object`). So the whole transition system must be
    // blind to whether an address names an array or a non-array object. Rather
    // than duplicating every case above, run the same scripts against both
    // allocation kinds and assert the observable outcomes coincide.
    // -------------------------------------------------------------------

    [<Test>]
    let ``monitor transitions are identical for array and non-array targets`` () : unit =
        let waiters : Op list =
            [
                Op.Enter (1, None)
                Op.Enter (1, None)
                Op.Wait (1, Some 7)
                Op.Enter (2, None)
                Op.Wait (2, None)
                Op.Enter (3, None)
            ]

        let scripts : (string * Op list) list =
            [
                "wait", waiters
                "pulse", waiters @ [ Op.Pulse 3 ; Op.Run 1 ; Op.Exit 3 ; Op.Run 1 ]
                "pulseAll", waiters @ [ Op.PulseAll 3 ; Op.Exit 3 ; Op.Run 2 ; Op.Run 1 ]
                "timeout", waiters @ [ Op.Tick 70_000L ; Op.Exit 3 ; Op.Run 1 ]
            ]

        for name, script in scripts do
            // Both allocators hand out address 1 from a fresh heap, so the statuses —
            // which embed the address — are directly comparable.
            let view (allocate : IlMachineState -> ManagedHeapAddress * IlMachineState) : View =
                let addr, subject = subject 3 allocate

                (subject, script)
                ||> List.fold (fun subject op -> apply addr op subject |> fst)
                |> viewOfSubject addr

            let ofObject = view allocateHeapObject
            let ofArray = view allocateHeapArray

            if ofArray <> ofObject then
                failwith
                    $"script %s{name}: array target produced %A{ofArray} but non-array target produced %A{ofObject}"

    [<Test>]
    let ``a freshly allocated array is an unlocked monitor target`` () : unit =
        let addr, state = allocateHeapArray (baseState.Force ())

        syncBlockOf addr state |> shouldEqual SyncBlock.empty

    // -------------------------------------------------------------------
    // Spurious wakeups
    // -------------------------------------------------------------------

    /// A monitor with threads 1 to `count` asleep in `Monitor.Wait` on it, in that order.
    let private asleepInWait (count : int) : ManagedHeapAddress * IlMachineState =
        let addr, subject = subject count allocateHeapObject

        let subject =
            (subject, [ 1..count ])
            ||> List.fold (fun subject thread ->
                let subject, _ = apply addr (Op.Enter (thread, None)) subject
                apply addr (Op.Wait (thread, None)) subject |> fst
            )

        addr, subject.State

    /// Snapshot of just the parts of `IlMachineState` that
    /// `applySpuriousWakeups` is allowed to touch. ThreadState as a whole
    /// is not equality-comparable (it embeds frame state with structural
    /// non-equality), so we compare what we care about explicitly.
    let private wakeupVisibleState (state : IlMachineState) =
        let blocks = HeapObserver.syncBlocks state.ManagedHeap

        let statuses = state.ThreadState |> Map.map (fun _ ts -> ts.Status)
        blocks, statuses

    [<Test>]
    let ``spuriousWake wakes its thread as a pulse does`` () : unit =
        let addr, asleep = asleepInWait 2

        let woken = SyncBlockMonitor.spuriousWake addr (ThreadId 2) asleep

        let block = syncBlockOf addr woken
        block.WaitQueue |> shouldEqual [ ThreadId 1 ]
        block.Woken |> shouldEqual (Map.ofList [ ThreadId 2, MonitorWake.Pulsed ])
        statusOf (ThreadId 2) woken |> shouldEqual ThreadStatus.Runnable

        statusOf (ThreadId 1) woken
        |> shouldEqual (ThreadStatus.BlockedOnSyncBlockWait (addr, None))

        match SyncBlockMonitor.resume (ThreadId 2) addr (MonitorSleep.Waiting 4) woken with
        | SyncBlockMonitor.Progress.Returns (result, state) ->
            // Nothing distinguishes a spurious wake from a pulse in what `Monitor.Wait` returns.
            result |> shouldEqual true
            (syncBlockOf addr state).Lock |> shouldEqual (heldBy 2 4)
        | SyncBlockMonitor.Progress.Sleeps (sleep, _) -> failwith $"nobody holds the monitor, but it slept: %O{sleep}"

    [<Test>]
    let ``spuriousWake fails loud when thread is not asleep in Wait`` () : unit =
        let addr, asleep = asleepInWait 1

        // One has left the wait queue. The other has not, though it is awake, because a pulse can still
        // reach it.
        let woken = SyncBlockMonitor.spuriousWake addr (ThreadId 1) asleep
        let timedOut = SyncBlockMonitor.fireTimeout (ThreadId 1) addr asleep

        for state in [ woken ; timedOut ] do
            let exn =
                Assert.Throws<System.Exception> (fun () ->
                    SyncBlockMonitor.spuriousWake addr (ThreadId 1) state |> ignore
                )

            exn.Message |> shouldContainText "WaitQueue"

    [<Test>]
    let ``applySpuriousWakeups Disabled is bit-identical to the input state`` () : unit =
        let _, state = asleepInWait 2

        let state' =
            SyncBlockMonitor.applySpuriousWakeups SyncBlockSpuriousWakeupStrategy.Disabled 42L state

        wakeupVisibleState state' |> shouldEqual (wakeupVisibleState state)

    [<Test>]
    let ``applySpuriousWakeups AlwaysAll wakes every waiter, but none its timeout has woken`` () : unit =
        let addr, subject = subject 3 allocateHeapObject

        let subject =
            (subject,
             [
                 Op.Enter (1, None)
                 Op.Wait (1, Some 1)
                 Op.Enter (2, None)
                 Op.Wait (2, None)
                 Op.Enter (3, None)
                 Op.Wait (3, Some 9)
                 Op.Tick 10_000L
             ])
            ||> List.fold (fun subject op -> apply addr op subject |> fst)

        let state =
            SyncBlockMonitor.applySpuriousWakeups SyncBlockSpuriousWakeupStrategy.AlwaysAll 0L subject.State

        let block = syncBlockOf addr state
        block.WaitQueue |> shouldEqual [ ThreadId 1 ]

        block.Woken
        |> shouldEqual (
            Map.ofList
                [
                    ThreadId 1, MonitorWake.TimedOut
                    ThreadId 2, MonitorWake.Pulsed
                    ThreadId 3, MonitorWake.Pulsed
                ]
        )

    [<Test>]
    let ``applySpuriousWakeups Scripted only fires at the named tick`` () : unit =
        let addr, state = asleepInWait 2
        let script = SyncBlockSpuriousWakeupStrategy.Scripted [ 5L, addr, ThreadId 2 ]

        // At tick 0: nothing scripted; state passes through.
        let state0 = SyncBlockMonitor.applySpuriousWakeups script 0L state
        wakeupVisibleState state0 |> shouldEqual (wakeupVisibleState state)

        // At tick 5: only thread 2 wakes.
        let state5 = SyncBlockMonitor.applySpuriousWakeups script 5L state
        (syncBlockOf addr state5).WaitQueue |> shouldEqual [ ThreadId 1 ]
        statusOf (ThreadId 2) state5 |> shouldEqual ThreadStatus.Runnable

        statusOf (ThreadId 1) state5
        |> shouldEqual (ThreadStatus.BlockedOnSyncBlockWait (addr, None))

    [<Test>]
    let ``applySpuriousWakeups Scripted fails loud on a stale waiter`` () : unit =
        let addr, subject = subject 1 allocateHeapObject
        let script = SyncBlockSpuriousWakeupStrategy.Scripted [ 0L, addr, ThreadId 1 ]

        let exn =
            Assert.Throws<System.Exception> (fun () ->
                SyncBlockMonitor.applySpuriousWakeups script 0L subject.State |> ignore
            )

        exn.Message |> shouldContainText "WaitQueue"

    [<Test>]
    let ``applySpuriousWakeups Random with probability 0.0 is a no-op`` () : unit =
        let _, state = asleepInWait 2

        let state' =
            SyncBlockMonitor.applySpuriousWakeups (SyncBlockSpuriousWakeupStrategy.Random (42UL, 0.0)) 7L state

        wakeupVisibleState state' |> shouldEqual (wakeupVisibleState state)

    [<Test>]
    let ``applySpuriousWakeups Random with probability 1.0 matches AlwaysAll`` () : unit =
        let _, state = asleepInWait 3

        let always =
            SyncBlockMonitor.applySpuriousWakeups SyncBlockSpuriousWakeupStrategy.AlwaysAll 0L state

        let random =
            SyncBlockMonitor.applySpuriousWakeups (SyncBlockSpuriousWakeupStrategy.Random (0UL, 1.0)) 0L state

        wakeupVisibleState random |> shouldEqual (wakeupVisibleState always)

    [<Test>]
    let ``applySpuriousWakeups Random is deterministic in (seed, tick)`` () : unit =
        let _, state = asleepInWait 4
        let strategy = SyncBlockSpuriousWakeupStrategy.Random (123UL, 0.5)

        let r1 = SyncBlockMonitor.applySpuriousWakeups strategy 17L state
        let r2 = SyncBlockMonitor.applySpuriousWakeups strategy 17L state

        wakeupVisibleState r1 |> shouldEqual (wakeupVisibleState r2)

    [<TestCase(System.Double.NaN, "NaN")>]
    [<TestCase(1.5, "outside")>]
    [<TestCase(-0.1, "outside")>]
    let ``applySpuriousWakeups Random rejects a probability that is not one`` (probability : float, says : string) =
        let _, state = asleepInWait 1

        let exn =
            Assert.Throws<System.Exception> (fun () ->
                SyncBlockMonitor.applySpuriousWakeups
                    (SyncBlockSpuriousWakeupStrategy.Random (1UL, probability))
                    0L
                    state
                |> ignore
            )

        exn.Message |> shouldContainText says
