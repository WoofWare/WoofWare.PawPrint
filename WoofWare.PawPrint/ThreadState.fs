namespace WoofWare.PawPrint

open System.Reflection

/// Whether a thread's wait on a wait handle is *alertable* in CoreCLR's sense
/// (`WaitMode_Alertable`, passed to `Thread::DoAppropriateWait`). Only an alertable wait sets
/// `TS_Interruptible`, so only such a wait is reported as `WaitSleepJoin` by `Thread.ThreadState`
/// and can be broken by `Thread.Interrupt`. Nothing about when the wait is satisfied depends on it.
[<RequireQualifiedAccess>]
type WaitAlertability =
    /// A `WaitHandle.WaitOne` and everything built on it, unless it asked for a trivial wait.
    | Alertable
    /// A wait with `useTrivialWaits` set, which CoreCLR's `WaitHandle_WaitOneCore` makes with
    /// `WaitMode_None`; and `WaitHandle_WaitOnePrioritized`, where `LowLevelLifoSemaphore` (so
    /// every idle thread-pool worker) parks, which calls the PAL wait directly.
    | NonAlertable

/// Scheduling status of a thread. The scheduler only picks Runnable threads; a thread in any
/// other state is paused until something external (another thread terminating, for instance)
/// flips it back to Runnable.
type ThreadStatus =
    | Runnable
    /// The managed `Thread` heap object has been constructed (its `Initialize`
    /// QCall / InternalCall ran, allocating a `ThreadId` slot for it) but
    /// `Thread.Start` has not yet been called, so no IL has executed on this
    /// thread. The scheduler never picks `NotStarted` threads; `StartInternal`
    /// flips the status to `Runnable` after populating the bottom frame with
    /// the user's delegate target. Lets us model state that lives on the
    /// managed `Thread` object before its first execution (notably
    /// `IsBackground`, which the thread-pool worker setup writes between the
    /// constructor call and `Start`) by keeping the per-thread record alive
    /// from construction time. Threads that are constructed and never started
    /// (e.g. a `new Thread(...)` reference that the guest then drops on the
    /// floor) remain `NotStarted` for the lifetime of the run; they do not
    /// contribute to deadlock detection beyond appearing in the stuck-threads
    /// description.
    ///
    /// Such a thread has no OS thread, and so no task in the kernel: CoreCLR's
    /// `Thread` constructor only records the thread (`SetupUnstartedThread`),
    /// and `pthread_create` is `Thread.Start`'s. `cpu` is the logical processor
    /// its task will run on once started, which the CPU rotation chose when the
    /// thread was constructed.
    | NotStarted of cpu : WoofWare.PosixKernel.CpuId
    /// This thread is blocked inside `Thread.Join`, waiting for the named
    /// thread to terminate. The wake comes from
    /// `Scheduler.onThreadTerminated`, which sweeps every
    /// `BlockedOnJoin (target, _)` whose `target` matches the terminating
    /// thread and flips them back to `Runnable`.
    ///
    /// `deadlineTicks = None` is an infinite wait (`Thread.Join()` /
    /// `Thread.Join(-1)` / `Timeout.Infinite`); `Some ms` is a finite
    /// timeout (`Thread.Join(int)` with a non-zero positive value),
    /// expressed as the absolute virtual-clock tick at which the
    /// wait expires. When `VirtualClockTicks` advances past the deadline and
    /// the thread is still parked, the driver fires a timeout wake
    /// (`Scheduler.fireJoinTimeout`): the optimistic `Int32 1` slot
    /// pushed at park time by the Join handler is rewritten to `Int32 0`
    /// (so the BCL's `Join(int)` returns `false`), and the status flips
    /// back to `Runnable`. Storing the deadline in the status itself
    /// rather than in a parallel map makes the invariant "no deadline
    /// once Runnable again" structural — a wake naturally forgets it.
    /// `Thread.Join(0)` is a non-blocking poll handled at the call site
    /// (no `BlockedOnJoin` transition); only `> 0` finite timeouts and
    /// `-1` infinite reach this variant.
    | BlockedOnJoin of target : ThreadId * deadlineTicks : int64 option
    /// This thread tried to access a type whose .cctor is currently being run by another
    /// thread. Per ECMA-335 II.10.5.3.3 it must wait for that thread to finish initialising
    /// the type before it can proceed.
    ///
    /// A thread never parks here when doing so would close a cycle of such waits: if
    /// `blocker` is itself parked `BlockedOnClassInit` on a thread that is parked on another,
    /// and that chain leads back to this thread, II.10.5.3.3 step 2.2.2 says this thread must
    /// proceed instead and see the type partially initialised. `ThreadState.classInitWaitChainReaches`
    /// is that check, and `loadClass` applies it before reporting `StateLoadResult.Blocked`.
    | BlockedOnClassInit of blocker : ThreadId
    /// This thread called `SystemNative_LowLevelMonitor_Acquire` (or transitioned out
    /// of `BlockedOnMonitorWait` and is now waiting to reacquire) on a monitor whose
    /// owner is another thread. The scheduler unblocks at most one such thread when
    /// the owner calls `Release` (or `Signal_Release`); FIFO order over the acquire
    /// queue is required for fairness of higher-level locks built on top of this
    /// primitive (e.g. `LowLevelLock`).
    | BlockedOnMonitorAcquire of monitor : LowLevelMonitorId
    /// This thread called `SystemNative_LowLevelMonitor_Wait` (infinite
    /// timeout) or `SystemNative_LowLevelMonitor_TimedWait` (finite
    /// timeout) and is sitting on the monitor's wait queue with the
    /// monitor temporarily released. A subsequent `Signal_Release` from
    /// another thread transitions the head of the wait queue to
    /// `BlockedOnMonitorAcquire`; reacquisition then runs through the
    /// normal acquire path.
    ///
    /// `deadlineTicks = None` is an infinite wait; `Some ms` is a finite
    /// timeout, expressed as the absolute virtual-clock tick at
    /// which the wait expires. When `VirtualClockTicks` advances to that
    /// point and the thread is still parked, the driver fires a timeout
    /// wake (`LowLevelMonitor.fireTimeout`): the thread is dequeued from
    /// the monitor's `WaitQueue`, moved to the `AcquireQueue` tail (or
    /// granted ownership directly if the monitor is unowned), and the
    /// `Int32 1` optimistic-signalled slot pushed at park time is
    /// rewritten to `Int32 0` so the BCL's `TimedWait` returns `false`.
    /// Storing the deadline in the status itself (rather than alongside
    /// in a separate map) makes "no deadline once the wake has fired"
    /// structural — the new status carries no deadline field.
    | BlockedOnMonitorWait of monitor : LowLevelMonitorId * deadlineTicks : int64 option
    /// This thread called `Monitor.Enter` (or its `TryEnter` cousin with a non-zero
    /// timeout) on an object whose SyncBlock is `Held` by a different thread, and
    /// is parked at the SyncBlock's `AcquireQueue`. The lock owner's eventual
    /// `Monitor.Exit` transfers ownership directly to the FIFO head of the queue,
    /// flipping that thread back to `Runnable` already holding the lock — mirroring
    /// the `LowLevelMonitor` ownership-transfer model so the resumed thread's IL
    /// continues past the `Enter` call site already owning the SyncBlock.
    ///
    /// `deadlineTicks = None` is an infinite acquire (`Monitor.Enter(obj)` /
    /// `Monitor.TryEnter(obj, Timeout.Infinite)`); `Some ms` is a finite
    /// timeout (`Monitor.TryEnter(obj, ms)` with `ms > 0`), expressed as the
    /// absolute virtual-clock tick at which the timed acquire expires.
    /// Only the `TryEnter_Slowpath` path produces `Some _` — the fast-path
    /// short-circuits zero-timeout contention and parks infinite-timeout
    /// contention with `None` directly. When `VirtualClockTicks` advances past
    /// the deadline and the thread is still parked, the driver fires
    /// `SyncBlockMonitor.fireAcquireTimeout`: the thread is dequeued from the
    /// SyncBlock's `AcquireQueue`, the optimistic `Int32 1` (acquired) slot
    /// pushed at park time is rewritten to `Int32 0` (timed out), and the
    /// status flips back to `Runnable`. Storing the deadline in the status
    /// itself rather than in a parallel map makes the invariant "no deadline
    /// once Runnable again" structural — a wake naturally forgets it.
    | BlockedOnSyncBlockAcquire of lockObject : ManagedHeapAddress * deadlineTicks : int64 option
    /// This thread called `Monitor.Wait` on an object's SyncBlock and is parked at
    /// the SyncBlock's `WaitQueue` with the lock fully released. A subsequent
    /// `Monitor.Pulse` / `PulseAll` from another thread (or a spurious wake)
    /// transitions the head of the wait queue onto the SyncBlock's `AcquireQueue`
    /// carrying its prior reentrancy depth as a `Some depth` snapshot; the resumed
    /// thread becomes `BlockedOnSyncBlockAcquire` until the current owner's `Exit`
    /// hands ownership over, at which point its `ReentrancyCount` is restored to
    /// the snapshotted depth and the IL resumes past the `Wait` call site already
    /// re-owning the lock. Parallel with `BlockedOnMonitorWait` but for managed
    /// SyncBlocks rather than `LowLevelMonitor`.
    ///
    /// `deadlineTicks = None` is an infinite wait (`Monitor.Wait(obj)` / managed
    /// `Timeout.Infinite`); `Some ms` is a finite timeout
    /// (`Monitor.Wait(obj, ms)`), expressed as the absolute virtual-clock
    /// millisecond at which the wait expires. When `VirtualClockTicks` advances
    /// past the deadline and the thread is still parked, the driver fires a
    /// timeout wake (`SyncBlockMonitor.fireWaitTimeout`): the thread is dequeued
    /// from the SyncBlock's `WaitQueue`, routed through the same reacquire
    /// path that `pulse`/`spuriousWake` use (carrying the snapshot depth into
    /// the new owner/AcquireQueue entry), and the optimistic `Int32 1`
    /// (signalled) slot pushed at park time is rewritten to `Int32 0`
    /// (timed out). Storing the deadline in the status itself rather than
    /// in a parallel map makes the invariant "no deadline once Runnable
    /// again" structural — a wake naturally forgets it.
    | BlockedOnSyncBlockWait of lockObject : ManagedHeapAddress * deadlineTicks : int64 option
    /// This thread called `WaitHandle.WaitOne` (via the `WaitHandle_WaitOneCore`
    /// QCall) on a wait handle whose count was zero / unsignalled, and is
    /// parked at the handle's FIFO `WaitQueue`. A subsequent state change that
    /// produces a wake (semaphore `Release`, event `Set`, mutex unlock) flips
    /// the head of the queue back to `Runnable`; the IL `WaitOne` call site
    /// has already advanced past itself, so when the scheduler picks the woken
    /// thread it resumes with `WAIT_OBJECT_0` already on the evaluation stack.
    /// Single-handle blocking only; `BlockedOnWaitHandles` is the multi-handle
    /// counterpart.
    ///
    /// `deadlineTicks = None` is an infinite wait (Win32 `INFINITE` / managed
    /// `Timeout.Infinite`); `Some ms` is a finite timeout, expressed as the
    /// absolute virtual-clock tick at which the wait expires. When
    /// `VirtualClockTicks` advances to that point and the thread is still
    /// parked, the driver fires a timeout wake (`WaitHandle.fireTimeout`):
    /// the thread is dequeued from the handle's `WaitQueue`, the
    /// `WAIT_OBJECT_0` slot pushed at park time is rewritten to
    /// `WAIT_TIMEOUT`, and the status flips back to `Runnable`. Storing the
    /// deadline in the status itself (rather than alongside in a separate
    /// map) makes the invariant "no deadline once Runnable again" structural
    /// — a wake naturally forgets it.
    ///
    /// `alertability` records which kind of wait the guest asked for; it is what
    /// `Thread.ThreadState` needs to know, and has no effect on the wake.
    | BlockedOnWaitHandle of handle : WaitHandleId * deadlineTicks : int64 option * alertability : WaitAlertability
    /// This thread called `WaitHandle.WaitAny` / `WaitAll` (via the
    /// `WaitHandle_WaitMultipleIgnoringSyncContext` QCall) and could not be
    /// satisfied immediately, so it is parked at the FIFO tail of *every* named
    /// handle's `WaitQueue` (once per distinct handle — `handles` may repeat an
    /// entry for a wait-any, and the index reported to the guest is recovered
    /// from this list rather than from queue membership).
    ///
    /// `waitAll = false` (wait-any) is satisfied by any one handle becoming
    /// acquirable. `waitAll = true` requires every handle to be simultaneously
    /// acquirable, and acquires them atomically; duplicate handles are
    /// rejected for that mode (with a guest `DuplicateWaitObjectException`,
    /// as CoreCLR raises), so `handles` is distinct whenever `waitAll` is
    /// set.
    ///
    /// Unlike the single-handle case, the value the guest sees is not known at
    /// park time — a wait-any returns `WAIT_OBJECT_0 + index` for whichever
    /// handle satisfied it. The waker therefore rewrites the optimistic
    /// `WAIT_OBJECT_0` slot pushed at park time, exactly as the timeout path
    /// does. A multi-wait is the only waiter kind whose *signal* wake rewrites
    /// the slot; a single-handle wake still leaves it untouched.
    ///
    /// A parked multi-waiter that is not currently satisfiable stays queued
    /// while the handles it is queued on become signalled and are handed to
    /// other waiters — see the weakened queue invariants documented on
    /// `SemaphoreState` / `MutexState` / `EventState`.
    ///
    /// `deadlineTicks` has the same meaning as on `BlockedOnWaitHandle`: `None`
    /// for `INFINITE`, `Some ms` for an absolute virtual-clock deadline, at
    /// which `WaitHandle.fireMultipleTimeout` dequeues the thread from every
    /// handle it is registered on and rewrites its slot to `WAIT_TIMEOUT`.
    | BlockedOnWaitHandles of handles : WaitHandleId list * waitAll : bool * deadlineTicks : int64 option
    /// This thread called `Thread.Sleep` (routed via the `ThreadNative_Sleep`
    /// QCall) and is parked against the virtual clock with no associated
    /// wait-queue or signalling primitive. There is no per-primitive FIFO
    /// here because the wake is purely time-driven: the scheduler advances
    /// `VirtualClockTicks` one tick at a time, and once it crosses the deadline
    /// the driver fires `Scheduler.fireSleepTimeout`, which flips the status
    /// back to `Runnable`. The IL `Sleep(int)` call site has already
    /// advanced past itself (Sleep returns `void`, so there is no
    /// eval-stack slot to rewrite at park time — distinguishes this from
    /// `BlockedOnJoin`/`BlockedOnSyncBlockWait` et al., which use the
    /// optimistic-push-then-rewrite pattern).
    ///
    /// `deadlineTicks = None` is an infinite sleep (`Thread.Sleep(-1)` /
    /// `Timeout.Infinite`), which currently parks the thread forever
    /// because `Thread.Interrupt` is not yet implemented (a future slice
    /// that wires interrupt will be the only way out of an infinite
    /// sleep — matching real CoreCLR semantics). `Some ms` is a finite
    /// timeout (`Thread.Sleep(ms)` with `ms > 0`), expressed as the
    /// absolute virtual-clock tick at which the sleep expires.
    /// `Thread.Sleep(0)` does not produce a `BlockedOnSleep` transition
    /// at all: it is a no-op handled inline at the call site (the BCL
    /// uses it as a yield hint; PawPrint has no preemption to invoke).
    /// Storing the deadline in the status itself rather than in a
    /// parallel map makes the invariant "no deadline once Runnable
    /// again" structural — a wake naturally forgets it.
    | BlockedOnSleep of deadlineTicks : int64 option
    /// This thread is parked inside a blocking syscall, and will run again only when that
    /// syscall can be finished. Today that is `SystemNative_WaitForSocketEvents` (`epoll_wait`
    /// on Linux, `kevent` on Darwin), waiting for an event on some descriptor registered with a
    /// socket event port, and `SystemNative_FLock` without `LOCK_NB`, waiting for a lock another
    /// open file description holds.
    ///
    /// **Carries nothing**, not even which syscall. What the thread waits for is the
    /// `ParkedSyscall` its task holds, which the emulated kernel must have anyway — the
    /// re-entry finishes the call from it, and `UnixDescriptor.close` refuses a close that would
    /// strand a waiter, a rule it can only apply to a park it can see. A payload here would be a
    /// second copy of that record with nothing keeping the two equal, read by the sweep while
    /// the completion read the record.
    ///
    /// One case rather than one per syscall, for the same reason: the syscall's identity is in
    /// the record, and every exhaustive match over this type would otherwise answer the same
    /// thing once per parking syscall. That the answers really are the same is forced rather
    /// than observed — a parking syscall completes by writing through the caller's own
    /// pointers, which PawPrint can only do from the caller's frame, so every one of them parks
    /// re-entrantly, keeping its native frame and leaving its program counter naming the call.
    /// A future syscall that broke that would need its own status, which is a change the
    /// compiler drives from here.
    ///
    /// **Carries no deadline**, and neither park can time out, so `RunningProgram.dueDeadline` answers
    /// `None` and the clock can never wake such a thread. `Interop.Sys.WaitForSocketEvents`
    /// takes no timeout parameter on any CoreLib flavour and both PAL implementations wait
    /// indefinitely — `epoll_wait(port, events, *count, -1)` and
    /// `kevent(port, NULL, 0, events, n, NULL)`. A parking syscall that *does* take a timeout
    /// puts the deadline in its record, where a client reads it as data.
    ///
    /// **Signal delivery must not wake such a thread.** Both PALs retry `EINTR` in their native
    /// loops — the socket wait in its own, and `while ((result = flock(...)) < 0 && errno ==
    /// EINTR);` (pal_io.c) — so no managed caller can observe `EINTR` from either.
    ///
    /// The wake is the driver's syscall wakes (`MultiProgram.advance`), one sweep for every
    /// parking syscall: it asks each parked task's record what it is waiting for and the kernel
    /// whether that has happened, then flips the thread back to `Runnable`; the handler re-enters
    /// and finishes the call itself.
    | BlockedInSyscall
    /// This thread has executed its final `ret`; it will never run again. Its state is kept
    /// only so other threads can observe termination (e.g. to satisfy Join).
    | Terminated
    /// PawPrint-internal auxiliary thread, idle between the pieces of guest IL
    /// the runtime hands it, and never picked by the scheduler while idle. The
    /// dispatcher thread spawned by `SystemNative_InitializeTerminalAndSignalHandling`
    /// is the current (and only) inhabitant: it mirrors real CoreCLR's
    /// `SignalHandlerLoop` pthread, which sits blocked in a native `read` until
    /// a signal arrives; its task sleeps in that read in the kernel, which
    /// `SignalDispatch` makes and finishes for it. `SignalDispatch` moves it to
    /// `Runnable` onto a handler frame and back to `Parked` when that frame
    /// returns.
    ///
    /// The difference from `NotStarted` is that no `Thread.Start` call will ever
    /// fire to flip it to `Runnable`. A managed `Thread` object need not back it,
    /// but one can: guest code running on the dispatcher that reads
    /// `Thread.CurrentThread` binds one, which outlives the handler.
    ///
    /// A permanently-`Parked` thread is no obstacle to the run ending: it does
    /// not keep the process alive (`ThreadStatus.keepsProcessAlive`), and the
    /// driver reports a deadlock only while some thread does.
    | Parked
    /// The entry thread after `Main` has returned. CoreCLR's `RunMainPost` blocks the
    /// entry thread in `ThreadStore::WaitForOtherThreads` until no other foreground thread
    /// is alive, and only then does the process exit; this is that wait. The thread never
    /// runs again — its final frame stays in place — but it is *not* dead: a `Join` on it
    /// blocks for as long as the process lasts, exactly as on real .NET.
    ///
    /// `WaitForOtherThreads` makes the waiting thread background before it waits, so a
    /// thread in this status has `IsBackground = true` unless a worker has since set it
    /// back — in which case it holds the process open again, as on real .NET, where that
    /// is a hang.
    ///
    /// Only the entry thread ever holds this status, and only `Program.stepPrepared` puts
    /// it there. Nothing takes it out again: the run ends with `NormalExit` at the first
    /// tick at which no foreground thread `keepsProcessAlive`.
    | WaitingForForegroundThreads

