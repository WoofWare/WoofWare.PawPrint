namespace WoofWare.PawPrint

/// .NET 10's `Monitor` over an object's `SyncBlock`: what CoreCLR's `AwareLock` and `SyncBlock` do
/// (`syncblk.cpp`, `syncblk.inl`) for the natives that CoreLib's `Monitor` calls. .NET 11's CoreLib
/// has a managed monitor of its own instead.
///
/// The protocol is CoreCLR's, because it decides which orders of events a guest can see:
///
/// * A release leaves the monitor free and wakes the first thread queued for it. Any running
///   thread may take the monitor before the woken one does, and then the woken one goes to the
///   back of the queue. Until the woken thread has run, releases wake nobody else.
/// * When no queued thread has got the monitor for 100 ms, the monitor is reserved for the queue, so
///   that queued threads are not starved for ever: only one of them may take it next. CoreCLR looks
///   out for this when a release wakes a thread and, with more than one processor, when a
///   `Monitor.Enter` or `TryEnter` is about to wait.
/// * A pulse wakes its thread at once, while the pulsing thread still holds the monitor. The woken
///   thread asks for the monitor as a newcomer does, so it can get it ahead of threads that were
///   already queued, and it joins the queue if it cannot have it.
/// * A `Monitor.Wait` whose timeout has expired can still be reached by a pulse until its thread
///   runs. That pulse is spent on it, although the call returns `false`.
/// * Every try for the monitor that a `Monitor.TryEnter` loses costs it at least a millisecond of
///   its timeout, so under contention it can give up early.
///
/// With more than one processor, a thread also spins for a while on CoreCLR before it sleeps.
/// PawPrint's does not: a guest cannot tell a spinning thread from one which has yet to be scheduled
/// for its next try.
///
/// A thread sleeps inside its native call, whose frame stays on its stack. A wake makes the thread
/// Runnable and no more; when it runs, its handler carries the call on with `resume`. So nothing
/// here touches a sleeping thread's frames, and no thread is ever given the monitor by another.
///
/// The module is pure: every transition is a function of the machine state.
[<RequireQualifiedAccess>]
module SyncBlockMonitor =

    /// Where a blocking call on a monitor stands when its native handler has done all it can for now.
    [<RequireQualifiedAccess>]
    type Progress =
        /// The call returns `result`.
        | Returns of result : bool * IlMachineState
        /// The calling thread is asleep. When it next runs, `resume` carries the call on from
        /// `sleep`, which the caller must keep until then.
        | Sleeps of sleep : MonitorSleep * IlMachineState

    /// `AwareLock::WaiterStarvationDurationMsBeforeStoppingPreemptingWaiters`.
    let private starvationLimitMs : uint32 = 100u

    /// `minipal_lowres_ticks`, the clock CoreCLR times its waiters by: the virtual clock in whole
    /// milliseconds.
    let private nowMs (state : IlMachineState) : int64 =
        state.Kernel.VirtualClockTicks / ClockPal.ticksPerMillisecond

    /// For a queue which begins now, or one of whose threads is getting the monitor now:
    /// `AwareLock::RecordWaiterStarvationStartTime`.
    let private startStarvation (state : IlMachineState) : QueueStarvation =
        {
            SinceMs =
                match uint32<int64> (nowMs state) with
                // CoreCLR keeps 0 for "no time recorded".
                | 0u -> System.UInt32.MaxValue
                | now -> now
            MonitorReserved = false
        }

    /// Reserve the monitor for the threads queued for it, if there are any and they have gone without it
    /// for too long: `InterlockedTrySetShouldNotPreemptWaitersIfNecessary`.
    let private reserveIfStarved (state : IlMachineState) (block : SyncBlock) : SyncBlock =
        match block.Starvation with
        // The subtraction wraps with the 32-bit clock, as CoreCLR's does.
        | Some starvation when uint32<int64> (nowMs state) - starvation.SinceMs >= starvationLimitMs ->
            { block with
                Starvation =
                    Some
                        { starvation with
                            MonitorReserved = true
                        }
            }
        | Some _
        | None -> block

    let private isReserved (block : SyncBlock) : bool =
        match block.Starvation with
        | Some starvation -> starvation.MonitorReserved
        | None -> false

    /// The timeout which CoreLib's `Monitor` passes to `native` as `milliseconds`: `None` for
    /// `Timeout.Infinite`.
    ///
    /// Fails loudly if it is any other negative number, which CoreLib refuses before it calls a native.
    let timeoutOfMilliseconds (native : string) (milliseconds : int) : int option =
        if milliseconds = System.Threading.Timeout.Infinite then
            None
        elif milliseconds >= 0 then
            Some milliseconds
        else
            failwith
                $"%s{native}: negative timeout %d{milliseconds} ms is not Infinite (-1); the BCL's Monitor validates its timeout before it calls the native, so reaching here means the wrapper was bypassed."

    let private deadlineTicks (timeoutMs : int option) (state : IlMachineState) : int64 option =
        timeoutMs
        |> Option.map (fun ms -> state.Kernel.VirtualClockTicks + int64<int> ms * ClockPal.ticksPerMillisecond)

    let private heldBy (thread : ThreadId) (depth : int) (block : SyncBlock) : SyncBlock =
        { block with
            Lock =
                SyncBlockLock.Held
                    {
                        LockingThread = thread
                        ReentrancyCount = depth
                    }
        }

    /// Write `block`, in which none of `threads` sleeps any longer, and let them run to find `reason`.
    let private wake
        (reason : MonitorWake)
        (threads : ThreadId list)
        (addr : ManagedHeapAddress)
        (block : SyncBlock)
        (state : IlMachineState)
        : IlMachineState
        =
        let block =
            { block with
                Woken =
                    (block.Woken, threads)
                    ||> List.fold (fun woken thread -> woken |> Map.add thread reason)
            }

        (IlMachineState.setSyncBlock addr block state, threads)
        ||> List.fold (fun state thread -> state |> Scheduler.setThreadStatus thread ThreadStatus.Runnable)

    /// Whether a thread that a release woke has yet to run: `AwareLock`'s `IsWaiterSignaledToWake`.
    let private releaseWokeSomebody (block : SyncBlock) : bool =
        block.Woken |> Map.exists (fun _ reason -> reason = MonitorWake.Released)

    /// Put `thread` to sleep at the back of the queue for the monitor, for at most `timeoutMs`.
    let private sleepInAcquireQueue
        (thread : ThreadId)
        (timeoutMs : int option)
        (addr : ManagedHeapAddress)
        (block : SyncBlock)
        (state : IlMachineState)
        : IlMachineState
        =
        state
        |> IlMachineState.setSyncBlock
            addr
            { block with
                AcquireQueue = block.AcquireQueue @ [ thread ]
                Starvation =
                    match block.Starvation with
                    | Some starvation -> Some starvation
                    | None -> Some (startStarvation state)
            }
        |> Scheduler.setThreadStatus
            thread
            (ThreadStatus.BlockedOnSyncBlockAcquire (addr, deadlineTicks timeoutMs state))

    /// Free the monitor, and wake the first thread queued for it unless a release has already woken
    /// one that has yet to run.
    let private release (addr : ManagedHeapAddress) (block : SyncBlock) (state : IlMachineState) : IlMachineState =
        match block.AcquireQueue with
        | next :: rest when not (releaseWokeSomebody block) ->
            let block =
                { block with
                    Lock = SyncBlockLock.Free
                    AcquireQueue = rest
                }
                |> reserveIfStarved state

            wake MonitorWake.Released [ next ] addr block state
        | _ ->
            IlMachineState.setSyncBlock
                addr
                { block with
                    Lock = SyncBlockLock.Free
                }
                state

    /// Have `thread` enter the monitor of the object at `addr` if it need not wait to: if it already
    /// holds the monitor, or nobody does. `None`, with the monitor as it was, otherwise, which
    /// includes a monitor nobody holds that is reserved for the threads queued for it.
    let private tryEnter
        (thread : ThreadId)
        (addr : ManagedHeapAddress)
        (state : IlMachineState)
        : IlMachineState option
        =
        let block = IlMachineState.getSyncBlock addr state

        let enter (depth : int) : IlMachineState option =
            Some (IlMachineState.setSyncBlock addr (heldBy thread depth block) state)

        match block.Lock with
        | SyncBlockLock.Free when not (isReserved block) -> enter 1
        | SyncBlockLock.Held held when held.LockingThread = thread -> enter (held.ReentrancyCount + 1)
        | SyncBlockLock.Held _
        | SyncBlockLock.Free -> None

    /// Have `thread` enter the monitor of the object at `addr` if it need not wait to, and give whether
    /// it did. If not, the caller goes on to `enter`, unless `timeoutMs`, which is how long it is
    /// ready to wait, is 0. `None` is without limit.
    let enterFastPath
        (thread : ThreadId)
        (addr : ManagedHeapAddress)
        (timeoutMs : int option)
        (state : IlMachineState)
        : bool * IlMachineState
        =
        match tryEnter thread addr state with
        | Some state -> true, state
        | None ->

        match timeoutMs with
        | Some 0 -> false, state
        // `g_SystemInfo.dwNumberOfProcessors` is what the kernel gives the process, whatever
        // `DOTNET_PROCESSOR_COUNT` says.
        | None
        | Some _ when state.Kernel.ProcessorCount > 1 ->
            // CoreCLR's thread would spin now, and first makes sure that it is not starving those which
            // are already queued (`TryEnterBeforeSpinLoopHelper`).
            let block = IlMachineState.getSyncBlock addr state |> reserveIfStarved state
            false, IlMachineState.setSyncBlock addr block state
        | None
        | Some _ -> false, state

    /// Have `thread` leave the monitor of the object at `addr` once, which releases it if that is as
    /// often as `thread` entered it. `None`, with the monitor as it was, if `thread` does not hold it.
    let exit (thread : ThreadId) (addr : ManagedHeapAddress) (state : IlMachineState) : IlMachineState option =
        let block = IlMachineState.getSyncBlock addr state

        match block.Lock with
        | SyncBlockLock.Held held when held.LockingThread = thread ->
            if held.ReentrancyCount > 1 then
                Some (IlMachineState.setSyncBlock addr (heldBy thread (held.ReentrancyCount - 1) block) state)
            else
                Some (release addr block state)
        | SyncBlockLock.Held _
        | SyncBlockLock.Free -> None

    /// Begin a call in which `thread` enters the monitor of the object at `addr`, once `enterFastPath`
    /// has failed. The call waits for up to `timeoutMs`, or without limit if that is `None`, and
    /// returns whether `thread` entered.
    let enter
        (thread : ThreadId)
        (addr : ManagedHeapAddress)
        (timeoutMs : int option)
        (state : IlMachineState)
        : Progress
        =
        match tryEnter thread addr state with
        | Some state -> Progress.Returns (true, state)
        | None ->

        match timeoutMs with
        | Some 0 -> Progress.Returns (false, state)
        | None
        | Some _ ->

        let timeout =
            timeoutMs
            |> Option.map (fun ms ->
                {
                    RemainingMs = ms
                    AsleepSinceMs = nowMs state
                }
            )

        Progress.Sleeps (
            MonitorSleep.Entering timeout,
            sleepInAcquireQueue thread timeoutMs addr (IlMachineState.getSyncBlock addr state) state
        )

    /// Begin a `Monitor.Wait` by `thread` on the object at `addr`, which waits for a pulse for up to
    /// `timeoutMs`, or without limit if that is `None`. It releases the monitor, however often
    /// `thread` entered it, and has it back as deep when the call returns, which it does with whether
    /// a pulse ended the wait.
    ///
    /// Fails loudly if `thread` does not hold the monitor.
    let wait
        (thread : ThreadId)
        (addr : ManagedHeapAddress)
        (timeoutMs : int option)
        (state : IlMachineState)
        : Progress
        =
        let block = IlMachineState.getSyncBlock addr state

        let depth =
            match block.Lock with
            | SyncBlockLock.Held held when held.LockingThread = thread -> held.ReentrancyCount
            | SyncBlockLock.Held held ->
                failwith
                    $"Monitor.Wait on object %O{addr}: caller %O{thread} does not own the lock (owner = %O{held.LockingThread}). The BCL would raise SynchronizationLockException."
            | SyncBlockLock.Free ->
                failwith
                    $"Monitor.Wait on object %O{addr}: SyncBlock is Free but Wait requires the caller to own the lock. The BCL would raise SynchronizationLockException."

        let state =
            state
            |> release
                addr
                { block with
                    WaitQueue = block.WaitQueue @ [ thread ]
                }
            |> Scheduler.setThreadStatus
                thread
                (ThreadStatus.BlockedOnSyncBlockWait (addr, deadlineTicks timeoutMs state))

        Progress.Sleeps (MonitorSleep.Waiting depth, state)

    /// What is left of `timeout` for a call whose try for the monitor at `now` has failed.
    let private afterLosing (now : int64) (timeout : MonitorTimeout) : MonitorTimeout =
        // As `EnterEpilogHelper` has it: the time the thread slept, but at least 1 ms, "to ensure we
        // make forward progress if there's a lot of contention on the mutex". On real .NET 10 a
        // `TryEnter` of 20 ms has been seen to give up after 2.3 ms (measured on 10.0.15).
        let slept = max 1L (now - timeout.AsleepSinceMs)

        {
            RemainingMs = timeout.RemainingMs - int<int64> (min slept (int64<int> timeout.RemainingMs))
            AsleepSinceMs = now
        }

    /// Carry on the call in which `thread` went to sleep on the monitor of the object at `addr`,
    /// from the `sleep` it kept, now that `thread` has been woken and is running.
    ///
    /// Fails loudly if nothing has woken `thread`.
    let resume
        (thread : ThreadId)
        (addr : ManagedHeapAddress)
        (sleep : MonitorSleep)
        (state : IlMachineState)
        : Progress
        =
        let block = IlMachineState.getSyncBlock addr state

        let reason =
            match block.Woken |> Map.tryFind thread with
            | Some reason -> reason
            | None ->
                failwith
                    $"SyncBlockMonitor.resume: thread %O{thread} is running, but nothing has woken it from its sleep (%O{sleep}) on the monitor of %O{addr} (this is an interpreter bug)."

        let block =
            { block with
                Woken = block.Woken |> Map.remove thread
            }

        // A release woke `thread` from the queue. If it gets the monitor, it takes it `depth` deep
        // and returns `result`; if another thread got there first, it sleeps again, keeping
        // `ifLost`, for at most `remainingMs`.
        let retry (depth : int) (result : bool) (ifLost : MonitorSleep) (remainingMs : int option) : Progress =
            match block.Lock with
            // If the monitor is reserved, it is for this thread: no other queued thread is awake.
            | SyncBlockLock.Free ->
                let block =
                    { heldBy thread depth block with
                        Starvation =
                            match block.AcquireQueue with
                            | [] -> None
                            | _ :: _ -> Some (startStarvation state)
                    }

                Progress.Returns (result, IlMachineState.setSyncBlock addr block state)
            | SyncBlockLock.Held _ -> Progress.Sleeps (ifLost, sleepInAcquireQueue thread remainingMs addr block state)

        match sleep, reason with
        | MonitorSleep.Entering timeout, MonitorWake.Released ->
            let timeout = timeout |> Option.map (afterLosing (nowMs state))
            retry 1 true (MonitorSleep.Entering timeout) (timeout |> Option.map _.RemainingMs)
        | MonitorSleep.Returning (depth, signalled), MonitorWake.Released -> retry depth signalled sleep None
        // A deadline ends the call even if the monitor is free by the time its thread runs.
        | MonitorSleep.Entering (Some _), MonitorWake.TimedOut ->
            Progress.Returns (false, IlMachineState.setSyncBlock addr block state)
        | MonitorSleep.Waiting depth, MonitorWake.Pulsed
        | MonitorSleep.Waiting depth, MonitorWake.TimedOut ->
            let signalled = reason = MonitorWake.Pulsed

            let block =
                { block with
                    // A timeout leaves its thread here until now.
                    WaitQueue = block.WaitQueue |> List.filter (fun waiter -> waiter <> thread)
                }

            match block.Lock with
            | SyncBlockLock.Free when not (isReserved block) ->
                Progress.Returns (signalled, IlMachineState.setSyncBlock addr (heldBy thread depth block) state)
            | SyncBlockLock.Free
            | SyncBlockLock.Held _ ->
                Progress.Sleeps (
                    MonitorSleep.Returning (depth, signalled),
                    sleepInAcquireQueue thread None addr block state
                )
        | MonitorSleep.Entering None, MonitorWake.TimedOut
        | MonitorSleep.Entering _, MonitorWake.Pulsed
        | MonitorSleep.Returning _, MonitorWake.TimedOut
        | MonitorSleep.Returning _, MonitorWake.Pulsed
        | MonitorSleep.Waiting _, MonitorWake.Released ->
            failwith
                $"SyncBlockMonitor.resume: thread %O{thread} slept on the monitor of %O{addr} in %O{sleep}, which %O{reason} cannot end (this is an interpreter bug)."

    /// Have a pulse reach `reached`, the threads in `block.WaitQueue` other than `unreached`: wake each,
    /// unless its timeout already has.
    let private pulseWaiters
        (reached : ThreadId list)
        (unreached : ThreadId list)
        (addr : ManagedHeapAddress)
        (block : SyncBlock)
        (state : IlMachineState)
        : IlMachineState
        =
        // Real .NET 10 loses a pulse to a wait that has timed out this way (measured on 10.0.15: about
        // 1 in 300 pulses sent just as the timeout expired).
        let asleep =
            reached
            |> List.filter (fun waiter -> not (block.Woken |> Map.containsKey waiter))

        wake
            MonitorWake.Pulsed
            asleep
            addr
            { block with
                WaitQueue = unreached
            }
            state

    let private requireHeld (operation : string) (thread : ThreadId) (addr : ManagedHeapAddress) (block : SyncBlock) =
        match block.Lock with
        | SyncBlockLock.Held held when held.LockingThread = thread -> ()
        | SyncBlockLock.Held held ->
            failwith
                $"Monitor.%s{operation} on object %O{addr}: caller %O{thread} does not own the lock (owner = %O{held.LockingThread}). The BCL would raise SynchronizationLockException."
        | SyncBlockLock.Free ->
            failwith
                $"Monitor.%s{operation} on object %O{addr}: SyncBlock is Free but %s{operation} requires the caller to own the lock. The BCL would raise SynchronizationLockException."

    /// `Monitor.Pulse` by `thread` on the object at `addr`: reach the thread that has been in
    /// `Monitor.Wait` longest, if there is one. `thread` keeps the monitor.
    ///
    /// Fails loudly if `thread` does not hold the monitor.
    let pulse (thread : ThreadId) (addr : ManagedHeapAddress) (state : IlMachineState) : IlMachineState =
        let block = IlMachineState.getSyncBlock addr state
        requireHeld "Pulse" thread addr block

        match block.WaitQueue with
        | [] -> state
        | first :: rest -> pulseWaiters [ first ] rest addr block state

    /// `Monitor.PulseAll` by `thread` on the object at `addr`: reach every thread in `Monitor.Wait`.
    /// `thread` keeps the monitor.
    ///
    /// Fails loudly if `thread` does not hold the monitor.
    let pulseAll (thread : ThreadId) (addr : ManagedHeapAddress) (state : IlMachineState) : IlMachineState =
        let block = IlMachineState.getSyncBlock addr state
        requireHeld "PulseAll" thread addr block
        pulseWaiters block.WaitQueue [] addr block state

    /// Wake `thread` from its sleep on the monitor of the object at `addr`, in the queue for it or in
    /// `Monitor.Wait`, because its deadline has come.
    ///
    /// Fails loudly if `thread` is not asleep there.
    let fireTimeout (thread : ThreadId) (addr : ManagedHeapAddress) (state : IlMachineState) : IlMachineState =
        let block = IlMachineState.getSyncBlock addr state

        if block.Woken |> Map.containsKey thread then
            failwith
                $"SyncBlockMonitor.fireTimeout: the deadline of thread %O{thread} on the monitor of %O{addr} has come, but the thread has already been woken: %O{block} (this is an interpreter bug)."

        let block =
            if block.AcquireQueue |> List.contains thread then
                let block =
                    { block with
                        AcquireQueue = block.AcquireQueue |> List.filter (fun queued -> queued <> thread)
                    }

                if block.AcquireQueue.IsEmpty && not (releaseWokeSomebody block) then
                    { block with
                        Starvation = None
                    }
                else
                    block
            elif block.WaitQueue |> List.contains thread then
                // It stays within reach of a pulse until it runs (`PendingSync::Restore`).
                block
            else
                failwith
                    $"SyncBlockMonitor.fireTimeout: the deadline of thread %O{thread} on the monitor of %O{addr} has come, but the thread is in neither of its queues: %O{block} (this is an interpreter bug)."

        wake MonitorWake.TimedOut [ thread ] addr block state

    /// Wake `thread` from its `Monitor.Wait` on the object at `addr` as a pulse would, though nothing
    /// pulsed it.
    ///
    /// Fails loudly if `thread` is not asleep there: a script that named a stale thread would
    /// otherwise drift unnoticed.
    let spuriousWake (addr : ManagedHeapAddress) (thread : ThreadId) (state : IlMachineState) : IlMachineState =
        let block = IlMachineState.getSyncBlock addr state

        if
            not (block.WaitQueue |> List.contains thread)
            || block.Woken |> Map.containsKey thread
        then
            failwith
                $"SyncBlockMonitor.spuriousWake: cannot spuriously wake thread %O{thread} on object %O{addr} because it is not asleep in WaitQueue: %O{block}."

        let others = block.WaitQueue |> List.filter (fun waiter -> waiter <> thread)
        pulseWaiters [ thread ] others addr block state

    /// SplitMix64-style hash, deriving a per-(tick, addr, thread) coin flip
    /// in `[0.0, 1.0)`. Replayability comes from the function being a pure
    /// hash with no mutable PRNG state.
    let private coinFlip (seed : uint64) (tick : int64) (ManagedHeapAddress aid) (ThreadId tid) : float =
        let mix (h : uint64) (x : uint64) : uint64 =
            let h = h ^^^ x
            h * 0x100000001B3UL

        let finalise (h : uint64) : uint64 =
            let h = h ^^^ (h >>> 33)
            let h = h * 0xff51afd7ed558ccdUL
            let h = h ^^^ (h >>> 33)
            let h = h * 0xc4ceb9fe1a85ec53UL
            h ^^^ (h >>> 33)

        let h = seed
        let h = mix h (uint64 tick)
        let h = mix h (uint64 aid)
        let h = mix h (uint64 tid)
        let h = finalise h
        float (h >>> 11) / float (1UL <<< 53)

    /// Enumerate the spurious wakeups requested by `strategy` for `tick`
    /// against the threads asleep in `Monitor.Wait`,
    /// then apply each `spuriousWake` in deterministic order (ascending
    /// `ManagedHeapAddress`, then FIFO position within the queue).
    /// Snapshotting the (addr, thread) list first means strategy decisions
    /// are computed against the state at entry — applying an earlier wake
    /// never affects which later wakes the strategy would have chosen on
    /// this tick.
    ///
    /// `Disabled` is the identity. `Random.probability` outside
    /// `[0.0, 1.0]` (or NaN) is a programmer error and fails loud.
    /// `Scripted` triples that name a thread not asleep in the named SyncBlock's
    /// `WaitQueue` at the named tick fail loud — silent skip would let
    /// scripts drift when the underlying interleaving changes.
    let applySpuriousWakeups
        (strategy : SyncBlockSpuriousWakeupStrategy)
        (tick : int64)
        (state : IlMachineState)
        : IlMachineState
        =
        match strategy with
        | SyncBlockSpuriousWakeupStrategy.Disabled -> state

        | SyncBlockSpuriousWakeupStrategy.AlwaysAll ->
            ManagedHeap.syncBlockWaiters state.ManagedHeap
            |> List.fold (fun acc (addr, tid) -> spuriousWake addr tid acc) state

        | SyncBlockSpuriousWakeupStrategy.Random (seed, probability) ->
            if probability < 0.0 || probability > 1.0 || System.Double.IsNaN probability then
                failwith
                    $"SyncBlockSpuriousWakeupStrategy.Random: probability %f{probability} is outside [0.0, 1.0] (NaN or out of range)."

            ManagedHeap.syncBlockWaiters state.ManagedHeap
            |> List.filter (fun (addr, tid) -> coinFlip seed tick addr tid < probability)
            |> List.fold (fun acc (addr, tid) -> spuriousWake addr tid acc) state

        | SyncBlockSpuriousWakeupStrategy.Scripted wakeups ->
            wakeups
            |> List.filter (fun (t, _, _) -> t = tick)
            |> List.fold (fun acc (_, addr, tid) -> spuriousWake addr tid acc) state
