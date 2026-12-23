namespace WoofWare.PawPrint.ExternImplementations

open WoofWare.PawPrint

/// The FCalls of .NET 10's `System.Threading.Monitor`. None of them waits: each answers from the
/// object's `SyncBlock` as it stands, and CoreLib calls the QCall for the matching slow path when the
/// answer is not enough.
[<RequireQualifiedAccess>]
module System_Threading_Monitor =
    /// `Monitor.EnterHelperResult`, as `syncblk.h` numbers it. CoreCLR's `UseSlowPath` (2) stands for
    /// states of an object's header word which PawPrint does not have, and tells a thread which would
    /// wait that it is not to spin first. On the latter CoreLib does as it does on `Contention`.
    let private contention : int = 0
    let private entered : int = 1

    /// `Monitor.LeaveHelperAction`, as `syncblk.h` numbers it.
    let private leaveNone : int = 0
    let private leaveError : int = 4

    let private popArgument
        (currentThread : ThreadId)
        (argIndex : int)
        (state : IlMachineState)
        : EvalStackValue * IlMachineState
        =
        state
        |> IlMachineState.loadArgument currentThread argIndex
        |> IlMachineState.popEvalStack currentThread

    let private pushInt32 (value : int) (currentThread : ThreadId) (state : IlMachineState) : IlMachineState =
        IlMachineState.pushToEvalStack (CliType.Numeric (CliNumericType.Int32 value)) currentThread state

    /// .NET 10 InternalCall: Monitor.TryEnter_FastPath(obj) -> bool.
    /// Whether the thread entered the monitor. If not, `Monitor.Enter` goes on to
    /// `Monitor_Enter_Slowpath`, which waits for it.
    let TryEnter_FastPath
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (currentThread : ThreadId)
        (state : IlMachineState)
        : ExecutionResult
        =
        let lockObj, state = popArgument currentThread 0 state

        let hasEntered, state =
            match IlMachineState.evalStackValueToObjectRef baseClassTypes state lockObj with
            | None -> failwith "TODO: Monitor.TryEnter_FastPath should throw ArgumentNullException for null obj"
            | Some addr -> SyncBlockMonitor.enterFastPath currentThread addr None state

        let state =
            IlMachineState.pushToEvalStack (CliType.ofBool hasEntered) currentThread state

        (state, WhatWeDid.Executed) |> ExecutionResult.stepped

    /// .NET 10 InternalCall: Monitor.TryEnter_FastPath_WithTimeout(obj, int32) -> EnterHelperResult.
    /// `Entered` if the thread entered the monitor, and otherwise `Contention`, on which
    /// `Monitor.TryEnter` returns `false` if its timeout is 0 and goes on to
    /// `Monitor_TryEnter_Slowpath` if not.
    let TryEnter_FastPath_WithTimeout
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (currentThread : ThreadId)
        (state : IlMachineState)
        : ExecutionResult
        =
        let lockObj, state = popArgument currentThread 0 state
        let timeout, state = popArgument currentThread 1 state

        let timeoutMs =
            let native = "Monitor.TryEnter_FastPath_WithTimeout"

            match timeout with
            | EvalStackValue.Int32 (Int32Source.Verbatim timeout) ->
                SyncBlockMonitor.timeoutOfMilliseconds native timeout
            | other -> failwith $"%s{native}: expected int32 timeout, got %O{other}"

        let hasEntered, state =
            match IlMachineState.evalStackValueToObjectRef baseClassTypes state lockObj with
            | None ->
                failwith "TODO: Monitor.TryEnter_FastPath_WithTimeout should throw ArgumentNullException for null obj"
            | Some addr -> SyncBlockMonitor.enterFastPath currentThread addr timeoutMs state

        let result = if hasEntered then entered else contention

        (pushInt32 result currentThread state, WhatWeDid.Executed)
        |> ExecutionResult.stepped

    /// .NET 10 InternalCall: Monitor.IsEnteredNative(obj) -> bool.
    /// Returns true if the SyncBlock for `obj` is held by the current thread.
    let IsEnteredNative
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (currentThread : ThreadId)
        (state : IlMachineState)
        : ExecutionResult
        =
        let lockObj, state = popArgument currentThread 0 state

        let result =
            match IlMachineState.evalStackValueToObjectRef baseClassTypes state lockObj with
            | None -> failwith "TODO: Monitor.IsEnteredNative should throw ArgumentNullException for null obj"
            | Some addr ->
                match (IlMachineState.getSyncBlock addr state).Lock with
                | SyncBlockLock.Free -> false
                | SyncBlockLock.Held locked -> locked.LockingThread = currentThread

        let state =
            IlMachineState.pushToEvalStack (CliType.ofBool result) currentThread state

        (state, WhatWeDid.Executed) |> ExecutionResult.stepped

    /// .NET 10 InternalCall: Monitor.Exit_FastPath(obj) -> LeaveHelperAction.
    /// Returns LeaveHelperAction.None (0) when the thread left the monitor, and the IL skips the slow
    /// path. When the current thread does not own the monitor it returns LeaveHelperAction.Error
    /// (4) with the monitor unchanged, as CoreCLR's FCall does, and the IL's `Exit_Slowpath`
    /// raises.
    let Exit_FastPath
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (currentThread : ThreadId)
        (state : IlMachineState)
        : ExecutionResult
        =
        let lockObj, state = popArgument currentThread 0 state

        let state, action =
            match IlMachineState.evalStackValueToObjectRef baseClassTypes state lockObj with
            | None -> failwith "TODO: Monitor.Exit_FastPath should throw ArgumentNullException for null obj"
            | Some addr ->
                // CoreCLR answers Signal when a queued thread has to be woken, and wakes it in the
                // slow path a few instructions later. The release here wakes it at once, which no
                // guest can tell from the scheduler leaving it until then.
                match SyncBlockMonitor.exit currentThread addr state with
                | Some state -> state, leaveNone
                | None -> state, leaveError

        (pushInt32 action currentThread state, WhatWeDid.Executed)
        |> ExecutionResult.stepped

    /// .NET 10 QCall: Monitor.Exit_Slowpath(ObjectHandleOnStack obj, LeaveHelperAction exitBehavior),
    /// reached when `Exit_FastPath` returned an action other than None. For every action but Signal,
    /// CoreCLR's `Monitor_Exit_Slowpath` attempts the release again and throws
    /// `SynchronizationLockException` if it fails. `None` says the current thread does not own the
    /// monitor, which is unchanged, and the caller raises that exception.
    let Exit_Slowpath
        (currentThread : ThreadId)
        (addr : ManagedHeapAddress)
        (exitBehavior : int)
        (state : IlMachineState)
        : IlMachineState option
        =
        match exitBehavior with
        | 0 ->
            failwith
                "Monitor_Exit_Slowpath was called with LeaveHelperAction.None, which the BCL's Exit and ExitIfLockTaken never pass it"
        | 1 ->
            failwith
                "Monitor_Exit_Slowpath was called with LeaveHelperAction.Signal, which PawPrint's Exit_FastPath never returns: it wakes the queued thread itself"
        | 2
        | 3
        | 4 -> SyncBlockMonitor.exit currentThread addr state
        | other -> failwith $"Monitor_Exit_Slowpath was called with %d{other}, which is not a LeaveHelperAction"