[<RequireQualifiedAccess>]
module ThreadStatus =
    /// True iff the thread has no live frames — the state set up by
    /// `allocateUnstartedThread` / `allocateParkedThread` and restored by
    /// `reParkDispatcher`. Callers reading `threadState.MethodState` /
    /// `ActiveAssemblyFullName` / `ActiveMethodState` must check this (or
    /// `TryActiveMethodState`) first to avoid failing on a frameless thread.
    ///
    /// `Terminated` is *not* frame-less: a terminating thread keeps its
    /// final frames around so other threads can observe state for Join
    /// (and so the debugger can show what was running when the thread
    /// ended). The set is therefore exactly `NotStarted` and `Parked`,
    /// the two states a thread enters before any IL has executed on it.
    let hasNoActiveFrame (status : ThreadStatus) : bool =
        // Fully-enumerated match (not `| _ -> false`) so a new frameless
        // `ThreadStatus` variant fires an exhaustiveness error here instead of
        // silently masking bugs in the dozens of callers that read frame data
        // behind this guard.
        match status with
        | ThreadStatus.NotStarted _ -> true
        | ThreadStatus.Parked -> true
        | ThreadStatus.Runnable -> false
        | ThreadStatus.Terminated -> false
        | ThreadStatus.WaitingForForegroundThreads -> false
        | ThreadStatus.BlockedOnJoin _ -> false
        | ThreadStatus.BlockedOnClassInit _ -> false
        | ThreadStatus.BlockedOnMonitorAcquire _ -> false
        | ThreadStatus.BlockedOnMonitorWait _ -> false
        | ThreadStatus.BlockedOnSyncBlockAcquire _ -> false
        | ThreadStatus.BlockedOnSyncBlockWait _ -> false
        | ThreadStatus.BlockedOnWaitHandle _ -> false
        | ThreadStatus.BlockedOnWaitHandles _ -> false
        | ThreadStatus.BlockedOnSleep _ -> false
        | ThreadStatus.BlockedInSyscall -> false

    /// True iff a thread in this status parked with its program counter already advanced
    /// *past* the call that blocked it, so the active frame's `IlOpIndex` names the
    /// instruction after the blocking call rather than the call itself.
    ///
    /// Every blocking QCall handler advances the caller's PC before parking, so that the
    /// wake resumes after the call — `Scheduler.blockOnSleep` states that contract and
    /// notes it is shared by "every other QCall handler that blocks" — and
    /// `dispatchNative` then pops the native frame on `Completed`. So for these statuses
    /// the blocking call site is one instruction back, and reporting the raw PC names the
    /// *next* statement.
    ///
    /// `BlockedOnClassInit` is the exception, and for the opposite reason: the dispatcher
    /// leaves the native frame on the stack so the handler can be re-entered
    /// when the `.cctor` lock is released (see `NativeHandlerResult.BlockedOnClassInit`).
    /// Nothing has been popped and no PC has advanced.
    ///
    /// `BlockedInSyscall` answers the same way, and for the same reason: a parking syscall
    /// completes by writing through the caller's own pointers, which can only be done from the
    /// caller's frame, so every one of them parks re-entrantly — leaving its native frame in
    /// place and its caller's PC alone — rather than the wake having to reach into a frame it
    /// does not own from another thread's step.
    ///
    /// Only diagnostics consume this; nothing about execution may depend on it. Callers
    /// must still confirm that the preceding instruction really is a call before stepping
    /// back onto it, because this classifier is a statement about how a status is *reached*
    /// and cannot see the frame it is asked about.
    let parksPastTheBlockingCall (status : ThreadStatus) : bool =
        // Fully enumerated, like `hasNoActiveFrame` above, so a new `ThreadStatus`
        // forces an answer here rather than silently inheriting one.
        match status with
        | ThreadStatus.NotStarted _ -> false
        | ThreadStatus.Parked -> false
        | ThreadStatus.Runnable -> false
        | ThreadStatus.Terminated -> false
        | ThreadStatus.WaitingForForegroundThreads -> false
        | ThreadStatus.BlockedOnClassInit _ -> false
        | ThreadStatus.BlockedInSyscall -> false
        | ThreadStatus.BlockedOnJoin _ -> true
        | ThreadStatus.BlockedOnMonitorAcquire _ -> true
        | ThreadStatus.BlockedOnMonitorWait _ -> true
        | ThreadStatus.BlockedOnSyncBlockAcquire _ -> true
        | ThreadStatus.BlockedOnSyncBlockWait _ -> true
        | ThreadStatus.BlockedOnWaitHandle _ -> true
        | ThreadStatus.BlockedOnWaitHandles _ -> true
        | ThreadStatus.BlockedOnSleep _ -> true

    /// True iff a thread in this status is one the process waits for before it can exit,
    /// provided the thread is foreground: it has been started and has not finished. This is
    /// the population CoreCLR's `ThreadStore::OtherThreadsComplete` counts — every thread in
    /// the store, less the unstarted and the dead — and `Program.stepPrepared` ends the run
    /// once `Main` has returned and no foreground thread answers true here.
    ///
    /// `Parked` is false because such a thread stands for a pthread the runtime owns rather
    /// than a managed thread in the store. `WaitingForForegroundThreads` is true: the waiting
    /// entry thread is in the store and is counted like any other, and what normally excludes
    /// it is the background flag `WaitForOtherThreads` sets on it — which a worker can clear,
    /// after which the process waits for a thread that will never finish, as on real .NET.
    let keepsProcessAlive (status : ThreadStatus) : bool =
        // Fully enumerated, like the two above, so a new `ThreadStatus` must say whether the
        // process waits for it.
        match status with
        | ThreadStatus.NotStarted _ -> false
        | ThreadStatus.Terminated -> false
        | ThreadStatus.Parked -> false
        | ThreadStatus.WaitingForForegroundThreads -> true
        | ThreadStatus.Runnable -> true
        | ThreadStatus.BlockedOnJoin _ -> true
        | ThreadStatus.BlockedOnClassInit _ -> true
        | ThreadStatus.BlockedOnMonitorAcquire _ -> true
        | ThreadStatus.BlockedOnMonitorWait _ -> true
        | ThreadStatus.BlockedOnSyncBlockAcquire _ -> true
        | ThreadStatus.BlockedOnSyncBlockWait _ -> true
        | ThreadStatus.BlockedOnWaitHandle _ -> true
        | ThreadStatus.BlockedOnWaitHandles _ -> true
        | ThreadStatus.BlockedOnSleep _ -> true
        | ThreadStatus.BlockedInSyscall -> true

    /// True iff a thread in this status has an OS thread, and so a task in the kernel: it has
    /// been started and has not exited. `Parked` is true, because the signal dispatcher stands
    /// for the pthread System.Native creates when it initialises signal handling.
    let hasOsThread (status : ThreadStatus) : bool =
        // Fully enumerated, like the ones above, so a new `ThreadStatus` must say whether the
        // kernel has a task for it.
        match status with
        | ThreadStatus.NotStarted _ -> false
        | ThreadStatus.Terminated -> false
        | ThreadStatus.Parked -> true
        | ThreadStatus.WaitingForForegroundThreads -> true
        | ThreadStatus.Runnable -> true
        | ThreadStatus.BlockedOnJoin _ -> true
        | ThreadStatus.BlockedOnClassInit _ -> true
        | ThreadStatus.BlockedOnMonitorAcquire _ -> true
        | ThreadStatus.BlockedOnMonitorWait _ -> true
        | ThreadStatus.BlockedOnSyncBlockAcquire _ -> true
        | ThreadStatus.BlockedOnSyncBlockWait _ -> true
        | ThreadStatus.BlockedOnWaitHandle _ -> true
        | ThreadStatus.BlockedOnWaitHandles _ -> true
        | ThreadStatus.BlockedOnSleep _ -> true
        | ThreadStatus.BlockedInSyscall -> true

    /// What `Thread.ThreadState` reports on `runtime` for a thread in this status whose
    /// `IsBackground` flag is `isBackground` and whose `ThreadState.InWaitSleepJoin` is
    /// `inWaitSleepJoin`: CoreCLR's `ThreadNative_GetThreadState` (comsynchronizable.cpp), which
    /// every row below was measured against on real .NET 10.
    ///
    /// .NET 11 reports the same bits, except that it reports `WaitSleepJoin` exactly when its
    /// managed `WaitSubsystem` has set `TS_WaitSleepJoin`, which is `inWaitSleepJoin`: no native
    /// wait sets that bit, so the entry thread waiting for foreground threads reads
    /// `Background | Stopped` alone (measured on 11.0.0-rc.1). On Unix that subsystem makes every
    /// sleep, join and wait-handle wait. Only a started, live thread can be in such a wait, so
    /// `inWaitSleepJoin` must be `false` for any other.
    ///
    /// On .NET 10, whose CoreLib cannot set it, `inWaitSleepJoin` must be `false`, and
    /// `WaitSleepJoin` is CoreCLR's `TS_Interruptible`, which only an *alertable* wait sets:
    /// `Sleep`, `Join`, `Monitor.Enter`/`Wait`, and a wait-handle wait whose `WaitAlertability`
    /// says so. A thread parked on a class initialiser, on a `LowLevelMonitor` (a plain pthread
    /// P/Invoke), in a non-alertable wait-handle wait (such as an idle thread-pool worker's) or
    /// inside a blocking syscall reads as running.
    ///
    /// A dead thread reads `Stopped` alone whatever `isBackground` says, because CoreCLR
    /// clears `TS_Background` on death. The entry thread waiting for foreground threads reads
    /// `Stopped` too, but keeps its other bits: `WaitForOtherThreads` marks it
    /// `TS_ReportDead` and then waits alertably. The idle signal dispatcher reads as running,
    /// as `SignalHandlerLoop` does while blocked in its native `read`.
    let managedThreadState
        (runtime : EmulatedRuntime)
        (isBackground : bool)
        (inWaitSleepJoin : bool)
        (status : ThreadStatus)
        : System.Threading.ThreadState
        =
        let background =
            if isBackground then
                System.Threading.ThreadState.Background
            else
                System.Threading.ThreadState.Running

        if inWaitSleepJoin then
            match runtime, status with
            | EmulatedRuntime.Net10, _ ->
                failwith "managedThreadState: .NET 10's CoreLib cannot set InWaitSleepJoin, which is .NET 11's"
            | _, ThreadStatus.NotStarted _
            | _, ThreadStatus.Terminated ->
                failwith
                    $"managedThreadState: a thread in status %O{status} cannot be inside .NET 11's managed wait (InWaitSleepJoin)"
            | EmulatedRuntime.Net11, _ -> ()

        // .NET 10's answer. Fully enumerated, like the ones above, so a new `ThreadStatus` must
        // say what the guest sees.
        let fromStatus =
            match status with
            | ThreadStatus.Runnable -> background
            | ThreadStatus.NotStarted _ -> System.Threading.ThreadState.Unstarted ||| background
            | ThreadStatus.Terminated -> System.Threading.ThreadState.Stopped
            | ThreadStatus.WaitingForForegroundThreads ->
                System.Threading.ThreadState.Stopped
                ||| System.Threading.ThreadState.WaitSleepJoin
                ||| background
            | ThreadStatus.BlockedOnWaitHandle (_, _, WaitAlertability.NonAlertable) -> background
            | ThreadStatus.BlockedOnWaitHandle (_, _, WaitAlertability.Alertable)
            | ThreadStatus.BlockedOnJoin _
            | ThreadStatus.BlockedOnSleep _
            | ThreadStatus.BlockedOnWaitHandles _
            | ThreadStatus.BlockedOnSyncBlockAcquire _
            | ThreadStatus.BlockedOnSyncBlockWait _ -> System.Threading.ThreadState.WaitSleepJoin ||| background
            | ThreadStatus.BlockedOnClassInit _
            | ThreadStatus.BlockedOnMonitorAcquire _
            | ThreadStatus.BlockedOnMonitorWait _
            | ThreadStatus.BlockedInSyscall
            | ThreadStatus.Parked -> background

        match runtime with
        | EmulatedRuntime.Net10 -> fromStatus
        | EmulatedRuntime.Net11 ->
            let managedWait =
                if inWaitSleepJoin then
                    System.Threading.ThreadState.WaitSleepJoin
                else
                    System.Threading.ThreadState.Running

            (fromStatus &&& ~~~System.Threading.ThreadState.WaitSleepJoin) ||| managedWait


