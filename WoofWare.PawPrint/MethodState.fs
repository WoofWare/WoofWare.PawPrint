namespace WoofWare.PawPrint

open System.Collections.Immutable

/// Accumulates IL prefix opcodes (ECMA-335 III.2) that have been executed but not yet
/// consumed by their target instruction. Multiple prefixes can stack on a single
/// target instruction (e.g. `volatile. unaligned. ldfld`), so this is a record of
/// independent slots rather than a single-slot DU.
///
/// Prefixes apply to the immediately-following instruction; after the target instruction
/// consumes the state, callers must reset it back to `PrefixState.empty`.
type PrefixState =
    {
        /// `constrained. T` (III.2.1) — applies to the next `callvirt`.
        Constrained : ConcreteTypeHandle option
        /// `volatile.` (III.2.5) — applies to the next ldind/stind/ldfld/stfld/ldobj/stobj/initblk/cpblk.
        Volatile : bool
        /// `tail.` (III.2.4) — applies to the next call/callvirt/calli.
        /// PawPrint never sets this: `tail.` executes as a no-op (see `NullaryIlOp.execute`),
        /// so there is nothing for the following call to consume. It exists for a future
        /// implementation that actually releases the caller's frame.
        Tail : bool
        /// `unaligned. alignment` (III.2.3) — applies to the next
        /// ldind/stind/ldfld/stfld/ldobj/stobj/initblk/cpblk.
        /// PawPrint never sets this: `unaligned.` executes as a no-op (see `UnaryConstIlOp.execute`,
        /// which explains why the interpreter has no alignment to be wrong about), so there is
        /// nothing for the following instruction to consume. It exists for a future implementation
        /// that actually models alignment.
        Unaligned : uint8 option
        /// `readonly.` (III.2.2) — applies to the next ldelema.
        Readonly : bool
    }

[<RequireQualifiedAccess>]
module PrefixState =
    let empty : PrefixState =
        {
            Constrained = None
            Volatile = false
            Tail = false
            Unaligned = None
            Readonly = false
        }


/// Whether a frame was entered by a `newobj` in its caller, and if so under which of
/// the CLI's two object-construction calling conventions. On return, this decides what
/// (if anything) gets pushed onto the caller's evaluation stack.
type ConstructionState =
    /// The frame was entered by an ordinary `call`/`callvirt`, not a `newobj`. Whatever
    /// the method's signature says it returns is what gets pushed.
    | NotConstructing
    /// Fixed-size object: `newobj` allocated the object *before* the constructor ran and
    /// passed its address as `this`, so the address is known up front. On return we push
    /// that address (or, for value types, the object's now-complete contents).
    | Constructing of ManagedHeapAddress

/// A field on a runtime-synthesised exception that CoreCLR's `EEException::CreateThrowable` would
/// have populated through a constructor overload PawPrint does not run. Each case names one field
/// of one exception type; `IlMachineState.setRuntimeExceptionField` writes it.
[<RequireQualifiedAccess>]
type RuntimeExceptionField =
    /// `System.Exception._message`: what a message-taking constructor overload would have stored.
    | Message of string
    /// `System.TypeLoadException._className`, which `TypeLoadException.TypeName` reports.
    | TypeLoadClassName of string
    /// `System.TypeLoadException._assemblyName`: the display name of the assembly the failing
    /// type key belongs to, as `ClassLoader::ThrowTypeLoadException` records it.
    | TypeLoadAssemblyName of string
    /// `System.TypeLoadException._resourceId`: the `mscorrc` resource id of the message's format
    /// string (`src/coreclr/dlls/mscorrc/resource.h`), which the four-argument constructor stores
    /// and `GetObjectData` serialises as `TypeLoadResourceID`. The `Message` case must carry what
    /// that format string renders.
    | TypeLoadResourceId of int
    /// `System.IO.FileNotFoundException.FileName`, which the two-argument constructor stores
    /// and `ToString` reports; for a failed assembly bind it is the requested display name.
    | FileNotFoundFileName of string
    /// `System.Exception._HResult`, for an exception the runtime raises for a specific
    /// `HRESULT` rather than with the type's default.
    | HResult of int

/// Which of the runtime's two ways of making an exception a constructor frame the interpreter
/// pushed itself belongs to, which decides what happens to the object once that constructor
/// returns and before it is dispatched.
[<RequireQualifiedAccess>]
type RuntimeExceptionMaking =
    /// `EEException::CreateThrowable`: the runtime raising an exception of its own. Once the
    /// constructor has run, `_HResult` is overwritten with the runtime's mapped value
    /// (`SetHResult(GetHR())`), and then each of `fields` is written. They have to be applied
    /// after the constructor, because the parameterless one sets `_message` to the type's default
    /// resource string and would otherwise clobber it. Use them where the CLR would have called a
    /// constructor overload that PawPrint cannot yet invoke (e.g.
    /// `IndexOutOfRangeException(SR.IndexOutOfRange_ArrayRankIndex)`, or the four-argument
    /// `TypeLoadException` constructor the EE uses); leave the list empty to accept the
    /// parameterless constructor's defaults, which is what the CLR produces when it throws the
    /// exception with no argument.
    | Raised of fields : RuntimeExceptionField list
    /// `WrapNonCompliantException`: a `RuntimeWrappedException` whose `(object)` constructor has
    /// been given an object a `throw` threw that is not an exception. The constructor's own
    /// `_HResult` and `_message` stand.
    | WrappedNonException

