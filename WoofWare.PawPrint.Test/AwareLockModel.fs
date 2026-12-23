namespace WoofWare.PawPrint.Test

/// .NET 10's native monitor as CoreCLR writes it, to hold `SyncBlockMonitor` against: `AwareLock`,
/// and the parts of `SyncBlock` behind `Monitor.Wait` and `Pulse`, transliterated from `syncblk.h`,
/// `syncblk.inl`, `syncblk.cpp` and `threads.cpp`. A function or field with a C++ name is the C++
/// function or field of that name, over the same state word.
///
/// Of the interleavings CoreCLR allows, this takes the ones in which a thread is interrupted only
/// where it sleeps, but for one that is easier to say here than to avoid: a thread whose wait for the
/// lock times out unregisters as a waiter at that moment, and does the rest when it next runs. With
/// more than one processor the C++ spins; here a spin ends as soon as it has begun.
[<RequireQualifiedAccess>]
module AwareLockModel =

    /// `Thread::GetThreadId`, which is never 0.
    type Tid = int

    /// What a thread does once it has entered the lock.
    [<RequireQualifiedAccess>]
    type AfterEnter =
        /// Return TRUE from `AwareLock::Enter` or `TryEnter` to managed code.
        | Return
        /// Enter until it has done so `enterCount` times, as `PendingSync::Restore` does, and return
        /// `signalled` from `SyncBlock::Wait` to managed code.
        | Restore of enterCount : int * signalled : bool

    /// Where a thread is in the C++, with its locals there.
    [<RequireQualifiedAccess>]
    type Location =
        /// In managed code.
        | Managed
        /// In `EnterEpilogHelper`, at `m_SemEvent.Wait(timeOut, TRUE)`; no `timeOut` is INFINITE.
        | SemEventWait of timeOut : int option * start : int64 * after : AfterEnter
        /// In `Thread::Block`, at the wait for the thread's own `m_EventWait`, having left the lock
        /// `enterCount` times.
        | EventWait of enterCount : int

    type WaitResult =
        | WAIT_OBJECT_0
        | WAIT_TIMEOUT

    type State =
        {
            /// `g_SystemInfo.dwNumberOfProcessors`.
            Processors : int
            /// The time in 100 ns ticks.
            NowTicks : int64
            m_state : uint32
            m_Recursion : int
            /// 0 if no thread holds the lock.
            m_HoldingThreadId : Tid
            /// 0 if no time has been recorded.
            m_waiterStarvationStartTimeMs : uint32
            /// The threads waiting for the auto-reset `m_SemEvent`, which releases the first.
            SemEventWaiters : Tid list
            /// The `ThreadQueue` hanging from `SyncBlock::m_Link`.
            m_Link : Tid list
            Locations : Map<Tid, Location>
            /// When each wait that has a timeout, and has not ended, times out.
            Timers : Map<Tid, int64>
            /// The result of each wait that has ended, whose thread has yet to run since.
            Ended : Map<Tid, WaitResult>
        }

    let initial (processors : int) (nowTicks : int64) (threads : Tid list) : State =
        {
            Processors = processors
            NowTicks = nowTicks
            m_state = 0u
            m_Recursion = 0
            m_HoldingThreadId = 0
            m_waiterStarvationStartTimeMs = 0u
            SemEventWaiters = []
            m_Link = []
            Locations = threads |> List.map (fun t -> t, Location.Managed) |> Map.ofList
            Timers = Map.empty
            Ended = Map.empty
        }

    let private IsLockedMask : uint32 = 1u <<< 0
    let private ShouldNotPreemptWaitersMask : uint32 = 1u <<< 1
    let private IsWaiterSignaledToWakeMask : uint32 = 1u <<< 5
    let private WaiterCountIncrement : uint32 = 1u <<< 6

    let private WaiterStarvationDurationMsBeforeStoppingPreemptingWaiters : uint32 =
        100u

    let private ticksPerMs : int64 = 10_000L
    let private minipal_lowres_ticks (s : State) : int64 = s.NowTicks / ticksPerMs

    // ----- AwareLock::LockState -----

    let IsLocked (s : State) : bool = s.m_state &&& IsLockedMask <> 0u

    let ShouldNotPreemptWaiters (s : State) : bool =
        s.m_state &&& ShouldNotPreemptWaitersMask <> 0u

    let IsWaiterSignaledToWake (s : State) : bool =
        s.m_state &&& IsWaiterSignaledToWakeMask <> 0u

    let HasAnyWaiters (s : State) : bool = s.m_state >= WaiterCountIncrement

    let private ShouldNonWaiterAttemptToAcquireLock (s : State) : bool =
        s.m_state &&& (IsLockedMask + ShouldNotPreemptWaitersMask) = 0u

    let private NeedToSignalWaiter (s : State) : bool =
        HasAnyWaiters s && not (IsWaiterSignaledToWake s)

    let private withState (m_state : uint32) (s : State) : State =
        { s with
            m_state = m_state
        }

    let private RecordWaiterStarvationStartTime (s : State) : State =
        let currentTimeMs = uint32<int64> (minipal_lowres_ticks s)

        { s with
            m_waiterStarvationStartTimeMs =
                if currentTimeMs = 0u then
                    currentTimeMs - 1u
                else
                    currentTimeMs
        }

    let private ShouldStopPreemptingWaiters (s : State) : bool =
        s.m_waiterStarvationStartTimeMs <> 0u
        && uint32<int64> (minipal_lowres_ticks s) - s.m_waiterStarvationStartTimeMs
           >= WaiterStarvationDurationMsBeforeStoppingPreemptingWaiters

    let private InterlockedTryLock (s : State) : State option =
        if ShouldNonWaiterAttemptToAcquireLock s then
            Some (withState (s.m_state ^^^ IsLockedMask) s)
        else
            None

    /// The state after unlocking, and whether a waiter must be signalled.
    let private InterlockedUnlock (s : State) : State * bool =
        let s = withState (s.m_state - 1u) s

        if NeedToSignalWaiter s then
            withState (s.m_state ^^^ IsWaiterSignaledToWakeMask) s, true
        else
            s, false

    let private InterlockedTrySetShouldNotPreemptWaitersIfNecessary (s : State) : State =
        if not (HasAnyWaiters s) || ShouldNotPreemptWaiters s then
            s
        elif ShouldStopPreemptingWaiters s then
            withState (s.m_state ^^^ ShouldNotPreemptWaitersMask) s
        else
            s

    let private InterlockedTryLock_Or_RegisterWaiter (s : State) : State * bool =
        match InterlockedTryLock s with
        | Some s -> s, true
        | None ->
            let hadWaiters = HasAnyWaiters s
            let s = withState (s.m_state + WaiterCountIncrement) s
            (if hadWaiters then s else RecordWaiterStarvationStartTime s), false

    let private InterlockedUnregisterWaiter (s : State) : State =
        let s = withState (s.m_state - WaiterCountIncrement) s

        if ShouldNotPreemptWaiters s && not (HasAnyWaiters s) then
            withState (s.m_state ^^^ ShouldNotPreemptWaitersMask) s
        else
            s

    let private InterlockedObserveWakeSignal_Try_LockAndUnregisterWaiter (s : State) : State * bool =
        let s = withState (s.m_state - IsWaiterSignaledToWakeMask) s

        if IsLocked s then
            s, false
        else
            let s = withState ((s.m_state ^^^ IsLockedMask) - WaiterCountIncrement) s

            let s =
                if ShouldNotPreemptWaiters s then
                    withState (s.m_state ^^^ ShouldNotPreemptWaitersMask) s
                else
                    s

            (if HasAnyWaiters s then
                 RecordWaiterStarvationStartTime s
             else
                 s),
            true

    // ----- The waits -----

    let private at (t : Tid) (location : Location) (s : State) : State =
        { s with
            Locations = s.Locations |> Map.add t location
        }

    let private sleep (t : Tid) (location : Location) (timeOut : int option) (s : State) : State =
        { at t location s with
            Timers =
                match timeOut with
                | None -> s.Timers
                | Some ms -> s.Timers |> Map.add t (s.NowTicks + int64<int> ms * ticksPerMs)
        }

    let private endWait (t : Tid) (result : WaitResult) (s : State) : State =
        { s with
            Timers = s.Timers |> Map.remove t
            Ended = s.Ended |> Map.add t result
        }

    // ----- AwareLock -----

    let private holding (t : Tid) (s : State) : State =
        { s with
            m_HoldingThreadId = t
            m_Recursion = 1
        }

    /// `EnterEpilogHelper` from the top of its loop.
    let private EnterEpilogHelper (t : Tid) (timeOut : int option) (after : AfterEnter) (s : State) : State =
        { sleep t (Location.SemEventWait (timeOut, minipal_lowres_ticks s, after)) timeOut s with
            SemEventWaiters = s.SemEventWaiters @ [ t ]
        }

    let private afterEntering (t : Tid) (after : AfterEnter) (s : State) : State * bool option =
        let s = at t Location.Managed s

        match after with
        | AfterEnter.Return -> s, Some true
        | AfterEnter.Restore (enterCount, signalled) ->
            // `Restore` has entered once. Each `Enter` after the first finds that this thread holds
            // the lock.
            { s with
                m_Recursion = s.m_Recursion + (enterCount - 1)
            },
            Some signalled

    let private enterOrSleep (t : Tid) (timeOut : int option) (after : AfterEnter) (s : State) : State * bool option =
        if not (IsLocked s) || s.m_HoldingThreadId <> t then
            match InterlockedTryLock_Or_RegisterWaiter s with
            | s, true -> holding t s |> afterEntering t after
            | s, false -> EnterEpilogHelper t timeOut after s, None
        else
            { s with
                m_Recursion = s.m_Recursion + 1
            }
            |> afterEntering t after

    // Every call below answers the state it leaves, and what it returns to managed code, which is
    // `None` if the thread sleeps instead.

    /// `ObjectNative::Monitor_TryEnter_FastPath` (no `timeOut`) or `Monitor_TryEnter_FastPath_WithTimeout`,
    /// on an object that has a sync block.
    let Monitor_TryEnter_FastPath (t : Tid) (timeOut : int option) (s : State) : State * bool option =
        // `EnterObjMonitorHelper`, which is `AwareLock::TryEnterHelper`.
        match InterlockedTryLock s with
        | Some s -> holding t s, Some true
        | None ->

        if IsLocked s && s.m_HoldingThreadId = t then
            { s with
                m_Recursion = s.m_Recursion + 1
            },
            Some true
        elif timeOut = Some 0 then
            s, Some false
        // `EnterObjMonitorHelperSpin`.
        elif s.Processors = 1 then
            s, Some false
        else
            // `TryEnterBeforeSpinLoopHelper`. If that did not reserve the lock, the thread registers as a
            // spinner, which `TryEnterAfterSpinLoopHelper` undoes, finding the lock still taken.
            InterlockedTrySetShouldNotPreemptWaitersIfNecessary s, Some false

    /// `AwareLock::Enter` (no `timeOut`) or `TryEnter`.
    let Enter (t : Tid) (timeOut : int option) (s : State) : State * bool option =
        match timeOut with
        | Some 0 ->
            if IsLocked s && s.m_HoldingThreadId = t then
                { s with
                    m_Recursion = s.m_Recursion + 1
                },
                Some true
            else
                match InterlockedTryLock s with
                | Some s -> holding t s, Some true
                | None -> s, Some false
        | None
        | Some _ -> enterOrSleep t timeOut AfterEnter.Return s

    let private SetSemEvent (s : State) : State =
        match s.SemEventWaiters with
        | first :: rest ->
            { s with
                SemEventWaiters = rest
            }
            |> endWait first WAIT_OBJECT_0
        | [] ->
            // Every registered waiter is waiting for the event or has been released by it, and in the
            // second case the lock says so and signals nobody.
            failwith "m_SemEvent was set with nobody waiting for it, which cannot happen in these interleavings"

    /// `AwareLock::Leave`: `false` if `t` does not hold the lock.
    let Leave (t : Tid) (s : State) : State * bool =
        if s.m_HoldingThreadId <> t then
            s, false
        elif s.m_Recursion > 1 then
            { s with
                m_Recursion = s.m_Recursion - 1
            },
            true
        else
            let s, signal =
                InterlockedUnlock
                    { s with
                        m_HoldingThreadId = 0
                        m_Recursion = 0
                    }

            if signal then
                SetSemEvent s |> InterlockedTrySetShouldNotPreemptWaitersIfNecessary, true
            else
                s, true

    let private LeaveCompletely (t : Tid) (s : State) : State * int =
        let rec go (count : int) (s : State) : State * int =
            match Leave t s with
            | s, true -> go (count + 1) s
            | s, false -> s, count

        go 0 s

    // ----- SyncBlock -----

    /// `SyncBlock::Wait`, by a thread that holds the lock.
    let Wait (t : Tid) (timeOut : int option) (s : State) : State * bool option =
        let s, enterCount =
            { s with
                m_Link = s.m_Link @ [ t ]
            }
            |> LeaveCompletely t

        sleep t (Location.EventWait enterCount) timeOut s, None

    /// `SyncBlock::Pulse`.
    let Pulse (s : State) : State =
        match s.m_Link with
        | [] -> s
        | first :: rest ->
            let s =
                { s with
                    m_Link = rest
                }

            // Setting the event of a thread whose wait has already timed out changes nothing: the
            // thread resets it before it next waits.
            if s.Ended |> Map.containsKey first then
                s
            else
                endWait first WAIT_OBJECT_0 s

    /// `SyncBlock::PulseAll`.
    let rec PulseAll (s : State) : State =
        if s.m_Link.IsEmpty then s else PulseAll (Pulse s)

    // ----- Scheduling -----

    /// Run `t`, whose wait has ended, until its call returns or it sleeps again.
    let Run (t : Tid) (s : State) : State * bool option =
        let result = s.Ended |> Map.find t

        let s =
            { s with
                Ended = s.Ended |> Map.remove t
            }

        match s.Locations |> Map.find t, result with
        | Location.Managed, _ -> failwith $"thread %d{t} was woken from no wait"
        | Location.SemEventWait _, WAIT_TIMEOUT -> at t Location.Managed s, Some false
        | Location.SemEventWait (timeOut, start, after), WAIT_OBJECT_0 ->
            match InterlockedObserveWakeSignal_Try_LockAndUnregisterWaiter s with
            | s, true -> holding t s |> afterEntering t after
            | s, false ->
                let timeOut =
                    timeOut
                    |> Option.map (fun timeOut ->
                        let ``end`` = minipal_lowres_ticks s
                        let duration = if ``end`` = start then 1L else ``end`` - start
                        timeOut - int<int64> (min duration (int64<int> timeOut))
                    )

                EnterEpilogHelper t timeOut after s, None
        | Location.EventWait enterCount, result ->
            let s =
                match result with
                | WAIT_OBJECT_0 -> s
                // `Restore(TRUE)`: `ThreadQueue::RemoveThread`.
                | WAIT_TIMEOUT ->
                    { s with
                        m_Link = s.m_Link |> List.filter (fun waiter -> waiter <> t)
                    }

            enterOrSleep t None (AfterEnter.Restore (enterCount, (result = WAIT_OBJECT_0))) s

    /// Let `ticks` pass, which ends the waits whose timeouts have come.
    let Tick (ticks : int64) (s : State) : State =
        let s =
            { s with
                NowTicks = s.NowTicks + ticks
            }

        (s, s.Timers)
        ||> Map.fold (fun s t at ->
            if at > s.NowTicks then
                s
            else
                let s = endWait t WAIT_TIMEOUT s

                match s.Locations |> Map.find t with
                | Location.Managed -> failwith $"thread %d{t} has a timer in managed code"
                | Location.EventWait _ -> s
                | Location.SemEventWait _ ->
                    { s with
                        SemEventWaiters = s.SemEventWaiters |> List.filter (fun waiter -> waiter <> t)
                    }
                    |> InterlockedUnregisterWaiter
        )