/// The live frames of a thread, split into the active frame and the enclosing/inactive
/// frames.
///
/// Invariant: when `Active (FrameId activeRaw, _, inactiveFrames)`, `activeRaw` is never
/// a key in `inactiveFrames`.
// Keeping the active frame directly on the thread state makes active-frame reads and updates
// O(1) without walking or copying a persistent tree, while keeping `ThreadState` purely
// immutable and snapshottable. Inactive frames are keyed by the raw integer inside `FrameId`
// so non-active lookups use F#'s primitive `int` comparison rather than generic structural
// comparison.
[<Struct ; RequireQualifiedAccess>]
type LiveFrames =
    /// A thread with no live frames (`NotStarted` or `Parked`, or a test stub).
    | Empty
    /// A thread with at least one live frame: its active frame plus all other live frames.
    | Active of activeId : FrameId * activeFrame : MethodState * inactiveFrames : Map<int, MethodState>

type ThreadState =
    {
        // TODO: thread-local storage, synchronisation state, exception handling context
        _Frames : LiveFrames
        _NextFrameId : int
        Status : ThreadStatus
        /// Mirrors the CoreCLR `Thread.IsBackground` flag, written by the
        /// `ThreadNative_SetIsBackground` QCall and read back by its getter.
        /// Once `Main` has returned, the process ends at the first tick at
        /// which no thread with this `false` still `keepsProcessAlive`
        /// (`Program.stepPrepared`), so setting it on a worker decides whether
        /// the process waits for that worker. Default `false` matches the BCL.
        IsBackground : bool
        /// Diagnostic mirror of the thread's name, populated when the guest
        /// invokes the `ThreadNative_InformThreadNameChange` QCall (i.e. via
        /// the managed `Thread.Name` setter). The canonical name lives in the
        /// managed `Thread._name` field; the BCL getter reads that field
        /// directly without consulting us, so this mirror is *not* an
        /// authoritative source for guest reads. It exists so PawPrint's
        /// debugger, tracing, and snapshot tooling can surface a thread's
        /// name without walking heap fields. Reflection-based writes to
        /// `_name` would not update this mirror, but such drift is invisible
        /// to guests because they read `_name`, not this field. `None` means
        /// the guest has either never set the name or has cleared it.
        Name : string option
        /// Threads this one must see run — or see leave the Runnable set — before the
        /// scheduler will choose it again. Empty for every thread that has not just yielded,
        /// and empty means eligible; `Scheduler.candidates` filters out any Runnable thread
        /// whose debt is still outstanding.
        ///
        /// This is `sched_yield(2)` semantics stated as data: an honoured `Thread.Yield()` /
        /// `Thread.Sleep(0)` sends the caller to the back of the run queue, and the queue is
        /// "everyone who was Runnable alongside me at that moment".
        /// `Scheduler.onStepOutcome` charges the debt (see `WhatWeDid.VoluntaryYield`);
        /// `Scheduler.dischargeYieldDebts`, applied by the driver to every retired step,
        /// removes members as they run.
        ///
        /// Bounded and self-clearing by construction. The set only ever shrinks, and `Scheduler.candidates` additionally
        /// intersects it with the live Runnable set at read time, so a member that blocks,
        /// parks or terminates stops counting even before its id is removed — no wake path
        /// needs a cleanup hook.
        ///
        /// A peer that never yields nonetheless *discharges* the debt by running. A rule
        /// that instead held a yielder out until
        /// its peers also yielded would let one non-yielding busy-waiter exclude it forever:
        /// `Thread.Yield(); f = true;` racing `while (!f) {}` would livelock under such a
        /// rule.
        YieldDebt : Set<ThreadId>
        /// Set by `Exception.PrepareForForeignExceptionRaise` and consumed by the next throw on
        /// this thread, which is the only reader. It means: the exception about to be raised is
        /// carrying frames restored from an earlier throw, so keep them instead of starting a
        /// fresh trace, and mark the last of them as the point where that earlier trace ended.
        ///
        /// `ExceptionDispatchInfo.Throw()` is the only thing that sets it, via
        /// `Exception.RestoreDispatchState` (Exception.CoreCLR.cs:145), and the `throw` that
        /// follows in the same method is what consumes it — so in practice the window in which
        /// this is `true` is a single guest instruction wide.
        ///
        /// This is CoreCLR's `TEF_ForeignExceptionRaise` (exstate.h:113), which likewise lives on
        /// the thread's exception state and not on the exception. It has to be per-thread rather
        /// than per-exception because the flag is set before the runtime knows which object will
        /// be raised: `RestoreDispatchState` runs to completion, and only then does `throw`
        /// nominate a target. Two threads rethrowing the same captured exception concurrently
        /// therefore do not interfere.
        ///
        /// A `ThreadState` field rather than kernel state: `EmulatedKernel` holds what the guest
        /// could learn by asking the OS, and nothing in this is OS-visible. It sits beside
        /// `IsBackground` as another per-thread runtime fact the guest can only influence
        /// indirectly.
        IsRaisingForeignException : bool
        /// CoreCLR's `TS_WaitSleepJoin`, which .NET 11's managed `WaitSubsystem` sets through the
        /// `ThreadNative_SetWaitSleepJoinState` QCall when this thread begins a wait, sleep or
        /// join, and clears through `ThreadNative_ClearWaitSleepJoinState` when it ends. Always
        /// `false` on .NET 10, whose CoreLib declares neither QCall.
        InWaitSleepJoin : bool
    }

    // --- Frame resolution primitives ---

    /// The next raw frame id that will be assigned to a newly created frame on this thread.
    member this.NextFrameId : int = this._NextFrameId

    /// The active frame's id, if this thread has any live frames.
    member this.TryActiveMethodState : FrameId option =
        match this._Frames with
        | LiveFrames.Empty -> None
        | LiveFrames.Active (activeId, _, _) -> Some activeId

    /// The active frame's id. Fails if this thread has no live frames; callers that may see a
    /// frameless thread should use `TryActiveMethodState`.
    member this.ActiveMethodState : FrameId =
        match this._Frames with
        | LiveFrames.Empty -> failwith "Thread has no active frame"
        | LiveFrames.Active (activeId, _, _) -> activeId

    /// The frame, if it is still live on this thread. A frame stops being live when it is unwound
    /// — by an ordinary return, or by exception dispatch passing through it — so a caller holding a
    /// `FrameId` across an operation that can unwind wants this rather than `getFrame`, which
    /// treats absence as a bug.
    static member tryGetFrame (frameId : FrameId) (s : ThreadState) : MethodState option =
        match s._Frames with
        | LiveFrames.Empty -> None
        | LiveFrames.Active (FrameId.FrameId activeRaw, activeFrame, inactiveFrames) ->
            let (FrameId.FrameId targetRaw) = frameId

            if targetRaw = activeRaw then
                Some activeFrame
            else
                Map.tryFind targetRaw inactiveFrames

    /// Whether `frameId` is currently live on this thread.
    static member hasFrame (frameId : FrameId) (s : ThreadState) : bool =
        match s._Frames with
        | LiveFrames.Empty -> false
        | LiveFrames.Active (FrameId.FrameId activeRaw, _, inactiveFrames) ->
            let (FrameId.FrameId targetRaw) = frameId
            targetRaw = activeRaw || Map.containsKey targetRaw inactiveFrames

    static member getFrame (frameId : FrameId) (s : ThreadState) : MethodState =
        match s._Frames with
        | LiveFrames.Empty -> failwith $"Frame %O{frameId} is not live in this thread"
        | LiveFrames.Active (FrameId.FrameId activeRaw, activeFrame, inactiveFrames) ->
            let (FrameId.FrameId targetRaw) = frameId

            if targetRaw = activeRaw then
                activeFrame
            else
                match Map.tryFind targetRaw inactiveFrames with
                | Some frame -> frame
                | None -> failwith $"Frame %O{frameId} is not live in this thread"

    static member setFrame (frameId : FrameId) (frame : MethodState) (s : ThreadState) : ThreadState =
        match s._Frames with
        | LiveFrames.Empty -> failwith $"Cannot update frame %O{frameId} because it is not live in this thread"
        | LiveFrames.Active (activeId, activeFrame, inactiveFrames) ->
            let (FrameId.FrameId activeRaw) = activeId
            let (FrameId.FrameId targetRaw) = frameId

            if targetRaw = activeRaw then
                { s with
                    _Frames = LiveFrames.Active (activeId, frame, inactiveFrames)
                }
            else
                let updatedInactive =
                    inactiveFrames
                    |> Map.change
                        targetRaw
                        (fun existing ->
                            match existing with
                            | None -> failwith $"Cannot update frame %O{frameId} because it is not live in this thread"
                            | Some _ -> Some frame
                        )

                { s with
                    _Frames = LiveFrames.Active (activeId, activeFrame, updatedInactive)
                }

    static member mapFrame (frameId : FrameId) (f : MethodState -> MethodState) (s : ThreadState) : ThreadState =
        match s._Frames with
        | LiveFrames.Empty -> failwith $"Frame %O{frameId} is not live in this thread"
        | LiveFrames.Active (activeId, activeFrame, inactiveFrames) ->
            let (FrameId.FrameId activeRaw) = activeId
            let (FrameId.FrameId targetRaw) = frameId

            if targetRaw = activeRaw then
                { s with
                    _Frames = LiveFrames.Active (activeId, f activeFrame, inactiveFrames)
                }
            else
                let updatedInactive =
                    inactiveFrames
                    |> Map.change
                        targetRaw
                        (fun existing ->
                            match existing with
                            | None -> failwith $"Frame %O{frameId} is not live in this thread"
                            | Some frame -> Some (f frame)
                        )

                { s with
                    _Frames = LiveFrames.Active (activeId, activeFrame, updatedInactive)
                }

    /// Replaces the active frame's `MethodState` without changing which frame is active.
    /// Fails if this thread has no live frames.
    static member setActiveFrameValue (frame : MethodState) (s : ThreadState) : ThreadState =
        match s._Frames with
        | LiveFrames.Empty -> failwith "Cannot update active frame because this thread has no live frames"
        | LiveFrames.Active (activeId, _, inactiveFrames) ->
            { s with
                _Frames = LiveFrames.Active (activeId, frame, inactiveFrames)
            }

    static member appendFrame (frame : MethodState) (s : ThreadState) : FrameId * ThreadState =
        match s._Frames with
        | LiveFrames.Empty ->
            failwith
                "Cannot append frame to a thread with no active frame; use replaceFrames to install the initial frame"
        | LiveFrames.Active (activeId, activeFrame, inactiveFrames) ->
            let (FrameId.FrameId activeRaw) = activeId
            let newRaw = s._NextFrameId

            if newRaw = activeRaw then
                failwith $"NextFrameId %d{newRaw} collides with active frame %O{activeId}"

            let newId = FrameId.FrameId newRaw

            let s =
                { s with
                    _NextFrameId = newRaw + 1
                    _Frames = LiveFrames.Active (activeId, activeFrame, inactiveFrames |> Map.add newRaw frame)
                }

            newId, s

    /// Appends `callee` as a new frame and makes it the active frame.
    /// Fails if this thread has no active frame; use `replaceFrames` to install the initial frame.
    static member pushActiveFrame (callee : MethodState) (s : ThreadState) : FrameId * ThreadState =
        match s._Frames with
        | LiveFrames.Empty ->
            failwith
                "Cannot push active frame onto a thread with no active frame; use replaceFrames to install the initial frame"
        | LiveFrames.Active (FrameId.FrameId oldActiveRaw, oldActiveFrame, inactiveFrames) ->
            let newRaw = s._NextFrameId

            if newRaw = oldActiveRaw then
                failwith $"NextFrameId %d{newRaw} collides with active frame %O{FrameId.FrameId oldActiveRaw}"

            let newId = FrameId.FrameId newRaw

            let s =
                { s with
                    _NextFrameId = newRaw + 1
                    _Frames = LiveFrames.Active (newId, callee, inactiveFrames |> Map.add oldActiveRaw oldActiveFrame)
                }

            newId, s

    /// Replaces the current active frame with `updatedCaller`, appends `callee` as a new frame,
    /// and makes `callee` the active frame.
    /// Fails if this thread has no active frame; use `replaceFrames` to install the initial frame.
    static member pushActiveFrameWithCaller
        (updatedCaller : MethodState)
        (callee : MethodState)
        (s : ThreadState)
        : FrameId * ThreadState
        =
        match s._Frames with
        | LiveFrames.Empty ->
            failwith
                "Cannot push active frame onto a thread with no active frame; use replaceFrames to install the initial frame"
        | LiveFrames.Active (FrameId.FrameId oldActiveRaw, _, inactiveFrames) ->
            let newRaw = s._NextFrameId

            if newRaw = oldActiveRaw then
                failwith $"NextFrameId %d{newRaw} collides with active frame %O{FrameId.FrameId oldActiveRaw}"

            let newId = FrameId.FrameId newRaw

            let s =
                { s with
                    _NextFrameId = newRaw + 1
                    _Frames = LiveFrames.Active (newId, callee, inactiveFrames |> Map.add oldActiveRaw updatedCaller)
                }

            newId, s

    static member removeFrame (frameId : FrameId) (s : ThreadState) : ThreadState =
        match s._Frames with
        | LiveFrames.Empty -> failwith $"Cannot remove frame %O{frameId} because it is not live in this thread"
        | LiveFrames.Active (activeId, activeFrame, inactiveFrames) ->
            let (FrameId.FrameId activeRaw) = activeId
            let (FrameId.FrameId targetRaw) = frameId

            if targetRaw = activeRaw then
                failwith $"Cannot remove active frame %O{frameId}; switch active frames first"

            let updatedInactive =
                inactiveFrames
                |> Map.change
                    targetRaw
                    (fun existing ->
                        match existing with
                        | None -> failwith $"Cannot remove frame %O{frameId} because it is not live in this thread"
                        | Some _ -> None
                    )

            { s with
                _Frames = LiveFrames.Active (activeId, activeFrame, updatedInactive)
            }

    static member setActiveFrame (frameId : FrameId) (s : ThreadState) : ThreadState =
        match s._Frames with
        | LiveFrames.Empty -> failwith $"Cannot make frame %O{frameId} active because it is not live in this thread"
        | LiveFrames.Active (activeId, activeFrame, inactiveFrames) ->
            let (FrameId.FrameId activeRaw) = activeId
            let (FrameId.FrameId targetRaw) = frameId

            if targetRaw = activeRaw then
                s
            else
                match Map.tryFind targetRaw inactiveFrames with
                | None -> failwith $"Cannot make frame %O{frameId} active because it is not live in this thread"
                | Some targetFrame ->
                    let newInactive =
                        inactiveFrames |> Map.remove targetRaw |> Map.add activeRaw activeFrame

                    { s with
                        _Frames = LiveFrames.Active (frameId, targetFrame, newInactive)
                    }

    /// Removes the currently active frame and makes `targetFrameId` the new active frame.
    /// Fails if this thread has no live frames, if `targetFrameId` is the active frame itself,
    /// or if `targetFrameId` is not live on this thread.
    static member popActiveFrameTo (targetFrameId : FrameId) (s : ThreadState) : ThreadState =
        match s._Frames with
        | LiveFrames.Empty ->
            failwith $"Cannot make frame %O{targetFrameId} active because it is not live in this thread"
        | LiveFrames.Active (FrameId.FrameId activeRaw, _, inactiveFrames) ->
            let (FrameId.FrameId targetRaw) = targetFrameId

            if targetRaw = activeRaw then
                failwith $"Cannot pop active frame %O{targetFrameId} onto itself"

            match Map.tryFind targetRaw inactiveFrames with
            | None -> failwith $"Cannot make frame %O{targetFrameId} active because it is not live in this thread"
            | Some targetFrame ->
                { s with
                    _Frames = LiveFrames.Active (targetFrameId, targetFrame, Map.remove targetRaw inactiveFrames)
                }

    static member replaceFrames (methodState : MethodState) (s : ThreadState) : ThreadState =
        let newRaw = s._NextFrameId

        { s with
            _Frames = LiveFrames.Active (FrameId.FrameId newRaw, methodState, Map.empty)
            _NextFrameId = newRaw + 1
        }

    /// Clears all live frames and resets `NextFrameId` to 0, leaving the thread frameless.
    static member clearFrames (s : ThreadState) : ThreadState =
        { s with
            _Frames = LiveFrames.Empty
            _NextFrameId = 0
        }

    /// All live frames on this thread in ascending `FrameId` order, including the active frame.
    /// Preserves each frame's object identity; intended for diagnostics, debugging, and tests
    /// rather than the execution hot path.
    static member liveFrames (s : ThreadState) : (FrameId * MethodState) array =
        match s._Frames with
        | LiveFrames.Empty -> Array.empty
        | LiveFrames.Active (activeId, activeFrame, inactiveFrames) ->
            let (FrameId.FrameId activeRaw) = activeId
            let result = Array.zeroCreate (1 + inactiveFrames.Count)
            let mutable i = 0
            let mutable activeInserted = false

            for KeyValue (rawId, frame) in inactiveFrames do
                if not activeInserted && activeRaw < rawId then
                    result.[i] <- activeId, activeFrame
                    i <- i + 1
                    activeInserted <- true

                result.[i] <- FrameId.FrameId rawId, frame
                i <- i + 1

            if not activeInserted then
                result.[i] <- activeId, activeFrame

            result

    // --- Derived operations (implemented via the primitives above) ---

    member this.MethodState : MethodState =
        match this._Frames with
        | LiveFrames.Empty -> failwith "Thread has no active frame"
        | LiveFrames.Active (_, activeFrame, _) -> activeFrame

    /// The definition identity of the assembly whose token space the running method's IL is spelled in.
    member this.ActiveAssemblyFullName : string =
        this.MethodState.ExecutingMethod.DeclaringAssemblyFullName

    member this.LiveFrameCount : int =
        match this._Frames with
        | LiveFrames.Empty -> 0
        | LiveFrames.Active (_, _, inactiveFrames) -> 1 + inactiveFrames.Count

    /// Constructs a frameless thread state for a status with no live frame (`NotStarted` or
    /// `Parked`). Fails if `ThreadStatus.hasNoActiveFrame status` is false.
    static member frameless (status : ThreadStatus) : ThreadState =
        if not (ThreadStatus.hasNoActiveFrame status) then
            failwith
                $"ThreadState.frameless: status %O{status} expects a live frame; only NotStarted and Parked threads may be frameless"

        ThreadState.framelessStub status

    /// Constructs a frameless stub thread state with an arbitrary status for unit tests that
    /// exercise status-only transitions without building method frames.
    static member internal framelessStub (status : ThreadStatus) : ThreadState =
        {
            _Frames = LiveFrames.Empty
            _NextFrameId = 0
            Status = status
            IsBackground = false
            Name = None
            YieldDebt = Set.empty
            IsRaisingForeignException = false
            InWaitSleepJoin = false
        }

    /// The caller must also make sure the thread has a task in the kernel
    /// (`UnixThreadLifecycle.spawn`, or the leader `EmulatedKernel.create`
    /// made), which is where its processor and OS thread id live. `ThreadState`
    /// cannot do that itself — `EmulatedKernel` is compiled after this file —
    /// and `EmulatedKernel.checkTaskInvariants` reports a thread without a
    /// task.
    static member New (methodState : MethodState) : ThreadState =
        {
            _Frames = LiveFrames.Active (FrameId.FrameId 0, methodState, Map.empty)
            _NextFrameId = 1
            Status = ThreadStatus.Runnable
            IsBackground = false
            Name = None
            YieldDebt = Set.empty
            IsRaisingForeignException = false
            InWaitSleepJoin = false
        }

    static member peekEvalStack (state : ThreadState) : EvalStackValue option =
        MethodState.peekEvalStack state.MethodState

    static member popFromEvalStack (state : ThreadState) : EvalStackValue * ThreadState =
        match state._Frames with
        | LiveFrames.Empty -> failwith "Cannot pop from evaluation stack because this thread has no active frame"
        | LiveFrames.Active (activeId, activeFrame, inactiveFrames) ->
            let ret, popped = activeFrame |> MethodState.popFromStack

            ret,
            { state with
                _Frames = LiveFrames.Active (activeId, popped, inactiveFrames)
            }

    static member pushToEvalStack (o : CliType) (frameId : FrameId) (state : ThreadState) : ThreadState =
        ThreadState.mapFrame frameId (MethodState.pushToEvalStack o) state

    static member pushToEvalStack' (e : EvalStackValue) (frameId : FrameId) (state : ThreadState) : ThreadState =
        ThreadState.mapFrame frameId (MethodState.pushToEvalStack' e) state

    static member pushToActiveEvalStack (o : CliType) (state : ThreadState) : ThreadState =
        match state._Frames with
        | LiveFrames.Empty -> failwith "Cannot push to evaluation stack because this thread has no active frame"
        | LiveFrames.Active (activeId, activeFrame, inactiveFrames) ->
            { state with
                _Frames = LiveFrames.Active (activeId, MethodState.pushToEvalStack o activeFrame, inactiveFrames)
            }

    static member pushToActiveEvalStack' (e : EvalStackValue) (state : ThreadState) : ThreadState =
        match state._Frames with
        | LiveFrames.Empty -> failwith "Cannot push to evaluation stack because this thread has no active frame"
        | LiveFrames.Active (activeId, activeFrame, inactiveFrames) ->
            { state with
                _Frames = LiveFrames.Active (activeId, MethodState.pushToEvalStack' e activeFrame, inactiveFrames)
            }

    static member jumpProgramCounter (bytes : int) (state : ThreadState) : ThreadState =
        match state._Frames with
        | LiveFrames.Empty -> failwith "Cannot jump program counter because this thread has no active frame"
        | LiveFrames.Active (activeId, activeFrame, inactiveFrames) ->
            { state with
                _Frames = LiveFrames.Active (activeId, MethodState.jumpProgramCounter bytes activeFrame, inactiveFrames)
            }

    static member advanceProgramCounter (state : ThreadState) : ThreadState =
        match state._Frames with
        | LiveFrames.Empty -> failwith "Cannot advance program counter because this thread has no active frame"
        | LiveFrames.Active (activeId, activeFrame, inactiveFrames) ->
            { state with
                _Frames = LiveFrames.Active (activeId, MethodState.advanceProgramCounter activeFrame, inactiveFrames)
            }

    static member loadArgument (i : int) (state : ThreadState) : ThreadState =
        match state._Frames with
        | LiveFrames.Empty -> failwith "Cannot load argument because this thread has no active frame"
        | LiveFrames.Active (activeId, activeFrame, inactiveFrames) ->
            { state with
                _Frames = LiveFrames.Active (activeId, MethodState.loadArgument i activeFrame, inactiveFrames)
            }

    static member setLocalVariable
        (frameId : FrameId)
        (localVariable : uint16)
        (value : CliType)
        (s : ThreadState)
        : ThreadState
        =
        match s._Frames with
        | LiveFrames.Empty -> failwith $"Frame %O{frameId} is not live in this thread"
        | LiveFrames.Active (activeId, activeFrame, inactiveFrames) ->
            let (FrameId.FrameId activeRaw) = activeId
            let (FrameId.FrameId targetRaw) = frameId

            if targetRaw = activeRaw then
                let updated =
                    { activeFrame with
                        LocalVariables = activeFrame.LocalVariables.SetItem (int<uint16> localVariable, value)
                    }

                { s with
                    _Frames = LiveFrames.Active (activeId, updated, inactiveFrames)
                }
            else
                let updatedInactive =
                    inactiveFrames
                    |> Map.change
                        targetRaw
                        (fun existing ->
                            match existing with
                            | None -> failwith $"Frame %O{frameId} is not live in this thread"
                            | Some frame ->
                                Some
                                    { frame with
                                        LocalVariables =
                                            frame.LocalVariables.SetItem (int<uint16> localVariable, value)
                                    }
                        )

                { s with
                    _Frames = LiveFrames.Active (activeId, activeFrame, updatedInactive)
                }

    static member setArgument
        (frameId : FrameId)
        (argument : uint16)
        (value : CliType)
        (s : ThreadState)
        : ThreadState
        =
        match s._Frames with
        | LiveFrames.Empty -> failwith $"Frame %O{frameId} is not live in this thread"
        | LiveFrames.Active (activeId, activeFrame, inactiveFrames) ->
            let (FrameId.FrameId activeRaw) = activeId
            let (FrameId.FrameId targetRaw) = frameId

            if targetRaw = activeRaw then
                let updated =
                    { activeFrame with
                        Arguments = activeFrame.Arguments.SetItem (int<uint16> argument, value)
                    }

                { s with
                    _Frames = LiveFrames.Active (activeId, updated, inactiveFrames)
                }
            else
                let updatedInactive =
                    inactiveFrames
                    |> Map.change
                        targetRaw
                        (fun existing ->
                            match existing with
                            | None -> failwith $"Frame %O{frameId} is not live in this thread"
                            | Some frame ->
                                Some
                                    { frame with
                                        Arguments = frame.Arguments.SetItem (int<uint16> argument, value)
                                    }
                        )

                { s with
                    _Frames = LiveFrames.Active (activeId, activeFrame, updatedInactive)
                }

    /// Look up the IL operation the thread's active frame is about to execute
    /// without modifying any state. Used by the PCT scheduler to classify the
    /// imminent op via `ContextSwitchPrior.ofIlOp` before deciding whether to
    /// demote the running thread; mirrors the dispatch pattern in
    /// `AbstractMachine.executeOneStep` but without the side-effecting machinery.
    ///
    /// Returns:
    ///   - `Some op` when the active frame has an `Il` body and the current
    ///     `IlOpIndex` is in its `Locations` map. This is the only case the
    ///     classifier can reason about; every other case carries no IL.
    ///   - `None` when the active frame's body is `InternalCall`, `PInvoke`,
    ///     or `RuntimeProvided _`. These dispatch through native handlers that
    ///     execute as a single atomic step from the scheduler's point of view,
    ///     and have no `IlOp` to classify. The caller (PCT) treats `None` as
    ///     "always-guest-visible" because native steps almost always have
    ///     observable effects (writes, I/O, syscalls).
    ///
    /// Fails loudly if:
    ///   - the thread has no active frame (`NotStarted`, `Parked`, or
    ///     `LiveFrames.Empty`) — calling this on a non-runnable thread is a caller
    ///     bug; the scheduler only peeks at Runnable threads.
    ///   - the body is `Abstract` — virtual dispatch should already have
    ///     resolved to a concrete override, so reaching this here mirrors
    ///     `AbstractMachine.executeOneStep`'s own BUG path for the same case.
    ///   - the body is `Il` but the `IlOpIndex` is missing from `Locations`
    ///     — same invariant the dispatch path asserts; surfacing it here
    ///     means a corrupted PC, not a missing IL handler.
    static member peekNextOp (state : ThreadState) : IlOp option =
        if ThreadStatus.hasNoActiveFrame state.Status then
            failwith
                $"ThreadState.peekNextOp: thread has no active frame (status: %O{state.Status}); the scheduler should only peek at threads with a live frame."

        let frame = state.MethodState

        match frame.ExecutingMethod.Body with
        | MethodBody.Il instr ->
            match instr.Locations.TryGetValue frame.IlOpIndex with
            | true, op -> Some op
            | false, _ ->
                failwith
                    $"ThreadState.peekNextOp: IlOpIndex %d{frame.IlOpIndex} is not in Locations for method %s{MethodOwner.describe frame.ExecutingMethod.Owner}.%s{frame.ExecutingMethod.Name}; the PC is corrupt."
        | MethodBody.InternalCall
        | MethodBody.PInvoke
        | MethodBody.RuntimeProvided _ -> None
        | MethodBody.MissingIl ->
            failwith
                $"ThreadState.peekNextOp: reached %s{MethodOwner.describe frame.ExecutingMethod.Owner}.%s{frame.ExecutingMethod.Name}, an IL method whose row names no body; callMethod refuses to push a frame for one."
        | MethodBody.AsyncIl _ ->
            failwith
                $"ThreadState.peekNextOp: reached %s{MethodOwner.describe frame.ExecutingMethod.Owner}.%s{frame.ExecutingMethod.Name}, whose frame carries runtime-async IL; IlMachineStateExecution.frameBody gives a frame that IL only as an IL body."
        | MethodBody.Abstract ->
            failwith
                $"ThreadState.peekNextOp: reached abstract method %s{MethodOwner.describe frame.ExecutingMethod.Owner}.%s{frame.ExecutingMethod.Name}; virtual dispatch should have resolved to a concrete override."

    /// Whether `thread` parking `BlockedOnClassInit holder` would close a cycle of
    /// class-initialisation waits: `holder` is parked `BlockedOnClassInit` on some thread,
    /// which is parked on another, and so on until the chain reaches `thread` itself.
    ///
    /// ECMA-335 II.10.5.3.3 step 2.2.1 tells a thread that finds a type's initialisation lock
    /// held to check "whether this thread or any thread waiting for this thread to complete
    /// already holds the lock", and step 2.2.2 that if so it must proceed rather than block,
    /// seeing the type partially initialised; CoreCLR's `DeadlockAwareLock::TryBeginEnterLock`
    /// is the same walk over holders and their blocking locks. This is the "any thread waiting
    /// for this thread" half of that test; the caller handles `holder = thread` itself.
    ///
    /// Only `BlockedOnClassInit` links are followed, as in CoreCLR: a holder parked on a monitor,
    /// a join or a syscall is "running free" as far as class initialisation is concerned, so the
    /// chain stops there and the answer is `false` (this thread blocks, and if that wait never
    /// ends the driver reports a deadlock). A holder that is `Runnable` also ends the chain: it
    /// may have been speculatively woken and be about to re-park, but it will then run this same
    /// check itself and find the cycle from its side.
    ///
    /// Fails if the walk revisits a thread other than `thread`, because a closed cycle of
    /// `BlockedOnClassInit` statuses that excludes the thread asking cannot exist: the thread
    /// which would have added its last link ran this check first and proceeded instead.
    static member classInitWaitChainReaches
        (thread : ThreadId)
        (holder : ThreadId)
        (threads : Map<ThreadId, ThreadState>)
        : bool
        =
        let rec walk (current : ThreadId) (visited : Set<ThreadId>) : bool =
            if current = thread then
                true
            elif visited.Contains current then
                failwith
                    $"ThreadState.classInitWaitChainReaches: threads %A{Set.toList visited} are parked BlockedOnClassInit in a cycle that does not include %O{thread}, which is asking whether to park behind %O{holder}. Such a cycle can never form, because whichever thread closed it should have proceeded instead of parking."
            else

            match Map.tryFind current threads with
            | None ->
                failwith
                    $"ThreadState.classInitWaitChainReaches: %O{thread} would park BlockedOnClassInit behind %O{holder}, but following that chain reached %O{current}, which has no thread state"
            | Some ts ->
                match ts.Status with
                | ThreadStatus.BlockedOnClassInit next -> walk next (visited.Add current)
                | ThreadStatus.Runnable
                | ThreadStatus.NotStarted _
                | ThreadStatus.Parked
                | ThreadStatus.Terminated
                | ThreadStatus.BlockedOnJoin _
                | ThreadStatus.BlockedOnMonitorAcquire _
                | ThreadStatus.BlockedOnMonitorWait _
                | ThreadStatus.BlockedOnSyncBlockAcquire _
                | ThreadStatus.BlockedOnSyncBlockWait _
                | ThreadStatus.BlockedOnWaitHandle _
                | ThreadStatus.BlockedOnWaitHandles _
                | ThreadStatus.BlockedOnSleep _
                | ThreadStatus.BlockedInSyscall
                | ThreadStatus.WaitingForForegroundThreads -> false

        walk holder Set.empty