/// Where .NET 11's runtime raises the exception a `VmRaiseStep` settles on.
[<RequireQualifiedAccess>]
type VmRaiseSite =
    /// From the active frame's `throw` of an object that is not an exception, which
    /// `WrapNonCompliantException` (excep.cpp) wrapped: `IL_Throw` dispatches it from the `throw`.
    | NonExceptionThrow
    /// From the active native frame, whose runtime code throws an exception object it already
    /// holds (`COMPlusThrow(OBJECTREF)`), as `UnmanagedCallersOnlyCaller::InvokeThrowing` does with
    /// what the `[UnmanagedCallersOnly]` method it called handed back.
    | NativeFrame

/// What .NET 11's runtime does once a CoreLib helper it called, on the way to raising an exception,
/// has returned. Each helper is an `[UnmanagedCallersOnly]` method that stores what it raised in an
/// out-slot, and the runtime preserves the trace of any exception it is about to raise
/// (`RealCOMPlusThrow`'s `ExceptionPreserveStackTrace`), so the steps run until one raises nothing.
[<RequireQualifiedAccess>]
type VmRaiseStep =
    /// `Exception.CreateRuntimeWrappedException` returned on the object `thrown` holds, for
    /// `WrapNonCompliantException`: `result` holds the wrapper, unless `raised` holds what its
    /// constructor raised.
    | AfterCreate of thrown : NativeReferenceCell * result : NativeReferenceCell * raised : NativeReferenceCell
    /// `Exception.InternalPreserveStackTrace` returned on `candidate`, the exception the runtime is
    /// about to raise from `site`, which `preserved` holds; `raised` holds what preserving it
    /// raised, if anything. `reraises` is how many earlier preserves raised.
    | AfterPreserve of
        site : VmRaiseSite *
        candidate : ManagedHeapAddress *
        preserved : NativeReferenceCell *
        raised : NativeReferenceCell *
        reraises : int

/// The thread's contexts as a user-written runtime-async body captured them on entry, which it puts
/// back when it returns and when an exception leaves it: the hidden locals CoreCLR's JIT gives such
/// a body (`SaveAsyncContexts`, jit/async.cpp).
type AsyncContexts =
    {
        /// What `AsyncHelpers.CaptureContexts` stored through its `thread` parameter.
        Thread : ManagedHeapAddress option
        /// What `AsyncHelpers.CaptureContexts` stored through its `execCtx` parameter.
        ExecutionContext : ManagedHeapAddress option
        /// What `AsyncHelpers.CaptureContexts` stored through its `syncCtx` parameter.
        SynchronizationContext : ManagedHeapAddress option
        /// Whether the frame has been resumed from a suspension, in which case `RestoreContexts`
        /// puts nothing back.
        Resumed : bool
    }

/// How far a user-written runtime-async body has got with the contexts it saves and restores.
[<RequireQualifiedAccess>]
type AsyncContextHandling =
    /// `AsyncHelpers.CaptureContexts` has not returned, so none of the body has run: this is the
    /// frame's prologue, after its type-initialisation check.
    | AwaitingCapture
    /// The body is running, and captured these on entry.
    | Captured of AsyncContexts
    /// The exception `unwind` describes is leaving the body, which first calls
    /// `AsyncHelpers.RestoreContexts` with these, as the JIT's fault handler round the whole body
    /// does.
    | RestoringOnUnwind of
        AsyncContexts *
        unwind : ExceptionUnwindState<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>
    /// `AsyncHelpers.RestoreContexts` has returned, so the frame leaves next.
    | Restored

/// Whether a frame of runtime async's own machinery has asked, through `AsyncHelpers.TailAwait()`,
/// that its next call with runtime async's calling convention be a tail await: one that, if the
/// callee suspends, returns the callee's continuation as the frame's own, with no continuation of
/// the frame's (`m_nextAwaitIsTail`, jit/importercalls.cpp). That call's frame records it
/// (`OnSuspension.TailAwait`).
[<RequireQualifiedAccess>]
type TailAwait =
    | NotRequested
    /// `TailAwait()` has run, and the frame has made no call with runtime async's calling convention
    /// since.
    | Requested

/// How far an async version, the async variant of a promise-returning method with IL and no
/// `MethodImplAttributes.Async` flag, has got towards returning (decision 17 of
/// `docs/plans/2026-11-11-runtime-async.md`).
[<RequireQualifiedAccess>]
type AsyncVersionStep =
    /// The frame runs its IL, whose `ret` awaits the promise it returns.
    | Running
    /// The frame has called, in place of the rest of its IL, a method with runtime async's calling
    /// convention whose result is the frame's own: in a tail shape, its callee's async variant, or
    /// at a `ret`, `AsyncHelpers.TransparentAwait`. Once that call has completed, by returning or by
    /// the frame's resuming, the frame returns the result on its evaluation stack before running
    /// another instruction, dropping it first if `dropsResult` (the callee's `Task<T>` returned as a
    /// `Task`).
    | Returning of dropsResult : bool

/// A frame running a method with runtime async's calling convention.
[<RequireQualifiedAccess>]
type AsyncFrame =
    /// Runtime async's own machinery (`AsyncHelpers.Await` and the like), which handles no contexts,
    /// and alone may call `AsyncHelpers.TailAwait()`.
    | Transparent of TailAwait
    /// The async variant of a method flagged `MethodImplAttributes.Async`, which saves and restores
    /// the thread's contexts (`MethodDesc::RequiresAsyncContextSaveAndRestore`).
    | SavesContexts of AsyncContextHandling
    /// An async version: the async variant of a promise-returning method with IL and no `Async`
    /// flag, which runs the method's own IL and saves no contexts.
    | AsyncVersion of AsyncVersionStep

/// What a frame suspending at an await has made, which it records once its last CoreLib helper has
/// returned to it and it leaves.
type PendingSuspension =
    {
        /// The continuation the frame made for itself, which it returns as its hidden continuation.
        Continuation : ManagedHeapAddress
        /// The type of `Continuation`.
        Layout : ContinuationLayout
        /// The native block holding the `ResumeInfo` that `Continuation.ResumeInfo` points at.
        ResumeInfo : NativeMemoryBlockId
        /// The IL offset of the call the frame awaits.
        CallSite : int
    }

/// What the runtime does once a CoreLib helper it called for a runtime-async frame's contexts has
/// returned to that frame.
[<RequireQualifiedAccess>]
type AsyncContextStep =
    /// `AsyncHelpers.CaptureContexts` returned, having stored what it captured in these cells.
    | AfterCapture of
        thread : NativeReferenceCell *
        executionContext : NativeReferenceCell *
        synchronizationContext : NativeReferenceCell
    /// `AsyncHelpers.RestoreContexts` returned before the body's `ret`.
    | AfterRestoreOnReturn
    /// `AsyncHelpers.RestoreContexts` returned while an exception was leaving the body.
    | AfterRestoreOnUnwind
    /// `AsyncHelpers.FinishSuspensionNoContinuationContext` returned to the body, which is
    /// suspending at an await with `suspension`; it leaves next.
    | AfterFinishSuspension of suspension : PendingSuspension
    /// `AsyncHelpers.CaptureExecutionContext` returned its result to a frame of runtime async's own
    /// machinery or an async version, which is suspending at an await with `suspension`; the result
    /// goes into the continuation's `ExecutionContext` slot, and the frame leaves next.
    | AfterCaptureExecutionContext of suspension : PendingSuspension

/// The monitor a frame running a synchronized method has called the runtime's enter helper for:
/// what CoreCLR's JIT passes that helper and its exit helper (`fgCreateMonitorTree`,
/// jit/flowgraph.cpp).
type SynchronizedMonitor =
    {
        /// The object whose monitor the method holds: its `this`, or for a static method the
        /// `RuntimeType` of its exact declaring type.
        Lock : ManagedHeapAddress
        /// The JIT's hidden local saying whether the monitor is held, which the enter helper sets
        /// and the exit helper reads and clears.
        LockTaken : NativeFlagCell
    }

/// How far a frame running a synchronized method (`MethodImplAttributes.Synchronized`) has got
/// with its monitor. CoreCLR's JIT calls the runtime's enter helper before the body, inside a
/// `try` round the whole body whose `fault` handler calls the exit helper, and calls the exit
/// helper again before each `ret` (`fgAddSyncMethodEnterExit`, jit/flowgraph.cpp). The helpers are
/// `SynchronizedMethodHelpers.onRuntime`.
[<RequireQualifiedAccess>]
type SynchronizedFrame =
    /// The enter helper has not been called, so nothing of the frame has run, not even its
    /// type-initialisation check, which the JIT puts inside the region the monitor guards.
    | AwaitingEnter
    /// The frame is calling the enter helper, inside the region whose fault handler calls the exit
    /// helper but outside every clause of the method's own.
    | Entering of SynchronizedMonitor
    /// The enter helper has returned, and the body runs inside the region whose fault handler
    /// calls the exit helper.
    | Holding of SynchronizedMonitor
    /// The frame is calling the exit helper at a `ret`, inside the region whose fault handler calls
    /// the exit helper but outside every clause of the method's own; the `ret` runs again once it
    /// returns.
    | ExitingOnReturn of SynchronizedMonitor
    /// The exception `unwind` describes is leaving the body, and the fault handler is calling the
    /// exit helper, outside every clause of the method's own; the second pass resumes once it
    /// returns. An exception leaving the helper replaces `unwind`, and leaves the frame without
    /// running anything more of it.
    | ExitingOnUnwind of
        SynchronizedMonitor *
        unwind : ExceptionUnwindState<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>
    /// The exit helper has returned as the frame leaves, so it leaves next.
    | Exited

/// What the runtime does once a monitor helper it called for a synchronized method's frame has
/// returned to that frame.
[<RequireQualifiedAccess>]
type SynchronizedMethodStep =
    /// The enter helper returned before the body: the body runs next.
    | AfterEnter
    /// The exit helper returned before the body's `ret`, which runs again and returns.
    | AfterExitOnReturn
    /// The exit helper returned while an exception was leaving the body, whose unwind resumes.
    | AfterExitOnUnwind

/// What `returnStackFrame` should do with a frame's product — the object it was constructing if
/// `Constructing`, otherwise the value its signature says it returns — once it returns.
[<RequireQualifiedAccess>]
type ReturnValueDisposition =
    /// The ordinary convention: push the returned value, or under `newobj` the constructed
    /// object (or, for value types, its now-complete contents), onto the caller's evaluation
    /// stack.
    | PushToCaller
    /// The runtime made this exception and pushed its ctor frame itself (see
    /// `IlMachineStateExecution.raiseRuntimeException` and `wrapNonException`). Dispatch the
    /// constructed object as a managed exception instead of pushing it, once `making` has said
    /// what else happens to it first.
    | DispatchAsException of making : RuntimeExceptionMaking
    /// Throw the returned value away rather than pushing it. The interpreter pushed this frame
    /// itself, on top of a caller that is mid-instruction, to run something the CLR would have
    /// run inside that instruction; the caller wants the frame's *effect*, not its value, and
    /// its own evaluation stack already holds operands that a push would sit on top of.
    ///
    /// The canonical caller is `DynamicScopeOperand.mintDynamicMethod`, which runs the guest's
    /// `DynamicMethod.GetMethodDescriptor` when a `call` names a callee that has not been minted:
    /// the interpreter reads the resulting `_methodHandle` off the heap when the `call`
    /// re-executes, so the `RuntimeMethodHandle` the method returns is redundant.
    ///
    /// Only meaningful for a `NotConstructing` frame: a constructor's product is the object, not
    /// a return value, and no caller wants that discarded.
    | Discard
    /// The runtime called this `[UnmanagedCallersOnly]` helper on the way to raising an exception
    /// from the caller, and does `step` next (see `IlMachineStateExecution.resumeVmRaise`). The
    /// helpers return nothing.
    | ResumeVmRaise of step : VmRaiseStep
    /// The runtime called this CoreLib helper for the contexts of the runtime-async frame it returns
    /// to, and does `step` next, with what the helper returned.
    | ResumeAsyncContexts of step : AsyncContextStep
    /// The runtime called this monitor helper for the synchronized method's frame it returns to,
    /// and does `step` next. The helpers return nothing.
    | ResumeSynchronizedMethod of step : SynchronizedMethodStep
    /// The frame is a suspended runtime-async frame that CoreLib's dispatcher resumed through
    /// `FunctionPointerTarget.AsyncResume`, whose return is a continuation. If the frame returns,
    /// its value goes through `resultLocation`, the result slot of the continuation after it, and
    /// the caller gets null; if it suspends again, the caller gets its new continuation.
    | ResumedAsync of resultLocation : ManagedPointerSource

/// What happens to an exception that escapes a frame, decided by whatever pushed the frame rather
/// than by the frame's own method: the runtime code that calls a method can catch what it throws.
[<RequireQualifiedAccess>]
type ExceptionEscape =
    /// The exception unwinds into the caller frame, as from any call the guest made itself.
    | Propagate
    /// The exception is wrapped in a fresh `System.Reflection.TargetInvocationException` whose
    /// `_innerException` points at the original exception object. Used by the
    /// `Activator.CreateInstance<T>()` intrinsic to reproduce CoreCLR's
    /// `RuntimeType.CreateInstanceOfT` `try { ctor } catch (Exception e) { throw new
    /// TargetInvocationException(e); }` wrap without synthesising a trampoline frame, and by the
    /// `RuntimeFieldHandle_GetValue`/`_SetValue` QCalls on the `.cctor` frame they push, for
    /// CoreCLR's `EX_TRY` around the initialiser in `InvokeUtil::GetFieldValue`/`SetValidField`.
    /// The wrap fires only on unwind across this frame's boundary, so a `try`/`catch` *inside*
    /// the frame that handles the exception is unaffected.
    | WrapInTargetInvocation
    /// The runtime calls this method from native code that catches every exception and discards
    /// it, so nothing beyond this frame ever observes one: CoreCLR's `EX_CATCH {}` around a call
    /// into managed code. `runtimeCaller` names that native code, for diagnostics.
    ///
    /// PawPrint does not yet model the discard. Exception dispatch ends the run on reaching such
    /// a frame's boundary rather than let the exception unwind into a caller that CoreCLR would
    /// never have shown it to.
    | SwallowedByRuntime of runtimeCaller : string
    /// The runtime calls this method from native code that catches every exception at this
    /// frame's boundary and raises it again from the caller's call site: .NET 10's `EX_CATCH`
    /// around `RuntimeWrappedException`'s constructor in `WrapNonCompliantException`, after which
    /// `IL_Throw` dispatches what it caught in the wrapper's place. (.NET 11 runs that constructor
    /// inside a CoreLib helper of its own instead; see `VmRaiseStep`.) The first raise
    /// ends at this boundary, so every `finally` inside the frame runs before any filter outside
    /// it, and the second continues the trace the first left.
    | RaisedAgainFromCaller
    /// The runtime calls this `[UnmanagedCallersOnly]` method from native code, which no exception
    /// may unwind through: one that escapes it is unhandled, and ends the process.
    /// `runtimeCaller` names that native code, for diagnostics.
    ///
    /// PawPrint does not model the process ending there. Exception dispatch ends the run on
    /// reaching such a frame's boundary rather than let the exception unwind into a caller the
    /// runtime would never have shown it to.
    | UnhandledAtNativeCaller of runtimeCaller : string
    /// The runtime calls this CoreLib helper for the contexts of the runtime-async frame beneath it
    /// (`AsyncContextStep`), where CoreCLR's JIT puts the call outside every handler of the frame's
    /// method. Nothing the helpers do raises, so PawPrint does not model an exception escaping
    /// one: exception dispatch ends the run on reaching such a frame's boundary.
    | AsyncContextHelper
    /// The runtime calls this monitor helper for the synchronized method's frame beneath it
    /// (`SynchronizedMethodStep`). CoreCLR's JIT makes the call inside the `try` its fault handler
    /// guards but outside every clause of the method's own, so the frame beneath offers an
    /// exception escaping the helper none of its clauses and runs none of its cleanup clauses. The
    /// frame's `SynchronizedFrame` says it is making such a call, which the instruction it is at
    /// cannot.
    | SynchronizedMethodHelper

/// Where `SystemNative_SendFile` is in the loop its Darwin build makes `sendfile(2)` in. The
/// call says how many bytes it sent through a cell of the C function's own, which it is given
/// the count in.
type SendFileLoop =
    {
        /// The C function's `count`: how many bytes the loop has yet to send.
        Count : int64
        /// A signal interrupted the last call, which had put `Sent` in the cell.
        Interrupted : InterruptedSendFile option
    }

/// A Darwin `sendfile(2)` that a signal interrupted.
and InterruptedSendFile =
    {
        /// How many bytes the call had sent, which it stored in its count cell.
        Sent : int64
        /// How the call ended, once its thread has returned to user mode: with `EINTR`, or
        /// restarted by the kernel, which reads the count from the cell again.
        Ended : WoofWare.PosixKernel.InterruptedCall option
    }

/// What `SystemNative_ReadV` and `SystemNative_WriteV` keep through the loop they transfer and
/// poll in.
type VectoredTransferLoop =
    {
        /// How many iovecs `GetAllowedVectorCount` allowed, reading their lengths on Darwin,
        /// before the loop.
        Allowed : int
        /// The transfer failed with `EAGAIN`, and the loop is waiting in `poll` for the descriptor
        /// to be ready.
        Polling : bool
    }

/// What a native frame PawPrint implements keeps between its entries: what a C function
/// in the runtime's native shim read from guest memory once, before a loop that makes a
/// syscall again, which a call made again must use, where reading the guest's memory
/// afresh would see whatever another thread has written there since; how far a call a
/// signal interrupted has got towards its end; or what a call which slept carries on from.
[<RequireQualifiedAccess>]
type NativeLocals =
    /// `SystemNative_Accept`'s `socklen_t addrLen`, read from `*socketAddressLen` before
    /// its `accept4` loop.
    | AcceptAddressLength of int
    /// `Common_Poll`'s `struct pollfd` array, converted from the caller's `PollEvent`s
    /// before its `poll` loop.
    | PollEntries of WoofWare.PosixKernel.PollEntry list
    /// `SystemNative_SendMessage`'s `struct msghdr`, converted from the caller's
    /// `MessageHeader` before its `sendmsg` loop. The kernel reads the iovec array and
    /// the name it points to again on each call; the shim does not.
    | SendMessageHeader of WoofWare.PosixKernel.MessageHeader<KernelAddress>
    /// `SystemNative_ReadV` or `SystemNative_WriteV` is inside its loop.
    | VectoredTransferLoop of loop : VectoredTransferLoop
    /// `SystemNative_SendFile` is inside its Darwin build's loop.
    | SendFileLoop of loop : SendFileLoop
    /// `SystemNative_WaitForSocketEvents` is inside `WaitForSocketEventsInner`'s loop,
    /// past the wrapper's screens, which a call made again does not run: `*count` is
    /// read again, by the syscall alone.
    | SocketEventWaitLoop
    /// The `sigsuspend`, `pause` or futex wait this native frame made was interrupted by a
    /// signal (an `Interrupted` answer), and the thread has yet to return to user mode, where
    /// the kernel ends the call (`UnixSignal.onReturnToUser`).
    | AwaitingReturnToUser
    /// The thread has returned to user mode from the `sigsuspend`, `pause` or futex wait this
    /// native frame made, which a signal interrupted, and the return ended the call as `ended`
    /// says.
    | ReturnedToUser of ended : WoofWare.PosixKernel.InterruptedCall
    /// `Monitor_Enter_Slowpath`, `Monitor_TryEnter_Slowpath` or `Monitor_Wait` put its thread to
    /// sleep on an object's monitor, and carries on from `sleep` when the thread next runs
    /// (`SyncBlockMonitor.resume`).
    | MonitorSleep of sleep : MonitorSleep

/// What happens when a frame with runtime async's calling convention leaves by suspension, which
/// whatever made the call decided when it made it (decision 18 of
/// `docs/plans/2026-11-11-runtime-async.md`).
[<RequireQualifiedAccess>]
type OnSuspension =
    /// The caller has the ordinary calling convention and takes the continuation as a value: the
    /// task-returning thunk through `AsyncHelpers.AsyncCallContinuation()`, or CoreLib's dispatcher
    /// as its `calli`'s result (`ReturnValueDisposition.ResumedAsync`).
    | CallerTakesContinuation
    /// The call is a tail await: the caller, a frame of runtime async's machinery, leaves by
    /// suspension in turn with the same continuation, and makes none of its own.
    | TailAwait
    /// The caller suspends too, making a continuation of its own, which `flags` describe.
    | CallerSuspends of flags : SuspendedCallFlags

/// What a frame running IL knows of its body's stack shape (`StackShapeOfMethod`).
[<RequireQualifiedAccess>]
type FrameStackShape =
    /// The frame has not looked its body's shape up yet.
    | Unresolved
    /// The shape `RuntimeGlobals.StackShapes` holds for the frame's body.
    | Resolved of shape : StackShape

type MethodReturnState =
    {
        /// Handle to the caller's frame
        JumpTo : FrameId
        WasInitialisingType : ConcreteTypeHandle option
        /// Whether a Newobj instruction in the caller is awaiting an object reference to be
        /// pushed immediately after Ret, and under which construction calling convention.
        Constructing : ConstructionState
        /// The IL offset of the call/callvirt/newobj instruction in the caller that created
        /// this frame. Exception dispatch must use this (not the caller's resumed IlOpIndex)
        /// so that handler lookup sees the call site inside the protected region, even when
        /// the advanced resume PC falls outside it.
        CallSiteIlOpIndex : int
        /// What to do with this frame's product when it returns — the constructed object if
        /// `Constructing`, otherwise the returned value. Anything other than `PushToCaller`
        /// marks a frame the interpreter pushed itself rather than one a guest `call` or
        /// `newobj` asked for: `DispatchAsException` by `raiseRuntimeException`, which runs
        /// exception ctors via the dispatch loop, and `Discard` by
        /// `DynamicScopeOperand.mintDynamicMethod`.
        ReturnValueDisposition : ReturnValueDisposition
        /// What happens to an exception that escapes this frame.
        ExceptionEscape : ExceptionEscape
        /// What happens when this frame leaves by suspension. `None` for a frame with the ordinary
        /// calling convention, which cannot.
        OnSuspension : OnSuspension option
    }

and MethodState =
    {
        // TODO: local variables are initialised to 0 if the localsinit flag is set for the method
        LocalVariables : CliType ImmutableArray
        /// The concrete type of each local, in slot order: the method's local signature concretised
        /// against this frame's instantiation when the frame was created.
        LocalVariableTypes : ConcreteTypeHandle ImmutableArray
        /// Index into the stream of IL bytes.
        _IlOpIndex : int
        EvaluationStack : EvalStack
        Arguments : CliType ImmutableArray
        ExecutingMethod : WoofWare.PawPrint.MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>
        StackMemoryPool : StackMemoryPool
        /// On return, we restore this state. This should be Some almost always; an exception is the entry point.
        ReturnState : MethodReturnState option
        Generics : ImmutableArray<ConcreteTypeHandle>
        /// When executing finally/fault/filter bodies, we need to know how to resume.
        /// Nested EH inside those bodies pushes a new continuation over the outer one.
        ExceptionContinuations :
            ExceptionContinuationFrame<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle> list
        /// Active catch/filter handler body -> caught exception.
        /// TODO: replace with a push/pop active-catch stack so escaped handlers cannot leave stale entries.
        CatchExceptions : Map<ExceptionOffset, CliException<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>>
        /// Prefix opcodes (constrained./volatile./tail./unaligned./readonly.) executed but
        /// not yet consumed by the following instruction. Reset to `PrefixState.empty` after
        /// consumption.
        PendingPrefix : PrefixState
        /// This frame's declaring type still needs its initialiser run, and no instruction of
        /// the frame may execute until it has. Cleared once the check reports nothing to do.
        ///
        /// This is a method prologue, which is where the CLR puts the check: the frame is
        /// established first, so a `.cctor` that throws produces a `TypeInitializationException`
        /// whose trace names *this* method, and a stack walk taken during the `.cctor` sees this
        /// frame. Running it at the call site instead loses both, and answers for the type named
        /// at the call site rather than the one whose method actually runs, which differ for an
        /// interface call.
        ///
        /// Deliberately survives the suspension paths. When the check pushes a `.cctor` frame, or
        /// parks the thread on another thread's initialisation, this frame is re-entered with the
        /// field still set and asks again.
        PendingTypeInit : ConcreteTypeHandle option
        /// For a P/Invoke frame, whether the forward stub has zeroed the thread's system
        /// error before the call, as it does for an import declaring `SetLastError`
        /// (`NativeDispatch.clearLastError`). The stub does that once per call, so a
        /// re-entry of the same frame finds whatever the call has written since: a C
        /// wrapper that calls again after `EINTR` has left errno at `EINTR`.
        ///
        /// Meaningless for any other frame.
        LastErrorCleared : bool
        /// For a native frame which a signal interrupted, or whose thread slept on a monitor,
        /// what the runtime's native function kept in its own locals to carry on with. `None`
        /// for every other frame.
        NativeLocals : NativeLocals option
        /// The stub the runtime emits that this frame runs in place of its method's own body, whose
        /// operands the body's `FromStubScope` operands index. `None` for a frame running its
        /// method's own body.
        VmStub : VmStub option
        /// The frame's method has runtime async's calling convention, and this is what of it the
        /// frame keeps. `None` for a method with the ordinary convention.
        AsyncFrame : AsyncFrame option
        /// The frame's method is synchronized, and this is how far the frame has got with its
        /// monitor. `None` for a method that is not.
        Synchronized : SynchronizedFrame option
        /// The hidden continuation the last method with runtime async's calling convention that this
        /// frame called returned: `None` (null) when that call completed, and the continuation
        /// describing its suspension otherwise. `AsyncHelpers.AsyncCallContinuation()` reads and
        /// clears it; a frame must not call anything else, or return, while it is non-null.
        AsyncCallContinuation : ManagedHeapAddress option
        /// What this frame knows of its body's stack shape. Once `Resolved`, it is the very shape
        /// `RuntimeGlobals.StackShapes` holds for `ExecutingMethod`, which therefore must not change
        /// for the life of the frame. `RuntimeSetup.CheckFrameStackShapes` checks it at every
        /// instruction.
        StackShape : FrameStackShape
    }

    member this.IlOpIndex = this._IlOpIndex

    member this.ExceptionContinuation =
        this.ExceptionContinuations |> List.tryHead |> Option.map _.Continuation

    /// Set the program counter to an absolute byte offset from the start of the method.
    static member setProgramCounter (absoluteOffset : int) (state : MethodState) =
        { state with
            _IlOpIndex = absoluteOffset
        }

    static member jumpProgramCounter (bytes : int) (state : MethodState) =
        MethodState.setProgramCounter (state._IlOpIndex + bytes) state

    static member advanceProgramCounter (state : MethodState) =
        let instruction =
            match state.ExecutingMethod.Body with
            | MethodBody.Il body -> body.Instructions.AtOffset state.IlOpIndex
            | other ->
                failwith
                    $"advanceProgramCounter: executing method %O{state.ExecutingMethod} has no IL body (Body=%A{other})"

        MethodState.jumpProgramCounter (IlOp.NumberOfBytes instruction) state

    /// The instruction laid out immediately after the current one in the IL stream, which is
    /// what a linear execution would run next; `None` when the current instruction ends the
    /// body. Branch targets are not considered: this answers what the bytes say, which is the
    /// question CoreCLR's importer asks when it looks one opcode ahead.
    static member peekNextInstruction (state : MethodState) : IlOp option =
        match state.ExecutingMethod.Body with
        | MethodBody.Il body ->
            let current = body.Instructions.AtOffset state.IlOpIndex

            body.Instructions.TryAtOffset (state.IlOpIndex + IlOp.NumberOfBytes current)
            |> ValueOption.toOption
        | other ->
            failwith $"peekNextInstruction: executing method %O{state.ExecutingMethod} has no IL body (Body=%A{other})"

    static member peekEvalStack (state : MethodState) : EvalStackValue option = EvalStack.Peek state.EvaluationStack

    static member clearEvalStack (state : MethodState) : MethodState =
        { state with
            EvaluationStack = EvalStack.Empty
        }

    static member pushExceptionContinuation
        (scope : ExceptionContinuationScope)
        (cont : ExceptionContinuation<_, _, _>)
        (state : MethodState)
        : MethodState
        =
        match scope, cont with
        | ExceptionContinuationScope.FilterHandler _, ExceptionContinuation.ResumeAfterFilter _
        | ExceptionContinuationScope.FinallyHandler _, ExceptionContinuation.ResumeAfterFinally _
        | ExceptionContinuationScope.FinallyHandler _, ExceptionContinuation.PropagatingException _
        | ExceptionContinuationScope.FaultHandler _, ExceptionContinuation.PropagatingException _ -> ()
        | _ -> failwith $"Exception continuation scope %O{scope} does not match continuation %O{cont}"

        { state with
            ExceptionContinuations =
                {
                    Scope = scope
                    Continuation = cont
                }
                :: state.ExceptionContinuations
        }

    static member popExceptionContinuation
        (state : MethodState)
        : ExceptionContinuationFrame<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle> option * MethodState
        =
        match state.ExceptionContinuations with
        | [] -> None, state
        | head :: tail ->
            Some head,
            { state with
                ExceptionContinuations = tail
            }

    /// Store the full caught exception for `rethrow`, which must preserve the original
    /// stack trace rather than creating a fresh throw record from the eval-stack object.
    static member setCatchException
        (offset : ExceptionOffset)
        (exn : CliException<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>)
        (state : MethodState)
        : MethodState
        =
        { state with
            CatchExceptions = state.CatchExceptions |> Map.add offset exn
        }

    static member clearCatchException (offset : ExceptionOffset) (state : MethodState) : MethodState =
        { state with
            CatchExceptions = state.CatchExceptions |> Map.remove offset
        }

    /// Record that this frame's declaring type must be initialised before any of its
    /// instructions run. See `PendingTypeInit`.
    static member withPendingTypeInit (ty : ConcreteTypeHandle) (state : MethodState) : MethodState =
        { state with
            PendingTypeInit = Some ty
        }

    /// The prologue's check has reported nothing left to do, so the frame may execute.
    static member clearPendingTypeInit (state : MethodState) : MethodState =
        { state with
            PendingTypeInit = None
        }

    /// The forward P/Invoke stub has zeroed the thread's system error for this call. See
    /// `LastErrorCleared`.
    static member markLastErrorCleared (state : MethodState) : MethodState =
        { state with
            LastErrorCleared = true
        }

    /// Record how far this frame's runtime-async body has got with its contexts. See `AsyncFrame`.
    static member withAsyncContextHandling (handling : AsyncContextHandling) (state : MethodState) : MethodState =
        match state.AsyncFrame with
        | Some (AsyncFrame.SavesContexts _) ->
            { state with
                AsyncFrame = Some (AsyncFrame.SavesContexts handling)
            }
        | other ->
            failwith
                $"BUG: %O{state.ExecutingMethod} was given the context handling %A{handling}, but its frame is %A{other}, which saves no contexts"

    /// Record how far this frame's synchronized method has got with its monitor. See
    /// `SynchronizedFrame`.
    static member withSynchronizedFrame (progress : SynchronizedFrame) (state : MethodState) : MethodState =
        match state.Synchronized with
        | Some _ ->
            { state with
                Synchronized = Some progress
            }
        | None ->
            failwith
                $"BUG: %O{state.ExecutingMethod} was given the monitor progress %A{progress}, but its method is not synchronized"

    /// Keep `locals` for this native frame's next entry. See `NativeLocals`.
    static member withNativeLocals (locals : NativeLocals option) (state : MethodState) : MethodState =
        { state with
            NativeLocals = locals
        }

    /// `state`, knowing `shape` of its body's stack shape.
    static member withStackShape (shape : FrameStackShape) (state : MethodState) : MethodState =
        { state with
            StackShape = shape
        }

    /// Clear any pending prefix opcodes. Must be called whenever the PC is set to a
    /// non-sequential target (exception handler entry, finally entry) so that a prefix
    /// set before the transfer cannot be consumed by an unrelated instruction in the handler.
    static member clearPendingPrefix (state : MethodState) : MethodState =
        { state with
            PendingPrefix = PrefixState.empty
        }

    static member pushToEvalStack' (e : EvalStackValue) (state : MethodState) : MethodState =
        { state with
            EvaluationStack = EvalStack.Push' e state.EvaluationStack
        }

    static member pushToEvalStack (o : CliType) (state : MethodState) : MethodState =
        { state with
            EvaluationStack = EvalStack.Push o state.EvaluationStack
        }

    /// Pop the eval stack into the given argument slot.
    static member popFromStackToArg (index : int) (state : MethodState) : MethodState =
        let popped, state = MethodState.popFromStack state

        let arg =
            if index < state.Arguments.Length then
                state.Arguments.[index]
            else
                failwith
                    $"Tried to get element {index} of the args list for method {state.ExecutingMethod.Name}, which has only {state.Arguments.Length} elements"

        let popped = EvalStackValue.toCliTypeCoerced arg popped

        { state with
            Arguments = state.Arguments.SetItem (index, popped)
        }

    static member loadArgument (index : int) (state : MethodState) : MethodState =
        // Correct CIL guarantees that we are loading an argument from an index that exists.
        MethodState.pushToEvalStack state.Arguments.[index] state

    static member popFromStack (state : MethodState) : EvalStackValue * MethodState =
        let popped, newStack = EvalStack.Pop state.EvaluationStack

        let state =
            { state with
                EvaluationStack = newStack
            }

        popped, state

    static member popFromStackToVariable (localVariableIndex : int) (state : MethodState) : MethodState =
        if localVariableIndex >= state.LocalVariables.Length then
            failwith
                $"Tried to access zero-indexed local variable %i{localVariableIndex} but only %i{state.LocalVariables.Length} exist"

        if localVariableIndex < 0 || localVariableIndex >= 65535 then
            failwith $"Incorrect CIL encountered: local variable index has value %i{localVariableIndex}"

        let popped, state = MethodState.popFromStack state

        let desiredValue =
            EvalStackValue.toCliTypeCoerced state.LocalVariables.[localVariableIndex] popped

        { state with
            LocalVariables = state.LocalVariables.SetItem (localVariableIndex, desiredValue)
        }

    /// `args` must be populated with entries of the right type.
    /// If `method` is an instance method, `args` must be of length 1+numParams.
    /// If `method` is static, `args` must be of length numParams.
    /// `localTypes` must be the method's locals concretised against this instantiation, as
    /// `ExecutionConcretization.concretizeLocals` gives them.
    static member Empty
        (concreteTypes : AllConcreteTypes)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (loadedAssemblies : LoadedAssemblies)
        (containingAssembly : DumpedAssembly)
        (method : WoofWare.PawPrint.MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>)
        (methodGenerics : ImmutableArray<ConcreteTypeHandle>)
        (localTypes : ImmutableArray<ConcreteTypeHandle>)
        (args : ImmutableArray<CliType>)
        (returnState : MethodReturnState option)
        : Result<MethodState, WoofWare.PawPrint.AssemblyReference list>
        =
        do
            let expectsThis = not method.IsStatic

            let expected = MethodInfo.arity method + (if expectsThis then 1 else 0)

            if args.Length <> expected then
                let shape =
                    if method.IsStatic then
                        "Static method"
                    else
                        "Non-static method"

                failwith
                    $"%s{shape} {method.Name} should have had %i{expected} parameters, but was given %i{args.Length}"

            match method.Body with
            | MethodBody.AsyncIl _ ->
                failwith
                    $"BUG: a frame of %O{method} was asked for with its runtime-async IL; IlMachineStateExecution.frameBody gives a frame that IL only as an IL body"
            | MethodBody.Il _
            | MethodBody.InternalCall
            | MethodBody.PInvoke
            | MethodBody.RuntimeProvided _
            | MethodBody.Abstract
            | MethodBody.MissingIl -> ()

            CatchClauseRefusal.check baseClassTypes loadedAssemblies containingAssembly method

        // CoreCLR's JIT holds a synchronized method's monitor round its whole body
        // (`fgAddSyncMethodEnterExit`, jit/flowgraph.cpp), which the frame does by calling the same
        // helpers at the same points (`SynchronizedMethodMonitor`). Decided here because every frame
        // of a method, however the interpreter enters it, is made here.
        let synchronized =
            match method with
            | MethodInfo.Metadata (_, facts, _) when
                facts.ImplAttributes.HasFlag System.Reflection.MethodImplAttributes.Synchronized
                ->
                let declaringType =
                    containingAssembly.TypeDefs.[method.RequiredDeclaringType.Definition.Get]

                if LoadedTypeInfo.isValueType baseClassTypes loadedAssemblies declaringType then
                    failwith
                        $"TODO: %O{method} is a synchronized method of a value type; CoreCLR refuses to load such a type (BFA_SYNC_METHOD_IN_VT, a TypeLoadException), which PawPrint does not model"

                match method.Body with
                | MethodBody.Il _ -> Some SynchronizedFrame.AwaitingEnter
                | body ->
                    failwith
                        $"TODO: %O{method} is synchronized, but its body is %A{body}; CoreCLR's JIT holds the monitor only round an IL body, and the VM refuses a synchronized P/Invoke with TypeLoadException (IDS_EE_NOSYNCHRONIZED), which PawPrint does not model"
            | MethodInfo.Metadata _
            | MethodInfo.Synthesised _ -> None

        let declaredLocals =
            match MethodInfo.tryIlBody method |> Option.bind _.LocalVars with
            | None -> 0
            | Some vars -> vars.Length

        if localTypes.Length <> declaredLocals then
            failwith
                $"BUG: a frame of %s{method.Name} was given %d{localTypes.Length} concrete local type(s), but the method declares %d{declaredLocals} local(s)"

        // I think valid code should remain valid if we unconditionally localsInit - it should be undefined
        // to use an uninitialised value? Not checked this; TODO.

        let localVars =
            let result = ImmutableArray.CreateBuilder ()

            for var in localTypes do
                // Deliberately the non-loading walk. This function returns only a `MethodState`,
                // so it has nowhere to put an updated registry or load context; handing it a real
                // loader would let it mint `ConcreteTypeHandle`s into a registry that is then
                // discarded, leaving the locals' `FieldId`s pointing at handles the machine state
                // does not know. `Concretization.concretizeLocals` primes every local's type
                // before we get here, so a miss really is a bug — see
                // `IAssemblyLoad.alreadyLoadedOnly`.
                let zero, _, _ =
                    CliType.zeroOf IAssemblyLoad.alreadyLoadedOnly concreteTypes loadedAssemblies baseClassTypes var

                result.Add zero

            result.ToImmutable ()

        {
            EvaluationStack = EvalStack.Empty
            LocalVariables = localVars
            LocalVariableTypes = localTypes
            _IlOpIndex = 0
            Arguments = args
            ExecutingMethod = method
            StackMemoryPool = StackMemoryPool.empty
            ReturnState = returnState
            Generics = methodGenerics
            ExceptionContinuations = []
            CatchExceptions = Map.empty
            PendingPrefix = PrefixState.empty
            PendingTypeInit = None
            LastErrorCleared = false
            NativeLocals = None
            VmStub = None
            AsyncFrame = None
            Synchronized = synchronized
            AsyncCallContinuation = None
            StackShape = FrameStackShape.Unresolved
        }
        |> Ok
