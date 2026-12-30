namespace WoofWare.PawPrint

open System
open System.Buffers.Binary
open System.Collections.Immutable
open WoofWare.PosixKernel

/// A buffer-pointer argument to a `SystemNative_*` entry point, classified as
/// far as a kernel's own address check can see it.
///
/// This is the same split `ManagedPointerSource.tryBitPatternBits` makes: a
/// byref names storage, while `Null` and `NativeIntPlaceholder` are bit
/// patterns naming none. A guest produces the latter only by hand-rolling a
/// P/Invoke, since the BCL's own wrappers pass real spans.
[<RequireQualifiedAccess>]
type internal BufferPointer =
    /// Real allocated guest storage, and so an address inside the user address
    /// space of any platform we model. Carried decomposed rather than as a whole
    /// `ManagedPointerSource` so that a bit pattern cannot be spelled here: the
    /// address check below treats every `Storage` as in range without asking.
    | Storage of root : ByrefRoot * projections : ByrefProjection list
    /// A raw address naming no storage. `RawAddress 0UL` is the null pointer,
    /// which some entry points must tell apart from an unmapped one because
    /// their C counterpart does.
    | RawAddress of address : uint64
    /// The address of a runtime data structure — a method table, a type handle,
    /// a GC handle — which PawPrint models symbolically and so has no number
    /// for.
    ///
    /// A user address, because on a real runtime it is ordinary allocated
    /// memory: `write(fd, (byte*)typeof(int).TypeHandle.Value, 0)` succeeds on
    /// the host. Not addressable byte by byte, though, so a caller that reaches
    /// the transfer itself must refuse rather than invent the bytes.
    | Symbolic of operation : string * argName : string * argument : CliType
    /// A value with no address behind it at all: the difference of two pointers
    /// into separate storages, which PawPrint keeps synthetic precisely because
    /// it has no number for it.
    ///
    /// Distinct from `Symbolic`, which names real memory whose address merely
    /// goes unmodelled. Nothing can be transferred through this, and a kernel
    /// that screens addresses up front cannot be asked about it either — but
    /// neither refusal belongs at classification time, because an entry point
    /// that never inspects its buffer still has to answer.
    | Unstatable of operation : string * argName : string * argument : CliType

[<RequireQualifiedAccess>]
module internal BufferPointer =
    /// How this classification looks to a kernel, which is less than PawPrint
    /// knows.
    ///
    /// `Symbolic` and `Unstatable` carry diagnostic payloads only so that a
    /// refusal can name the value the guest passed; a kernel has no concept of
    /// either, and what it does have a concept of — mapped, unmapped, and the
    /// two shapes it cannot answer about — is what crosses.
    let toUserBuffer (pointer : BufferPointer) : UserBuffer<KernelAddress> =
        match pointer with
        | BufferPointer.Storage (root, projections) ->
            UserBuffer.Mapped (
                KernelAddress.Guest
                    {
                        Root = root
                        Projections = projections
                    }
            )
        | BufferPointer.RawAddress address -> UserBuffer.Unmapped address
        | BufferPointer.Symbolic _ -> UserBuffer.Opaque
        | BufferPointer.Unstatable _ -> UserBuffer.Addressless

    /// PawPrint's half of a refused buffer: which entry point asked, which
    /// argument it was, what the guest actually passed, and what PawPrint would
    /// have to represent to answer. The library's half says why no kernel answer
    /// exists.
    ///
    /// Total rather than partial, and loudly so for the two answerable cases:
    /// storage and a raw address are both things a kernel answers about, so a
    /// refusal naming one is an interpreter bug rather than a message to render.
    let refusalMessage (pointer : BufferPointer) (refusal : BufferRefusal) : string =
        match pointer with
        | BufferPointer.Symbolic (operation, argName, argument) ->
            $"%s{operation}: %s{argName} is %O{argument}, the address of a runtime data structure PawPrint models symbolically rather than as bytes. %s{BufferRefusal.describe refusal} Pass a buffer that names guest storage."
        | BufferPointer.Unstatable (operation, argName, argument) ->
            $"%s{operation}: %s{argName} is %O{argument}, the difference of two pointers into separate storages. %s{BufferRefusal.describe refusal} Subtracting pointers that do not point into one object does not produce a buffer."
        | BufferPointer.Storage _
        | BufferPointer.RawAddress _ ->
            failwith
                $"BufferPointer.refusalMessage: %O{pointer} names a buffer a kernel can answer about, so there is no refusal to describe (this is an interpreter bug)."

    /// What PawPrint knows, from the pointer alone, about why a kernel call
    /// given this buffer can have been refused: a symbolic or unstatable
    /// pointer is a buffer the kernel cannot represent. Empty for a pointer a
    /// kernel answers about, whose refusal was some other reason's.
    let unmodelledHint (pointer : BufferPointer) : string =
        match pointer with
        | BufferPointer.Symbolic (_, argName, argument) ->
            $"`%s{argName}` is %O{argument}, the address of a runtime data structure PawPrint models symbolically rather than as bytes; pass a buffer that names guest storage."
        | BufferPointer.Unstatable (_, argName, argument) ->
            $"`%s{argName}` is %O{argument}, the difference of two pointers into separate storages, which does not produce a buffer."
        | BufferPointer.Storage _
        | BufferPointer.RawAddress _ -> ""

    /// The pointer this classification names, for a caller about to transfer
    /// bytes through it.
    ///
    /// `None` for every raw address, null included: real `write(2)` and
    /// `getcwd(3)` alike answer EFAULT for both, having performed no I/O, so an
    /// entry point that is about to dereference its buffer collapses them
    /// rather than aborting the interpreter. Callers whose C counterpart
    /// distinguishes them match on `RawAddress 0UL` instead.
    ///
    /// A symbolic address refuses instead of answering. EFAULT would be a wrong
    /// answer rather than an approximate one: a real runtime's method table is
    /// mapped and readable, so the host transfers those bytes, and PawPrint has
    /// no bytes to transfer.
    let dereferenceable (pointer : BufferPointer) : ManagedPointerSource option =
        match pointer with
        | BufferPointer.Storage (root, projections) ->
            Some (
                ManagedPointerSource.Byref
                    {
                        Root = root
                        Projections = projections
                    }
            )
        | BufferPointer.RawAddress _ -> None
        | BufferPointer.Symbolic _ -> failwith (refusalMessage pointer BufferRefusal.OpaqueAtTransfer)
        | BufferPointer.Unstatable _ -> failwith (refusalMessage pointer BufferRefusal.AddresslessAtTransfer)

/// What System.Native's `SystemNative_HandleNonCanceledPosixSignal` did to the
/// process: the signal's default, which the shim applies when no managed
/// handler cancelled the signal.
[<RequireQualifiedAccess>]
type NonCanceledPosixSignal =
    /// The process carries on, in this state.
    | Continues of IlMachineState
    /// The process carries on, in this state, with errno left holding `error`:
    /// a call the shim made failed, and the shim does not check.
    | ContinuesWithErrno of IlMachineState * error : UnixError
    /// The shim re-raised the signal at its default, which killed the process;
    /// the state is the machine as it stood when the signal was re-raised, and
    /// `ended` the kernel's answer to the re-raise, whose `EndedProcess.termination` is
    /// `ProcessTermination.Signaled`.
    | Terminated of IlMachineState * ended : ProcessEnd

[<RequireQualifiedAccess>]
module NativeSystemNative =
    /// The OS thread id of the thread currently executing the native call.
    let private osThreadIdOf (_operation : string) (ctx : NativeCallContext) : OsThreadId =
        UnixThreadState.osThreadId (EmulatedKernel.taskOf ctx.Thread ctx.State.Kernel.Tasks)

    let private pushInt32 (value : int) (ctx : NativeCallContext) : NativeHandlerResult =
        ctx.State
        |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim value)) ctx.Thread
        |> NativeHandlerResult.completed

    /// What a read did: the bytes it moved into the caller's buffer, not yet
    /// built, or the errno it failed with.
    let private (|Moved|ReadFailed|) (answer : ReadAnswer) : Choice<CopyOutBytes, UnixError> =
        match answer with
        | ReadAnswer.Completed bytes -> Moved bytes
        | ReadAnswer.Failed error -> ReadFailed error

    /// What a guest did to reach one of the kernel's refusals of a Darwin row
    /// nobody has measured, and what would lift it. The kernel names the row;
    /// every handler that can meet one adds this.
    let private unmeasuredDarwinRow : string =
        "Only a Darwin kernel refuses this, and only for an inode whose owner or group is not the caller's, which a guest meets when `KernelConfig.FileSystem` or `KernelConfig.FileSystemRootOwner` states another owner. Measuring the row needs root, or a second user, on Darwin; the flavour-divergence table in the emulated-posix-kernel skill lists what has been measured."

    /// `unmeasuredDarwinRow`, for a handler whose call a Darwin kernel can
    /// refuse for such a row, said only on Darwin: elsewhere no such row exists.
    let private darwinRowAdvice (platform : SimulatedUnixPlatform) : string =
        match SimulatedUnixPlatform.flavour platform with
        | SimulatedUnixFlavour.Darwin -> $"If the kernel names an unmeasured Darwin row: %s{unmeasuredDarwinRow}"
        | SimulatedUnixFlavour.Linux -> ""

    /// The socket `fd` names in `kernel`'s process, if it names one: what a handler reads
    /// to say how a guest came to hold the socket a call was refused for.
    let private socketOf (fd : int) (kernel : EmulatedKernel) : SocketDescription option =
        match UnixSystem.descriptorTarget kernel.ProcessId fd kernel.System with
        | Some (OpenFileTarget.Socket socket) -> UnixSystem.socket socket kernel.System
        | Some _
        | None -> None

    /// PawPrint's half of a refused transfer through `buffer` on `fd`, which it
    /// derives from its own state: how a guest came to make the call, which is
    /// a fact about CoreLib rather than about any kernel. `entryPoint` is the
    /// managed call the advice names (`Send`, `Receive`), and `palFlags` the
    /// guest's `SocketFlags`, for a socket call.
    let private transferAdvice
        (entryPoint : string)
        (fd : int)
        (buffer : BufferPointer)
        (palFlags : int option)
        (kernel : EmulatedKernel)
        : string
        =
        let system = kernel.System

        KernelRefusal.advising
            [
                BufferPointer.unmodelledHint buffer
                match buffer with
                | BufferPointer.RawAddress _ ->
                    $"`buffer` is %O{buffer}: CoreLib passes a buffer it holds, so this is a hand-rolled P/Invoke."
                | BufferPointer.Storage _
                | BufferPointer.Symbolic _
                | BufferPointer.Unstatable _ -> ""
                match palFlags with
                | Some flags when flags <> 0 ->
                    $"The guest passed SocketFlags 0x%x{flags}, which CoreLib passes through from the caller's Socket.%s{entryPoint}."
                | Some _
                | None -> ""
                match UnixSystem.descriptorTarget kernel.ProcessId fd system with
                | Some (OpenFileTarget.Socket socket) ->
                    match UnixSystem.socket socket system with
                    | Some description when (SocketPhase.connectionEnd description.Phase).IsNone ->
                        $"A Socket.%s{entryPoint} on a socket that is not connected reaches this."
                    | Some _
                    | None -> ""
                | Some _
                | None -> ""
                if ProcessId.toInt32 kernel.ProcessId = 1 then
                    "If the kernel names the init process: configure a process ID other than 1 (KernelConfig.ProcessId)."
                else
                    ""
                "If the kernel says which task would take SIGPIPE is not modelled: PawPrint delivers a process's signals to its main thread only (SignalDispatch), so a guest that catches SIGPIPE must not block it on its main thread while another thread does not."
            ]

    /// What lifts a refusal of a privileged caller's row on Darwin, which
    /// nobody has measured, said only where the process is such a caller.
    let private privilegedDarwinAdvice (kernel : EmulatedKernel) : string =
        match SimulatedUnixPlatform.flavour kernel.UnixPlatform with
        | SimulatedUnixFlavour.Darwin when
            (UnixSystem.credentials kernel.ProcessId kernel.System).EffectiveUser = UserId.root
            ->
            "Configure a user other than root (KernelConfig.UserId), or the Linux platform, to run this guest."
        | SimulatedUnixFlavour.Darwin
        | SimulatedUnixFlavour.Linux -> ""

    /// Store the errno a failed syscall earned, in the raw numbering this
    /// kernel's flavour uses, and hand back the state to push a sentinel from.
    ///
    /// The library speaks `UnixError`; which integer that is on this platform is
    /// a fact `SimulatedUnixPlatform` owns, and applying it is the last thing
    /// PawPrint does before the guest sees a number.
    ///
    /// For a syscall whose signature returns no system, so that there is nothing
    /// to write back. Handing the unchanged projection to `withErrno` instead
    /// would work, but it would say the syscall wrote.
    let internal withErrnoOnly (ctx : NativeCallContext) (error : UnixError) (state : IlMachineState) : IlMachineState =
        let numbering = SimulatedUnixPlatform.rawErrnoNumbering state.Kernel.UnixPlatform

        state.MapKernel (EmulatedKernel.withLastSystemError ctx.Thread (UnixError.toRawErrnoUnder numbering error))

    /// Record what a C library function that succeeded left in errno.
    let private withErrnoOnSuccess
        (ctx : NativeCallContext)
        (errno : ErrnoOnSuccess)
        (state : IlMachineState)
        : IlMachineState
        =
        match errno with
        | ErrnoOnSuccess.Untouched -> state
        | ErrnoOnSuccess.Cleared -> state.MapKernel (EmulatedKernel.withLastSystemError ctx.Thread 0)
        | ErrnoOnSuccess.Left error -> withErrnoOnly ctx error state

    /// Write back the system a syscall failed from, and record the errno that
    /// failure produced. A failure still changes the system in general: `flock`
    /// advances the descriptor table before it discovers the conflict.
    let internal withErrno
        (ctx : NativeCallContext)
        (error : UnixError)
        (system : UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>)
        (state : IlMachineState)
        : IlMachineState
        =
        state.MapKernel (EmulatedKernel.withUnix system) |> withErrnoOnly ctx error

    /// The signal that a signo handed to `SystemNative_EnablePosixSignalHandling`,
    /// `SystemNative_DisablePosixSignalHandling` or
    /// `SystemNative_HandleNonCanceledPosixSignal` names under the configured
    /// platform's numbering.
    ///
    /// By contract the BCL only calls those entry points with a signo that
    /// `SystemNative_GetPlatformSignalNumber` returned non-zero for, and the
    /// real shim asserts `signalCode > 0 && signalCode <= GetSignalMax()`. A
    /// signo outside that range can only be a guest bypassing the registration
    /// path with a hand-rolled P/Invoke, and this fails loudly rather than
    /// mirror the shim indexing its tables out of bounds. Within the range,
    /// `ValueNone` is the one number the shim admits that the kernel has no
    /// signal for: Darwin's 32, which is its `NSIG`.
    let private signalWithinShimRange
        (operation : string)
        (numbering : SignalNumbering)
        (signo : int)
        : Signal voption
        =
        let signalMax = PosixSignalPal.signalMax numbering

        if signo <= 0 || signo > signalMax then
            failwith
                $"%s{operation}: refusing out-of-range signo %d{signo} (signos arriving here must lie within (0, %d{signalMax}] under the %O{numbering} numbering; this looks like a guest bypassing SystemNative_GetPlatformSignalNumber)"

        Signal.ofRawSignoUnder numbering signo

    /// Write back the system a syscall answered from, having neither failed nor
    /// been refused. Errno is left alone, as a successful syscall leaves it.
    let internal withAnswered
        (system : UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>)
        (state : IlMachineState)
        : IlMachineState
        =
        state.MapKernel (EmulatedKernel.withUnix system)

    /// A sleeping syscall that a signal interrupted (an `Interrupted` answer), made
    /// by a shim function that calls it again: every one that sleeps does, in a
    /// `while ((rv = call(...)) < 0 && errno == EINTR);` loop, and a kernel
    /// restart has the same effect without the `EINTR`. So the guest never sees
    /// the interruption returned, only its trace: after `EINTR`, errno holds it,
    /// and keeps it if the call then succeeds.
    ///
    /// Writes `system` back, with the park the interruption cleared, and leaves
    /// the thread Runnable to issue the call again from the top. The thread owes
    /// its return to user mode, which the leader makes between two steps
    /// (`SignalDispatch.poll`): that runs the signal's handlers, and ends the
    /// call, writing `EINTR` to errno if it fails with it. A re-entered handler
    /// finds no park and makes the call again. It reads its arguments again, as
    /// the shim does, except `locals`: what the shim read from guest memory
    /// once, before its loop, which the frame keeps for the handler to use
    /// instead.
    let private callAgainAfterSignal
        (ctx : NativeCallContext)
        (operation : string)
        (locals : NativeLocals option)
        (system : UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>)
        (state : IlMachineState)
        : NativeHandlerResult
        =
        // Only the leader takes a signal (`SignalDispatch.poll`), so only the
        // leader returns to user mode before the call is made again; another
        // thread interrupted would make its next call owing that return.
        if ctx.Thread <> state.Kernel.Leader then
            failwith
                $"%s{operation}: a signal interrupted thread %O{ctx.Thread}'s sleeping call, but PawPrint returns only the leader %O{state.Kernel.Leader} to user mode. Nothing PawPrint answers directs a signal at any other thread (this is an interpreter bug)."

        let state =
            withAnswered system state
            |> IlMachineState.mapFrame
                ctx.Thread
                state.ThreadState.[ctx.Thread].ActiveMethodState
                (MethodState.withNativeLocals locals)

        NativeHandlerResult.reenterRetainingFrame state

    /// `SystemNative_HandleNonCanceledPosixSignal(signo)`: apply `signo`'s
    /// default, which no managed handler cancelled, as System.Native does.
    /// The BCL calls it from managed code, and the shim's dispatcher calls it
    /// itself for a signal it finds no registration for, or whose callback
    /// reported it unhandled. `operation` names the caller, for a refusal, and
    /// `thread` is the thread that makes the call.
    ///
    /// Which signal a signo names, and so which arm it takes, is read under
    /// the configured platform's numbering: 29 is SIGIO on Linux and
    /// terminates, and SIGINFO on Darwin and is discarded.
    let handleNonCanceledPosixSignal
        (operation : string)
        (thread : ThreadId)
        (signo : int)
        (state : IlMachineState)
        : NonCanceledPosixSignal
        =
        let numbering = SimulatedUnixPlatform.signalNumbering state.Kernel.UnixPlatform

        match signalWithinShimRange operation numbering signo with
        | ValueNone ->
            // Darwin's 32. The shim's `default:` branch restores a handler
            // that was never installed and calls `kill(g_pid, 32)`; the kernel
            // refuses both with EINVAL, the shim checks neither, and the
            // process carries on with that errno.
            NonCanceledPosixSignal.ContinuesWithErrno (state, UnixError.EINVAL)
        | ValueSome signal when PosixSignalPal.handledWithoutRestoring signal ->
            // An explicit no-op arm (SIGCONT, SIGTSTP, SIGTTIN, SIGTTOU,
            // SIGCHLD, SIGURG, SIGWINCH): the runtime cannot stop or continue
            // itself, and the ignored ones are literally no-ops. What the
            // SIGCONT and SIGCHLD arms do besides is for a terminal and for
            // console configuration, which PawPrint has neither of. The
            // shim's handler stays installed.
            NonCanceledPosixSignal.Continues state
        | ValueSome signal ->

        // The `default:` arm does nothing if the disposition the shim saved
        // when it installed its handler was a handler (which its own handler
        // has already run, unless the signal is SIGINT, SIGQUIT or SIGTERM) or
        // `SIG_IGN`. Otherwise it restores that saved disposition and
        // re-raises the signal with `kill(2)`, so the process gets the
        // kernel's default: this sends it through the kernel model as a
        // signal the process sends itself.
        match PosixSignalShim.original signal state.Kernel.PosixSignalShim with
        | SignalDisposition.Catch _ when not (PosixSignalShim.isCancelableTermination signal) ->
            NonCanceledPosixSignal.Continues state
        | SignalDisposition.Catch saved ->
            // SIGINT, SIGQUIT or SIGTERM, restored to a handler the shim did
            // not run: that handler would run on the re-raise. PawPrint's
            // startup table holds none for these three, and nothing else
            // installs one.
            failwith
                $"%s{operation}: %O{signal} under the %O{numbering} numbering would be restored to %O{saved} and re-raised, running native code PawPrint does not model."
        // The shim returns early for a saved SIG_IGN ("Original handler
        // doesn't do anything"). Restoring the ignore and re-raising the
        // signal, as below, discards it, which comes to the same thing.
        | SignalDisposition.Ignore
        | SignalDisposition.Default ->

        match Signal.defaultDispositionUnder numbering signal with
        | DefaultDisposition.Stop
        | DefaultDisposition.Continue ->
            // The `default:` arm would restore `SIG_DFL` and re-raise, and the
            // kernel would then stop or continue the whole process, which
            // PawPrint does not model. No signal the BCL can register gets
            // here — the ones with these defaults either have an explicit arm
            // or are SIGSTOP, which `EnablePosixSignalHandling` refuses — so
            // this is a guest hand-rolling the P/Invoke, and it is refused
            // rather than answered with an invented continuation.
            failwith
                $"%s{operation}: signo %d{signo} (%O{signal} under the %O{numbering} numbering) reaches the shim's default arm, which would restore the kernel's disposition and re-raise it; the kernel would then stop or continue the process, which PawPrint does not model. Only a guest bypassing PosixSignalRegistration can reach this."
        | DefaultDisposition.Ignore
        | DefaultDisposition.Terminate ->
            // `RestoreSignalHandler`, then `kill(g_pid, signalCode)`. For a
            // signal the kernel discards (Darwin's SIGIO and SIGINFO) the
            // process carries on, with no native handler for the signal any
            // more; `g_hasPosixSignalRegistrations` stays set, but it is only
            // read for a signal the native handler has written to the pipe,
            // and the handler is gone. An instance the native handler wrote
            // before the restore is still in the pipe, and still reaches the
            // callback.
            //
            // `sigaction` refuses the restore for SIGKILL, SIGSTOP and glibc's
            // 32 and 33, which the shim does not check: it re-raises the signal
            // under whatever disposition it has. The errno the refusal leaves
            // is never read: of those, SIGKILL and Linux's 32 kill the process
            // below, the stop signals were refused above, and glibc's 33 is
            // refused below.
            let restored =
                state.MapKernel (fun kernel ->
                    let system, shim, _ =
                        PosixSignalShim.restoreHandler
                            numbering
                            signal
                            (kernel.Caller thread)
                            kernel.System
                            kernel.PosixSignalShim

                    { EmulatedKernel.withUnix system kernel with
                        PosixSignalShim = shim
                    }
                )

            // Asked of the kernel rather than through the C library, which will
            // not report Linux's 33.
            match UnixSignal.sigactionSyscall (state.Kernel.Caller thread) signo None restored.Kernel.System with
            | SigactionAnswer.Completed (SignalDisposition.Catch action), _ ->
                // Linux's 33, whose handler is glibc's own.
                failwith
                    $"%s{operation}: re-raising %O{signal} under the %O{numbering} numbering would run its handler (%O{action.Handler}), native code PawPrint does not model."
            | SigactionAnswer.Completed SignalDisposition.Default, _
            | SigactionAnswer.Completed SignalDisposition.Ignore, _
            // Darwin will not report SIGKILL, which nothing can catch.
            | SigactionAnswer.Failed _, _ -> ()

            let system = restored.Kernel.System

            match
                UnixSignal.kill (state.Kernel.Caller thread) (ProcessId.toInt32 state.Kernel.ProcessId) signo system
            with
            | ProcessFate.Continues (KillAnswer.Completed KillOutcome.ProcessRuns, after) ->
                NonCanceledPosixSignal.Continues (restored.MapKernel (EmulatedKernel.withUnix after))
            | ProcessFate.ProcessEnded (ended, remaining) ->
                match EndedProcess.termination ended with
                | ProcessTermination.Signaled _ ->
                    NonCanceledPosixSignal.Terminated (
                        restored,
                        {
                            Ended = ended
                            Remaining = remaining
                        }
                    )
                | ProcessTermination.Exited _ ->
                    failwith
                        $"%s{operation}: re-raising %O{signal} ended the process with an exit status (%O{EndedProcess.termination ended}), which only an exit can"
            | other ->
                failwith
                    $"%s{operation}: re-raising %O{signal} under the %O{numbering} numbering at its default did not terminate or discard it: %O{other}"

    /// The managed method an unmanaged-function-pointer argument names, which
    /// the BCL takes with `&Callback` (a `ldftn`) on an
    /// `[UnmanagedCallersOnly]` method of its own. Fails on any other value:
    /// it has no callable identity to record, and dropping it would let the
    /// BCL register a callback that PawPrint could never call.
    ///
    /// The callback's locals are concretised here, in the step that installs it,
    /// which may load an assembly: see `SignalHandler.ofMethodInfo`.
    let private signalCallbackArgument
        (ctx : NativeCallContext)
        (operation : string)
        (argument : CliType)
        (state : IlMachineState)
        : IlMachineState * SignalHandler
        =
        match CliType.unwrapPrimitiveLikeDeep argument with
        | CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.FunctionPointer target)) ->
            let callback = FunctionPointerTarget.requireManaged operation target

            let state, localTypes =
                ExecutionConcretization.concretizeLocals ctx.LoggerFactory ctx.BaseClassTypes callback state

            state, SignalHandler.ofMethodInfo callback localTypes
        | other ->
            failwith
                $"%s{operation}: expected a FunctionPointer argument (from Ldftn on a managed callback), got %O{other}"

    /// The signal half of `SystemNative_InitializeTerminalAndSignalHandling`,
    /// issued by `thread`: on the first call, `InitializeSignalHandlingCore`
    /// makes the signal pipe with `pipe()` (`O_CLOEXEC`, blocking), starts the
    /// dispatcher, and saves the console signals' dispositions (see
    /// `PosixSignalShim.saveConsoleSignals`). Every later call finds it done
    /// and changes nothing.
    ///
    /// The pipe takes the two lowest free descriptors, read end first, as any
    /// pipe does, so every descriptor the guest is handed afterwards is two
    /// higher than it would have been. `Error` is the errno the pipe failed
    /// with, when no pipe or dispatcher was made.
    let initializeSignalHandling
        (operation : string)
        (thread : ThreadId)
        (state : IlMachineState)
        : Result<IlMachineState, UnixError>
        =
        if PosixSignalShim.isInitialized state.Kernel.PosixSignalShim then
            Ok state
        else

        // Measured: in a real .NET 10 process, registering the first
        // PosixSignalRegistration took exactly the two lowest free
        // descriptors, a pipe whose read end is the lower, O_RDONLY and O_WRONLY,
        // both FD_CLOEXEC and neither O_NONBLOCK, on Darwin 27.0.0 (.NET 10.0.7)
        // and Linux in a container (.NET 10.0.11); the next descriptor opened
        // was two higher than before
        // (docs/plans/2026-08-23-posix-kernel-extraction/signal-pipe-descriptors.cs).
        let flags = PipeFlagsPal.closeOnExec state.Kernel.UnixPlatform

        let created =
            try
                UnixPipe.pipe2
                    (state.Kernel.Caller thread)
                    flags
                    (UserBuffer.Mapped KernelAddress.ByValue)
                    state.Kernel.System
            with :? UnmodelledException as e ->
                KernelRefusal.fail $"%s{operation}: the kernel will not make System.Native's signal pipe" e

        match created with
        // `pipe2` leaves the system as it was when it fails.
        | Pipe2Answer.Failed error, _ -> Error error
        | Pipe2Answer.Created (readFd, writeFd), system ->

        let readDescription =
            match
                FileDescriptorRegistry.tryFindId readFd (UnixSystem.fileDescriptors state.Kernel.ProcessId system)
            with
            | Some id -> id
            | None ->
                failwith
                    $"%s{operation}: the kernel answered descriptor %d{readFd} as the signal pipe's read end, but no descriptor %d{readFd} is open (this is a bug in UnixPipe.pipe2)."

        let state, dispatcher =
            withAnswered system state |> IlMachineState.allocateParkedThread thread

        state.MapKernel (fun kernel ->
            let numbering = SimulatedUnixPlatform.signalNumbering kernel.UnixPlatform

            { kernel with
                PosixSignalShim =
                    kernel.PosixSignalShim
                    |> PosixSignalShim.saveConsoleSignals numbering (kernel.Caller thread) kernel.System
                    |> PosixSignalShim.markInitialized
                        dispatcher
                        {
                            ReadEnd = readFd
                            WriteEnd = writeFd
                            ReadDescription = readDescription
                        }
            }
        )
        |> Ok

    /// The `int32_t` a shim's transfer entry point returns for a kernel answer
    /// of `written` bytes, when it was asked to move `bufferSize`.
    ///
    /// The shim casts the kernel's `ssize_t` straight to `int32_t`, asserting
    /// that it is at most the size it asked for; a kernel never moves more than
    /// it was asked to, so anything else is a bug here or in the library.
    let private shimTransferCount (operation : string) (bufferSize : int) (written : int64) : int =
        if written < 0L || written > int64 bufferSize then
            failwith
                $"%s{operation}: the kernel reported moving %d{written} bytes of the %d{bufferSize} it was asked for. A kernel never moves more than it was asked to, nor a negative number of bytes (this is an interpreter bug)."

        int written

    /// Decode an `intptr_t` file-descriptor argument to the descriptor the
    /// kernel is asked about, as the shim's `ToFileDescriptor`
    /// (src/native/libs/Common/pal_utilities.h) does: by keeping the low 32
    /// bits, so `0x1_0000_0003` is descriptor 3. PawPrint represents such an
    /// argument as `NativeIntSource.Verbatim`. Refuses non-verbatim sources
    /// because their provenance encodes something other than an fd integer,
    /// which the FileDescriptorRegistry has no way to interpret.
    let private fdArgument (operation : string) (arg : CliType) : int =
        match CliType.unwrapPrimitiveLikeDeep arg with
        | CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim value)) ->
            // `ToFileDescriptor` asserts that the value is a plausible
            // descriptor, but the shipped shim is a release build, so the
            // assert is compiled out and what remains is `(int)fd`.
            int value
        | CliType.Numeric (CliNumericType.NativeInt source) ->
            failwith
                $"%s{operation}: expected verbatim IntPtr file descriptor, got tagged native-int source %O{source} (fd integers should arrive as plain numeric values across the SystemNative boundary)"
        | other -> failwith $"%s{operation}: expected IntPtr file descriptor, got %O{other}"

    /// The bits of an `nuint`-shaped size argument.
    ///
    /// Fails on a synthetic cross-storage subtraction value, which the interpreter cannot translate
    /// to a concrete `size_t`.
    let internal sizeArgument (operation : string) (arg : CliType) : uint64 =
        match CliType.unwrapPrimitiveLikeDeep arg with
        | CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim count)) -> uint64<int64> count
        | CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.SyntheticCrossArrayOffset count)) ->
            failwith
                $"%s{operation}: size came from synthetic cross-storage pointer subtraction %O{count}, which is not a valid UIntPtr length"
        | CliType.Numeric (CliNumericType.Int64 (Int64Source.Verbatim count)) -> uint64<int64> count
        | CliType.Numeric (CliNumericType.Int64 (Int64Source.SyntheticCrossArrayOffset count)) ->
            failwith
                $"%s{operation}: size came from synthetic cross-storage pointer subtraction %O{count}, which is not a valid UIntPtr length"
        | CliType.Numeric (CliNumericType.Int32 count) -> uint64<int64> (int64<int> count)
        | other -> failwith $"%s{operation}: expected UIntPtr size, got %O{other}"

    /// Decode an `nuint`-shaped allocation size argument to an `int` byte count.
    /// Returns `ValueNone` for a size larger than the interpreter's Int32 byte-offset
    /// model can represent, which it cannot allocate even in principle, so that the
    /// caller can return a null pointer, as a C library does for a size it cannot
    /// satisfy, and let CoreLib raise a catchable `OutOfMemoryException`.
    ///
    /// Fails as `sizeArgument` does.
    let private allocationSizeArgument (operation : string) (arg : CliType) : int voption =
        let bits = sizeArgument operation arg

        if bits > uint64<int> System.Int32.MaxValue then
            ValueNone
        else
            ValueSome (int<uint64> bits)

    /// Classify a buffer-pointer argument, keeping the numeric address of the
    /// ones that have one.
    ///
    /// Pure inspection of the argument's shape: it resolves nothing to a cell,
    /// so an entry point whose C counterpart returns an error *without
    /// dereferencing the buffer* may classify first and still answer that error
    /// — a guest may legally hand such a call an unresolvable bit pattern like
    /// `(byte*)123`, and the real shim never touches it.
    ///
    /// The two encodings of one guest-level value agree here. A raw address can
    /// arrive as a `Verbatim` bit pattern or, after a managed conversion, as a
    /// `NativeIntPlaceholder`; both are `RawAddress`, so neither reaches storage
    /// resolution.
    let internal bufferPointerArgument (operation : string) (argName : string) (arg : CliType) : BufferPointer =
        let classify (ptr : ManagedPointerSource) : BufferPointer =
            match ptr with
            | ManagedPointerSource.Byref {
                                             Root = root
                                             Projections = projections
                                         } -> BufferPointer.Storage (root, projections)
            | ManagedPointerSource.Null -> BufferPointer.RawAddress 0UL
            // The placeholder's own contract is that it must never be
            // dereferenced; it exists to carry a bit pattern through a managed
            // reference.
            | ManagedPointerSource.NativeIntPlaceholder bits -> BufferPointer.RawAddress (uint64 bits)

        // The conversions below are reinterpretations, not range checks: a
        // guest's `(byte*)-1` is the top of the address space, which is exactly
        // the value an address check must see.
        match CliType.unwrapPrimitiveLikeDeep arg with
        | CliType.RuntimePointer pointer ->
            // Matched without a catch-all so that a new `CliRuntimePointer` case
            // has to be classified here rather than falling into the
            // interpreter-bug arm below, where it would abort a call the host
            // answers.
            match pointer with
            | CliRuntimePointer.Managed ptr -> classify ptr
            | CliRuntimePointer.Verbatim bits -> BufferPointer.RawAddress (uint64 bits)
            | CliRuntimePointer.TypeHandlePtr _
            | CliRuntimePointer.TypeDescPtr _
            | CliRuntimePointer.FieldRegistryHandle _
            | CliRuntimePointer.MethodRegistryHandle _
            | CliRuntimePointer.MethodTablePtr _
            | CliRuntimePointer.MethodTableAuxiliaryDataPtr _
            | CliRuntimePointer.PerInstInfoPtr _
            | CliRuntimePointer.PerInstDictPtr _
            | CliRuntimePointer.GcHandlePtr _ -> BufferPointer.Symbolic (operation, argName, arg)
        | CliType.Numeric (CliNumericType.NativeInt source) ->
            // Exhaustive for the same reason as the pointer match above, and it
            // is reached: `(byte*)(delegate*<void>)&M` stays a
            // `NativeIntSource.FunctionPointer` rather than becoming a
            // `RuntimePointer`, so a buffer parameter does see these.
            match source with
            | NativeIntSource.ManagedPointer ptr -> classify (ManagedPointerSource.Byref ptr)
            | NativeIntSource.Verbatim bits -> BufferPointer.RawAddress (uint64 bits)
            // An opaque hash is an exact bit pattern by its own contract, so it
            // is as good an address as any other number a guest invents.
            | NativeIntSource.OpaqueHashBits bits -> BufferPointer.RawAddress (uint64 bits)
            | NativeIntSource.FunctionPointer _
            | NativeIntSource.TypeHandlePtr _
            | NativeIntSource.TypeDescPtr _
            | NativeIntSource.MethodTablePtr _
            | NativeIntSource.MethodTableAuxiliaryDataPtr _
            | NativeIntSource.PerInstInfoPtr _
            | NativeIntSource.PerInstDictPtr _
            | NativeIntSource.MethodHandlePtr _
            | NativeIntSource.FieldHandlePtr _
            | NativeIntSource.AssemblyHandle _
            | NativeIntSource.ModuleHandle _
            | NativeIntSource.MetadataImportHandle _
            | NativeIntSource.GcHandlePtr _
            | NativeIntSource.EventPipeProviderPtr _
            | NativeIntSource.EventPipeEventPtr _
            | NativeIntSource.LowLevelMonitorPtr _
            | NativeIntSource.WaitHandlePtr _
            | NativeIntSource.OpenSslPtr _
            | NativeIntSource.AssemblyBinderPtr _
            | NativeIntSource.ObjcPtr _ -> BufferPointer.Symbolic (operation, argName, arg)
            // Not an address at all, but classification must stay total: an
            // entry point that never inspects its buffer has to keep answering,
            // so the refusal waits until something actually needs the address.
            | NativeIntSource.SyntheticCrossArrayOffset _ -> BufferPointer.Unstatable (operation, argName, arg)
        | other ->
            failwith
                $"%s{operation}: expected %s{argName} to be a managed pointer, raw verbatim address, or null literal, got %O{other} (this is an interpreter bug)"

    /// Which way bytes move through a caller-supplied buffer.
    [<RequireQualifiedAccess>]
    type internal BufferTransfer =
        | Into
        | OutOf

    /// Refuse a transfer whose bytes would not all land inside the storage the
    /// buffer names.
    ///
    /// Nothing a kernel does: `access_ok` bounds a range against the address
    /// space, never against the guest's own allocation, so a real kernel serves
    /// an over-long transfer by touching whatever follows the buffer. PawPrint's
    /// address space is a graph of typed cells with nothing following anything,
    /// so it has no bytes to touch — and reporting the guest's mistake is worth
    /// more here than reproducing the corruption would be.
    ///
    /// Only what has been established is refused: a buffer whose coordinate or
    /// whose storage's size cannot be derived is let past, to fail (or not) at
    /// the access itself.
    let internal requireBufferRoom
        (ctx : NativeCallContext)
        (operation : string)
        (direction : BufferTransfer)
        (buffer : ManagedPointerSource)
        (byteCount : int)
        (state : IlMachineState)
        : unit
        =
        match StorageLocation.byteRangeFit ctx.BaseClassTypes state buffer byteCount with
        | StorageLocation.ByteRangeFit.Fits
        | StorageLocation.ByteRangeFit.Undecided -> ()
        | StorageLocation.ByteRangeFit.Escapes (storage, offset, extent) ->
            let verb, wouldTouch =
                match direction with
                | BufferTransfer.Into -> "write", "overwrite whatever follows that buffer"
                | BufferTransfer.OutOf -> "read", "send whatever follows that buffer"

            let byteCountOf (count : int64) : string =
                if count = 1L then "1 byte" else $"%d{count} bytes"

            failwith
                $"%s{operation}: the call would %s{verb} %s{byteCountOf (int64 byteCount)} starting at byte %d{offset} of %O{storage}, which spans %s{byteCountOf extent}, so the range leaves the storage the buffer names. A real kernel would %s{wouldTouch}; PawPrint's address space is a graph of typed cells, so there is nothing following it and no answer to give. Pass a buffer with room for the bytes requested."

    /// Write `bytes` through a caller-supplied `byte*`, whatever storage the
    /// pointer actually names (a `localloc` block, a pinned `byte[]`, native
    /// heap).
    ///
    /// `buffer` must not be null; that is the caller's business, because what a
    /// null buffer *means* differs per entry point (ERANGE here, EFAULT
    /// elsewhere). Room for the bytes is checked here rather than by the caller,
    /// because what must fit is what actually moves — a short read at
    /// end-of-file transfers nothing and so needs no room at all.
    let internal writeBytesThrough
        (ctx : NativeCallContext)
        (operation : string)
        (buffer : ManagedPointerSource)
        (bytes : ImmutableArray<byte>)
        (state : IlMachineState)
        : IlMachineState
        =
        requireBufferRoom ctx operation BufferTransfer.Into buffer bytes.Length state

        // An out-parameter exactly one cell wide is overwritten whole, without
        // reading it, as the C's `*out = value` does: a slot whose last value
        // came from a pointer has no bytes for the walk below to write into.
        match
            IlMachineState.tryWriteBytesOverWholeCell
                ctx.BaseClassTypes
                state
                (ManagedPointerSource.requireAddressed buffer)
                bytes
        with
        | ValueSome state -> state
        | ValueNone ->

        // One byte at a time: the simulated address space is a graph of typed
        // cells rather than a flat byte array, so "memcpy into the caller's
        // buffer" is necessarily this per-byte walk;
        // `ManagedPointerByteView.addByteOffset` is what resolves each offset
        // back to a cell, whatever storage the pointer actually names.
        let byteConcreteType =
            NativeCall.requiredByteConcreteType operation ctx.BaseClassTypes state

        let mutable state = state

        for i = 0 to bytes.Length - 1 do
            let dest = ManagedPointerByteView.addByteOffset state byteConcreteType i buffer

            state <-
                IlMachineState.writeManagedByrefBytesOrTypedCell
                    ctx.BaseClassTypes
                    state
                    (ManagedPointerSource.requireAddressed dest)
                    (CliType.Numeric (CliNumericType.UInt8 (UInt8Source.Verbatim bytes.[i])))

        state

    /// `writeBytesThrough` for the bytes a read moved, which are built only once
    /// `buffer` is known to have room for as many as there are: a read of a
    /// large file into a small buffer is refused without building them.
    let internal writeCopiedOutThrough
        (ctx : NativeCallContext)
        (operation : string)
        (buffer : ManagedPointerSource)
        (bytes : CopyOutBytes)
        (state : IlMachineState)
        : IlMachineState
        =
        requireBufferRoom ctx operation BufferTransfer.Into buffer (CopyOutBytes.count bytes) state
        writeBytesThrough ctx operation buffer (CopyOutBytes.bytes bytes) state

    /// Drain `byteCount` bytes from a caller-supplied `byte*`: the mirror of
    /// `writeBytesThrough`, with the same room requirement and the same per-byte
    /// walk.
    let internal readBytesThrough
        (ctx : NativeCallContext)
        (operation : string)
        (buffer : ManagedPointerSource)
        (byteCount : int)
        (state : IlMachineState)
        : ImmutableArray<byte>
        =
        requireBufferRoom ctx operation BufferTransfer.OutOf buffer byteCount state

        let byteConcreteType =
            NativeCall.requiredByteConcreteType operation ctx.BaseClassTypes state

        let builder = ImmutableArray.CreateBuilder<byte> byteCount

        for i = 0 to byteCount - 1 do
            let src = ManagedPointerByteView.addByteOffset state byteConcreteType i buffer

            let cell =
                IlMachineState.readManagedByrefBytesAs
                    ctx.BaseClassTypes
                    state
                    (ManagedPointerSource.requireAddressed src)
                    (CliType.Numeric (CliNumericType.UInt8 (UInt8Source.Verbatim 0uy)))

            match cell with
            | CliType.Numeric (CliNumericType.UInt8 b) ->
                builder.Add (UInt8Source.value $"%s{operation}: byte read at offset %d{i}" b)
            | other ->
                failwith
                    $"%s{operation}: byte read at offset %d{i} returned non-UInt8 cell %O{other} (this is an interpreter bug)"

        builder.MoveToImmutable ()

    /// The storage a buffer pointer names, for a pointer the C dereferences with
    /// no null check at all — `SystemNative_GetPort`'s `port` out-parameter, and
    /// its siblings.
    ///
    /// Always a refusal when the pointer names no storage, and null is not
    /// special: upstream would fault on a null exactly as it would on any other
    /// address naming nothing.
    let internal requireUnscreenedStorage
        (operation : string)
        (argName : string)
        (pointer : BufferPointer)
        : ManagedPointerSource
        =
        match BufferPointer.dereferenceable pointer with
        | Some storage -> storage
        | None ->
            failwith
                $"%s{operation}: `%s{argName}` is %O{pointer}, which names no storage. A real run would dereference it and fault; PawPrint does not model that fault. Pass a pointer to real storage."

    /// The storage a buffer pointer names, for a pointer whose caller has already
    /// screened it for null.
    ///
    /// Refuses rather than answering EFAULT, for the reason
    /// `SystemNative_CreateSocketEventPort` gives at length: a non-null address
    /// naming no storage passes a C null check, so the real code runs on and
    /// faults dereferencing it — a SIGSEGV that kills the process, not an error
    /// code the guest can catch. Answering EFAULT would turn that crash into a
    /// plausible wrong answer.
    let internal requireStorage
        (operation : string)
        (argName : string)
        (pointer : BufferPointer)
        : ManagedPointerSource
        =
        match BufferPointer.dereferenceable pointer with
        | Some storage -> storage
        | None ->
            failwith
                $"%s{operation}: `%s{argName}` is %O{pointer}, which is not null but names no storage. The C screens only for null, so a real run would dereference this address and fault; PawPrint does not model that fault. Pass a real buffer."

    /// The storage `offset` bytes into a caller's buffer.
    ///
    /// `readBytesThrough` and `writeBytesThrough` both start at the pointer they
    /// are given, so reaching one field of a struct — or one element of an array
    /// of them — means advancing the pointer first. Reaching fields individually
    /// rather than transferring the whole struct is deliberate: it keeps the
    /// bytes PawPrint touches to the bytes the C touches, which matters because
    /// the two differ. A `SocketAddress` for an IPv4 endpoint is 16 bytes and a
    /// guest can read all of them back, while PawPrint's typed address space
    /// aborts on a read that runs past the storage rather than inventing what
    /// follows it; and `SystemNative_Poll` writes back only each entry's
    /// `TriggeredEvents`, leaving the `FileDescriptor` and `Events` the caller
    /// set exactly as they were.
    let private bufferFieldAt
        (ctx : NativeCallContext)
        (operation : string)
        (buffer : ManagedPointerSource)
        (offset : int)
        (state : IlMachineState)
        : ManagedPointerSource
        =
        if offset = 0 then
            buffer
        else

        let byteConcreteType =
            NativeCall.requiredByteConcreteType operation ctx.BaseClassTypes state

        ManagedPointerByteView.addByteOffset state byteConcreteType offset buffer

    /// The bytes `range` names of the storage `buffer` names, which a call the
    /// kernel parked holding `buffer` asks for now.
    ///
    /// Fails loudly for any `buffer` but guest storage: the kernel copies only
    /// from storage it was given as `UserBuffer.Mapped`, and no resumed call
    /// copies from a `KernelAddress.ByValue`.
    let internal readAtKernelAddress
        (ctx : NativeCallContext)
        (operation : string)
        (buffer : UserBuffer<KernelAddress>)
        (range : CopyRange)
        (state : IlMachineState)
        : ImmutableArray<byte>
        =
        match buffer with
        | UserBuffer.Mapped (KernelAddress.Guest storage) ->
            readBytesThrough
                ctx
                operation
                (bufferFieldAt ctx operation (ManagedPointerSource.Byref storage) range.FirstByte state)
                range.ByteCount
                state
        | UserBuffer.Mapped KernelAddress.ByValue ->
            failwith
                $"%s{operation}: the kernel asked for %d{range.ByteCount} bytes of memory PawPrint supplied by value after the call that named it, but no resumed call copies from such memory (this is an interpreter bug)."
        | UserBuffer.Unmapped _
        | UserBuffer.Opaque
        | UserBuffer.Addressless ->
            failwith
                $"%s{operation}: the kernel asked for %d{range.ByteCount} bytes of %O{buffer}, which names no storage it copies from (this is a bug in the kernel library)."

    /// The cell `offset` bytes into the caller's storage `structure`, read as
    /// `template`, as `ldind` reads one: a struct holding pointers has no byte
    /// image, and a pointer read as bytes would lose the storage it names.
    let private storageCell
        (ctx : NativeCallContext)
        (operation : string)
        (structure : ManagedPointerSource)
        (offset : int)
        (template : CliType)
        (state : IlMachineState)
        : CliType
        =
        // The offset is taken as a byte cursor even when it is 0: the bare
        // pointer names the whole struct, not its first field.
        structure
        |> ManagedPointerByteView.addByteOffset
            state
            (NativeCall.requiredByteConcreteType operation ctx.BaseClassTypes state)
            offset
        |> ManagedPointerSource.requireAddressed
        |> IlMachineState.readManagedByrefAs ctx.BaseClassTypes state template
        |> CliType.unwrapPrimitiveLikeDeep

    let private nativeIntTemplate : CliType =
        CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim 0L))

    /// The `uintptr_t` `offset` bytes into the caller's storage `structure`,
    /// which `name` says to a reader of a refusal.
    let private uintptrCell
        (ctx : NativeCallContext)
        (operation : string)
        (structure : ManagedPointerSource)
        (offset : int)
        (name : string)
        (state : IlMachineState)
        : uint64
        =
        match storageCell ctx operation structure offset nativeIntTemplate state with
        | CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim value)) -> uint64 value
        | other ->
            failwith
                $"%s{operation}: `%s{name}` is %O{other}, which is not a verbatim uintptr_t. The kernel takes the count's bits, and PawPrint cannot materialise a provenance-tracked value to them."

    /// The pointer `offset` bytes into the caller's storage `structure`, which
    /// `name` says to a reader of a refusal.
    let private pointerCell
        (ctx : NativeCallContext)
        (operation : string)
        (structure : ManagedPointerSource)
        (offset : int)
        (name : string)
        (state : IlMachineState)
        : BufferPointer
        =
        storageCell ctx operation structure offset nativeIntTemplate state
        |> bufferPointerArgument operation name

    /// The first `count` of the shim's `IOVector`s, `{ uint8_t* Base; uintptr_t
    /// Count; }`, at `vectors`, which `struct iovec` lays out alike. `name` is
    /// what the C calls the array.
    ///
    /// Fails loudly for any `vectors` but guest storage.
    let private ioVectorsAt
        (ctx : NativeCallContext)
        (operation : string)
        (name : string)
        (vectors : UserBuffer<KernelAddress>)
        (count : int)
        (state : IlMachineState)
        : ImmutableArray<IoVector<KernelAddress>>
        =
        match vectors with
        | UserBuffer.Mapped (KernelAddress.Guest storage) ->
            let array = ManagedPointerSource.Byref storage

            Seq.init
                count
                (fun i ->
                    let element = bufferFieldAt ctx operation array (16 * i) state

                    {
                        VectorBase =
                            pointerCell ctx operation element 0 $"%s{name}[%d{i}].Base" state
                            |> BufferPointer.toUserBuffer
                        VectorLength = uintptrCell ctx operation element 8 $"%s{name}[%d{i}].Count" state
                    }
                )
            |> ImmutableArray.CreateRange
        | other ->
            failwith
                $"%s{operation}: the kernel asked for %d{count} iovecs from %O{other}, which names no storage it copies from (this is a bug in the kernel library)."

    /// The bytes of each iovec the kernel names, an empty range read from
    /// nothing: an iovec of no bytes may have no storage at all.
    let private gatherIoVectors
        (ctx : NativeCallContext)
        (operation : string)
        (ranges : ImmutableArray<UserBuffer<KernelAddress> * CopyRange>)
        (state : IlMachineState)
        : ImmutableArray<ImmutableArray<byte>>
        =
        ranges
        |> Seq.map (fun (buffer, range) ->
            if range.ByteCount = 0 then
                ImmutableArray.Empty
            else
                readAtKernelAddress ctx operation buffer range state
        )
        |> ImmutableArray.CreateRange

    /// `IsInBounds(sockAddr, socketAddressLen, &sockAddr->sa_family,
    /// sizeof_member(sockaddr, sa_family))` (pal_networking.c:692), which every
    /// entry point below applies before it reads or writes a blob's family.
    ///
    /// Upstream's `IsInBounds` compares addresses; since the family field is at a
    /// fixed offset from the base, that reduces to whether the caller's declared
    /// length covers the field. It is the *declared* length that this answers
    /// for, not the storage the pointer actually names — a guest may declare less
    /// than it allocated, and the shim believes it.
    ///
    /// A negative `socketAddressLen` fails this, which is what upstream does too
    /// and is not obvious from reading it: the cast to `size_t` makes the bound
    /// `SIZE_MAX`, so `baseAddr + len` wraps to *below* the base and the
    /// comparison fails. Measured rather than reasoned — `SystemNative_GetPort`
    /// with a length of -1 answers EFAULT on both platforms, including for a
    /// family whose own switch arm would have answered EAFNOSUPPORT.
    let private sockaddrFamilyIsInBounds (platform : SimulatedUnixPlatform) (socketAddressLen : int) : bool =
        SockaddrFamilyField.reachedBy (SimulatedUnixPlatform.sockaddrFamilyField platform) socketAddressLen

    /// `sockAddr->sa_family`, in the platform's own `AF_*` numbering: the
    /// family field's bytes read through `buffer`, which the library decodes.
    let private readSockaddrFamily
        (ctx : NativeCallContext)
        (operation : string)
        (platform : SimulatedUnixPlatform)
        (buffer : ManagedPointerSource)
        (state : IlMachineState)
        : int
        =
        let field = SimulatedUnixPlatform.sockaddrFamilyField platform

        readBytesThrough
            ctx
            operation
            (bufferFieldAt ctx operation buffer (SockaddrFamilyField.offset field) state)
            (SockaddrFamilyField.width field)
            state
        |> SimulatedUnixPlatform.decodeSockaddrFamily platform

    /// `sockAddr->sa_family = (sa_family_t) value`, truncated to this platform's
    /// width exactly as the C's assignment through a `sa_family_t*` is. The
    /// truncation is not hypothetical: upstream's conversion failure path stores
    /// the unconverted PAL number through that same pointer.
    let private writeSockaddrFamily
        (ctx : NativeCallContext)
        (operation : string)
        (platform : SimulatedUnixPlatform)
        (buffer : ManagedPointerSource)
        (platformFamily : int)
        (state : IlMachineState)
        : IlMachineState
        =
        let field = SimulatedUnixPlatform.sockaddrFamilyField platform

        writeBytesThrough
            ctx
            operation
            (bufferFieldAt ctx operation buffer (SockaddrFamilyField.offset field) state)
            (ImmutableArray.CreateRange (SimulatedUnixPlatform.encodeSockaddrFamily platform platformFamily))
            state

    /// The `length` bytes `bind(2)` or `connect(2)` copies in from
    /// `socketAddress`, as `PausedBind.copyRange` or `PausedConnect.copyRange`
    /// names them.
    ///
    /// Every one of them is read, not only the fields the kernel goes on to
    /// decode, because the kernel copies them all: a fault anywhere in them is
    /// the kernel's EFAULT. Where the storage the pointer names ends before
    /// `length` does, whether a real kernel faults depends on which pages
    /// happen to be mapped beyond the object, which PawPrint does not model --
    /// measured, a 128-byte declared length over a 64-byte stack buffer succeeds
    /// on Linux, because the stack below it is mapped -- so that is refused
    /// (`readBytesThrough`'s room check), as is any byte PawPrint cannot
    /// produce. Refusing is the honest answer to a question whose real one is
    /// not a property of the program.
    let private copiedSockaddr
        (ctx : NativeCallContext)
        (operation : string)
        (socketAddress : BufferPointer)
        (length : int)
        (state : IlMachineState)
        : ImmutableArray<byte>
        =
        if length = 0 then
            ImmutableArray.Empty
        else

        match BufferPointer.dereferenceable socketAddress with
        | Some blob -> readBytesThrough ctx operation blob length state
        | None ->
            failwith
                $"%s{operation}: the kernel copies %d{length} bytes from `socketAddress`, which names no storage, yet the library admitted the copy rather than answering EFAULT. This is an interpreter bug."

    /// `sizeof(DirectoryEntry)`: a pointer, then two 32-bit fields.
    let private directoryEntrySize : int = 16

    /// The native block a guest's `DIR*` names.
    ///
    /// Loudly partial: a `DIR*` is opaque, and the only legal values are the
    /// ones `SystemNative_OpenDir` handed out. Passing anything else to
    /// `readdir`/`closedir` is undefined behaviour on a real libc rather than an
    /// error it reports, so there is no errno to give back.
    let private directoryStreamBlock (operation : string) (ptr : ManagedPointerSource) : NativeMemoryBlockId =
        match NativeCall.tryResolveNativeHeapFreeTarget ptr with
        | Ok (Some block) -> block
        | Ok None ->
            failwith
                $"%s{operation}: the guest passed a null DIR*. `opendir` returns NULL only on failure, which CoreLib checks before ever calling this, so a null here is a guest that ignored that failure — undefined behaviour on a real libc."
        | Error reason ->
            failwith $"%s{operation}: the DIR* argument is not a directory stream this kernel handed out: %s{reason}"

    /// Fill in a guest's `Interop.Sys.DirectoryEntry`.
    ///
    /// Unlike `writeFileStatus` this cannot write a byte image at ABI offsets,
    /// because the first field is a *pointer* and a pointer has no byte image
    /// here — PawPrint's address space is a graph of typed cells, not a flat
    /// array. So the struct is written as a whole value, exactly as the guest's
    /// own `stobj` would write it, with each field found **by its offset and
    /// width** rather than by name: the ABI is the contract, and a guest that
    /// hand-rolls this P/Invoke may call its fields whatever it likes.
    let private writeDirectoryEntry
        (ctx : NativeCallContext)
        (operation : string)
        (directoryEntryHandle : ConcreteTypeHandle)
        (output : ManagedPointerSource)
        (name : ManagedPointerSource)
        (nameLength : int)
        (inodeType : int)
        (state : IlMachineState)
        : IlMachineState
        =
        let zeroed, state =
            IlMachineState.cliTypeZeroOfHandle state ctx.BaseClassTypes directoryEntryHandle

        if CliType.sizeOf zeroed <> directoryEntrySize then
            failwith
                $"%s{operation}: the output struct is %d{CliType.sizeOf zeroed} bytes, but `DirectoryEntry` is %d{directoryEntrySize}. Either the guest hand-rolled this P/Invoke with a struct that is not layout-identical to `Interop.Sys.DirectoryEntry`, or upstream has changed the layout — check `ConvertDirent` in pal_io.c against `Interop.ReadDir.cs`."

        let structure =
            match zeroed with
            | CliType.ValueType structure -> structure
            | other ->
                failwith
                    $"%s{operation}: `DirectoryEntry` came back as %O{other} rather than a value type; this is an interpreter bug."

        /// The one field of `structure` that covers exactly `size` bytes at
        /// `offset`. Ambiguity would mean an overlapping layout, which this
        /// struct does not have and which the caller could not resolve anyway.
        let fieldAt (offset : int) (size : int) (structure : CliValueType) : CliConcreteField =
            match CliValueType.FieldsAt offset structure |> List.filter (fun f -> f.Size = size) with
            | [ field ] -> field
            | found ->
                failwith
                    $"%s{operation}: `DirectoryEntry` has %d{List.length found} fields of %d{size} bytes at offset %d{offset}, expected exactly one. The guest's struct is not layout-identical to `Interop.Sys.DirectoryEntry`."

        let setInt32At (offset : int) (value : int32) (structure : CliValueType) : CliValueType =
            let field = fieldAt offset 4 structure
            let bytes = Array.zeroCreate<byte> 4
            BinaryPrimitives.WriteInt32LittleEndian (Span<byte> bytes, value)
            // Shaped from the field's own zero value rather than assembled as a
            // bare `Int32`: `InodeType` is a CLR enum in CoreLib's declaration
            // and a plain `int` in a hand-rolled one, and this writes whichever
            // the guest declared.
            CliValueType.WithFieldSetById field.Id (CliType.OfBytesLike field.Contents bytes) structure

        let namePointer = NativeIntSource.ofManagedPointer name

        let structure =
            structure
            |> (fun structure ->
                CliValueType.WithFieldSetById
                    (fieldAt 0 8 structure).Id
                    (CliType.Numeric (CliNumericType.NativeInt namePointer))
                    structure
            )
            |> setInt32At 8 nameLength
            |> setInt32At 12 inodeType

        IlMachineState.writeManagedByrefWithBase
            ctx.BaseClassTypes
            state
            (ManagedPointerSource.requireAddressed output)
            (CliType.ValueType structure)

    /// `sizeof(FileStatus)`: four 32-bit fields, then twelve 64-bit ones, then
    /// a trailing `uint32_t`, rounded up to the struct's 8-byte alignment.
    let private fileStatusSize : int = 120

    /// How much of `FileStatus` is fields rather than trailing padding. The C
    /// shim writes exactly this much — `ConvertFileStatus` assigns fields and
    /// never touches the four bytes after `UserFlags` — so neither does
    /// PawPrint.
    let private fileStatusDataSize : int = 116

    /// Fill in a guest's `Interop.Sys.FileStatus` from a status the kernel
    /// reported, and hand back the zero that says the call succeeded.
    ///
    /// Shared by `SystemNative_Stat`/`LStat`, which reach the inode from a
    /// path, and by `SystemNative_FStat`, which reaches it from a file
    /// descriptor. One encoder rather than two: the 120-byte layout *is* the
    /// contract with the guest, and two copies of it could disagree — a
    /// disagreement no differential test could catch, since the real runtime
    /// would agree with itself either way.
    ///
    /// This is the whole of PawPrint's half of `stat`. `UnixPathResolution.fstat`
    /// answers what a kernel knows; the layout it goes into is .NET's platform
    /// abstraction layer, which is PawPrint's business and not a POSIX
    /// simulator's — so the offsets, the `FileStatusFlags` word and the
    /// `UserFlags` encoding are decided here. The shim's struct carries no
    /// `st_nlink`, `st_blksize` or `st_blocks`, so nothing here reads the
    /// kernel's link count.
    ///
    /// The output struct is written as a **byte image at ABI offsets**, not by
    /// setting fields on the pointee type by name. That is what the C does — it
    /// receives a `FileStatus*` and writes through it, and the guest's own
    /// declaration is merely its view of the same bytes; deriving the offsets
    /// from the pointee would honour that declaration's names and order rather
    /// than the ABI. The pointee handle is still used, for the one thing it is
    /// authoritative about: how much room the caller actually provided.
    let private writeFileStatus
        (ctx : NativeCallContext)
        (operation : string)
        (fileStatusHandle : ConcreteTypeHandle)
        (status : FileStatus)
        (output : ManagedPointerSource)
        (state : IlMachineState)
        : NativeHandlerResult
        =
        // How much room the guest gave us. Derived from the pointee handle
        // rather than assumed, because a too-small buffer would otherwise be
        // written past: `MemoryBlock`'s own bounds check bounds the whole
        // backing block, not this struct's extent, so an overflow could land in
        // adjacent memory rather than failing.
        let buffer, state =
            IlMachineState.cliTypeZeroOfHandle state ctx.BaseClassTypes fileStatusHandle

        if CliType.sizeOf buffer <> fileStatusSize then
            failwith
                $"%s{operation}: the output struct is %d{CliType.sizeOf buffer} bytes, but `FileStatus` is %d{fileStatusSize}. Either the guest hand-rolled this P/Invoke with a struct that is not layout-identical to `Interop.Sys.FileStatus`, or upstream has changed the layout — check `ConvertFileStatus` in pal_io.c against `Interop.Stat.cs`."

        let image : byte array = Array.zeroCreate fileStatusDataSize

        let putInt32 (offset : int) (value : int32) : unit =
            BinaryPrimitives.WriteInt32LittleEndian (Span<byte> (image, offset, 4), value)

        let putUInt32 (offset : int) (value : uint32) : unit =
            BinaryPrimitives.WriteUInt32LittleEndian (Span<byte> (image, offset, 4), value)

        let putInt64 (offset : int) (value : int64) : unit =
            BinaryPrimitives.WriteInt64LittleEndian (Span<byte> (image, offset, 8), value)

        let putTime (offset : int) (timestamp : UnixTimestamp) : unit =
            putInt64 offset (UnixTimestamp.seconds timestamp)
            putInt64 (offset + 8) (int64 (UnixTimestamp.nanoseconds timestamp))

        // `FileStatusFlags.HasBirthTime = 1`; nothing else is defined. The
        // kernel says whether the platform it simulates would report a birth
        // time at all, and `pal_io.c` zeroes the field under `#else` when it
        // would not — so a withheld birth time is a zero *and* a clear flag,
        // which is the pair the BCL reads.
        putInt32 0 (if status.BirthTime.IsSome then 1 else 0)

        putInt32 4 status.Mode
        putUInt32 8 (UserId.toUInt32 status.UserId)
        putUInt32 12 (GroupId.toUInt32 status.GroupId)
        putInt64 16 status.Size
        putTime 24 status.AccessTime
        putTime 40 status.ModificationTime
        putTime 56 status.StatusChangeTime

        putTime
            72
            (match status.BirthTime with
             | Some birth -> birth
             | None -> UnixTimestamp.epoch)

        putInt64 88 status.DeviceId
        putInt64 96 status.SpecialFileDevice

        putInt64
            104
            (match status.Inode with
             | InodeNumber value -> value)

        putUInt32 112 (FileStatusPal.userFlags status.FileFlags)

        writeBytesThrough ctx operation output (ImmutableArray.CreateRange image) state
        |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim 0)) ctx.Thread
        |> NativeHandlerResult.completed

    /// The PawPrint half of the message when a directory on an NFS mount is
    /// statted: the kernel has no size to give, and `ConvertFileStatus` has no
    /// way to leave `Size` unset.
    let private nfsDirectoryReachability : string =
        "The PAL's FileStatus has no way to say a field is unknown, so PawPrint cannot report this directory at all. Configure a mount type other than Nfs for a guest that stats directories."

    /// PawPrint's half of a refused `fstat` of `fd`, which it derives from what
    /// `fd` names: what PawPrint would have to decide to answer for it.
    let private fstatAdvice (fd : int) (kernel : EmulatedKernel) : string =
        match UnixSystem.descriptorTarget kernel.ProcessId fd kernel.System with
        | Some (OpenFileTarget.Pipe _) ->
            "PawPrint launches every guest with its standard streams on pipes, and does not say who made them or when. The BCL reaches FStat on a standard stream only through a SafeFileHandle it opened itself, so this is a hand-rolled P/Invoke or a new code path -- and either wants a decision about the launcher's owner and timestamps rather than a guess."
        | Some (OpenFileTarget.Socket _)
        | Some (OpenFileTarget.Epoll _)
        | Some (OpenFileTarget.Kqueue _)
        | Some (OpenFileTarget.Inotify _) ->
            "Decide what an inode-free descriptor's struct stat is -- for streams, ports and sockets together (issue #956) -- rather than guessing."
        | Some (OpenFileTarget.Directory _) when
            EmulatedMount.fileSystemType (UnixSystem.mount kernel.System) = EmulatedFileSystemType.Nfs
            ->
            nfsDirectoryReachability
        | Some (OpenFileTarget.Directory _)
        | Some (OpenFileTarget.File _)
        | Some (OpenFileTarget.CharacterDevice _)
        | Some (OpenFileTarget.Fifo _)
        | None -> ""

    /// One pathname argument's *bytes*: the pointer and the scan up to its NUL,
    /// and no more than that.
    ///
    /// Every rule about a pathname -- EFAULT for an unreadable pointer,
    /// ENAMETOOLONG, the empty path, and where each falls among the call's other
    /// checks -- is the kernel's, applied when it copies the argument in. The
    /// scan stops at `PATH_MAX` bytes, the bound the kernel's copy-in states
    /// (`PathArgumentBytes.Bytes`), so an unterminated buffer is handed over as
    /// that many bytes for the kernel to refuse rather than scanned off the end
    /// of the guest's allocation.
    ///
    /// A pointer this interpreter cannot dereference at all (a symbolic one)
    /// refuses here, so a handler whose kernel screens another argument first
    /// reads the path only once the kernel asks for it.
    let internal pathArgumentBytes
        (ctx : NativeCallContext)
        (operation : string)
        (parameter : string)
        (argument : CliType)
        (state : IlMachineState)
        : PathArgumentBytes
        =
        match
            bufferPointerArgument operation parameter argument
            |> BufferPointer.dereferenceable
        with
        | None -> PathArgumentBytes.Unreadable
        | Some pointer ->

        let limits = SimulatedUnixPlatform.pathLimits state.Kernel.UnixPlatform

        let bytes =
            NativeCall.readNullTerminatedBytesWithin
                operation
                ctx.BaseClassTypes
                state
                pointer
                (PathLimits.pathMaxBytes limits)

        match UnixByteString.ofBytes (ImmutableArray.CreateRange bytes) with
        | Ok bytes -> PathArgumentBytes.Bytes bytes
        | Error (UnixByteStringDefect.ContainsNul offset) ->
            // The bytes come from reading the guest's C string up to its NUL,
            // so a NUL among them means that read went wrong.
            failwith
                $"%s{operation}: the bytes read for the guest's `%s{parameter}` hold a NUL at offset %d{offset}, which a C string cannot: the read ran past the string's end (this is an interpreter bug)."

    /// The one shape `SystemNative_MkDir`, `SystemNative_Unlink` and
    /// `SystemNative_RmDir` share: read a NUL-terminated path out of guest
    /// memory, hand its bytes to the kernel, and turn the answer into the zero
    /// or the -1-with-errno the C returns.
    ///
    /// The guest-memory read is PawPrint's, and everything about the path --
    /// including EFAULT and ENAMETOOLONG -- is the kernel's; `call` is the whole
    /// of what distinguishes the three. `advice` is what would lift a refusal
    /// of the call, as PawPrint can tell from its own state; empty for none.
    let private pathSyscall
        (ctx : NativeCallContext)
        (operation : string)
        (advice : string)
        (pathIndex : int)
        (call :
            PathArgumentBytes
                -> UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>
                -> SyscallAnswer * UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>)
        (state : IlMachineState)
        : NativeHandlerResult
        =
        let path =
            pathArgumentBytes ctx operation "path" ctx.Instruction.Arguments.[pathIndex] state

        let answer =
            try
                call path state.Kernel.System
            with :? UnmodelledException as e ->
                KernelRefusal.failAdvising operation advice e

        match answer with
        | SyscallAnswer.Failed error, system ->
            withErrno ctx error system state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim -1)) ctx.Thread
            |> NativeHandlerResult.completed
        | SyscallAnswer.Completed _, system ->
            withAnswered system state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim 0)) ctx.Thread
            |> NativeHandlerResult.completed

    /// The times `SystemNative_UTimensat` and `SystemNative_FUTimens` read
    /// through their `times` argument, before they make any call.
    ///
    /// The shim reads them itself and screens nothing, so a pointer that names
    /// no storage is refused as a fault rather than answered EFAULT.
    let private fileTimesArgument
        (ctx : NativeCallContext)
        (operation : string)
        (argument : CliType)
        (state : IlMachineState)
        : TimesArgument
        =
        let pointer = bufferPointerArgument operation "times" argument

        let times =
            match BufferPointer.dereferenceable pointer with
            | Some storage -> storage
            | None ->
                failwith
                    $"%s{operation}: `times` is %O{pointer}, which names no storage. The C reads two `TimeSpec`s through it unscreened, so a real run would fault; PawPrint does not model that fault. Pass a pointer to two `TimeSpec`s."

        let bytes = readBytesThrough ctx operation times FileTimesPal.TimesByteCount state

        FileTimesPal.decode (bytes.AsSpan ())

    /// `futimens(3)`: set the times of what `fd` names.
    let private futimens
        (caller : Caller<ThreadId>)
        (fd : int)
        (times : TimesArgument)
        (system : UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>)
        : SyscallAnswer * UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>
        =
        match SimulatedUnixPlatform.flavour (UnixSystem.platform system) with
        | SimulatedUnixFlavour.Darwin -> UnixPathResolution.futimens caller fd times system
        | SimulatedUnixFlavour.Linux ->

        // glibc screens a negative descriptor itself, and otherwise makes the
        // call utimensat(fd, NULL, times, 0). The screen shows: measured on
        // glibc 2.41, a descriptor not held succeeds when both times are
        // UTIME_OMIT, while -1 and AT_FDCWD (-100) are EBADF.
        if fd < 0 then
            SyscallAnswer.Failed UnixError.EBADF, system
        else
            UnixPathResolution.utimensat caller fd NullablePathArgument.Null times 0 system

    /// `SystemNative_Rename`: the only syscall here that takes two pathnames,
    /// and so the only one where *when* each is read out of guest memory is
    /// observable.
    ///
    /// The second pathname is not read until the kernel says it has reached the
    /// point of copying it in. That is not tidiness: reading one can refuse
    /// outright — a symbolic or unstatable pointer is a refusal at transfer —
    /// and both flavours have calls that finish without ever reading the
    /// destination. Reading it early turns those into a crash where the guest is
    /// owed the source's errno.
    let private renameSyscall (ctx : NativeCallContext) (state : IlMachineState) : NativeHandlerResult =
        let operation = "SystemNative_Rename"

        let answer (outcome : SyscallAnswer * UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>) =
            match outcome with
            | SyscallAnswer.Failed error, system ->
                withErrno ctx error system state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim -1)) ctx.Thread
                |> NativeHandlerResult.completed
            | SyscallAnswer.Completed _, system ->
                withAnswered system state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim 0)) ctx.Thread
                |> NativeHandlerResult.completed

        let source =
            pathArgumentBytes ctx operation "oldPath" ctx.Instruction.Arguments.[0] state

        // `rename(2)` is `renameat(2)` from `AT_FDCWD` on both sides, in the
        // flavour's numbering: Linux's own `rename` syscall runs exactly that.
        let system = state.Kernel.System

        let atFdCwd =
            AtDirectory.atFdCwd (SimulatedUnixPlatform.flavour (UnixSystem.platform system))

        let outcome =
            try
                match UnixNamespace.renameat (state.Kernel.Caller ctx.Thread) atFdCwd source atFdCwd system with
                | CallProgress.Answered outcome -> outcome
                | CallProgress.NeedsCopyIn paused ->
                    pathArgumentBytes ctx operation "newPath" ctx.Instruction.Arguments.[1] state
                    |> fun destination -> UnixNamespace.renameWithDestination destination paused
            with :? UnmodelledException as e ->
                KernelRefusal.failAdvising operation (darwinRowAdvice state.Kernel.UnixPlatform) e

        answer outcome

    /// `SystemNative_Link`, whose two pathnames are read as `rename`'s are: the
    /// new one not until the kernel has resolved the source and reached the
    /// point of copying it in, since a source that fails, and on Darwin a
    /// directory source, finish the call without it ever being read.
    let private linkSyscall (ctx : NativeCallContext) (state : IlMachineState) : NativeHandlerResult =
        let operation = "SystemNative_Link"

        let answer (outcome : SyscallAnswer * UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>) =
            match outcome with
            | SyscallAnswer.Failed error, system ->
                withErrno ctx error system state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim -1)) ctx.Thread
                |> NativeHandlerResult.completed
            | SyscallAnswer.Completed _, system ->
                withAnswered system state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim 0)) ctx.Thread
                |> NativeHandlerResult.completed

        let source =
            pathArgumentBytes ctx operation "source" ctx.Instruction.Arguments.[0] state

        match UnixNamespace.link (state.Kernel.Caller ctx.Thread) source state.Kernel.System with
        | CallProgress.Answered outcome -> answer outcome
        | CallProgress.NeedsCopyIn paused ->
            pathArgumentBytes ctx operation "linkTarget" ctx.Instruction.Arguments.[1] state
            |> fun destination -> UnixNamespace.linkWithDestination destination paused
            |> answer

    /// `SystemNative_SymLink`, whose two pathnames are read as `rename`'s are:
    /// the link's own pathname not until the kernel has copied the target in
    /// and reached the point of copying it, since an unreadable target, and
    /// Linux's empty one, finish the call without it ever being read.
    let private symlinkSyscall (ctx : NativeCallContext) (state : IlMachineState) : NativeHandlerResult =
        let operation = "SystemNative_SymLink"

        let answer (outcome : SyscallAnswer * UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>) =
            match outcome with
            | SyscallAnswer.Failed error, system ->
                withErrno ctx error system state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim -1)) ctx.Thread
                |> NativeHandlerResult.completed
            | SyscallAnswer.Completed _, system ->
                withAnswered system state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim 0)) ctx.Thread
                |> NativeHandlerResult.completed

        let target =
            pathArgumentBytes ctx operation "target" ctx.Instruction.Arguments.[0] state

        match UnixNamespace.symlink (state.Kernel.Caller ctx.Thread) target state.Kernel.System with
        | CallProgress.Answered outcome -> answer outcome
        | CallProgress.NeedsCopyIn paused ->
            pathArgumentBytes ctx operation "linkPath" ctx.Instruction.Arguments.[1] state
            |> fun path -> UnixNamespace.symlinkWithPath path paused
            |> answer

    /// The `major.minor` at the start of a kernel release string, read as
    /// `sscanf(release, "%u.%u", &major, &minor)` reads it into two zeroes: a
    /// field it cannot read stays 0, and so does everything after it.
    ///
    /// Each `%u` is `strtoul`'s: whitespace skipped, an optional sign, the
    /// digits saturating at `ULONG_MAX` (and a saturated value not negated),
    /// a minus otherwise negating modulo 2^64, and the result narrowed to 32
    /// bits by the store. The `.` between them is a
    /// literal, which matches only a `.`.
    let private releaseMajorMinor (release : string) : uint32 * uint32 =
        let unsignedAt (start : int) : uint32 option * int =
            let mutable index = start

            while index < release.Length && Char.IsWhiteSpace release.[index] do
                index <- index + 1

            let negative = index < release.Length && release.[index] = '-'

            if index < release.Length && (release.[index] = '+' || release.[index] = '-') then
                index <- index + 1

            let digits = index

            while index < release.Length && Char.IsAsciiDigit release.[index] do
                index <- index + 1

            if index = digits then
                None, start
            else
                // strtoul saturates an overflow at ULONG_MAX and does not then
                // negate it; a magnitude that fits is negated modulo 2^64.
                let digitValue =
                    Numerics.BigInteger.Parse (release.Substring (digits, index - digits))

                let value =
                    if digitValue > Numerics.BigInteger UInt64.MaxValue then
                        UInt64.MaxValue
                    elif negative then
                        0UL - uint64 digitValue
                    else
                        uint64 digitValue

                Some (uint32 value), index

        match unsignedAt 0 with
        | None, _ -> 0u, 0u
        | Some major, next ->
            if next < release.Length && release.[next] = '.' then
                match unsignedAt (next + 1) with
                | Some minor, _ -> major, minor
                | None, _ -> major, 0u
            else
                major, 0u

    /// `int32_t SystemNative_CopyFile(intptr_t sourceFd, intptr_t destinationFd,
    /// int64_t sourceLength)` (pal_io.c), as a Linux System.Native runs it:
    /// `ioctl(FICLONE)`, then `copy_file_range(2)` until the length is copied,
    /// then a read/write loop for whatever is left, then the source's access
    /// and modification times and its permission bits (not the set-ID or
    /// sticky bits) onto the destination, either of which may be EPERM without
    /// failing the copy. Each syscall that fails leaves its errno, so a copy
    /// that succeeds can leave one behind, as the shim's does.
    ///
    /// A Darwin System.Native is one `fcopyfile(3)` with `COPYFILE_ALL`, which
    /// is refused.
    let private copyFile (ctx : NativeCallContext) (state : IlMachineState) : NativeHandlerResult =
        let operation = "SystemNative_CopyFile"
        let instruction = ctx.Instruction
        let source = fdArgument operation instruction.Arguments.[0]
        let destination = fdArgument operation instruction.Arguments.[1]
        let sourceLength = NativeCall.int64Argument operation instruction.Arguments.[2]

        let returning (value : int) (state : IlMachineState) : NativeHandlerResult =
            state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim value)) ctx.Thread
            |> NativeHandlerResult.completed

        let system (state : IlMachineState) = state.Kernel.System

        match SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform with
        | SimulatedUnixFlavour.Darwin ->
            // Measured on Darwin 27.0 (`clonefile-rules.c`): COPYFILE_ALL gives
            // the destination the source's group (so it calls fchown), its
            // mode including the set-ID bits, and its access, modification and
            // birth times. A Darwin CoreLib reaches this only when clonefile
            // could not make the copy itself: an overwrite onto a symbolic
            // link, or onto a file its directory will not let it unlink.
            failwith
                $"%s{operation}: fd %d{source} to fd %d{destination} on a Darwin kernel, where the shim is fcopyfile(COPYFILE_ALL). It changes the destination's owner, which needs fchown(2), and its birth time, neither of which the kernel models yet."
        | SimulatedUnixFlavour.Linux ->

        // 1. `ioctl(outFd, FICLONE, inFd)` for a non-empty source. No
        // filesystem the kernel answers for shares blocks, so this always
        // fails, and the errno it leaves is what a successful copy returns
        // with unless a later call fails.
        let state =
            if sourceLength = 0L then
                state
            else

            match UnixDescriptor.fileClone (state.Kernel.Caller ctx.Thread) destination source (system state) with
            | SyscallAnswer.Failed error, system -> withErrno ctx error system state
            | SyscallAnswer.Completed _, _ ->
                failwith
                    $"%s{operation}: ioctl(fd %d{destination}, FICLONE, fd %d{source}) succeeded, but PawPrint's copy follows the shim only past a failed FICLONE, as every filesystem the kernel answers for has made it so far."

        // 2. `SupportsCopyFileRange()`, cached in the shim's static for the
        // life of the process. The probe, `copy_file_range(-1, -1, 0)`, leaves
        // its errno.
        let supported, state =
            match state.Kernel.CopyFileRangeSupport with
            | CopyFileRangeSupport.Supported -> true, state
            | CopyFileRangeSupport.Unsupported -> false, state
            | CopyFileRangeSupport.Unprobed ->
                let major, minor =
                    releaseMajorMinor (SimulatedUnixPlatform.unixRelease state.Kernel.UnixPlatform)

                let supported, state =
                    if major > 5u || (major = 5u && minor >= 3u) then
                        match
                            UnixReadWrite.copyFileRange (state.Kernel.Caller ctx.Thread) -1 -1 0UL 0 (system state)
                        with
                        | SyscallAnswer.Failed error, _ -> error <> UnixError.ENOSYS, withErrnoOnly ctx error state
                        | other ->
                            failwith
                                $"%s{operation}: the probe copy_file_range(-1, -1, 0) answered %A{other}, where a kernel holding neither descriptor answers EBADF (this is a bug in PawPrint)."
                    else
                        false, state

                let support =
                    if supported then
                        CopyFileRangeSupport.Supported
                    else
                        CopyFileRangeSupport.Unsupported

                supported,
                state.MapKernel (fun kernel ->
                    { kernel with
                        CopyFileRangeSupport = support
                    }
                )

        // 3. `copy_file_range(inFd, NULL, outFd, NULL, len, 0)` until the
        // length is copied, or until a call fails or moves nothing, which also
        // rules out sendfile.
        let ssizeMax = Int64.MaxValue

        let rec copyRanges (remaining : int64) (state : IlMachineState) : int64 * bool * IlMachineState =
            let length =
                if remaining >= ssizeMax then
                    uint64 ssizeMax
                else
                    uint64 remaining

            match
                UnixReadWrite.copyFileRange (state.Kernel.Caller ctx.Thread) source destination length 0 (system state)
            with
            | SyscallAnswer.Failed error, system -> remaining, false, withErrno ctx error system state
            | SyscallAnswer.Completed 0L, system -> remaining, false, withAnswered system state
            | SyscallAnswer.Completed sent, system ->
                let state = withAnswered system state
                let remaining = remaining - sent

                if remaining > 0L then
                    copyRanges remaining state
                else
                    remaining, true, state

        // `copied` is decided only by the copy_file_range loop: a length of 0
        // (which the caller's fstat can report for a file that does hold
        // bytes) leaves it false, so the read/write loop below still runs.
        let remaining, trySendFile, copied, state =
            if supported && sourceLength <> 0L then
                let remaining, trySendFile, state = copyRanges sourceLength state
                remaining, trySendFile, remaining = 0L, state
            else
                sourceLength, true, false, state

        // 4. sendfile(2), reached when the shim did not use copy_file_range (a
        // release older than 5.3), or when a negative length hint outlived it.
        if trySendFile && not copied && remaining <> 0L then
            let reason =
                if supported then
                    $"the length hint %d{sourceLength} is negative, so the copy_file_range loop ended with %d{remaining} still to copy"
                else
                    $"the kernel's release (%s{SimulatedUnixPlatform.unixRelease state.Kernel.UnixPlatform}) is older than 5.3"

            failwith $"%s{operation}: %s{reason}, so the shim copies with sendfile(2), which the kernel does not model."

        // 5. `CopyFile_ReadWrite`: 80 KiB reads, each written out whole.
        let bufferLength = 80UL * 1024UL

        let rec writeAll
            (bytes : ImmutableArray<byte>)
            (state : IlMachineState)
            : Result<IlMachineState, IlMachineState>
            =
            if bytes.IsEmpty then
                Ok state
            else

            // The destination was opened by path, and only a pipe raises a
            // signal on write, so the raising outcomes mean the filesystem
            // handed back something CoreLib's open never makes.
            // The shim's own buffer, which is always mapped: the kernel copies
            // what it takes of it from the bytes the read produced.
            let fate =
                match
                    UnixReadWrite.write
                        (state.Kernel.Caller ctx.Thread)
                        destination
                        (UserBuffer.Mapped KernelAddress.ByValue)
                        (uint64 bytes.Length)
                        (system state)
                with
                | CallProgress.Answered fate -> fate
                | CallProgress.NeedsCopyIn paused ->
                    let range = PausedWrite.copyRange paused

                    match
                        UnixReadWrite.writeWithBytes
                            (ImmutableArray.Create (bytes, range.FirstByte, range.ByteCount))
                            paused
                    with
                    | fate, None -> fate
                    | _, Some delivery ->
                        failwith
                            $"%s{operation}: writing the destination delivered %d{delivery.Bytes.Length} bytes out of the machine through %O{delivery.Endpoint}, but a destination opened by path is never a pipe"

            match fate with
            | ProcessFate.Continues (WriteOutcome.ReturnsRaising (answer, signal), _) ->
                failwith
                    $"%s{operation}: writing the destination answered %A{answer} and raised %A{signal}, but a destination opened by path is never a pipe"
            | ProcessFate.ProcessEnded (ended, _) ->
                failwith
                    $"%s{operation}: writing the destination ended the process (%A{EndedProcess.termination ended}), but a destination opened by path is never a pipe"
            | ProcessFate.Continues (WriteOutcome.WouldBlock condition, _) ->
                failwith
                    $"%s{operation}: writing the destination would sleep until %A{condition}, but a destination opened by path is never a pipe"
            | ProcessFate.Continues (WriteOutcome.Interrupted, _) ->
                failwith
                    $"%s{operation}: writing the destination was interrupted by a signal, but only a sleeping write is, and a destination opened by path is never a pipe"
            | ProcessFate.Continues (WriteOutcome.Returns (WriteAnswer.Failed error), system) ->
                Error (withErrno ctx error system state)
            | ProcessFate.Continues (WriteOutcome.Returns (WriteAnswer.Completed written), system) ->
                writeAll
                    (ImmutableArray.Create (bytes, int written, bytes.Length - int written))
                    (withAnswered system state)

        let rec readWrite (state : IlMachineState) : Result<IlMachineState, IlMachineState> =
            // As for the write: the source was opened by path, and only a
            // pipe's read sleeps.
            match
                UnixReadWrite.read
                    (state.Kernel.Caller ctx.Thread)
                    source
                    (UserBuffer.Mapped KernelAddress.ByValue)
                    bufferLength
                    (system state)
            with
            | ReadOutcome.WouldBlock condition, _ ->
                failwith
                    $"%s{operation}: reading the source would sleep until %A{condition}, but a source opened by path is never a pipe"
            | ReadOutcome.Interrupted, _ ->
                failwith
                    $"%s{operation}: reading the source was interrupted by a signal, but only a sleeping read is, and a source opened by path is never a pipe"
            | ReadOutcome.Answered (ReadFailed error), system -> Error (withErrno ctx error system state)
            | ReadOutcome.Answered (Moved bytes), system ->
                let state = withAnswered system state

                if bytes.IsEmpty then
                    Ok state
                else

                // At most the shim's own buffer's worth, so building them all
                // is bounded.
                writeAll (CopyOutBytes.bytes bytes) state
                |> Result.bind (fun state ->
                    // A source that never reaches end-of-file, once a whole
                    // round has been read and written, leaves the loop nothing
                    // to end on: every later read and write is answered as this
                    // one was, so a real process copies for ever. Here the loop
                    // runs inside one native call, which no step budget and no
                    // other thread could interrupt, so it is refused instead.
                    // A round that fails, as a write to a closed destination
                    // does, still returns its errno.
                    match UnixSystem.descriptorTarget state.Kernel.ProcessId source state.Kernel.System with
                    | Some (OpenFileTarget.CharacterDevice (_, CharacterDevice.URandom, _)) ->
                        failwith
                            $"%s{operation}: fd %d{source} is /dev/urandom, which never reaches end-of-file, so the shim's read/write loop would copy for ever inside one native call."
                    | _ -> readWrite state
                )

        let copiedState = if copied then Ok state else readWrite state

        match copiedState with
        | Error state -> returning -1 state
        | Ok state ->

        // 6. The source's times onto the destination, ignoring EPERM: a
        // destination someone else owns keeps its own.
        match
            UnixPathResolution.fstat
                (state.Kernel.Caller ctx.Thread)
                source
                (UserBuffer.Mapped KernelAddress.ByValue)
                (system state)
        with
        | FileStatusAnswer.Failed error ->
            if error = UnixError.EPERM then
                // The shim would go on to fchmod with a mode its failed fstat
                // never filled in; fstat of a descriptor the process holds
                // cannot be EPERM here.
                failwith $"%s{operation}: fstat of fd %d{source} answered EPERM (this is a bug in PawPrint)."

            returning -1 (withErrnoOnly ctx error state)
        | FileStatusAnswer.Reported status ->

        // The shim's futimens.
        let fieldsOf (time : UnixTimestamp) : TimespecFields =
            {
                Seconds = UnixTimestamp.seconds time
                Nanoseconds = int64 (UnixTimestamp.nanoseconds time)
            }

        let times =
            TimesArgument.Fields (fieldsOf status.AccessTime, fieldsOf status.ModificationTime)

        let timesFailed, state =
            match futimens (state.Kernel.Caller ctx.Thread) destination times (system state) with
            | SyscallAnswer.Failed error, system -> Some error, withErrno ctx error system state
            | SyscallAnswer.Completed _, system -> None, withAnswered system state

        match timesFailed with
        | Some error when error <> UnixError.EPERM -> returning -1 state
        | Some _
        | None ->

        // 7. The source's permission bits, without its set-ID and sticky bits,
        // again ignoring EPERM.
        match
            UnixPathResolution.fchmod
                (state.Kernel.Caller ctx.Thread)
                destination
                (status.Mode &&& 0o777)
                (system state)
        with
        | SyscallAnswer.Failed error, system ->
            let state = withErrno ctx error system state
            returning (if error = UnixError.EPERM then 0 else -1) state
        | SyscallAnswer.Completed _, system -> returning 0 (withAnswered system state)

    /// Shared body of `SystemNative_Stat` and `SystemNative_LStat`, which
    /// differ only in whether a symbolic link in the final position is
    /// followed.
    ///
    /// The output struct is written as a byte image at ABI offsets; see
    /// `writeFileStatus`.
    ///
    /// `ConvertFileStatus` in `pal_io.c` writes the output struct only when the
    /// underlying `stat_`/`lstat_` succeeded, so every failure path here must
    /// leave the guest's buffer untouched — a caller that checked the return
    /// value would otherwise read fields nobody wrote.
    let private statLike
        (ctx : NativeCallContext)
        (operation : string)
        (policy : SymlinkPolicy)
        (fileStatusHandle : ConcreteTypeHandle)
        (state : IlMachineState)
        : NativeHandlerResult
        =
        let instruction = ctx.Instruction

        let fail (error : UnixError) : NativeHandlerResult =
            let numbering = SimulatedUnixPlatform.rawErrnoNumbering state.Kernel.UnixPlatform

            state.MapKernel (EmulatedKernel.withLastSystemError ctx.Thread (UnixError.toRawErrnoUnder numbering error))
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim -1)) ctx.Thread
            |> NativeHandlerResult.completed

        // Both pointers are dereferenced by the C on the success path, and
        // neither is inspected before the lookup — but the path is copied in
        // first, so an unmapped `path` is EFAULT whatever the output pointer is.
        let path = pathArgumentBytes ctx operation "path" instruction.Arguments.[0] state

        let status =
            try
                UnixPathResolution.stat
                    (state.Kernel.Caller ctx.Thread)
                    policy
                    path
                    (UserBuffer.Mapped KernelAddress.ByValue)
                    state.Kernel.System
            with :? UnmodelledException as e ->
                KernelRefusal.failAdvising
                    operation
                    (match EmulatedMount.fileSystemType (UnixSystem.mount state.Kernel.System) with
                     | EmulatedFileSystemType.Nfs -> nfsDirectoryReachability
                     | EmulatedFileSystemType.Tmpfs
                     | EmulatedFileSystemType.Apfs -> "")
                    e

        match status with
        | FileStatusAnswer.Failed error -> fail error
        | FileStatusAnswer.Reported status ->

        // The output pointer is only decoded here, on the path that actually
        // writes through it.
        match
            bufferPointerArgument operation "output" instruction.Arguments.[1]
            |> BufferPointer.dereferenceable
        with
        | None -> fail UnixError.EFAULT
        | Some output ->

        writeFileStatus ctx operation fileStatusHandle status output state

    /// The destination of `SystemNative_GetNonCryptographicallySecureRandomBytes`
    /// or `SystemNative_GetCryptographicallySecureRandomBytes`, which declare
    /// the identical `(byte* buffer, int32 bufferLength)` argument list and
    /// differ only in which of minipal's paths fills the buffer.
    ///
    /// A length of zero is still a call: on Linux minipal opens its descriptor
    /// and reads nothing from it, and its non-secure path seeds `lrand48`. The
    /// buffer is not touched then, so CoreLib may pass a null pointer for an
    /// empty span.
    let private randomBytesDestination (ctx : NativeCallContext) (operation : string) : ManagedPointerSource * int =
        let buffer =
            NativeCall.managedPointerOfPointerArgument operation "buffer" ctx.Instruction.Arguments.[0]

        let length = NativeCall.int32Argument operation ctx.Instruction.Arguments.[1]

        if length < 0 then
            // CoreCLR's `pal_random.c` does not validate `bufferLength`;
            // a negative value would underflow `(size_t)bufferLength` in
            // the C call. CoreLib callers never pass negative lengths,
            // so seeing one here means a guest bug we want to surface
            // rather than a silently truncated buffer.
            failwith $"%s{operation}: bufferLength %d{length} is negative"

        match buffer with
        | ManagedPointerSource.Null when length > 0 ->
            failwith
                $"%s{operation}: refused to fill %d{length} bytes through null buffer pointer (CoreLib should not invoke this entry point with a null destination for a non-zero length)"
        | _ -> buffer, length

    /// How many bytes `buffer` has room for, when that is established to be
    /// fewer than `length`; `None` when it holds `length` bytes, or its size is
    /// not known.
    let private establishedRandomBytesRoom
        (ctx : NativeCallContext)
        (state : IlMachineState)
        (buffer : ManagedPointerSource)
        (length : int)
        : int option
        =
        // An empty fill touches nothing, and CoreLib may pass a null buffer for
        // one.
        if length = 0 then
            None
        else

        match StorageLocation.byteRangeFit ctx.BaseClassTypes state buffer length with
        | StorageLocation.ByteRangeFit.Fits
        | StorageLocation.ByteRangeFit.Undecided -> None
        | StorageLocation.ByteRangeFit.Escapes (_, offset, extent) ->
            // A buffer starting outside its storage has room for nothing. Inside
            // it, the room is fewer than `length` bytes, so it fits an `int`.
            if offset < 0L || offset > extent then
                Some 0
            else
                Some (int (extent - offset))

    /// `bytes` written through `buffer`, unless there are none, when the buffer
    /// is not touched at all.
    let private writeRandomBytes
        (ctx : NativeCallContext)
        (operation : string)
        (buffer : ManagedPointerSource)
        (bytes : ImmutableArray<byte>)
        (state : IlMachineState)
        : IlMachineState
        =
        if bytes.IsEmpty then
            state
        else
            writeBytesThrough ctx operation buffer bytes state

    /// `access(path, mode)` on behalf of the calling thread, with `path` the
    /// `const char*` argument the guest passed and `mode` raw: `<unistd.h>`'s
    /// numbering, which the shim's `AccessMode` static-asserts. The kernel
    /// screens the mode, per flavour, before it reads the path.
    let private accessAnswer
        (ctx : NativeCallContext)
        (operation : string)
        (path : CliType)
        (mode : int)
        (state : IlMachineState)
        : SyscallAnswer
        =
        try
            match UnixPathResolution.access (state.Kernel.Caller ctx.Thread) mode state.Kernel.System with
            | CallProgress.Answered answer -> answer
            | CallProgress.NeedsCopyIn paused ->
                // Read only now: a pointer this interpreter cannot
                // dereference would refuse at transfer, where Linux
                // answers a bad mode without looking at it.
                UnixPathResolution.accessWithPath (pathArgumentBytes ctx operation "path" path state) paused
        with :? UnmodelledException as e ->
            // `<unistd.h>`'s R_OK, W_OK and X_OK are the low three bits
            // on both flavours; anything above them on Darwin asks for
            // its extended rights.
            let extendedRights =
                match SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform with
                | SimulatedUnixFlavour.Darwin when mode &&& ~~~7 <> 0 ->
                    "Only a guest calling the shim by hand can ask for Darwin's extended rights; model them before answering."
                | SimulatedUnixFlavour.Darwin
                | SimulatedUnixFlavour.Linux -> ""

            KernelRefusal.failAdvising
                operation
                (String.concat " " [ privilegedDarwinAdvice state.Kernel ; extendedRights ])
                e

    /// `SystemNative_LChflagsCanSetHiddenFlag` and
    /// `SystemNative_CanGetHiddenFlag`: whether the shim was built with
    /// `lchflags(2)`, and with an `st_flags` that has a `UF_HIDDEN`. Darwin's was
    /// built with all of them and Linux's with none.
    let private hiddenFlagSupport (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            match SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform with
            | SimulatedUnixFlavour.Linux -> pushInt32 0 ctx
            | SimulatedUnixFlavour.Darwin -> pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int ()"

    /// The shim's answer where it is built without `lchflags(2)`, as Linux's is:
    /// ENOTSUP with no system call, whatever the arguments.
    let private fileFlagsUnsupported (ctx : NativeCallContext) : NativeHandlerResult =
        withErrnoOnly ctx UnixError.ENOTSUP ctx.State
        |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim -1)) ctx.Thread
        |> NativeHandlerResult.completed

    let private lChflags (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let signature = ctx.Instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_LChflags(const char* path, uint32_t flags)`
        // (pal_io.c:1778): an EINTR-retrying `lchflags(2)`, given the flags raw.
        | [ ConcretePointer _ ; ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            match SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform with
            | SimulatedUnixFlavour.Linux -> fileFlagsUnsupported ctx
            | SimulatedUnixFlavour.Darwin ->

            let operation = "SystemNative_LChflags"

            let flags = NativeCall.uint32Argument operation ctx.Instruction.Arguments.[1]

            pathSyscall
                ctx
                operation
                (privilegedDarwinAdvice state.Kernel)
                0
                (fun path system -> UnixPathResolution.lchflags (state.Kernel.Caller ctx.Thread) path flags system)
                state
        | _ -> NativeCall.refuseDeclaration ctx "int (byte*, uint)"

    let private fChflags (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let signature = ctx.Instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_FChflags(intptr_t fd, uint32_t flags)`
        // (pal_io.c:1791): an EINTR-retrying `fchflags(2)`, given the flags raw.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            match SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform with
            | SimulatedUnixFlavour.Linux -> fileFlagsUnsupported ctx
            | SimulatedUnixFlavour.Darwin ->

            let operation = "SystemNative_FChflags"
            let fd = fdArgument operation ctx.Instruction.Arguments.[0]

            let flags = NativeCall.uint32Argument operation ctx.Instruction.Arguments.[1]

            let changed =
                try
                    UnixPathResolution.fchflags (state.Kernel.Caller ctx.Thread) fd flags state.Kernel.System
                with :? UnmodelledException as e ->
                    KernelRefusal.failAdvising $"%s{operation}: fd %d{fd}" (privilegedDarwinAdvice state.Kernel) e

            match changed with
            | SyscallAnswer.Failed error, system ->
                withErrno ctx error system state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim -1)) ctx.Thread
                |> NativeHandlerResult.completed
            | SyscallAnswer.Completed _, system ->
                withAnswered system state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim 0)) ctx.Thread
                |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, uint)"

    let private getSocketAddressSizes (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer _ ; ConcretePointer _ ; ConcretePointer _ ; ConcretePointer _ ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            // `int32_t SystemNative_GetSocketAddressSizes(int32_t*, int32_t*,
            // int32_t*, int32_t*)` (pal_networking.c:700): four `sizeof`s of the
            // shim's own compile, with no socket, no errno and no state involved.
            //
            // The sole managed caller is `System.Net.Primitives`'
            // `SocketAddressPal` class initialiser, which latches all four and
            // sizes every `SocketAddress` by them — and which *discards the
            // return value* (`pop` at IL_0019), so the screen below is
            // unobservable through that caller and exists for a hand-rolled one.
            //
            // Not to be confused with `SystemNative_GetMaximumAddressSize` below,
            // despite the similar name and despite the fourth of these being the
            // same `sizeof(struct sockaddr_storage)`: different entry point,
            // different caller, and `SocketPal` latches that one separately.
            let operation = "SystemNative_GetSocketAddressSizes"

            let sizeOut (name : string) (index : int) : BufferPointer =
                bufferPointerArgument operation name instruction.Arguments.[index]

            let outputs =
                [
                    "ipv4SocketAddressSize", sizeOut "ipv4SocketAddressSize" 0
                    "ipv6SocketAddressSize", sizeOut "ipv6SocketAddressSize" 1
                    "udsSocketAddressSize", sizeOut "udsSocketAddressSize" 2
                    "maxSocketAddressSize", sizeOut "maxSocketAddressSize" 3
                ]

            if outputs |> List.exists (fun (_, p) -> p = BufferPointer.RawAddress 0UL) then
                // All four are screened together, before any of them is written,
                // so a call with one null out-parameter leaves the other three
                // untouched.
                state
                |> IlMachineState.pushToEvalStack'
                    (EvalStackValue.Int32 (Int32Source.Verbatim (UnixErrorPal.toPal UnixError.EFAULT)))
                    ctx.Thread
                |> NativeHandlerResult.completed
            else

            let cells =
                outputs
                |> List.map (fun (name, pointer) -> requireStorage operation name pointer)

            let sizes = SocketShimPal.socketAddressSizes state.Kernel.UnixPlatform

            let values =
                [ sizes.InterNetwork ; sizes.InterNetworkV6 ; sizes.UnixDomain ; sizes.Storage ]

            let state =
                List.zip cells values
                |> List.fold
                    (fun state (cell, value) ->
                        let bytes = Array.zeroCreate<byte> 4
                        BinaryPrimitives.WriteInt32LittleEndian (Span<byte> bytes, value)
                        writeBytesThrough ctx operation cell (ImmutableArray.CreateRange bytes) state
                    )
                    state

            state
            |> IlMachineState.pushToEvalStack'
                (EvalStackValue.Int32 (Int32Source.Verbatim UnixErrorPal.palSuccess))
                ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (int*, int*, int*, int*), which may return an enum over int"

    let private getDomainSocketSizes (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer _ ; ConcretePointer _ ; ConcretePointer _ ], MethodReturnType.Void ->
            // `void SystemNative_GetDomainSocketSizes(int32_t* pathOffset, int32_t* pathSize,
            // int32_t* addressSize)` (pal_networking.c): the layout of `struct sockaddr_un`. It
            // checks no pointer, so one that names no storage is a fault. The sole managed caller
            // is `UnixDomainSocketEndPoint`'s class initialiser.
            let operation = "SystemNative_GetDomainSocketSizes"
            let platform = state.Kernel.UnixPlatform

            [
                "pathOffset", SimulatedUnixPlatform.unixSocketPathOffset
                "pathSize", SimulatedUnixPlatform.unixSocketPathSize platform
                "addressSize", SimulatedUnixPlatform.unixSocketAddressSize platform
            ]
            |> List.mapi (fun index (name, value) ->
                let cell =
                    bufferPointerArgument operation name instruction.Arguments.[index]
                    |> requireUnscreenedStorage operation name

                cell, value
            )
            |> List.fold
                (fun state (cell, value) ->
                    let bytes = Array.zeroCreate<byte> 4
                    BinaryPrimitives.WriteInt32LittleEndian (Span<byte> bytes, value)
                    writeBytesThrough ctx operation cell (ImmutableArray.CreateRange bytes) state
                )
                state
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "void (int*, int*, int*)"

    let private getControlMessageBufferSize (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // `int32_t SystemNative_GetControlMessageBufferSize(int32_t isIPv4, int32_t isIPv6)`
            // (pal_networking.c): room for the packet information of each family that is asked for.
            let operation = "SystemNative_GetControlMessageBufferSize"

            let room (index : int) (size : int) : int =
                if NativeCall.int32Argument operation instruction.Arguments.[index] = 0 then
                    0
                else
                    int<int64> (SimulatedUnixPlatform.controlMessageSpace state.Kernel.UnixPlatform size)

            pushInt32
                (room 0 SimulatedUnixPlatform.internetPacketInformationSize
                 + room 1 SimulatedUnixPlatform.internetV6PacketInformationSize)
                ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (int isIPv4, int isIPv6)"

    let private getDeviceIdentifiers (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt64
            ConcretePointer _
            ConcretePointer _ ],
          MethodReturnType.Void ->
            // `void SystemNative_GetDeviceIdentifiers(uint64_t dev, uint32_t* majorNumber,
            // uint32_t* minorNumber)` (pal_io.c): `major(dev)` and `minor(dev)`. It checks neither
            // pointer, so one that names no storage is a fault. `System.Formats.Tar` calls it.
            let operation = "SystemNative_GetDeviceIdentifiers"

            let (DeviceNumber (major, minor)) =
                NativeCall.int64Argument operation instruction.Arguments.[0]
                |> SimulatedUnixPlatform.deviceNumber state.Kernel.UnixPlatform

            [ "majorNumber", major ; "minorNumber", minor ]
            |> List.mapi (fun index (name, value) ->
                let cell =
                    bufferPointerArgument operation name instruction.Arguments.[index + 1]
                    |> requireUnscreenedStorage operation name

                cell, value
            )
            |> List.fold
                (fun state (cell, value) ->
                    let bytes = Array.zeroCreate<byte> 4
                    BinaryPrimitives.WriteUInt32LittleEndian (Span<byte> bytes, value)
                    writeBytesThrough ctx operation cell (ImmutableArray.CreateRange bytes) state
                )
                state
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "void (ulong dev, uint* majorNumber, uint* minorNumber)"

    let private getAddressFamily (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer _ ; ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ; ConcretePointer _ ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            // `int32_t SystemNative_GetAddressFamily(const uint8_t* socketAddress,
            // int32_t socketAddressLen, int32_t* addressFamily)`
            // (pal_networking.c:714). Reads the family out of a blob the guest
            // owns and reports it in PAL numbering. No socket and no kernel state:
            // this and the seven below are pure `struct sockaddr` accessors, and
            // the only thing about them that is not arithmetic is which platform's
            // layout and `AF_*` numbering they use.
            let operation = "SystemNative_GetAddressFamily"
            let platform = state.Kernel.UnixPlatform

            let blob = bufferPointerArgument operation "socketAddress" instruction.Arguments.[0]
            let socketAddressLen = NativeCall.int32Argument operation instruction.Arguments.[1]

            let familyOut =
                bufferPointerArgument operation "addressFamily" instruction.Arguments.[2]

            let fail (error : UnixError) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack'
                    (EvalStackValue.Int32 (Int32Source.Verbatim (UnixErrorPal.toPal error)))
                    ctx.Thread
                |> NativeHandlerResult.completed

            if
                blob = BufferPointer.RawAddress 0UL
                || familyOut = BufferPointer.RawAddress 0UL
                || socketAddressLen < 0
            then
                fail UnixError.EFAULT
            elif not (sockaddrFamilyIsInBounds platform socketAddressLen) then
                // The declared length does not reach the family field. Screened
                // before the read, so a blob shorter than its family is EFAULT
                // rather than whatever the bytes past it happen to be.
                fail UnixError.EFAULT
            else

            let blobStorage = requireStorage operation "socketAddress" blob
            let familyStorage = requireStorage operation "addressFamily" familyOut

            let platformFamily = readSockaddrFamily ctx operation platform blobStorage state

            // A family the shim's switch has no case for is reported as
            // `AddressFamily_AF_UNKNOWN`, and the call still succeeds — upstream's
            // conversion writes the raw platform number through the out-parameter
            // on the way to returning false, and this entry point then overwrites
            // it, so that value never reaches a guest.
            let palFamily =
                match SocketArgumentsPal.addressFamilyPlatformToPal platform platformFamily with
                | Some pal -> pal
                | None -> -1

            let bytes = Array.zeroCreate<byte> 4
            BinaryPrimitives.WriteInt32LittleEndian (Span<byte> bytes, palFamily)

            writeBytesThrough ctx operation familyStorage (ImmutableArray.CreateRange bytes) state
            |> IlMachineState.pushToEvalStack'
                (EvalStackValue.Int32 (Int32Source.Verbatim UnixErrorPal.palSuccess))
                ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (byte*, int, int*), which may return an enum over int"

    let private setAddressFamily (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            // `int32_t SystemNative_SetAddressFamily(uint8_t* socketAddress,
            // int32_t socketAddressLen, int32_t addressFamily)`
            // (pal_networking.c:735).
            //
            // Nothing in the shim writes a BSD `sa_len` — grep
            // `pal_networking.c` and there is no mention of it. The byte a guest
            // sees there is written by managed code: `SocketAddress..ctor`
            // stores `(byte) _size` at index 0 before calling
            // `SetAddressFamily`, unconditionally on every platform, so BSD gets
            // its length byte and Linux has the same store overwritten by the
            // wider family.
            let operation = "SystemNative_SetAddressFamily"
            let platform = state.Kernel.UnixPlatform

            let blob = bufferPointerArgument operation "socketAddress" instruction.Arguments.[0]
            let socketAddressLen = NativeCall.int32Argument operation instruction.Arguments.[1]
            let palFamily = NativeCall.int32Argument operation instruction.Arguments.[2]

            let fail (error : UnixError) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack'
                    (EvalStackValue.Int32 (Int32Source.Verbatim (UnixErrorPal.toPal error)))
                    ctx.Thread
                |> NativeHandlerResult.completed

            if
                blob = BufferPointer.RawAddress 0UL
                || socketAddressLen < 0
                || not (sockaddrFamilyIsInBounds platform socketAddressLen)
            then
                fail UnixError.EFAULT
            else

            let blobStorage = requireStorage operation "socketAddress" blob

            // The conversion writes through the blob whether or not it succeeds:
            // upstream's failing branch stores `(sa_family_t) palAddressFamily`,
            // truncated to the field's width, and *then* returns EAFNOSUPPORT. So
            // an unconvertible family leaves the low byte or two of the value
            // behind in the blob rather than leaving it as it was.
            let converted = SocketArgumentsPal.addressFamilyPalToPlatform platform palFamily

            let written =
                match converted with
                | Some platformFamily -> platformFamily
                | None -> palFamily

            let state = writeSockaddrFamily ctx operation platform blobStorage written state

            match converted with
            | Some _ ->
                state
                |> IlMachineState.pushToEvalStack'
                    (EvalStackValue.Int32 (Int32Source.Verbatim UnixErrorPal.palSuccess))
                    ctx.Thread
                |> NativeHandlerResult.completed
            | None ->
                state
                |> IlMachineState.pushToEvalStack'
                    (EvalStackValue.Int32 (Int32Source.Verbatim (UnixErrorPal.toPal UnixError.EAFNOSUPPORT)))
                    ctx.Thread
                |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (byte*, int, int), which may return an enum over int"

    let private getPort (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer _ ; ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ; ConcretePointer _ ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            // `int32_t SystemNative_GetPort(const uint8_t* socketAddress,
            // int32_t socketAddressLen, uint16_t* port)` (pal_networking.c:752).
            //
            // Note the screen order, which is what makes a short blob and an
            // unsupported family distinguishable: the family bounds check comes
            // first and answers EFAULT, then the family switch answers
            // EAFNOSUPPORT for anything but the two internet families, and only
            // inside those arms is the blob's length compared against the whole
            // struct. So a two-byte AF_UNIX blob is EAFNOSUPPORT while a two-byte
            // AF_INET blob is EFAULT.
            let operation = "SystemNative_GetPort"
            let platform = state.Kernel.UnixPlatform

            let blob = bufferPointerArgument operation "socketAddress" instruction.Arguments.[0]
            let socketAddressLen = NativeCall.int32Argument operation instruction.Arguments.[1]
            let portOut = bufferPointerArgument operation "port" instruction.Arguments.[2]

            let complete (palError : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
                |> NativeHandlerResult.completed

            if blob = BufferPointer.RawAddress 0UL then
                complete (UnixErrorPal.toPal UnixError.EFAULT) state
            elif not (sockaddrFamilyIsInBounds platform socketAddressLen) then
                complete (UnixErrorPal.toPal UnixError.EFAULT) state
            else

            let blobStorage = requireStorage operation "socketAddress" blob
            let platformFamily = readSockaddrFamily ctx operation platform blobStorage state
            let sizes = SocketShimPal.socketAddressSizes platform

            // `switch (sockAddr->sa_family)` over `AF_INET` and `AF_INET6`, on the
            // raw platform number in the blob rather than on a converted one.
            let required =
                if platformFamily = SimulatedUnixPlatform.internetAddressFamily then
                    Some sizes.InterNetwork
                elif platformFamily = SimulatedUnixPlatform.internetV6AddressFamily platform then
                    Some sizes.InterNetworkV6
                else
                    None

            match required with
            | None ->
                // The switch's default. `port` is never touched, so a caller that
                // passed nothing to write through is not refused here.
                complete (UnixErrorPal.toPal UnixError.EAFNOSUPPORT) state
            | Some minimumLength ->

            if socketAddressLen < minimumLength then
                complete (UnixErrorPal.toPal UnixError.EFAULT) state
            else

            let portStorage = requireUnscreenedStorage operation "port" portOut

            let bytes =
                readBytesThrough
                    ctx
                    operation
                    (bufferFieldAt ctx operation blobStorage InternetSockaddr.port.Offset state)
                    2
                    state

            // `ntohs`: the port sits in the blob in network order and is reported
            // to the caller in the machine's own.
            let port = BinaryPrimitives.ReadUInt16BigEndian (bytes.AsSpan ())

            let output = Array.zeroCreate<byte> 2
            BinaryPrimitives.WriteUInt16LittleEndian (Span<byte> output, port)

            writeBytesThrough ctx operation portStorage (ImmutableArray.CreateRange output) state
            |> complete UnixErrorPal.palSuccess
        | _ -> NativeCall.refuseDeclaration ctx "int (byte*, int, ushort*), which may return an enum over int"

    let private setPort (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt16 ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            // `int32_t SystemNative_SetPort(uint8_t* socketAddress, int32_t
            // socketAddressLen, uint16_t port)` (pal_networking.c:794): the mirror
            // of `SystemNative_GetPort` above, screen for screen.
            let operation = "SystemNative_SetPort"
            let platform = state.Kernel.UnixPlatform

            let blob = bufferPointerArgument operation "socketAddress" instruction.Arguments.[0]
            let socketAddressLen = NativeCall.int32Argument operation instruction.Arguments.[1]
            let port = NativeCall.uint16Argument operation instruction.Arguments.[2]

            let complete (palError : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
                |> NativeHandlerResult.completed

            if blob = BufferPointer.RawAddress 0UL then
                complete (UnixErrorPal.toPal UnixError.EFAULT) state
            elif not (sockaddrFamilyIsInBounds platform socketAddressLen) then
                complete (UnixErrorPal.toPal UnixError.EFAULT) state
            else

            let blobStorage = requireStorage operation "socketAddress" blob
            let platformFamily = readSockaddrFamily ctx operation platform blobStorage state
            let sizes = SocketShimPal.socketAddressSizes platform

            // `switch (sockAddr->sa_family)` over `AF_INET` and `AF_INET6`, on the
            // raw platform number in the blob rather than on a converted one.
            let required =
                if platformFamily = SimulatedUnixPlatform.internetAddressFamily then
                    Some sizes.InterNetwork
                elif platformFamily = SimulatedUnixPlatform.internetV6AddressFamily platform then
                    Some sizes.InterNetworkV6
                else
                    None

            match required with
            | None -> complete (UnixErrorPal.toPal UnixError.EAFNOSUPPORT) state
            | Some minimumLength ->

            if socketAddressLen < minimumLength then
                complete (UnixErrorPal.toPal UnixError.EFAULT) state
            else

            // `htons`.
            let bytes = Array.zeroCreate<byte> 2
            BinaryPrimitives.WriteUInt16BigEndian (Span<byte> bytes, port)

            writeBytesThrough
                ctx
                operation
                (bufferFieldAt ctx operation blobStorage InternetSockaddr.port.Offset state)
                (ImmutableArray.CreateRange bytes)
                state
            |> complete UnixErrorPal.palSuccess
        | _ -> NativeCall.refuseDeclaration ctx "int (byte*, int, ushort), which may return an enum over int"

    let private getIPv4Address (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer _ ; ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ; ConcretePointer _ ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            // `int32_t SystemNative_GetIPv4Address(const uint8_t* socketAddress,
            // int32_t socketAddressLen, uint32_t* address)`
            // (pal_networking.c:836).
            //
            // Unlike the port accessors this screens the whole struct's length up
            // front rather than inside a family arm, and answers EINVAL rather
            // than EAFNOSUPPORT for the wrong family — the two entry points are
            // not written to the same shape, and the difference is guest-visible.
            let operation = "SystemNative_GetIPv4Address"
            let platform = state.Kernel.UnixPlatform

            let blob = bufferPointerArgument operation "socketAddress" instruction.Arguments.[0]
            let socketAddressLen = NativeCall.int32Argument operation instruction.Arguments.[1]
            let addressOut = bufferPointerArgument operation "address" instruction.Arguments.[2]

            let complete (palError : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
                |> NativeHandlerResult.completed

            let sizes = SocketShimPal.socketAddressSizes platform

            if
                blob = BufferPointer.RawAddress 0UL
                || addressOut = BufferPointer.RawAddress 0UL
                || socketAddressLen < 0
                || socketAddressLen < sizes.InterNetwork
                || not (sockaddrFamilyIsInBounds platform socketAddressLen)
            then
                complete (UnixErrorPal.toPal UnixError.EFAULT) state
            else

            let blobStorage = requireStorage operation "socketAddress" blob

            if
                readSockaddrFamily ctx operation platform blobStorage state
                <> SimulatedUnixPlatform.internetAddressFamily
            then
                complete (UnixErrorPal.toPal UnixError.EINVAL) state
            else

            // `*address = sin_addr.s_addr`, a whole-word copy with no `ntohl`:
            // both sides of this call hold the address in network order.
            let bytes =
                readBytesThrough
                    ctx
                    operation
                    (bufferFieldAt ctx operation blobStorage InternetSockaddr.address.Offset state)
                    4
                    state

            writeBytesThrough ctx operation (requireStorage operation "address" addressOut) bytes state
            |> complete UnixErrorPal.palSuccess
        | _ -> NativeCall.refuseDeclaration ctx "int (byte*, int, uint*), which may return an enum over int"

    let private setIPv4Address (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt32 ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            // `int32_t SystemNative_SetIPv4Address(uint8_t* socketAddress,
            // int32_t socketAddressLen, uint32_t address)` (pal_networking.c:861).
            let operation = "SystemNative_SetIPv4Address"
            let platform = state.Kernel.UnixPlatform

            let blob = bufferPointerArgument operation "socketAddress" instruction.Arguments.[0]
            let socketAddressLen = NativeCall.int32Argument operation instruction.Arguments.[1]
            let address = NativeCall.uint32Argument operation instruction.Arguments.[2]

            let complete (palError : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
                |> NativeHandlerResult.completed

            let sizes = SocketShimPal.socketAddressSizes platform

            if
                blob = BufferPointer.RawAddress 0UL
                || socketAddressLen < 0
                || socketAddressLen < sizes.InterNetwork
                || not (sockaddrFamilyIsInBounds platform socketAddressLen)
            then
                complete (UnixErrorPal.toPal UnixError.EFAULT) state
            else

            let blobStorage = requireStorage operation "socketAddress" blob

            if
                readSockaddrFamily ctx operation platform blobStorage state
                <> SimulatedUnixPlatform.internetAddressFamily
            then
                complete (UnixErrorPal.toPal UnixError.EINVAL) state
            else

            // Upstream also assigns `sin_family = AF_INET` here. The guard above
            // has already established that the field holds exactly that, and the
            // assignment is the same width, so it moves no byte; only the address
            // is written.
            let bytes = Array.zeroCreate<byte> 4
            BinaryPrimitives.WriteUInt32LittleEndian (Span<byte> bytes, address)

            writeBytesThrough
                ctx
                operation
                (bufferFieldAt ctx operation blobStorage InternetSockaddr.address.Offset state)
                (ImmutableArray.CreateRange bytes)
                state
            |> complete UnixErrorPal.palSuccess
        | _ -> NativeCall.refuseDeclaration ctx "int (byte*, int, uint), which may return an enum over int"

    let private getIPv6Address (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _ ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            // `int32_t SystemNative_GetIPv6Address(const uint8_t* socketAddress,
            // int32_t socketAddressLen, uint8_t* address, int32_t addressLen,
            // uint32_t* scopeId)` (pal_networking.c:882).
            let operation = "SystemNative_GetIPv6Address"
            let platform = state.Kernel.UnixPlatform

            let blob = bufferPointerArgument operation "socketAddress" instruction.Arguments.[0]
            let socketAddressLen = NativeCall.int32Argument operation instruction.Arguments.[1]
            let addressOut = bufferPointerArgument operation "address" instruction.Arguments.[2]
            let addressLen = NativeCall.int32Argument operation instruction.Arguments.[3]
            let scopeIdOut = bufferPointerArgument operation "scopeId" instruction.Arguments.[4]

            let complete (palError : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
                |> NativeHandlerResult.completed

            let sizes = SocketShimPal.socketAddressSizes platform

            if
                blob = BufferPointer.RawAddress 0UL
                || addressOut = BufferPointer.RawAddress 0UL
                || scopeIdOut = BufferPointer.RawAddress 0UL
                || socketAddressLen < 0
                || socketAddressLen < sizes.InterNetworkV6
                || addressLen < InternetV6Sockaddr.address.Width
                || not (sockaddrFamilyIsInBounds platform socketAddressLen)
            then
                complete (UnixErrorPal.toPal UnixError.EFAULT) state
            else

            let blobStorage = requireStorage operation "socketAddress" blob

            if
                readSockaddrFamily ctx operation platform blobStorage state
                <> SimulatedUnixPlatform.internetV6AddressFamily platform
            then
                complete (UnixErrorPal.toPal UnixError.EINVAL) state
            else

            // `memcpy_s` of exactly `NUM_BYTES_IN_IPV6_ADDRESS`, whatever the
            // caller declared `addressLen` to be beyond that.
            let addressBytes =
                readBytesThrough
                    ctx
                    operation
                    (bufferFieldAt ctx operation blobStorage InternetV6Sockaddr.address.Offset state)
                    InternetV6Sockaddr.address.Width
                    state

            let state =
                writeBytesThrough ctx operation (requireStorage operation "address" addressOut) addressBytes state

            // `*scopeId = sin6_scope_id`, host order on both sides, so this is a
            // straight four-byte copy like the IPv4 address above rather than the
            // byte-swap the port needs.
            //
            // Read *after* the address has been written, which is the order of the
            // two statements upstream and is observable: `address` may legally
            // point at byte 24 of this very blob, where `memcpy_s`'s own overlap
            // assertion still passes, and then the copy lands on `sin6_scope_id`
            // before it is read. Measured — a `fe80::` address aliased there
            // reports a scope of 33022 rather than the one that was set, on both
            // platforms alike.
            let scopeIdBytes =
                readBytesThrough
                    ctx
                    operation
                    (bufferFieldAt ctx operation blobStorage InternetV6Sockaddr.scopeId.Offset state)
                    4
                    state

            state
            |> writeBytesThrough ctx operation (requireStorage operation "scopeId" scopeIdOut) scopeIdBytes
            |> complete UnixErrorPal.palSuccess
        | _ -> NativeCall.refuseDeclaration ctx "int (byte*, int, byte*, int, uint*), which may return an enum over int"

    let private setIPv6Address (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt32 ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            // `int32_t SystemNative_SetIPv6Address(uint8_t* socketAddress,
            // int32_t socketAddressLen, uint8_t* address, int32_t addressLen,
            // uint32_t scopeId)` (pal_networking.c:912).
            let operation = "SystemNative_SetIPv6Address"
            let platform = state.Kernel.UnixPlatform

            let blob = bufferPointerArgument operation "socketAddress" instruction.Arguments.[0]
            let socketAddressLen = NativeCall.int32Argument operation instruction.Arguments.[1]
            let addressIn = bufferPointerArgument operation "address" instruction.Arguments.[2]
            let addressLen = NativeCall.int32Argument operation instruction.Arguments.[3]
            let scopeId = NativeCall.uint32Argument operation instruction.Arguments.[4]

            let complete (palError : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
                |> NativeHandlerResult.completed

            let sizes = SocketShimPal.socketAddressSizes platform

            if
                blob = BufferPointer.RawAddress 0UL
                || addressIn = BufferPointer.RawAddress 0UL
                || socketAddressLen < 0
                || socketAddressLen < sizes.InterNetworkV6
                || addressLen < InternetV6Sockaddr.address.Width
                || not (sockaddrFamilyIsInBounds platform socketAddressLen)
            then
                complete (UnixErrorPal.toPal UnixError.EFAULT) state
            else

            let blobStorage = requireStorage operation "socketAddress" blob

            if
                readSockaddrFamily ctx operation platform blobStorage state
                <> SimulatedUnixPlatform.internetV6AddressFamily platform
            then
                complete (UnixErrorPal.toPal UnixError.EINVAL) state
            else

            // `memcpy_s(&sin6_addr, 16, address, addressLen)`, whose failure mode
            // is not to fail: when `addressLen` exceeds the sixteen bytes of the
            // destination, the PAL's `memcpy_s` zeroes the destination, returns
            // ERANGE, and `ConvertByteArrayToIn6Addr` discards that — so the call
            // still reports success while having stored the all-zeroes address.
            // (The `assert(sizeInBytes >= count)` above it is compiled out of the
            // shipped Release build.) It reads nothing from the caller's buffer on
            // that path either, so neither does this.
            //
            // The getter is not symmetric: there `addressLen` is the *destination*
            // size, so a larger one is simply room to spare.
            let oversizedAddress = addressLen > InternetV6Sockaddr.address.Width

            let addressBytes =
                if oversizedAddress then
                    ImmutableArray.CreateRange (Array.zeroCreate<byte> InternetV6Sockaddr.address.Width)
                else
                    readBytesThrough
                        ctx
                        operation
                        (requireStorage operation "address" addressIn)
                        InternetV6Sockaddr.address.Width
                        state

            let flowInfo = Array.zeroCreate<byte> 4

            let scopeIdBytes = Array.zeroCreate<byte> 4
            BinaryPrimitives.WriteUInt32LittleEndian (Span<byte> scopeIdBytes, scopeId)

            // Upstream's `sin6_family = AF_INET6` is a no-op for the same reason
            // `SystemNative_SetIPv4Address`'s is. `sin6_flowinfo = 0` is not: it
            // clears whatever the caller's buffer held there, so it is written.
            state
            |> writeBytesThrough
                ctx
                operation
                (bufferFieldAt ctx operation blobStorage InternetV6Sockaddr.address.Offset state)
                addressBytes
            |> writeBytesThrough
                ctx
                operation
                (bufferFieldAt ctx operation blobStorage InternetV6Sockaddr.flowInfo.Offset state)
                (ImmutableArray.CreateRange flowInfo)
            |> writeBytesThrough
                ctx
                operation
                (bufferFieldAt ctx operation blobStorage InternetV6Sockaddr.scopeId.Offset state)
                (ImmutableArray.CreateRange scopeIdBytes)
            |> complete UnixErrorPal.palSuccess
        | _ -> NativeCall.refuseDeclaration ctx "int (byte*, int, byte*, int, uint), which may return an enum over int"

    let private getMaximumAddressSize (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // `int32_t SystemNative_GetMaximumAddressSize(void)` (pal_networking.c)
            // is `return sizeof(struct sockaddr_storage);` — a compile-time
            // constant of the shim, with no socket, no errno and no state
            // involved. `SimulatedUnixPlatform.maximumSocketAddressSize` records
            // the number and why it takes no flavour.
            //
            // The sole managed caller is `System.Net.Sockets.SocketPal`'s class
            // initialiser, which latches it into `SocketPal.MaximumAddressSize`
            // and sizes every address buffer by it. Note the address *sizes* the
            // managed `SocketAddress` type uses come from a different entry point,
            // `SystemNative_GetSocketAddressSizes`, so serving this one says
            // nothing about those.
            pushInt32 SimulatedUnixPlatform.maximumSocketAddressSize ctx
        | _ -> NativeCall.refuseDeclaration ctx "int ()"

    let private platformSupportsDualModeIPv4PacketInfo (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // `int32_t SystemNative_PlatformSupportsDualModeIPv4PacketInfo(void)`
            // (pal_networking.c) is nothing but `return 1;` or `return 0;` under
            // an `#if` on how the shim was built — no socket, no errno and no
            // state, like `SystemNative_GetMaximumAddressSize` above. Unlike that
            // one it takes the flavour;
            // `SocketShimPal.supportsDualModeIPv4PacketInfo` records the
            // cmake condition it comes from and why we answer as the platform we
            // impersonate rather than conservatively.
            //
            // Reported to CoreLib as an `int` that
            // `SocketPal.GetPlatformSupportsDualModeIPv4PacketInfo` compares
            // against zero, so any non-zero value would do; we answer 1 because
            // that is the literal upstream returns.
            //
            // Together with `SystemNative_GetMaximumAddressSize` this supplies
            // both of the native calls in `System.Net.Sockets.SocketPal`'s class
            // initialiser; its one remaining statement derives
            // `SelectOverPollIsBroken` from `OperatingSystem.IsMacOS` and
            // friends, which reach no native code.
            //
            // The latched result has exactly two readers, both branching on
            // `SocketPal.SupportsDualModeIPv4PacketInfo`. When it is false,
            // `CheckDualModePacketInfoSupport` throws
            // `PlatformNotSupportedException` out of `Socket.ReceiveMessageFrom`
            // and `ReceiveMessageFromAsync` on a dual-mode socket (the SR key is
            // named `..._dualmode_receivefrom_notsupported`, but plain
            // `ReceiveFrom` never consults it), and
            // `SetReceivingDualModeIPv4PacketInformation` becomes a no-op. When
            // it is true, that second one sets `SocketOptionLevel.IP` /
            // `SocketOptionName.PacketInformation`.
            let supported =
                SocketShimPal.supportsDualModeIPv4PacketInfo state.Kernel.UnixPlatform

            pushInt32 (if supported then 1 else 0) ctx
        | _ -> NativeCall.refuseDeclaration ctx "int ()"

    let private mapTcpState (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            // `int32_t SystemNative_MapTcpState(int32_t tcpState)` (pal_tcpstate.c:16).
            let tcpState =
                NativeCall.int32Argument "SystemNative_MapTcpState" instruction.Arguments.[0]

            pushInt32 (TcpStatePal.ofPlatform state.Kernel.UnixPlatform tcpState) ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (int tcpState), which may return an enum over int"

    let private fcntlCanGetSetPipeSz (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // `int32_t SystemNative_FcntlCanGetSetPipeSz(void)` (pal_io.c:621): whether <fcntl.h>
            // defines `F_GETPIPE_SZ` and `F_SETPIPE_SZ`, which only Linux's does.
            match SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform with
            | SimulatedUnixFlavour.Linux -> pushInt32 1 ctx
            | SimulatedUnixFlavour.Darwin -> pushInt32 0 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int ()"

    let private getOSArchitecture (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // `int32_t SystemNative_GetOSArchitecture(void)` (pal_runtimeinformation.c:75): the
            // kernel's `utsname.machine` as a `System.Runtime.InteropServices.Architecture`.
            match SimulatedUnixPlatform.architecture state.Kernel.UnixPlatform with
            | SimulatedUnixArchitecture.X64 -> pushInt32 1 ctx
            | SimulatedUnixArchitecture.Arm64 -> pushInt32 3 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int ()"

    let private getPlatformSigStop (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // `int32_t SystemNative_GetPlatformSIGSTOP(void)` (.NET 11's pal_signal.c:201) is
            // `return SIGSTOP;`.
            match EmulatedRuntime.ofCoreLib ctx.BaseClassTypes.Corelib with
            | EmulatedRuntime.Net11 -> ()
            | EmulatedRuntime.Net10 ->
                failwith
                    "SystemNative_GetPlatformSIGSTOP: .NET 10's libSystem.Native exports no such function, so a real process's P/Invoke of it throws EntryPointNotFoundException; PawPrint does not raise that"

            let numbering = SimulatedUnixPlatform.signalNumbering state.Kernel.UnixPlatform
            pushInt32 (Signal.toRawSignoUnder numbering Signal.SIGSTOP) ctx
        | _ -> NativeCall.refuseDeclaration ctx "int ()"

    let private sysConf (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int64) ->
            // `int64_t SystemNative_SysConf(int32_t name)` (pal_io.c:1082), over the shim's own
            // numbering of the two names it knows. Any other fails an `assert_msg`, which the shipped
            // release build compiles out, and is EINVAL.
            let push (value : int64) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int64 (Int64Source.Verbatim value)) ctx.Thread
                |> NativeHandlerResult.completed

            match NativeCall.int32Argument "SystemNative_SysConf" instruction.Arguments.[0] with
            // PAL_SC_CLK_TCK.
            | 1 -> push (int64<int> SimulatedUnixPlatform.clockTicksPerSecond) state
            // PAL_SC_PAGESIZE.
            | 2 ->
                let pageSize =
                    SimulatedPageSize.bytes (SimulatedUnixPlatform.pageSize state.Kernel.UnixPlatform)

                push (int64<int> pageSize) state
            | _ -> withErrnoOnly ctx UnixError.EINVAL state |> push -1L
        | _ -> NativeCall.refuseDeclaration ctx "long (int name), where name may be an enum over int"

    let private sysLog (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32 ; ConcretePointer _ ; ConcretePointer _ ],
          MethodReturnType.Void ->
            // `void SystemNative_SysLog(SysLogPriority priority, const char*
            // message, const char* arg1)` (pal_process.c) is `syslog((int)(LOG_USER
            // | priority), message, arg1)`. CoreLib calls it only from
            // `DebugProvider.WriteToDebugger`, with LOG_DEBUG and the format
            // "%s", which is how every `Debug.Write` reaches it when no debugger
            // is logging.
            //
            // syslog(3) returns nothing and reports no error, and what it sends
            // leaves the process, so no guest can observe the call; PawPrint
            // records the message in `EmulatedKernel.SystemLog` for the host.
            let operation = "SystemNative_SysLog"

            let priority = NativeCall.int32Argument operation instruction.Arguments.[0]

            let level =
                match SysLogPriorityPal.toLevel priority with
                | Some level -> level
                | None ->
                    failwith
                        $"%s{operation}: refusing priority %d{priority}, which is none of the PAL's eight `SysLogPriority` levels. The shim would hand syslog(3) `LOG_USER | %d{priority}`, whose facility or unknown bits PawPrint does not model; no caller in the BCL passes one."

            // A pointer naming no storage, null included, is refused rather than
            // modelled: syslog(3) would fault on it, or print glibc's "(null)"
            // for a null `arg1`.
            let storage (parameter : string) (index : int) : ManagedPointerSource =
                match
                    bufferPointerArgument operation parameter instruction.Arguments.[index]
                    |> BufferPointer.dereferenceable
                with
                | Some pointer -> pointer
                | None ->
                    failwith
                        $"%s{operation}: `%s{parameter}` names no storage. CoreLib always passes a marshalled string; PawPrint does not model what syslog(3) does with any other pointer."

            // The format is printf's, which PawPrint does not implement: it
            // accepts only the "%s" CoreLib passes. Scanning three bytes is
            // enough to tell "%s" from anything else.
            let format =
                NativeCall.readNullTerminatedBytesWithin operation ctx.BaseClassTypes state (storage "message" 1) 3

            if format <> [| byte '%' ; byte 's' |] then
                failwith
                    $"%s{operation}: refusing the format %A{format} (its first bytes): PawPrint implements only the format \"%%s\", the one CoreLib passes, and not printf's other conversions."

            // syslog(3) bounds no message length, so neither does this scan: it
            // stops at the NUL, or fails where the storage ends.
            let message =
                NativeCall.readNullTerminatedBytesWithin
                    operation
                    ctx.BaseClassTypes
                    state
                    (storage "arg1" 2)
                    System.Int32.MaxValue

            let message =
                match UnixByteString.ofBytes (ImmutableArray.CreateRange message) with
                | Ok message -> message
                | Error (UnixByteStringDefect.ContainsNul offset) ->
                    failwith
                        $"%s{operation}: the bytes read for `arg1` hold a NUL at offset %d{offset}, which a C string cannot: the read ran past the string's end (this is an interpreter bug)."

            state.MapKernel (
                EmulatedKernel.recordSystemLog
                    {
                        Level = level
                        Message = message
                    }
            )
            |> NativeHandlerResult.completed
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "void (int priority, byte* message, byte* arg1), where priority may be an enum over int"

    let private getErrNo (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            pushInt32 (EmulatedKernel.lastSystemErrorFor ctx.Thread state.Kernel) ctx
        | _ -> NativeCall.refuseDeclaration ctx "int ()"

    let private convertErrorPlatformToPal (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            // `int32_t SystemNative_ConvertErrorPlatformToPal(int32_t platformErrno)`
            // (pal_errno.c:6) is a one-line wrapper around
            // `ConvertErrorPlatformToPal` in `pal_error_common.h:146`, a pure
            // switch from the host's raw `<errno.h>` number to the
            // platform-independent `Interop.Error` value CoreLib switches on.
            //
            // Every BCL failure path goes through here: `Interop.Sys.
            // GetLastErrorInfo()` builds `ErrorInfo(Marshal.GetLastPInvokeError())`,
            // whose constructor calls this. So this is the single point at which
            // PawPrint's raw errno vocabulary becomes something the BCL can
            // branch on.
            //
            // The raw values reaching this are ones PawPrint's own syscalls
            // stored, under the configured flavour's numbering, or ones a guest
            // planted with `Marshal.SetLastSystemError`. Either way the answer
            // is the one the shim compiled for that flavour gives, including
            // `ENONSTANDARD` for a number it has no `case` for.
            let raw =
                NativeCall.int32Argument "SystemNative_ConvertErrorPlatformToPal" instruction.Arguments.[0]

            // Under the numbering the kernel actually reports, not the portable
            // subset: the errnos this handler is handed are the ones PawPrint's
            // own syscalls stored, so a `stat` that failed with ELOOP puts raw
            // 40 here on Linux and CoreLib must get `Interop.Error.ELOOP` back.
            // Converting it without the platform is exactly the round trip the
            // bare `UnixErrorPal.ofRawErrno` refuses to complete.
            let numbering = SimulatedUnixPlatform.rawErrnoNumbering state.Kernel.UnixPlatform

            pushInt32 (UnixErrorPal.ofRawErrnoUnder numbering raw) ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (int platformErrno), which may return an enum over int"

    let private convertErrorPalToPlatform (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // `int32_t SystemNative_ConvertErrorPalToPlatform(int32_t error)`
            // (pal_errno.c), the other direction: an `Interop.Error` value to the
            // raw number the configured kernel's `<errno.h>` gives that error.
            // CoreLib reaches it from `Interop.ErrorInfo.RawErrno` on an
            // `ErrorInfo` it built from a PAL value alone, as
            // `SafeFileHandle.Init` does to refuse a directory opened for
            // reading with `Interop.Error.EACCES.Info()`.
            let pal =
                NativeCall.int32Argument "SystemNative_ConvertErrorPalToPlatform" instruction.Arguments.[0]

            let numbering = SimulatedUnixPlatform.rawErrnoNumbering state.Kernel.UnixPlatform
            pushInt32 (UnixErrorPal.toRawErrnoUnder numbering pal) ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (int error), where error may be an enum over int"

    let private strErrorR (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePointer _) ->
            // `const char* SystemNative_StrErrorR(int32_t platformErrno,
            // char* buffer, int32_t bufferSize)` (pal_errno.c): the message
            // text for a raw errno, through the C library's `strerror_r`.
            // CoreLib's `Interop.Sys.StrError` calls it with a 1024-byte
            // `stackalloc` for every errno-built exception message and for
            // `Marshal.GetPInvokeErrorMessage`, and reads the string at the
            // returned pointer, or at the buffer for NULL. `StrErrorR.answer`
            // is the whole of what it does; this places the answer in guest
            // memory. errno is never touched (measured on both flavours).
            let operation = "SystemNative_StrErrorR"
            let platformErrno = NativeCall.int32Argument operation instruction.Arguments.[0]
            let bufferArgument = instruction.Arguments.[1]
            let bufferSize = NativeCall.int32Argument operation instruction.Arguments.[2]

            let library = state.Kernel.CLibrary

            // Only an answer that writes resolves the buffer, as only that one
            // dereferences it in C: a GNU answer of the library's own string
            // succeeds whatever pointer it was handed.
            let write (written : ImmutableArray<byte>) : IlMachineState =
                if written.IsEmpty then
                    state
                else

                let bufferPointer = bufferPointerArgument operation "buffer" bufferArgument

                match BufferPointer.dereferenceable bufferPointer with
                | Some destination -> writeBytesThrough ctx operation destination written state
                | None ->
                    failwith
                        $"%s{operation}: the C library would write %d{written.Length} bytes of errno %d{platformErrno}'s text through %O{bufferPointer}, which names no storage; strerror_r would fault there. Pass a buffer that names guest storage."

            let pushNull (state : IlMachineState) : IlMachineState =
                IlMachineState.pushToEvalStack'
                    (EvalStackValue.ManagedPointer ManagedPointerSource.Null)
                    ctx.Thread
                    state

            match StrErrorR.answer library platformErrno bufferSize with
            | StrErrorRAnswer.RefusedSize -> pushNull state |> NativeHandlerResult.completed
            | StrErrorRAnswer.LibraryText text ->
                // A copy per call, where glibc hands out one read-only string
                // per error: the bytes and the untouched buffer are what a
                // caller sees, and only comparing two returned pointers, or
                // writing through one (a fault on real glibc), tells them
                // apart. A managed array rather than native heap, so that
                // `SystemNative_Free` refuses it, where `free` of a string
                // glibc owns would abort.
                let text, state =
                    NativeCall.allocateNullTerminatedUtf8 ctx.BaseClassTypes text state

                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.ManagedPointer text) ctx.Thread
                |> NativeHandlerResult.completed
            | StrErrorRAnswer.Buffer written ->
                // The caller's own pointer back, exactly as it was passed.
                write written
                |> IlMachineState.pushToEvalStack bufferArgument ctx.Thread
                |> NativeHandlerResult.completed
            | StrErrorRAnswer.NullAfterWriting written -> write written |> pushNull |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "byte* (int, byte*, int)"

    let private getCpuUtilization (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Double) ->
            // `double SystemNative_GetCpuUtilization(ProcessCpuInformation* previous)`
            // (declared in `src/native/libs/System.Native/pal_time.h`, defined
            // in `pal_time.c` -- *not* `pal_process.c`, where you might
            // reasonably look first. That tree is outside our sparse
            // dotnet/runtime checkout, so fetch the file at the pinned commit
            // rather than looking in `$DOTNET_RUNTIME_SRC_NET10`.)
            // It is a stateful sampler: it reads the process's cumulative user/kernel CPU
            // time, diffs it against whatever `*previous` held from the
            // caller's last call, overwrites `*previous` with the fresh
            // sample, and returns the percentage of wall-clock time since
            // that last call spent running this process. CoreLib reaches it
            // from `PortableThreadPool.Unix`'s `CpuUtilizationReader`
            // (divides by `Environment.ProcessorCount` to feed the thread
            // pool's hill-climbing/starvation heuristics),
            // `RuntimeEventSourceHelper.Unix` (same, for an `EventCounter`
            // trace event), and -- via the struct's *cumulative* fields
            // rather than the return value -- the public `Environment.CpuUsage`
            // and `AppDomain.MonitoringTotalProcessorTime` properties.
            //
            // The generated P/Invoke stub takes the struct by raw pointer
            // (matched loosely here as `ConcretePointer _`, confirmed via
            // IlDump against real CoreLib metadata to be `ptr[...]`, not a
            // managed byref: `Interop.Sys.GetCpuUtilization` is
            // `[LibraryImport]`-generated and pins the caller's `ref` before
            // calling through). `ProcessCpuInformation` itself -- also
            // confirmed via metadata, since managed code never reads it
            // directly -- is `[StructLayout(LayoutKind.Sequential)]` with
            // three `ulong` fields (lastRecordedCurrentTime,
            // lastRecordedKernelTime, lastRecordedUserTime), of which only
            // the latter two are ever read back by managed code.
            //
            // PawPrint has no model of per-process CPU consumption: nothing
            // in the interpreter tracks "how much host CPU time was spent
            // executing this guest's instructions" as a quantity, and there
            // is no simulated contention for a virtual CPU that would make
            // "utilization" mean anything for a guest's own workload either.
            // We return a constant 0.
            let ptr =
                NativeCall.managedPointerOfPointerArgument
                    "SystemNative_GetCpuUtilization"
                    "previous"
                    instruction.Arguments.[0]

            match ptr with
            | ManagedPointerSource.Null ->
                failwith
                    "SystemNative_GetCpuUtilization: refused to write through null `previous` pointer (CoreLib should not invoke this entry point with a null destination -- ProcessCpuInformation is a fixed `ref` local, never null in valid IL)"
            | _ -> ()

            // sizeof(ProcessCpuInformation) = 3 fields * sizeof(ulong) = 24 bytes, verified
            // against both the managed declaration (via IlDump) and the native struct in
            // `pal_time.h` (no padding, three `uint64_t`).
            //
            // Known tech debt: this width is a literal with no structural link to either
            // declaration, and nothing would catch it drifting. The managed-BCL drift test
            // does not cover native `pal_*` headers. It is a literal because the boundary here
            // is untyped (`void*`), so deriving it would mean resolving
            // `ProcessCpuInformation`'s own ConcreteTypeHandle purely to describe three
            // all-zero `ulong`s. `writeBytesThrough` bounds the write against the storage the
            // pointer names, which catches a width larger than a caller's whole buffer but
            // not one that merely overruns this struct inside a larger block.
            writeBytesThrough
                ctx
                "SystemNative_GetCpuUtilization"
                ptr
                (ImmutableArray.CreateRange (Array.zeroCreate<byte> 24))
                state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Float (EvalStackFloat.Double 0.0)) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "double (ProcessCpuInformation*)"

    let private getLowResolutionTimestamp (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int64) ->
            // PAL entry behind `Environment.TickCount64` on Unix: the kernel's
            // monotonic clock in milliseconds, read from whichever clock the
            // real shim reads on the simulated flavour (see `ClockPal`).
            // Read-only: the scheduler is the sole writer of the clock.
            state
            |> IlMachineState.pushToEvalStack'
                (EvalStackValue.Int64 (
                    Int64Source.Verbatim (
                        ClockPal.lowResolutionTimestampMs (state.Kernel.Caller ctx.Thread) state.Kernel.System
                    )
                ))
                ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "long ()"

    let private schedGetCpu (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // `int32_t SystemNative_SchedGetCpu(void)` lives in
            // pal_threading.c, not pal_process.c. It is `sched_getcpu()` under
            // `#if HAVE_SCHED_GETCPU` and a hard `-1` otherwise -- Linux has
            // it, macOS does not. It surfaces
            // as the internal `Thread.GetCurrentProcessorNumber()`
            // (Thread.Unix.cs), which feeds the public
            // `Thread.GetCurrentProcessorId()` via `ProcessorIdCache`, and
            // thence `SharedArrayPool`'s partition selection,
            // `TimerQueue.Instances`, and
            // `PoolingAsyncValueTaskMethodBuilder`'s per-core cache. Every
            // one of those uses it purely as a shard index modulo a count
            // sized off `Environment.ProcessorCount`.
            //
            // PawPrint answers from simulated-process state rather than the
            // host, like every other value the guest could branch on: a host
            // read here would make the guest's shard choice — and so its
            // allocation pattern and its timer bucketing — depend on which
            // core the *interpreter* happened to be running on.
            //
            // The simulated flavour decides which build of the shim the guest
            // is calling. Darwin's libc has no `sched_getcpu`, so its shim is
            // built without HAVE_SCHED_GETCPU and answers -1 on every call (measured on
            // Darwin 27.0.0 through the real libSystem.Native), which CoreLib
            // reads as "not supported" and replaces with
            // `Environment.CurrentManagedThreadId`.
            //
            // Under Linux the shim calls `sched_getcpu`, which is the kernel's
            // `getcpu`: the processor the kernel records the calling task as
            // running on. The driver reports each thread it runs
            // (`EmulatedKernel.dispatch`) to the processor it was placed on at
            // creation (`EmulatedKernel.cpuForRotation`; see there for why
            // round-robin over the machine's processors rather than the count
            // the guest reads). The kernel's `getcpu` fails loudly if the
            // calling thread is not running, which would mean the driver
            // skipped that report.
            match SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform with
            | SimulatedUnixFlavour.Darwin -> pushInt32 (-1) ctx
            | SimulatedUnixFlavour.Linux ->
                let answer =
                    try
                        UnixScheduling.getcpu (state.Kernel.Caller ctx.Thread) state.Kernel.System
                    with :? UnmodelledException as e ->
                        KernelRefusal.fail
                            "SystemNative_SchedGetCpu: the Linux-flavoured kernel refused getcpu (this is a bug in PawPrint)"
                            e

                let (CpuId.CpuId cpu) = answer.Cpu
                pushInt32 cpu ctx
        | _ -> NativeCall.refuseDeclaration ctx "int ()"

    let private tryGetUInt32OSThreadId (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt32) ->
            // `Lock.ThreadId.InitializeForCurrentThread` (Lock.NonNativeAot.cs) is
            // `#if`-split per target: a Linux CoreLib calls this, and a macOS one calls
            // `GetUInt64OSThreadId` below. `OsThreadIdPal` says what each reports of the
            // kernel's thread ID.
            //
            // A real id rather than the shim's `(uint32)-1` "cannot determine a thread
            // id" sentinel, which CoreLib would replace with
            // `Environment.CurrentManagedThreadId`: the call works on both kernels this
            // simulates.
            let id =
                OsThreadIdPal.tryGetUInt32 (osThreadIdOf "SystemNative_TryGetUInt32OSThreadId" ctx)

            state
            |> IlMachineState.pushToEvalStack (NativeCall.cliUInt32 id) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "uint ()"

    let private getUInt64OSThreadId (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt64) ->
            let id =
                OsThreadIdPal.getUInt64 (osThreadIdOf "SystemNative_GetUInt64OSThreadId" ctx)

            state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Int64 (Int64Source.Verbatim (int64 id))) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "ulong ()"

    let private getTimestamp (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int64) ->
            // `int64_t SystemNative_GetTimestamp(void)` (pal_time.c) is a
            // one-line forward to `minipal_hires_ticks()`
            // (src/native/minipal/time.c): `clock_gettime_nsec_np(CLOCK_UPTIME_RAW)`
            // on macOS, `clock_gettime(CLOCK_MONOTONIC)` scaled to nanoseconds
            // on Linux.
            //
            // This is the PAL entry behind `Stopwatch.GetTimestamp()` on Unix,
            // and hence behind every `Stopwatch` instance, `Stopwatch.Elapsed`,
            // and `Stopwatch.GetElapsedTime`. It matters beyond explicit guest
            // timing: the thread pool's hill-climbing step times its own
            // sampling window with it (`PortableThreadPool.AdjustMaxWorkersActive`,
            // PortableThreadPool.cs:379), and `ProcessorIdCache`'s static
            // initialiser uses it to decide whether caching `sched_getcpu` is
            // worthwhile. The paired `minipal_hires_tick_frequency()` is the
            // constant 1e9, which is what `Stopwatch.GetFrequency()` hard-codes
            // on Unix (Stopwatch.Unix.cs) — so the units here are pinned by
            // CoreLib rather than chosen.
            //
            // The reading comes from the same kernel clock that backs
            // `SystemNative_GetLowResolutionTimestamp` above, because upstream
            // *that* entry point is `minipal_lowres_ticks()`, which reads the
            // same monotonic time in milliseconds. That reproduces a
            // relationship the guest can observe: `Environment.TickCount64` and
            // `Stopwatch` cannot disagree about elapsed time. Which clock each
            // reads, and the conversion, live in `ClockPal`.
            //
            // Read-only, like every other clock observer: the scheduler is the
            // sole writer of the clock.
            state
            |> IlMachineState.pushToEvalStack'
                (EvalStackValue.Int64 (
                    Int64Source.Verbatim (
                        ClockPal.monotonicTimestampNanos (state.Kernel.Caller ctx.Thread) state.Kernel.System
                    )
                ))
                ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "long ()"

    let private getSystemTimeAsTicks (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int64) ->
            // PAL entry behind `DateTime.UtcNow` on Unix: 100ns ticks since the
            // Unix epoch, which CoreLib offsets by `UnixEpochTicks` and stamps
            // `DateTimeKind.Utc` (DateTime.Unix.cs). Real CoreCLR reads
            // `clock_gettime(CLOCK_REALTIME)`, and so does this, from the
            // kernel's realtime clock, which moves with the monotonic clock
            // behind `Environment.TickCount64`. Read-only, like every other
            // clock observer: the scheduler is the sole writer of the clock,
            // and the boot instant never changes after configuration.
            state
            |> IlMachineState.pushToEvalStack'
                (EvalStackValue.Int64 (
                    Int64Source.Verbatim (
                        ClockPal.systemTimeAsTicks (state.Kernel.Caller ctx.Thread) state.Kernel.System
                    )
                ))
                ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "long ()"

    let private getBootTimeTicks (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let signature = ctx.Instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int64_t SystemNative_GetBootTimeTicks(void)` (pal_time.c). System.Diagnostics.Process
        // calls it on Linux, to turn a process's start since boot into a `DateTime`.
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int64) ->
            let ticks =
                ClockPal.bootTimeTicks (state.Kernel.Caller ctx.Thread) state.Kernel.System

            state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Int64 (Int64Source.Verbatim ticks)) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "long ()"

    let private getUnixRelease (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns (ConcretePointer _) ->
            // `char* SystemNative_GetUnixRelease(void)` (pal_runtimeinformation.c)
            // is `uname(&u)` followed by `strdup(u.release)`, i.e. it hands the
            // caller an owned C string. CoreLib reaches it from
            // `Environment.OSVersion` via a `StringMarshalling.Utf8`
            // `LibraryImport`, whose generated stub is `() -> byte*` and whose
            // wrapper calls `Utf8StringMarshaller.ConvertToManaged` and then
            // `Utf8StringMarshaller.Free` -> `NativeMemory.Free` ->
            // `SystemNative_Free`. So the pointer we return has to be a
            // native-heap block *base* (a byref into a managed `byte[]` is
            // refused by our `SystemNative_Free`), and it has to be a fresh
            // allocation per call — the guest owns and frees each one.
            //
            // The pointee type is matched loosely (`ConcretePointer _`): the
            // entry-point name plus zero parameters already pins the call
            // unambiguously, and a guest that hand-rolls the `[DllImport]` as
            // `void*`-returning rather than `byte*`-returning means exactly the
            // same thing here.
            //
            // PawPrint answers from `Kernel.UnixPlatform` rather than the host's
            // `uname(2)`: guests branch on `Environment.OSVersion`, so a host
            // read here would change guest control flow between runs. There is
            // correspondingly no failure path — real native code returns NULL if
            // `uname` fails or `strdup` cannot allocate, neither of which has an
            // analogue in the simulator — so we never return null, and (like the
            // C code on success) we leave errno untouched.
            let release = SimulatedUnixPlatform.unixRelease state.Kernel.UnixPlatform

            let ptr, state =
                NativeCall.allocateNativeHeapNullTerminatedUtf8 "SystemNative_GetUnixRelease" release state

            state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.ManagedPointer ptr) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "byte* ()"

    let private getProcessPath (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns (ConcretePointer _) ->
            // `char* SystemNative_GetProcessPath(void)` (pal_process.c:898-901) has
            // no body of its own: it is `return minipal_getexepath();`, so
            // `src/native/minipal/getexepath.h` is the whole specification.
            // There, both arms PawPrint models end in `realpath(..., NULL)` —
            // macOS on the buffer `_NSGetExecutablePath` filled, Linux on
            // `/proc/self/exe` and then on `AT_EXECFN` — which means the
            // result is `malloc`'d, canonical, and only produced at all if the
            // path resolved. (Arms PawPrint does not model differ: FreeBSD and
            // wasm `strdup` instead, so they promise ownership but not
            // resolution.) Ownership makes this a native-heap block base, as
            // for `GetUnixRelease` above: CoreLib reaches it through a
            // `StringMarshalling.Utf8` `LibraryImport` whose wrapper ends in
            // `Utf8StringMarshaller.Free` -> `SystemNative_Free`, which refuses
            // a byref into a managed array.
            //
            // The pointee type is matched loosely (`ConcretePointer _`) for the
            // same reason `GetUnixRelease` does so: name plus zero parameters
            // already pins the call, and a guest hand-rolling the import as
            // `void*`-returning means the same thing.
            match state.Kernel.ProcessPath with
            | None ->
                // No executable path. Answered the way both flavours answer a
                // process whose executable no longer resolves — NULL, errno
                // ENOENT — since that is the state PawPrint is genuinely in: it
                // models no `exec(2)`, so no file started this process. Measured
                // on macOS arm64 and Linux arm64 by having a guest unlink its own
                // executable before its first read; both give errno 2 and a null
                // `Environment.ProcessPath`.
                //
                // Not macOS's `errno = EINVAL` branch, which fires only when
                // `_NSGetExecutablePath` itself fails: that is "the dyld query
                // broke", a state with no analogue here, and one Linux never
                // reports. Not a `failwith` either — the flavours agree on an
                // answer, `Interop.Sys.GetProcessPath` is declared `string?`, and
                // `Environment.ProcessPath` handles null by design.
                withErrnoOnly ctx UnixError.ENOENT state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.ManagedPointer ManagedPointerSource.Null) ctx.Thread
                |> NativeHandlerResult.completed
            | Some path ->
                // A fresh allocation per call, because the guest owns and frees
                // each one. errno is left untouched, as on the C's success path.
                // (Measured, real .NET: macOS leaves a pre-set errno alone here
                // while Linux clobbers it with EINVAL, so no cross-flavour claim
                // is available and nothing may test it. CoreLib cannot see the
                // difference: its `SetLastError = true` stub zeroes errno before
                // the call and overwrites it after.)
                //
                // `Kernel.ProcessPath` is reported verbatim, and specifically is
                // *not* resolved against `Kernel.FileSystem` — see
                // `EmulatedKernel.ProcessPath` and docs/divergences.md, and note
                // `SystemNative_GetCwd` already answers `Kernel.CurrentDirectory`
                // the same way.
                let ptr, state =
                    NativeCall.allocateNativeHeapBlob
                        "SystemNative_GetProcessPath"
                        (Seq.append (UnixByteString.toBytes (AbsoluteUnixPath.toByteString path)) [ 0uy ]
                         |> Seq.toArray)
                        state

                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.ManagedPointer ptr) ctx.Thread
                |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "byte* ()"

    let private getCwd (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Byte)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePointer _) ->
            // `char* SystemNative_GetCwd(char* buffer, int32_t bufferSize)`
            // (pal_process.c:1302) guards a negative size and otherwise
            // delegates straight to `getcwd(3)`:
            //
            //   bufferSize < 0                      -> errno EINVAL, NULL
            //   bufferSize == 0 (non-NULL buffer)   -> errno EINVAL, NULL
            //   bufferSize < strlen(cwd) + 1        -> errno ERANGE, NULL
            //   otherwise      -> write the NUL-terminated path, return buffer
            //
            // The ERANGE case is used in actual domain logic:
            // CoreLib's `Interop.Sys.GetCwd()` tries a 256-byte `localloc`
            // first, and `GetCwdHelper` reads the errno back (as the PAL
            // `Interop.Error.ERANGE`) to decide whether to retry with
            // ArrayPool buffers at doubling sizes rather than throw. Getting
            // this wrong turns a long cwd into an IOException.
            //
            // The return value is the caller's own `buffer` on success, which
            // is what `getcwd` promises; note CoreLib only tests it against
            // NULL and then decodes `arg0`, so faithfulness here is for guests
            // that hand-roll the P/Invoke.
            //
            // PawPrint answers from `Kernel.CurrentDirectory` rather than the
            // host's `getcwd(3)`; see `EmulatedKernel.CurrentDirectory` for
            // why a host read would make a replay depend on where it was
            // recorded.
            let operation = "SystemNative_GetCwd"

            let bufferArgument = instruction.Arguments.[0]
            let bufferSize = NativeCall.int32Argument operation instruction.Arguments.[1]

            /// Set errno and hand the guest a NULL `char*`, as the C does on
            /// every failure path.
            let fail (error : UnixError) (state : IlMachineState) : NativeHandlerResult =
                withErrnoOnly ctx error state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.ManagedPointer ManagedPointerSource.Null) ctx.Thread
                |> NativeHandlerResult.completed

            // Classifying the pointer inspects the argument's shape and
            // resolves nothing to storage, so it is safe this early. Both
            // guards below are decided *without* that resolution, because the C
            // decides them without dereferencing the buffer: the negative-size
            // guard runs before `getcwd` is even called. A guest that
            // hand-rolls this P/Invoke may therefore legally pass a bit pattern
            // PawPrint cannot resolve — `GetCwd((byte*)123, 0)` returns EINVAL
            // on the real runtime.
            let bufferPointer = bufferPointerArgument operation "buffer" bufferArgument

            let bufferIsNull =
                match bufferPointer with
                | BufferPointer.RawAddress address -> address = 0UL
                | BufferPointer.Storage _
                | BufferPointer.Symbolic _
                | BufferPointer.Unstatable _ -> false

            if bufferSize < 0 then
                // The shim's own guard, ahead of `getcwd(3)`, which takes a
                // `size_t` and so never sees a negative size. It *also*
                // `assert`s this, so a checked native build would abort
                // instead; EINVAL is what a guest running against a retail
                // runtime can observe, and it is the only one of the two
                // behaviours we can reproduce.
                fail UnixError.EINVAL state
            elif bufferIsNull then
                // `getcwd(NULL, size)` is a glibc/BSD extension that mallocs
                // the result, and PawPrint does not model it: CoreLib's
                // `Interop.Sys.GetCwd` always supplies a `localloc` block or a
                // pinned `byte[]`, so a null here means a guest hand-rolled the
                // P/Invoke and is relying on the allocating form. Tested before
                // the size is handed to the kernel, which would otherwise report
                // EINVAL for `getcwd(NULL, 0)` — a call the real runtime
                // *succeeds*, and which the two flavours do not even agree on
                // (measured: `getcwd(NULL, 1)` mallocs the full path on Darwin
                // and is ERANGE under glibc).
                failwith
                    $"%s{operation}: refusing to honour the allocating `getcwd(NULL, %d{bufferSize})` extension (PawPrint models only the caller-supplied-buffer form, which is the only one CoreLib uses)"
            else

            let answer, system =
                try
                    UnixPathResolution.getcwd
                        (state.Kernel.Caller ctx.Thread)
                        (BufferPointer.toUserBuffer bufferPointer)
                        (uint64 bufferSize)
                        state.Kernel.System
                with :? UnmodelledException as e ->
                    KernelRefusal.failAdvising
                        operation
                        (KernelRefusal.advising
                            [
                                BufferPointer.unmodelledHint bufferPointer
                                (match bufferPointer with
                                 | BufferPointer.RawAddress _ ->
                                     $"`buffer` is %O{bufferPointer}; pass a buffer that names guest storage."
                                 | BufferPointer.Storage _
                                 | BufferPointer.Symbolic _
                                 | BufferPointer.Unstatable _ -> "")
                            ])
                        e

            match answer with
            | GetCwdAnswer.Failed error ->
                // Nothing is written here, and the buffer pointer is
                // deliberately not resolved: a call that writes nothing cannot
                // fault, and resolving it would turn an answer into a crash.
                // Darwin's own failure paths do scribble on the destination;
                // docs/divergences.md records what they leave and why this does
                // not reproduce it.
                withAnswered system state |> fail error
            | GetCwdAnswer.Reported terminated ->

            // Success returns the caller's own buffer, which is what `getcwd`
            // promises; note CoreLib only tests it against NULL and then decodes
            // `arg0`, so faithfulness here is for guests that hand-roll the
            // P/Invoke. So is what it leaves in errno, which CoreLib zeroes
            // immediately before the call.
            let destination =
                match BufferPointer.dereferenceable bufferPointer with
                | Some destination -> destination
                | None ->
                    failwith
                        $"%s{operation}: the kernel reported a path for a buffer that names no storage. Every such buffer is answered or refused before the transfer (this is an interpreter bug)."

            let errno =
                GetCwdErrno.onSuccess operation ctx.Thread (terminated.RemoveAt (terminated.Length - 1)) state.Kernel

            withAnswered system state
            |> withErrnoOnSuccess ctx errno
            |> writeBytesThrough ctx operation destination terminated
            |> IlMachineState.pushToEvalStack' (EvalStackValue.ManagedPointer destination) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "byte* (byte*, int)"

    let private getHostName (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Byte)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // `int32_t SystemNative_GetHostName(uint8_t* name, int32_t nameLength)`
            // (pal_networking.c) is `return gethostname((char*)name, (uint32_t)nameLength);`
            // behind two `assert`s that a retail build compiles out, so a
            // negative length reaches `gethostname` as a huge `size_t`. CoreLib
            // passes a 256-byte `stackalloc`, which holds any name either
            // flavour's kernel can.
            let operation = "SystemNative_GetHostName"
            let nameArgument = instruction.Arguments.[0]
            let nameLength = NativeCall.int32Argument operation instruction.Arguments.[1]
            let bufferPointer = bufferPointerArgument operation "name" nameArgument

            let answer =
                try
                    UnixHostName.getHostName
                        (state.Kernel.Caller ctx.Thread)
                        (BufferPointer.toUserBuffer bufferPointer)
                        (uint64 (uint32 nameLength))
                        state.Kernel.System
                with :? UnmodelledException as e ->
                    KernelRefusal.failAdvising
                        operation
                        (KernelRefusal.advising [ BufferPointer.unmodelledHint bufferPointer ])
                        e

            let placed, failure =
                match answer with
                | GetHostNameAnswer.Returned placed -> placed, None
                | GetHostNameAnswer.Failed (placed, error) -> placed, Some error

            // A call that places nothing does not resolve the buffer: it cannot
            // fault, and resolving it would turn an answer into a crash.
            let state =
                if placed.IsEmpty then
                    state
                else

                match BufferPointer.dereferenceable bufferPointer with
                | Some destination -> writeBytesThrough ctx operation destination placed state
                | None ->
                    failwith
                        $"%s{operation}: the kernel placed %d{placed.Length} bytes for a buffer that names no storage. Every such buffer is answered or refused before the transfer (this is an interpreter bug)."

            let ret, state =
                match failure with
                | None -> 0, state
                | Some error -> -1, withErrnoOnly ctx error state

            state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim ret)) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (byte*, int)"

    let private getPid (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // `int32_t SystemNative_GetPid(void)` (pal_process.c:684) is
            // `return getpid();`, infallible as `getpid(2)` is.
            let pid = UnixSystem.processId (state.Kernel.Caller ctx.Thread) state.Kernel.System

            state
            |> IlMachineState.pushToEvalStack
                (CliType.Numeric (CliNumericType.Int32 (ProcessId.toInt32 pid)))
                ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int ()"

    let private kill (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `Process.Kill` passes `Interop.Sys.Signals`.
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // `int32_t SystemNative_Kill(int32_t pid, int32_t signal)`
            // (pal_process.c:659): screen the PAL signal, then `kill(pid, signo)`.
            let operation = "SystemNative_Kill"
            let pid = NativeCall.int32Argument operation instruction.Arguments.[0]
            let palSignal = NativeCall.int32Argument operation instruction.Arguments.[1]
            let numbering = SimulatedUnixPlatform.signalNumbering state.Kernel.UnixPlatform

            match KillSignalPal.toSigno numbering palSignal with
            | None ->
                withErrnoOnly ctx UnixError.EINVAL state
                |> IlMachineState.pushToEvalStack (CliType.Numeric (CliNumericType.Int32 -1)) ctx.Thread
                |> NativeHandlerResult.completed
            | Some signo -> NativeLibc.kill operation ctx pid signo
        | _ -> NativeCall.refuseDeclaration ctx "int (int pid, int signal), where signal may be an enum over int"

    let private getEUid (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt32) ->
            // `uint32_t SystemNative_GetEUid(void)` (pal_uid.c:91) is
            // `return geteuid();` — infallible, as `geteuid(2)` is.
            //
            // CoreLib compares it with a file's `st_uid` in
            // `FileStatus.IsModeReadOnlyCore` (FileStatus.Unix.cs:106), and asks
            // `GetEGid` and `GetGroups` below only for a file this user does not
            // own.
            let uid =
                UserId.toUInt32 (UnixCredentials.geteuid (state.Kernel.Caller ctx.Thread) state.Kernel.System)

            state
            |> IlMachineState.pushToEvalStack (NativeCall.cliUInt32 uid) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "uint ()"

    let private setEUid (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_SetEUid(uint32_t euid)` (pal_uid.c), which is
        // `return seteuid(euid);`. System.IO.Pipes calls it for `RunAsClient`.
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "SystemNative_SetEUid"
            let euid = NativeCall.uint32Argument operation instruction.Arguments.[0]

            let complete (returned : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim returned)) ctx.Thread
                |> NativeHandlerResult.completed

            let answer, system =
                try
                    UnixCredentials.seteuid (state.Kernel.Caller ctx.Thread) euid state.Kernel.System
                with :? UnmodelledException as e ->
                    KernelRefusal.fail $"%s{operation}: effective user ID %d{euid}" e

            match answer with
            | SyscallAnswer.Completed _ -> withAnswered system state |> complete 0
            | SyscallAnswer.Failed error -> withErrno ctx error system state |> complete -1
        | _ -> NativeCall.refuseDeclaration ctx "int (uint euid)"

    let private getEGid (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt32) ->
            // `uint32_t SystemNative_GetEGid(void)` (pal_uid.c:96) is
            // `return getegid();`, infallible as `getegid(2)` is. CoreLib's
            // `Interop.Sys.IsMemberOfGroup` asks it first, and asks `GetGroups`
            // only for a group that is not this one.
            let gid =
                GroupId.toUInt32 (UnixCredentials.getegid (state.Kernel.Caller ctx.Thread) state.Kernel.System)

            state
            |> IlMachineState.pushToEvalStack (NativeCall.cliUInt32 gid) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "uint ()"

    let private getGroups (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ; ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // `int32_t SystemNative_GetGroups(int32_t ngroups, uint32_t* groups)`
            // (pal_uid.c:234) is `return getgroups(ngroups, groups);`. It also
            // asserts `ngroups >= 0` and `groups != NULL`, which a retail build
            // compiles out, so a guest sees what `getgroups` answers to both.
            //
            // CoreLib's `IsMemberOfGroup` passes a buffer of 64 (1 in a Debug
            // build), doubling it on EINVAL, and reads the first `rv` elements.
            let operation = "SystemNative_GetGroups"
            let size = NativeCall.int32Argument operation instruction.Arguments.[0]
            let buffer = bufferPointerArgument operation "groups" instruction.Arguments.[1]

            let answered (returned : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack (CliType.Numeric (CliNumericType.Int32 returned)) ctx.Thread
                |> NativeHandlerResult.completed

            let groups =
                try
                    UnixCredentials.getgroups
                        (state.Kernel.Caller ctx.Thread)
                        (BufferPointer.toUserBuffer buffer)
                        size
                        state.Kernel.System
                with :? UnmodelledException as e ->
                    KernelRefusal.failAdvising
                        operation
                        (KernelRefusal.advising [ BufferPointer.unmodelledHint buffer ])
                        e

            match groups with
            | GetGroupsAnswer.Counted count -> answered count state
            | GetGroupsAnswer.Failed error -> withErrnoOnly ctx error state |> answered -1
            | GetGroupsAnswer.Copied [] ->
                // Nothing is copied, so the buffer is never resolved: a real
                // `getgroups` of an empty list writes nothing through it.
                answered 0 state
            | GetGroupsAnswer.Copied groups ->
                let destination =
                    match BufferPointer.dereferenceable buffer with
                    | Some destination -> destination
                    | None ->
                        failwith
                            $"%s{operation}: the kernel copied groups into %O{buffer}, which names no storage. It answers EFAULT or refuses for every such buffer before the copy (this is an interpreter bug)."

                let bytes = Array.zeroCreate<byte> (4 * List.length groups)

                groups
                |> List.iteri (fun i group ->
                    BinaryPrimitives.WriteUInt32LittleEndian (Span<byte> (bytes, 4 * i, 4), GroupId.toUInt32 group)
                )

                // A successful call leaves errno alone.
                writeBytesThrough ctx operation destination (ImmutableArray.CreateRange bytes) state
                |> answered (List.length groups)
        | _ -> NativeCall.refuseDeclaration ctx "int (int, uint*)"

    let private stat (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_Stat(const char* path, FileStatus* output)` and
        // its `LStat` twin, from `pal_io.c`. CoreLib declares each of them
        // twice — `Interop.Stat.cs` takes a `string`, `Interop.Stat.Span.cs` a
        // `ref byte` filled by `ValueUtf8Converter` — but both generate the same
        // `(byte*, FileStatus*)` stub, so one arm serves both. `File.Exists` and
        // `Directory.Exists` reach the span form.
        //
        // The output parameter is matched loosely because
        // `Interop.Sys.FileStatus` is internal to CoreLib,
        // so a `sourcesPure` guest exercising this handler must declare its own
        // layout-identical struct, and a tight match would put the arm out of
        // its reach. The pointee handle is still bound, because it is what the
        // field layout is derived from.
        | [ ConcretePointer _ ; ConcretePointer fileStatusHandle ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            statLike ctx "SystemNative_Stat" SymlinkPolicy.Follow fileStatusHandle state
        | _ -> NativeCall.refuseDeclaration ctx "int (byte*, FileStatus*)"

    let private lStat (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer _ ; ConcretePointer fileStatusHandle ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            statLike ctx "SystemNative_LStat" SymlinkPolicy.NoFollowFinal fileStatusHandle state
        | _ -> NativeCall.refuseDeclaration ctx "int (byte*, FileStatus*)"

    /// `openat(2)` as the shim's `SystemNative_Open` and `SystemNative_OpenAt`
    /// make it. `dirfdIndex` is the argument holding the directory descriptor,
    /// or `None` for `AT_FDCWD`; the path, the PAL flags and the mode are the
    /// arguments from `pathIndex` on.
    let private openFrom
        (ctx : NativeCallContext)
        (operation : string)
        (dirfdIndex : int option)
        (pathIndex : int)
        : NativeHandlerResult
        =
        let state = ctx.State
        let instruction = ctx.Instruction

        let flags = NativeCall.int32Argument operation instruction.Arguments.[pathIndex + 1]

        let fail (error : UnixError) : NativeHandlerResult =
            let numbering = SimulatedUnixPlatform.rawErrnoNumbering state.Kernel.UnixPlatform

            state.MapKernel (EmulatedKernel.withLastSystemError ctx.Thread (UnixError.toRawErrnoUnder numbering error))
            |> IlMachineState.pushToEvalStack' (EvalStackValue.NativeInt (NativeIntSource.Verbatim -1L)) ctx.Thread
            |> NativeHandlerResult.completed

        // `Interop.Sys.OpenFlags` is a **PAL** enum, which the shim's
        // `ConvertOpenFlags` screens and translates to the platform's own
        // `<fcntl.h>` bits; `OpenFlagsPal` is that translation. Its EINVAL
        // (an unknown bit, or an access mode that is none of the three) is
        // the C's own, made without reaching the kernel. A checked build
        // `assert`s first and aborts instead -- the same
        // retail-behaviour-only reasoning `SystemNative_GetCwd` records.
        let runtime = EmulatedRuntime.ofCoreLib ctx.BaseClassTypes.Corelib

        match OpenFlagsPal.openWord runtime state.Kernel.UnixPlatform flags with
        | None -> fail UnixError.EINVAL
        | Some openFlags ->

        // Decoded only now because the shim screens the flags first, and
        // `fdArgument` stops the run for a native int that is not a number.
        let dirfd =
            match dirfdIndex with
            | None -> AtDirectory.atFdCwd (SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform)
            | Some index -> fdArgument operation instruction.Arguments.[index]

        // Read before the kernel sees the flags. That changes no answer:
        // the kernel is told of an unreadable path rather than answering
        // for it, so it can still refuse the flags first. But a pointer
        // `pathArgumentBytes` itself refuses, such as a function pointer or
        // one to storage that ends before any NUL, stops the run even where
        // real .NET's kernel answers EINVAL for the flags
        // (`O_CREAT|O_DIRECTORY`) without reading the path.
        let path =
            pathArgumentBytes ctx operation "path" instruction.Arguments.[pathIndex] state

        // The `mode` argument crosses raw and unvalidated; see
        // `UnixNamespace.openPath` for why refusing a nonzero one without
        // `O_CREAT` would refuse the BCL's own read path.
        let mode = NativeCall.int32Argument operation instruction.Arguments.[pathIndex + 2]

        let opened =
            try
                UnixNamespace.openat (state.Kernel.Caller ctx.Thread) dirfd path openFlags mode state.Kernel.System
            with :? UnmodelledException as e ->
                KernelRefusal.failAdvising operation (darwinRowAdvice state.Kernel.UnixPlatform) e

        match opened with
        | OpenOutcome.WouldBlock condition, _ ->
            failwith
                $"%s{operation}: thread %O{ctx.Thread}'s open would sleep until %A{condition}, and PawPrint does not yet park a thread in an open."
        | OpenOutcome.Answered (DescriptorAnswer.Failed error), system ->
            withErrno ctx error system state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.NativeInt (NativeIntSource.Verbatim -1L)) ctx.Thread
            |> NativeHandlerResult.completed
        | OpenOutcome.Answered (DescriptorAnswer.Returned fd), system ->

        withAnswered system state
        |> IlMachineState.pushToEvalStack' (EvalStackValue.NativeInt (NativeIntSource.Verbatim (int64 fd))) ctx.Thread
        |> NativeHandlerResult.completed

    let private openNative (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `intptr_t SystemNative_Open(const char* path, int32_t flags, int32_t mode)`
        // (pal_io.c:319). CoreLib declares the flags as its
        // `Interop.Sys.OpenFlags` enum.
        | [ ConcretePointer _
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcreteIntPtr state.TypeSystem.ConcreteTypes) ->
            openFrom ctx "SystemNative_Open" None 0
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "nint (byte* path, int flags, int mode), where flags may be an enum over int"

    let private mkDir (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_MkDir(const char* path, int32_t mode)`
        // (pal_io.c:696), an EINTR-retrying `mkdir(2)` and nothing else, which
        // is `mkdirat(2)` from `AT_FDCWD` (on Linux, glibc's `mkdir` is that
        // very syscall). CoreLib declares the mode as `int`, and
        // a guest may declare it as `UnixFileMode`. Unlike `open`'s flags it is a
        // *raw* mode rather than a PAL value -- the C passes it straight to
        // `mkdir`.
        | [ ConcretePointer _ ; NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "SystemNative_MkDir"
            // Read before the path, and harmlessly so: it is an immediate rather
            // than a pointer, so decoding it dereferences nothing and cannot
            // pre-empt the EFAULT a bad path earns.
            let mode = NativeCall.int32Argument operation instruction.Arguments.[1]

            pathSyscall
                ctx
                operation
                ""
                0
                (fun path system ->
                    let atFdCwd =
                        AtDirectory.atFdCwd (SimulatedUnixPlatform.flavour (UnixSystem.platform system))

                    UnixNamespace.mkdirat (state.Kernel.Caller ctx.Thread) atFdCwd path mode system
                )
                state
        | _ -> NativeCall.refuseDeclaration ctx "int (byte* path, int mode), where mode may be an enum over int"

    let private mkFifo (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_MkFifo(const char* pathName, uint32_t mode)`
        // (pal_io.c): an EINTR-retrying `mkfifo(3)`, given the mode raw.
        // CoreLib never calls it; `System.Formats.Tar` does.
        | [ ConcretePointer _ ; NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.UInt32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "SystemNative_MkFifo"
            let mode = NativeCall.uint32Argument operation instruction.Arguments.[1] |> int
            let fifo = 0o010000

            let nodeMode =
                match SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform with
                // glibc makes a FIFO by `mknod` of `mode | S_IFIFO`, so another
                // type's bits in `mode` reach the kernel. Measured on Linux
                // 6.18.5 with glibc 2.41: EINVAL for each, before the path.
                | SimulatedUnixFlavour.Linux -> mode ||| fifo
                // A system call of its own, which looks only at the permission
                // bits. Measured on Darwin 27.3.
                | SimulatedUnixFlavour.Darwin -> (mode &&& 0o7777) ||| fifo

            pathSyscall
                ctx
                operation
                ""
                0
                (fun path system -> UnixNamespace.mknod (state.Kernel.Caller ctx.Thread) path nodeMode 0u system)
                state
        | _ -> NativeCall.refuseDeclaration ctx "int (byte* path, uint mode), where mode may be an enum over uint"

    let private mkNod (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_MkNod(const char* pathName, uint32_t mode,
        // uint32_t major, uint32_t minor)` (pal_io.c): an EINTR-retrying
        // `mknod(2)` of the mode raw and `makedev(major, minor)`. CoreLib never
        // calls it; `System.Formats.Tar` does.
        | [ ConcretePointer _
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.UInt32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "SystemNative_MkNod"
            let mode = NativeCall.uint32Argument operation instruction.Arguments.[1] |> int

            let device =
                DeviceNumber (
                    NativeCall.uint32Argument operation instruction.Arguments.[2],
                    NativeCall.uint32Argument operation instruction.Arguments.[3]
                )
                |> SimulatedUnixPlatform.makedev state.Kernel.UnixPlatform

            let beyondSyscall =
                match SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform with
                // Linux's system call takes 32 bits of a 64-bit `dev_t`, and
                // glibc refuses a number that needs more. Measured with glibc
                // 2.41: EINVAL ahead of the path and of the mode's type.
                | SimulatedUnixFlavour.Linux -> uint64<int64> device > uint64<uint32> UInt32.MaxValue
                | SimulatedUnixFlavour.Darwin -> false

            if beyondSyscall then
                withErrnoOnly ctx UnixError.EINVAL state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim -1)) ctx.Thread
                |> NativeHandlerResult.completed
            else

            // As for `SystemNative_MkFifo`, the path is read before the kernel has looked at the
            // type, so a pointer that PawPrint cannot read a string from is refused even where a
            // real kernel would answer for the type alone.
            pathSyscall
                ctx
                operation
                ""
                0
                (fun path system ->
                    UnixNamespace.mknod (state.Kernel.Caller ctx.Thread) path mode (uint32<int64> device) system
                )
                state
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "int (byte* path, uint mode, uint major, uint minor), where mode may be an enum over uint"

    /// The bytes of the template `SystemNative_MkdTemp` or `SystemNative_MksTemps` was given, and
    /// the storage they are in. The C library reads and writes it itself, so a pointer that names no
    /// storage is refused as a fault rather than answered EFAULT.
    let private tempTemplateArgument
        (ctx : NativeCallContext)
        (operation : string)
        (state : IlMachineState)
        : ManagedPointerSource * ImmutableArray<byte>
        =
        let storage =
            bufferPointerArgument operation "pathTemplate" ctx.Instruction.Arguments.[0]
            |> requireUnscreenedStorage operation "pathTemplate"

        storage,
        NativeCall.readNullTerminatedBytes operation ctx.BaseClassTypes state storage
        |> ImmutableArray.CreateRange

    /// Store what a `TempName` call left in the caller's template and in errno.
    let private storeTempName
        (ctx : NativeCallContext)
        (operation : string)
        (template : ManagedPointerSource)
        (answer : TempNameAnswer<'made>)
        (kernel : EmulatedKernel)
        (state : IlMachineState)
        : IlMachineState
        =
        let state = state.MapKernel (fun _ -> kernel)

        let state =
            if answer.Written.IsEmpty then
                state
            else
                writeBytesThrough
                    ctx
                    operation
                    (bufferFieldAt ctx operation template answer.WrittenAt state)
                    answer.Written
                    state

        match answer.Ending with
        | TempNameEnding.Made (_, None) -> state
        | TempNameEnding.Made (_, Some error)
        | TempNameEnding.Failed error -> withErrnoOnly ctx error state

    let private mkdTemp (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let signature = ctx.Instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `char* SystemNative_MkdTemp(char* pathTemplate)` (pal_io.c): `mkdtemp(3)`, retried on an
        // EINTR which `mkdir` never answers. It returns the template on success.
        | [ ConcretePointer _ ], MethodReturnType.Returns (ConcretePointer _) ->
            let operation = "SystemNative_MkdTemp"
            let template, bytes = tempTemplateArgument ctx operation state

            let answer, kernel =
                TempName.mkdtemp operation (darwinRowAdvice state.Kernel.UnixPlatform) ctx.Thread bytes state.Kernel

            let returned =
                match answer.Ending with
                | TempNameEnding.Made ((), _) -> template
                | TempNameEnding.Failed _ -> ManagedPointerSource.Null

            storeTempName ctx operation template answer kernel state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.ManagedPointer returned) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "byte* (byte* pathTemplate)"

    let private mksTemps (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `intptr_t SystemNative_MksTemps(char* pathTemplate, int32_t suffixLength)` (pal_io.c):
        // `mkstemps(3)`, retried on an EINTR which an exclusive create never answers.
        | [ ConcretePointer _ ; ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcreteIntPtr state.TypeSystem.ConcreteTypes) ->
            let operation = "SystemNative_MksTemps"
            let suffixLength = NativeCall.int32Argument operation instruction.Arguments.[1]

            if suffixLength < 0 then
                // Both libraries answer this before they read the template, which may be null.
                withErrnoOnly ctx UnixError.EINVAL state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.NativeInt (NativeIntSource.Verbatim -1L)) ctx.Thread
                |> NativeHandlerResult.completed
            else

            let template, bytes = tempTemplateArgument ctx operation state

            let answer, kernel =
                TempName.mkstemps
                    operation
                    (darwinRowAdvice state.Kernel.UnixPlatform)
                    ctx.Thread
                    bytes
                    suffixLength
                    state.Kernel

            let returned =
                match answer.Ending with
                | TempNameEnding.Made (fd, _) -> int64 fd
                | TempNameEnding.Failed _ -> -1L

            storeTempName ctx operation template answer kernel state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.NativeInt (NativeIntSource.Verbatim returned)) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "nint (byte* pathTemplate, int suffixLength)"

    let private unlink (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_Unlink(const char* path)` (pal_io.c:368), an
        // EINTR-retrying `unlink(2)` and nothing else, which is `unlinkat(2)`
        // from `AT_FDCWD` with no flags (on Linux, glibc's `unlink` is that
        // very syscall). CoreLib declares it as `int Unlink(string)` under
        // UTF-8 marshalling, so the argument that arrives here is the same
        // NUL-terminated byte pointer `SystemNative_MkDir` takes.
        | [ ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            pathSyscall
                ctx
                "SystemNative_Unlink"
                (darwinRowAdvice state.Kernel.UnixPlatform)
                0
                (fun path system ->
                    let atFdCwd =
                        AtDirectory.atFdCwd (SimulatedUnixPlatform.flavour (UnixSystem.platform system))

                    UnixNamespace.unlinkat (state.Kernel.Caller ctx.Thread) atFdCwd path 0 system
                )
                state
        | _ -> NativeCall.refuseDeclaration ctx "int (byte*)"

    let private chDir (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_ChDir(const char* path)` (pal_io.c): `chdir(2)`
        // and nothing else. CoreLib declares it as `int ChDir(string)` under
        // UTF-8 marshalling, so what arrives is the same NUL-terminated byte
        // pointer `SystemNative_MkDir` takes.
        | [ ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            pathSyscall
                ctx
                "SystemNative_ChDir"
                ""
                0
                (fun path system -> UnixPathResolution.chdir (state.Kernel.Caller ctx.Thread) path system)
                state
        | _ -> NativeCall.refuseDeclaration ctx "int (byte*)"

    let private rmDir (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_RmDir(const char* path)` (pal_io.c): an
        // EINTR-retrying `rmdir(2)` and nothing else, which is `unlinkat(2)`
        // from `AT_FDCWD` with `AT_REMOVEDIR`, taking a UTF-8 path exactly as
        // `SystemNative_Unlink` does.
        | [ ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            pathSyscall
                ctx
                "SystemNative_RmDir"
                (darwinRowAdvice state.Kernel.UnixPlatform)
                0
                (fun path system ->
                    let flavour = SimulatedUnixPlatform.flavour (UnixSystem.platform system)

                    UnixNamespace.unlinkat
                        (state.Kernel.Caller ctx.Thread)
                        (AtDirectory.atFdCwd flavour)
                        path
                        (UnlinkAtRules.atRemoveDir flavour)
                        system
                )
                state
        | _ -> NativeCall.refuseDeclaration ctx "int (byte*)"

    let private chMod (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_ChMod(const char* path, int32_t mode)`
        // (pal_io.c): an EINTR-retrying `chmod(2)` and nothing else, which is
        // `fchmodat` from the flavour's `AT_FDCWD` with no flags. The mode is
        // raw, cast to `mode_t`: 16 bits on Darwin and 32 on Linux, which makes
        // no difference, since both kernels read only the low twelve. CoreLib
        // reaches it from `File.SetUnixFileMode`, `FileSystemInfo.UnixFileMode`'s
        // setter and `File.SetAttributes`, each given a path.
        | [ ConcretePointer _ ; ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "SystemNative_ChMod"
            // Read before the path, harmlessly, as `SystemNative_MkDir`'s is.
            let mode = NativeCall.int32Argument operation instruction.Arguments.[1]

            let atFdCwd =
                AtDirectory.atFdCwd (SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform)

            pathSyscall
                ctx
                operation
                (privilegedDarwinAdvice state.Kernel)
                0
                (fun path system ->
                    UnixPathResolution.fchmodat (state.Kernel.Caller ctx.Thread) atFdCwd path mode 0 system
                )
                state
        | _ -> NativeCall.refuseDeclaration ctx "int (byte*, int)"

    let private uTimensat (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_UTimensat(const char* path, TimeSpec* times)`
        // (pal_time.c): an EINTR-retrying `utimensat(2)` from `AT_FDCWD`, which
        // sets a symbolic link's own times. CoreLib reaches it from
        // `File.SetLastWriteTime`, `File.SetLastAccessTime` and their siblings,
        // each given a path.
        | [ ConcretePointer _ ; ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "SystemNative_UTimensat"
            let times = fileTimesArgument ctx operation instruction.Arguments.[1] state
            let flavour = SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform

            // `pathSyscall` reads the path before the kernel is asked, so a
            // path PawPrint cannot read (the address of a runtime structure) is
            // refused even with both times omitted, where Linux would succeed
            // without reading it.
            pathSyscall
                ctx
                operation
                ""
                0
                (fun path system ->
                    let path =
                        match bufferPointerArgument operation "path" instruction.Arguments.[0], flavour with
                        | BufferPointer.RawAddress 0UL, SimulatedUnixFlavour.Linux ->
                            // glibc screened a null path itself, answering
                            // EINVAL, until 2.41, which passes it to the kernel.
                            failwith
                                $"%s{operation}: `path` is null, which glibc 2.40 answers EINVAL for and glibc 2.41 passes to the kernel, so there is no one answer. Pass a path."
                        | BufferPointer.RawAddress 0UL, SimulatedUnixFlavour.Darwin -> NullablePathArgument.Null
                        | BufferPointer.RawAddress _, _
                        | BufferPointer.Storage _, _
                        | BufferPointer.Symbolic _, _
                        | BufferPointer.Unstatable _, _ -> NullablePathArgument.NotNull path

                    UnixPathResolution.utimensat
                        (state.Kernel.Caller ctx.Thread)
                        (AtDirectory.atFdCwd flavour)
                        path
                        times
                        (FileTimesPal.utimensatFlags flavour)
                        system
                )
                state
        | _ -> NativeCall.refuseDeclaration ctx "int (byte*, TimeSpec*)"

    let private access (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_Access(const char* path, int32_t mode)`
        // (pal_io.c): `access(2)` and nothing else. The shim's `AccessMode`
        // numbering is `<unistd.h>`'s, which it static-asserts, so the mode
        // arrives raw and the kernel screens it per flavour, before the path
        // is read: Linux rejects a bad mode before it copies the path in, so
        // a bad mode with an unreadable path is EINVAL there, and EFAULT on
        // Darwin. CoreLib reaches it from
        // `Environment.GetFolderPath`, which asks R_OK of the folder it is
        // about to return unless told not to verify it, and from reading the
        // XDG `user-dirs.dirs` file. `access(2)` checks with the real IDs where
        // every other call uses the effective ones. The process starts with the
        // two the same (`KernelConfig.UserId` and `GroupId` become real,
        // effective and saved alike), and `SystemNative_SetEUid` changes only
        // the effective user.
        // CoreLib declares the mode as its `Interop.Sys.AccessMode` enum.
        | [ ConcretePointer _ ; NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "SystemNative_Access"
            let mode = NativeCall.int32Argument operation instruction.Arguments.[1]

            match accessAnswer ctx operation instruction.Arguments.[0] mode state with
            | SyscallAnswer.Failed error ->
                withErrnoOnly ctx error state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim -1)) ctx.Thread
                |> NativeHandlerResult.completed
            | SyscallAnswer.Completed _ ->
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim 0)) ctx.Thread
                |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (byte* path, int mode), where mode may be an enum over int"

    let private forkAndExecProcess (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // .NET 10's `int32_t SystemNative_ForkAndExecProcess(const char* filename,
        // char* const argv[], char* const envp[], const char* cwd,
        // int32_t redirectStdin, int32_t redirectStdout, int32_t redirectStderr,
        // int32_t setCredentials, uint32_t userId, uint32_t groupId,
        // uint32_t* groups, int32_t groupsLength, int32_t* childPid,
        // int32_t* stdinFd, int32_t* stdoutFd, int32_t* stderrFd)` (pal_process.c).
        // Before it makes a pipe or forks, the shim asks `access(filename, X_OK)`,
        // and if that fails it stores -1 through each of the four out-pointers and
        // returns -1 with access's errno. `Process.Start` reaches it with a rooted
        // `FileName` unresolved, so a path naming nothing executable fails here.
        // Past that check the shim forks a child to `execve` the file, which
        // PawPrint does not model. (.NET 11's shim takes a different argument
        // list and has no such check: its child reports a failed `execve`.)
        | [ ConcretePointer _
            ConcretePointer _
            ConcretePointer _
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt32
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePointer _
            ConcretePointer _
            ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "SystemNative_ForkAndExecProcess"

            // The shim asserts each of these is 0 or 1.
            for index, name in
                [
                    4, "redirectStdin"
                    5, "redirectStdout"
                    6, "redirectStderr"
                    7, "setCredentials"
                ] do
                match NativeCall.int32Argument operation instruction.Arguments.[index] with
                | 0
                | 1 -> ()
                | other ->
                    failwith
                        $"%s{operation}: `%s{name}` is %d{other}, where the shim asserts 0 or 1. CoreLib passes only those; a hand-rolled P/Invoke passed this."

            // The shim asserts every out-pointer is non-null, and stores through
            // each of them on every path.
            let outCell (index : int) (name : string) : ManagedPointerSource =
                match bufferPointerArgument operation name instruction.Arguments.[index] with
                | BufferPointer.RawAddress 0UL ->
                    failwith
                        $"%s{operation}: `%s{name}` is null, where the shim asserts it is not. CoreLib passes the address of a local; a hand-rolled P/Invoke passed null."
                | pointer -> requireStorage operation name pointer

            let childPid = outCell 12 "childPid"
            let stdinFd = outCell 13 "stdinFd"
            let stdoutFd = outCell 14 "stdoutFd"
            let stderrFd = outCell 15 "stderrFd"

            // `<unistd.h>`'s X_OK, on both flavours.
            let executeOk = 1

            match accessAnswer ctx operation instruction.Arguments.[0] executeOk state with
            | SyscallAnswer.Completed _ ->
                failwith
                    $"%s{operation}: access(filename, X_OK) succeeded, so the shim would go on to make its pipes and fork a child to execve the file. PawPrint does not model child processes."
            | SyscallAnswer.Failed error ->
                let minusOne = Array.zeroCreate<byte> 4
                BinaryPrimitives.WriteInt32LittleEndian (Span<byte> minusOne, -1)
                let minusOne = ImmutableArray.CreateRange minusOne

                // In the shim's order: the three descriptors, then the pid.
                [ stdinFd ; stdoutFd ; stderrFd ; childPid ]
                |> List.fold (fun state cell -> writeBytesThrough ctx operation cell minusOne state) state
                |> withErrnoOnly ctx error
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim -1)) ctx.Thread
                |> NativeHandlerResult.completed
        | [ ConcretePointer _
            ConcretePointer _
            ConcretePointer _
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt32
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            failwith
                "SystemNative_ForkAndExecProcess: .NET 11's System.Diagnostics.Process declares it as int (byte*, byte**, byte**, byte*, int, uint, uint, uint*, int, int*, int, int, int, int*, int, int, int, int), which PawPrint does not implement; it implements only .NET 10's declaration"
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "int (byte*, byte**, byte**, byte*, int, int, int, int, uint, uint, uint*, int, int*, int*, int*, int*)"

    let private rename (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_Rename(const char* oldPath, const char* newPath)`
        // (pal_io.c): `rename(2)` and nothing else -- not even an EINTR retry,
        // which `rename` cannot return. CoreLib declares both a UTF-8 `string`
        // overload and a `ref byte` one; the `ReadOnlySpan<char>` wrapper every
        // BCL caller reaches goes through the latter, so what arrives here is a
        // pair of NUL-terminated byte pointers.
        | [ ConcretePointer _ ; ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            renameSyscall ctx state
        | _ -> NativeCall.refuseDeclaration ctx "int (byte*, byte*)"

    let private link (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_Link(const char* source, const char*
        // linkTarget)` (pal_io.c): an EINTR-retrying `link(2)` and nothing
        // else. CoreLib declares it as `int Link(string, string)` under UTF-8
        // marshalling, so what arrives is a pair of NUL-terminated byte
        // pointers, the existing name first.
        | [ ConcretePointer _ ; ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            linkSyscall ctx state
        | _ -> NativeCall.refuseDeclaration ctx "int (byte*, byte*)"

    let private symLink (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_SymLink(const char* target, const char*
        // linkPath)` (pal_io.c): an EINTR-retrying `symlink(2)` and nothing
        // else. CoreLib declares it as `int SymLink(string, string)` under
        // UTF-8 marshalling, so what arrives is a pair of NUL-terminated byte
        // pointers, the target first.
        | [ ConcretePointer _ ; ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            symlinkSyscall ctx state
        | _ -> NativeCall.refuseDeclaration ctx "int (byte*, byte*)"

    let private openDir (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `DIR* SystemNative_OpenDir(const char* path)` (pal_io.c:532), an
        // EINTR-retrying `opendir(3)` and nothing else. NULL with errno set on
        // failure; the handle is opaque to the guest, which only passes it back
        // to `ReadDir` and `CloseDir`.
        | [ ConcretePointer _ ], MethodReturnType.Returns (ConcreteIntPtr state.TypeSystem.ConcreteTypes) ->
            let operation = "SystemNative_OpenDir"

            let fail (error : UnixError) (state : IlMachineState) : NativeHandlerResult =
                let numbering = SimulatedUnixPlatform.rawErrnoNumbering state.Kernel.UnixPlatform

                state.MapKernel (
                    EmulatedKernel.withLastSystemError ctx.Thread (UnixError.toRawErrnoUnder numbering error)
                )
                |> IlMachineState.pushToEvalStack' (EvalStackValue.NativeInt (NativeIntSource.Verbatim 0L)) ctx.Thread
                |> NativeHandlerResult.completed

            let path = pathArgumentBytes ctx operation "path" instruction.Arguments.[0] state

            match DirectoryStream.opendir ctx.Thread path state.Kernel with
            | DirectoryStreamOpen.Failed error, kernel -> fail error (state.WithKernel kernel)
            | DirectoryStreamOpen.Opened block, kernel ->
                let handle =
                    ManagedPointerSource.Byref
                        {
                            Root = ByrefRoot.NativeMemoryByte (block, 0)
                            Projections = []
                        }

                state.WithKernel kernel
                |> IlMachineState.pushToEvalStack'
                    (EvalStackValue.NativeInt (NativeIntSource.ofManagedPointer handle))
                    ctx.Thread
                |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "nint (byte*)"

    let private readDir (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_ReadDir(DIR* dir, DirectoryEntry* outputEntry)`
        // (pal_io.c:506): 0 when an entry was retrieved, **-1 at end of stream**,
        // and a **raw** errno otherwise — this entry point does not use
        // `SetLastError`, and `FileSystemEnumerator.FindNextEntry` feeds the
        // return value straight to `new Interop.ErrorInfo(result)`, which
        // converts it with `ConvertErrorPlatformToPal`. The one failure is a
        // read through a descriptor the guest closed or replaced behind the
        // stream's back; a `DIR*` this kernel never issued is undefined
        // behaviour on a real libc rather than an errno, so
        // `EmulatedKernel.directoryStreamFd` refuses instead of inventing EBADF.
        //
        // The output parameter is matched loosely, as `SystemNative_Stat`'s is
        // and for the same reason: `Interop.Sys.DirectoryEntry` is internal to
        // CoreLib, so a guest exercising this handler declares its own
        // layout-identical struct. The pointee handle is bound because the
        // field offsets are derived from it.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ; ConcretePointer directoryEntryHandle ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "SystemNative_ReadDir"

            let block =
                directoryStreamBlock
                    operation
                    (NativeCall.managedPointerOfPointerArgument operation "dir" instruction.Arguments.[0])

            let output =
                NativeCall.managedPointerOfPointerArgument operation "outputEntry" instruction.Arguments.[1]

            let fd = EmulatedKernel.directoryStreamFd block state.Kernel

            // `errno = 0` before the `readdir`, which the C does itself
            // (pal_io.c:511) so that it can tell "end of stream" from "failed"
            // by reading errno back afterwards.
            //
            // Guest-observable, and *not* the same thing as the `SetLastError`
            // stub PawPrint does not model: this import declares no
            // `SetLastError`, so on real .NET nothing saves or restores errno
            // around the call and `Marshal.GetLastSystemError` reads what the C
            // left — zero. Without this, a guest that failed a syscall and then
            // enumerated a directory would still see the old errno.
            let state = state.MapKernel (EmulatedKernel.withLastSystemError ctx.Thread 0)

            let answer, system =
                try
                    UnixNamespace.readDirectoryEntry (state.Kernel.Caller ctx.Thread) fd state.Kernel.System
                with :? UnmodelledException as e ->
                    KernelRefusal.failAdvising
                        $"%s{operation}: the DIR* reads through fd %d{fd}"
                        "No CoreLib caller can reach this: nothing in it asks for a directory stream's descriptor."
                        e

            match answer with
            // glibc's `readdir` turns the ENOENT a removed directory answers into
            // end-of-stream.
            | ReadDirectoryAnswer.EndOfDirectory
            | ReadDirectoryAnswer.Failed UnixError.ENOENT ->
                // "0 returned with null result -> end-of-stream". The C
                // `memset`s the output struct first, with the comment "managed
                // out param must be initialized", so the guest sees a null
                // `Name` rather than the previous entry's.
                writeDirectoryEntry
                    ctx
                    operation
                    directoryEntryHandle
                    output
                    ManagedPointerSource.Null
                    0
                    0
                    (withAnswered system state)
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim -1)) ctx.Thread
                |> NativeHandlerResult.completed
            | ReadDirectoryAnswer.Failed error ->
                // "kernel set errno -> failure": the same zeroed entry, and the
                // raw errno as the return value. Reachable only by a guest that
                // closed or replaced the stream's descriptor behind its back.
                // `readdir` left the errno behind, and nothing restores it.
                let numbering = SimulatedUnixPlatform.rawErrnoNumbering state.Kernel.UnixPlatform
                let raw = UnixError.toRawErrnoUnder numbering error

                (withAnswered system state).MapKernel (EmulatedKernel.withLastSystemError ctx.Thread raw)
                |> writeDirectoryEntry ctx operation directoryEntryHandle output ManagedPointerSource.Null 0 0
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim raw)) ctx.Thread
                |> NativeHandlerResult.completed
            | ReadDirectoryAnswer.Entry record ->

            let nameBytes =
                (PathComponent.toByteString record.Name |> UnixByteString.toBytes).AsSpan().ToArray ()

            let kind = record.Kind

            if nameBytes.Length + 1 > DirectoryStream.nameBufferBytes then
                // No name either kernel can store reaches this: Linux bounds a
                // component at 255 bytes and Darwin at 765, and a seed is held
                // to the same `NAME_MAX` as a binding is. So this is an
                // assertion that nothing has put a longer name in the graph.
                //
                // The buffer's size is the ABI's rather than the kernel's, which
                // is why this check is here and not in `UnixNamespace.readDirectoryEntry`.
                failwith
                    $"%s{operation}: an entry of %d{nameBytes.Length} bytes does not fit the %d{DirectoryStream.nameBufferBytes}-byte `d_name` buffer. No name either modelled kernel can store is this long, so this filesystem was seeded with one that could not exist."

            let nameLength =
                match DirectoryEntryPal.directoryEntryNameLength state.Kernel.UnixPlatform with
                | DirectoryEntryNameLength.Reported -> nameBytes.Length
                | DirectoryEntryNameLength.WalkToTerminator -> -1

            let inodeType = DirectoryEntryPal.nodeType kind

            // The name, then its terminator. The block was zero-filled at
            // allocation, so the terminator is already there for a first entry —
            // written explicitly all the same, because a *shorter* name after a
            // longer one would otherwise read back with the tail of its
            // predecessor.
            let terminated = Array.zeroCreate<byte> (nameBytes.Length + 1)
            Array.blit nameBytes 0 terminated 0 nameBytes.Length

            let state =
                (withAnswered system state)
                    .MapKernel (fun kernel ->
                        { kernel with
                            NativeMemoryPool = NativeMemoryPool.writeBytes block 0 terminated kernel.NativeMemoryPool
                        }
                    )

            writeDirectoryEntry
                ctx
                operation
                directoryEntryHandle
                output
                (ManagedPointerSource.Byref
                    {
                        Root = ByrefRoot.NativeMemoryByte (block, 0)
                        Projections = []
                    })
                nameLength
                inodeType
                state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim 0)) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, DirectoryEntry*)"

    let private closeDir (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_CloseDir(DIR* dir)` (pal_io.c:542), which is
        // `closedir(3)` with EINTR folded into success.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "SystemNative_CloseDir"

            let block =
                directoryStreamBlock
                    operation
                    (NativeCall.managedPointerOfPointerArgument operation "dir" instruction.Arguments.[0])

            let state, result =
                match DirectoryStream.closedir ctx.Thread block state.Kernel with
                | Ok (), kernel -> state.WithKernel kernel, 0
                | Error error, kernel -> withErrno ctx error kernel.System (state.WithKernel kernel), -1

            state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim result)) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (nint)"

    let private getFileSystemType (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt32) ->
            // `uint32_t SystemNative_GetFileSystemType(intptr_t fd)`
            // (pal_io.c:1700): `fstatfs(2)` behind an EINTR retry. **Every
            // failure is reported as 0**, not -1, which is why the answer table
            // below is a success-or-failure rather than a bare number.
            //
            // Reached from `SafeFileHandle.CanLockTheFile`, and only there:
            // a `LOCK_SH` taken under write access is refused on NFS, CIFS and
            // SMB, where `flock` is unsafe. That is the combination
            // `File.WriteAllBytes` asks for (`FileMode.Create`,
            // `FileAccess.Write`, `FileShare.Read`), so this native is what
            // stands between a guest and the BCL's commonest write API.
            // `File.Create` never arrives here: it is `FileShare.None`, and
            // `CanLockTheFile` answers `LOCK_EX` without consulting anything.
            // So `KernelConfig.Mount = Some EmulatedMount.Nfs` is the one
            // configuration under which a `FileShare.Read` handle opened for
            // writing takes no `flock` at all.
            let operation = "SystemNative_GetFileSystemType"
            let fd = fdArgument operation instruction.Arguments.[0]

            // The library answers the whole of `fstatfs(2)`; the shim reads
            // only the fields naming the filesystem's type, which the library
            // always states. Deliberately no per-descriptor arms here: a
            // mutation swapping two rows would have somewhere to hide if the
            // classification were re-done in the handler.
            match
                UnixPathResolution.fstatfs
                    (state.Kernel.Caller ctx.Thread)
                    fd
                    (UserBuffer.Mapped KernelAddress.ByValue)
                    state.Kernel.System
            with
            | FileSystemStatisticsAnswer.Reported statistics ->
                // errno untouched on success, as `fstatfs` leaves it.
                let answer = FileSystemTypePal.ofFields (FileSystemStatistics.typeFields statistics)

                state
                |> IlMachineState.pushToEvalStack (NativeCall.cliUInt32 answer) ctx.Thread
                |> NativeHandlerResult.completed
            | FileSystemStatisticsAnswer.Failed error ->
                // CoreLib never reads this errno — its `LibraryImport` declares
                // no `SetLastError`, so `TryGetFileSystemType` sees only the 0.
                // A hand-rolled guest that does declare it would see the errno
                // on a real host, though, so recording it is what keeps the two
                // agreeing.
                withErrnoOnly ctx error state
                |> IlMachineState.pushToEvalStack (NativeCall.cliUInt32 0u) ctx.Thread
                |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "uint (nint)"

    /// Stops a call that .NET 10's library does not export.
    let private requireNet11Export (ctx : NativeCallContext) (operation : string) : unit =
        match EmulatedRuntime.ofCoreLib ctx.BaseClassTypes.Corelib with
        | EmulatedRuntime.Net11 -> ()
        | EmulatedRuntime.Net10 ->
            failwith
                $"%s{operation}: .NET 10's libSystem.Native exports no such function, so a real process's P/Invoke of it throws EntryPointNotFoundException; PawPrint does not raise that"

    // The three `*At` shims are in .NET 11.0.0's shipped library but not in the
    // source at the public v11.0.0 tag. Their C is at v11.0.1, whose pal_io.c
    // the shipped machine code matches.

    let private openAt (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `intptr_t SystemNative_OpenAt(intptr_t dirfd, const char* path,
        // int32_t flags, int32_t mode)`: `SystemNative_Open` from `dirfd`.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcreteIntPtr state.TypeSystem.ConcreteTypes) ->
            let operation = "SystemNative_OpenAt"
            requireNet11Export ctx operation
            openFrom ctx operation (Some 0) 1
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "nint (nint dirfd, byte* path, int flags, int mode), where flags may be an enum over int"

    let private mkDirAt (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_MkDirAt(intptr_t dirfd, const char* path,
        // int32_t mode)`: an EINTR-retrying `mkdirat(2)`, given the mode raw.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "SystemNative_MkDirAt"
            requireNet11Export ctx operation
            let dirfd = fdArgument operation instruction.Arguments.[0]
            let mode = NativeCall.int32Argument operation instruction.Arguments.[2]

            pathSyscall
                ctx
                operation
                ""
                1
                (fun path system -> UnixNamespace.mkdirat (state.Kernel.Caller ctx.Thread) dirfd path mode system)
                state
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "int (nint dirfd, byte* path, int mode), where mode may be an enum over int"

    let private unlinkAt (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_UnlinkAt(intptr_t dirfd, const char* path,
        // int32_t flags)`: `unlinkat(2)`, given the platform's `AT_REMOVEDIR`
        // for PAL_AT_REMOVEDIR (1), and EINVAL without the syscall for any word
        // but that and 0. CoreLib declares the flags as its
        // `Interop.Sys.UnlinkAtFlags` enum.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "SystemNative_UnlinkAt"
            requireNet11Export ctx operation
            let platform = state.Kernel.UnixPlatform

            match UnlinkAtFlagsPal.decode platform (NativeCall.int32Argument operation instruction.Arguments.[2]) with
            | None ->
                withErrno ctx UnixError.EINVAL state.Kernel.System state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim -1)) ctx.Thread
                |> NativeHandlerResult.completed
            | Some flags ->

            let dirfd = fdArgument operation instruction.Arguments.[0]

            pathSyscall
                ctx
                operation
                (darwinRowAdvice platform)
                1
                (fun path system -> UnixNamespace.unlinkat (state.Kernel.Caller ctx.Thread) dirfd path flags system)
                state
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "int (nint dirfd, byte* path, int flags), where flags may be an enum over int"

    let private fileSystemSupportsLocking (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `uint32_t SystemNative_FileSystemSupportsLocking(intptr_t fd, int32_t
        // lockOperation, int32_t accessWrite)` (.NET 11's pal_io.c:1720), which
        // .NET 11's `SafeFileHandle.CanLockTheFile` asks where .NET 10's asked
        // `SystemNative_GetFileSystemType` above and decided in managed code.
        // CoreLib declares the lock operation as its `Interop.Sys.LockOperations`
        // enum. Its `LibraryImport` reads the answer as an `int` `bool`, where a
        // guest transcribing the C declares `uint`; the evaluation stack holds
        // either as the same `int32`.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 | ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt32) ->
            let operation = "SystemNative_FileSystemSupportsLocking"

            requireNet11Export ctx operation

            let fd = fdArgument operation instruction.Arguments.[0]
            let lockOperation = NativeCall.int32Argument operation instruction.Arguments.[1]
            let accessWrite = NativeCall.int32Argument operation instruction.Arguments.[2]

            let push (answer : int32) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim answer)) ctx.Thread
                |> NativeHandlerResult.completed

            if not (FileLockingPal.asksFileSystem lockOperation accessWrite) then
                push 1 state
            else
                // `fstatfs(2)` behind an EINTR retry, and every failure answers
                // 0, as `SystemNative_GetFileSystemType`'s does.
                match
                    UnixPathResolution.fstatfs
                        (state.Kernel.Caller ctx.Thread)
                        fd
                        (UserBuffer.Mapped KernelAddress.ByValue)
                        state.Kernel.System
                with
                | FileSystemStatisticsAnswer.Reported statistics ->
                    let supported =
                        FileLockingPal.supportsLockingOn (FileSystemStatistics.typeFields statistics)

                    push (if supported then 1 else 0) state
                | FileSystemStatisticsAnswer.Failed error ->
                    // Unread by CoreLib, which declares no `SetLastError`;
                    // recorded for a guest that reads errno itself.
                    push 0 (withErrnoOnly ctx error state)
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "int or uint (nint fd, int lockOperation, int accessWrite), where lockOperation may be an enum over int"

    let private copyFileNative (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int64 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // CoreLib's `FileSystem.CopyFile` reaches it with the source opened
            // read-only and the destination created (or opened, locked and
            // truncated) for writing, and the source's length as fstat gave it.
            copyFile ctx state
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, nint, long)"

    let private fTruncate (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int64 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // `int32_t SystemNative_FTruncate(intptr_t fd, int64_t length)`
            // (pal_io.c:1094): `ftruncate(2)` verbatim behind an EINTR retry, with
            // no validation of its own, so the order the library applies is the
            // kernel's.
            //
            // This is how the BCL's commonest creation APIs truncate: with file
            // locking enabled `FileMode.Create` and `FileMode.Truncate` emit no
            // `O_TRUNC` at all and call this from `SafeFileHandle.Init`
            // (SafeFileHandle.Unix.cs:416) *after* the open has succeeded.
            // `FileStream.SetLength` reaches it through
            // `RandomAccess.SetFileLength`.
            let operation = "SystemNative_FTruncate"
            let fd = fdArgument operation instruction.Arguments.[0]
            let length = NativeCall.int64Argument operation instruction.Arguments.[1]

            let truncated =
                try
                    UnixDescriptor.ftruncate (state.Kernel.Caller ctx.Thread) fd length state.Kernel.System
                with :? UnmodelledException as e ->
                    KernelRefusal.failAdvising $"%s{operation}: fd %d{fd}" (darwinRowAdvice state.Kernel.UnixPlatform) e

            match truncated with
            | SyscallAnswer.Failed error, system ->
                withErrno ctx error system state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim -1)) ctx.Thread
                |> NativeHandlerResult.completed
            | SyscallAnswer.Completed _, system ->
                withAnswered system state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim 0)) ctx.Thread
                |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, long)"

    let private fChMod (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // `int32_t SystemNative_FChMod(intptr_t fd, int32_t mode)`
            // (pal_io.c): an EINTR-retrying `fchmod(2)` and nothing else, the
            // mode raw as `SystemNative_ChMod`'s is. CoreLib reaches it from
            // `File.SetUnixFileMode` and `File.SetAttributes` given a
            // `SafeFileHandle`.
            let operation = "SystemNative_FChMod"
            let fd = fdArgument operation instruction.Arguments.[0]
            let mode = NativeCall.int32Argument operation instruction.Arguments.[1]

            let changed =
                try
                    UnixPathResolution.fchmod (state.Kernel.Caller ctx.Thread) fd mode state.Kernel.System
                with :? UnmodelledException as e ->
                    KernelRefusal.failAdvising
                        $"%s{operation}: fd %d{fd}"
                        (KernelRefusal.advising
                            [
                                privilegedDarwinAdvice state.Kernel
                                (match UnixSystem.descriptorTarget state.Kernel.ProcessId fd state.Kernel.System with
                                 | Some (OpenFileTarget.Pipe _)
                                 | Some (OpenFileTarget.Socket _) ->
                                     "The BCL reaches FChMod only through a SafeFileHandle, which a guest can wrap around a standard stream or a socket by hand; decide who owns them (issue #956) rather than guessing."
                                 | Some _
                                 | None -> "")
                            ])
                        e

            match changed with
            | SyscallAnswer.Failed error, system ->
                withErrno ctx error system state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim -1)) ctx.Thread
                |> NativeHandlerResult.completed
            | SyscallAnswer.Completed _, system ->
                withAnswered system state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim 0)) ctx.Thread
                |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, int)"

    let private fUTimens (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_FUTimens(intptr_t fd, TimeSpec* times)`
        // (pal_time.c): an EINTR-retrying `futimens(3)`. CoreLib reaches it from
        // `File.SetLastWriteTime` and `File.SetLastAccessTime` given a
        // `SafeFileHandle`.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ; ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "SystemNative_FUTimens"
            let fd = fdArgument operation instruction.Arguments.[0]

            let times = fileTimesArgument ctx operation instruction.Arguments.[1] state

            let changed =
                try
                    futimens (state.Kernel.Caller ctx.Thread) fd times state.Kernel.System
                with :? UnmodelledException as e ->
                    KernelRefusal.failAdvising $"%s{operation}: fd %d{fd}" "" e

            match changed with
            | SyscallAnswer.Failed error, system ->
                withErrno ctx error system state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim -1)) ctx.Thread
                |> NativeHandlerResult.completed
            | SyscallAnswer.Completed _, system ->
                withAnswered system state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim 0)) ctx.Thread
                |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, TimeSpec*)"

    let private posixFAdvise (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_PosixFAdvise(intptr_t fd, int64_t offset,
        // int64_t length, int32_t advice)` (pal_io.c:1114). CoreLib declares
        // the advice as its `Interop.Sys.FileAdvice` enum.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int64
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int64
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // Unlike its neighbours this one reports failure by *returning* the
            // raw errno and leaving errno alone — the managed declaration says
            // `SetLastError = false`, "explicitly called out in the man page" —
            // so there is no last-error store here, and success is 0 rather
            // than a -1 sentinel.
            //
            // Reached from `SafeFileHandle.Init` (SafeFileHandle.Unix.cs:412)
            // for a file opened `FileOptions.SequentialScan` or
            // `FileOptions.RandomAccess`. That caller passes the result to
            // `CheckFileCall(..., ignoreNotSupported: true)`, which inspects
            // only `result < 0` — so no answer here can throw there, this being
            // a hint.
            let operation = "SystemNative_PosixFAdvise"
            let numbering = SimulatedUnixPlatform.rawErrnoNumbering state.Kernel.UnixPlatform

            // Decoded in the order the C reaches them, which is why the
            // arguments are not read up front as the neighbouring handlers read
            // theirs. `#if HAVE_POSIX_ADVISE` encloses the whole body, and the
            // advice `switch` precedes `ToFileDescriptor(fd)` and the two casts
            // — so on a platform without the call, and for an advice value the
            // shim does not know, none of the other three arguments is looked
            // at. A guest that passes a descriptor this interpreter cannot
            // decode must still get those answers rather than an abort.
            let returned =
                if not (SimulatedUnixPlatform.providesPosixFadvise state.Kernel.UnixPlatform) then
                    // The `#else` arm: "Not supported on this platform. Caller
                    // can ignore this failure since it's just a hint."
                    UnixError.toRawErrnoUnder numbering UnixError.ENOTSUP
                else

                match FileAdvicePal.decode (NativeCall.int32Argument operation instruction.Arguments.[3]) with
                | None -> UnixError.toRawErrnoUnder numbering UnixError.EINVAL
                | Some advice ->

                let fd = fdArgument operation instruction.Arguments.[0]
                let offset = NativeCall.int64Argument operation instruction.Arguments.[1]
                let length = NativeCall.int64Argument operation instruction.Arguments.[2]

                let answer =
                    try
                        UnixDescriptor.posixFadvise
                            (state.Kernel.Caller ctx.Thread)
                            fd
                            offset
                            length
                            advice
                            state.Kernel.System
                    with :? PlatformNotSupportedException as e ->
                        KernelRefusal.fail
                            $"%s{operation}: the library refused posix_fadvise as not provided on %O{state.Kernel.UnixPlatform}, but this handler answered that platform's missing call itself (ENOTSUP) before asking. The two disagree about which platforms provide it; this is a bug in PawPrint"
                            e

                match answer with
                | FileAdviceAnswer.Completed -> 0
                | FileAdviceAnswer.Failed error -> UnixError.toRawErrnoUnder numbering error

            state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim returned)) ctx.Thread
            |> NativeHandlerResult.completed
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "int (nint fd, long offset, long length, int advice), where advice may be an enum over int"

    let private fStat (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ; ConcretePointer fileStatusHandle ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // `int32_t SystemNative_FStat(intptr_t fd, FileStatus* output)`
            // (pal_io.c). The same struct `Stat`/`LStat` fill in, from a
            // descriptor rather than a path — so it shares their encoder, and
            // the output parameter is matched loosely for the same reason
            // theirs is.
            let operation = "SystemNative_FStat"
            let fd = fdArgument operation instruction.Arguments.[0]

            let status =
                try
                    UnixPathResolution.fstat
                        (state.Kernel.Caller ctx.Thread)
                        fd
                        (UserBuffer.Mapped KernelAddress.ByValue)
                        state.Kernel.System
                with :? UnmodelledException as e ->
                    KernelRefusal.failAdvising $"%s{operation}: fd %d{fd}" (fstatAdvice fd state.Kernel) e

            match status with
            | FileStatusAnswer.Failed error ->
                withErrnoOnly ctx error state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim -1)) ctx.Thread
                |> NativeHandlerResult.completed
            | FileStatusAnswer.Reported status ->

            // The output pointer is decoded only here, on the path that actually
            // writes through it — which is also the order the C has: `fstat_`
            // runs before `ConvertFileStatus` touches the caller's struct, so a
            // bad descriptor beats a bad address.
            match
                bufferPointerArgument operation "output" instruction.Arguments.[1]
                |> BufferPointer.dereferenceable
            with
            | None ->
                withErrnoOnly ctx UnixError.EFAULT state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim -1)) ctx.Thread
                |> NativeHandlerResult.completed
            | Some output ->

            writeFileStatus ctx operation fileStatusHandle status output state
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, FileStatus*)"

    let private fLock (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_FLock(intptr_t fd, int32_t operation)`
        // (pal_io.c:744). CoreLib declares the operation as its
        // `Interop.Sys.LockOperations` enum.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ; NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // `int32_t SystemNative_FLock(intptr_t fd, int32_t operation)`
            // (pal_io.c). The operation bits are passed straight through to
            // `flock(2)` — they are not PAL values that the C translates — so
            // they reach the library raw, which is where deciding that a
            // combination is malformed belongs.
            let operation = "SystemNative_FLock"
            let fd = fdArgument operation instruction.Arguments.[0]
            let request = NativeCall.int32Argument operation instruction.Arguments.[1]

            // Park re-entrantly: leave the native frame on the stack and the
            // caller's program counter naming the call, so a wake — the
            // driver's syscall wakes (`MultiProgram.advance`) flipping this thread back
            // to Runnable once the lock could be granted — re-enters this handler
            // and finishes the acquisition from the caller's own frame.
            let park (system : UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>) =
                // The library recorded the park in `system` when it answered
                // `WouldBlock`; what is left to this handler is the thread's
                // status, which is written from the same answer so the two
                // cannot disagree.
                withAnswered system state
                |> Scheduler.parkInSyscall ctx.Thread
                |> NativeHandlerResult.blockedRetainingFrame

            let granted (system : UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>) =
                withAnswered system state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim 0)) ctx.Thread
                |> NativeHandlerResult.completed

            // The library says which measured divergence it will not answer
            // across; PawPrint says what would lift it. Every divergence it
            // refuses is Darwin's, and a Linux refusal is a signal's.
            let refusing (e : exn) : SyscallOutcome * UnixSystem<ThreadId, NativeSignalHandler, KernelAddress> =
                let advice =
                    match SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform with
                    | SimulatedUnixFlavour.Darwin -> "Configure a Linux platform, or model Darwin's flock (issue #956)."
                    | SimulatedUnixFlavour.Linux -> ""

                KernelRefusal.failAdvising $"%s{operation}: fd %d{fd}" advice e

            // A re-entry is told apart from a first entry by the record, not by
            // anything about the frame: the wake leaves the call site exactly as
            // the park found it. The record is also what says *what* to finish —
            // the descriptor the guest passed cannot be trusted for that, since
            // numbers are reused as soon as they are freed and another thread
            // may have closed and reopened this one while this call slept.
            match UnixThreadState.parkedIn (EmulatedKernel.taskOf ctx.Thread state.Kernel.Tasks) with
            | Some (ParkedSyscall.EpollWait _)
            | Some (ParkedSyscall.Kevent _) ->
                // Unreachable: a task parked in a socket wait is not running IL,
                // and a woken one re-enters its own handler before it can reach
                // this one. Refused rather than treated as a first entry, which
                // would park over the stale record and destroy the evidence.
                failwith
                    $"%s{operation}: thread %O{ctx.Thread} entered an flock while its task is parked in a socket wait. A task blocks in one syscall at a time, so the wait's completion failed to clear its record (this is an interpreter bug)."
            | Some (ParkedSyscall.Poll _)
            | Some (ParkedSyscall.KqueuePoll _) ->
                // Unreachable, for the same reason.
                failwith
                    $"%s{operation}: thread %O{ctx.Thread} entered an flock while its task is parked in a poll. A task blocks in one syscall at a time, so the poll's completion failed to clear its record (this is an interpreter bug)."
            | Some (ParkedSyscall.Accept _) ->
                // Unreachable, for the same reason.
                failwith
                    $"%s{operation}: thread %O{ctx.Thread} entered an flock while its task is parked in an accept. A task blocks in one syscall at a time, so the accept's completion failed to clear its record (this is an interpreter bug)."
            | Some (ParkedSyscall.PipeRead _ as other)
            | Some (ParkedSyscall.SendFile _ as other)
            | Some (ParkedSyscall.PipeWrite _ as other)
            | Some (ParkedSyscall.SigSuspend as other)
            | Some (ParkedSyscall.Sleep _ as other)
            | Some (ParkedSyscall.Select _ as other)
            | Some (ParkedSyscall.SignalWait _ as other)
            | Some (ParkedSyscall.DatagramReceive _ as other)
            | Some (ParkedSyscall.DatagramSend _ as other)
            | Some (ParkedSyscall.Connect _ as other)
            | Some (ParkedSyscall.FifoOpen _ as other)
            | Some (ParkedSyscall.InotifyRead _ as other)
            | Some (ParkedSyscall.ConnectionRead _ as other)
            | Some (ParkedSyscall.ConnectionWrite _ as other)
            | Some (ParkedSyscall.Futex _ as other) ->
                // Unreachable, for the same reason.
                failwith
                    $"%s{operation}: thread %O{ctx.Thread} entered an flock while its task is parked in %A{other}. A task blocks in one syscall at a time, so that call's completion failed to clear its record (this is an interpreter bug)."
            | Some (ParkedSyscall.Flock parked) ->
                let outcome =
                    try
                        UnixDescriptor.flockAcquire (state.Kernel.Caller ctx.Thread) state.Kernel.System
                    with :? UnmodelledException as e ->
                        refusing e

                match outcome with
                | SyscallOutcome.WouldBlock _, system ->
                    // Woken and beaten: a release wakes every waiter and they
                    // race, so all but one of them find the lock gone. Park
                    // again on the same condition, which is the ordinary case
                    // rather than an edge one; the kernel has re-parked the task on
                    // the same record, behind every other waiter.
                    park system
                | SyscallOutcome.Answered (SyscallAnswer.Completed _), system ->
                    // The grant cleared the record.
                    granted system
                // A signal ended the sleep. The shim's `flock` loop calls again
                // after EINTR, and a restart calls again with no EINTR.
                | SyscallOutcome.Interrupted, system -> callAgainAfterSignal ctx operation None system state
                | SyscallOutcome.Answered (SyscallAnswer.Failed error), _ ->
                    failwith
                        $"%s{operation}: finishing a parked acquisition on %O{parked.Requester} answered %O{error}. A resume acquires on a description the close path is obliged to keep alive, so it can only be granted, still blocked, or ended by a signal (this is an interpreter bug)."
            | None ->

            let outcome =
                try
                    UnixDescriptor.flock (state.Kernel.Caller ctx.Thread) fd request state.Kernel.System
                with :? UnmodelledException as e ->
                    refusing e

            match outcome with
            | SyscallOutcome.WouldBlock _, system ->
                // The system this parks with is not the one the call arrived
                // with: a conversion has already dropped the caller's old lock,
                // which is what a real kernel does before it sleeps.
                //
                // CoreLib never reaches this: SafeFileHandle.Init always sets
                // LOCK_NB. A guest hand-rolling the P/Invoke can.
                park system
            | SyscallOutcome.Answered (SyscallAnswer.Failed error), system ->
                withErrno ctx error system state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim -1)) ctx.Thread
                |> NativeHandlerResult.completed
            | SyscallOutcome.Answered (SyscallAnswer.Completed _), system -> granted system
            | SyscallOutcome.Interrupted, _ ->
                failwith
                    $"%s{operation}: fd %d{fd}: a first `flock` was interrupted by a signal, which only a finishing call answers (this is an interpreter bug)."
        | _ -> NativeCall.refuseDeclaration ctx "int (nint fd, int operation), where operation may be an enum over int"

    let private pRead (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_PRead(intptr_t fd, void* buffer, int32_t
        // bufferSize, int64_t fileOffset)` (pal_io.c:1832): `pread(2)` verbatim,
        // with an EINTR retry and — unlike `SystemNative_Read`, which goes
        // through `Common_Read` — no argument validation of its own.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int64 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "SystemNative_PRead"
            let fd = fdArgument operation instruction.Arguments.[0]
            let bufferSize = NativeCall.int32Argument operation instruction.Arguments.[2]
            let fileOffset = NativeCall.int64Argument operation instruction.Arguments.[3]

            // A negative size is the one input whose real behaviour PawPrint
            // cannot reproduce, so it is refused before anything else is
            // considered — and here rather than in the library, because it is
            // this shim's cast that produces it. The C casts the size to
            // `uint32_t`, asking the kernel for ~4 GB: measured, macOS answers
            // EINVAL (the count exceeds what it will accept) while Linux answers
            // EFAULT (the buffer's mapping does not extend that far), so Linux's
            // answer depends on the *guest's address space*, which PawPrint does
            // not model to that fidelity. Either choice would be a documented
            // divergence on one platform, and a silent one at that.
            //
            // Refusing first means a negative size beats an otherwise-diagnosable
            // bad fd, which real kernels would report as EBADF — a known
            // over-refusal on a two-fault input, recorded here because a green
            // suite cannot show it.
            //
            // CoreLib never sends one: every caller is `RandomAccess`, whose
            // sizes come from span lengths.
            if bufferSize < 0 then
                failwith
                    $"%s{operation}: fd %d{fd} was given bufferSize %d{bufferSize}, which is negative. The C shim casts that to an unsigned ~4 GB count rather than rejecting it (unlike SystemNative_Read, which goes through Common_Read and answers EINVAL), and what a kernel then does is not a fact PawPrint can state: measured, macOS answers EINVAL and Linux answers EFAULT, Linux's answer depending on how far the guest's buffer happens to be mapped. Pass a non-negative size."
            else

            let buffer = bufferPointerArgument operation "buffer" instruction.Arguments.[1]

            // `RandomAccess.ReadAtOffset` is the BCL's only caller and it reads
            // these answers: it catches ESPIPE (and ENXIO), clears
            // `SupportsRandomAccess`, and retries through `SystemNative_Read`.
            // The Darwin answer for stdout and stderr does *not* get that retry,
            // EBADF not being one of the errnos that clears the flag.
            let answer =
                try
                    UnixReadWrite.pread
                        (state.Kernel.Caller ctx.Thread)
                        fd
                        (BufferPointer.toUserBuffer buffer)
                        (uint64 bufferSize)
                        fileOffset
                        state.Kernel.System
                with :? UnmodelledException as e ->
                    KernelRefusal.failAdvising $"%s{operation}: fd %d{fd}" (BufferPointer.unmodelledHint buffer) e

            match answer with
            | ReadFailed error, system ->
                withErrno ctx error system state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim -1)) ctx.Thread
                |> NativeHandlerResult.completed
            | Moved bytes, system ->

            let state = withAnswered system state

            // Empty means the read moved nothing *and did not touch the buffer*,
            // so the pointer must not be resolved: `pread(f, NULL, 5, atEof)` is
            // 0 rather than EFAULT, and resolving it here would turn that answer
            // into a crash for a symbolic address.
            let state =
                if bytes.IsEmpty then
                    state
                else

                let destination =
                    match BufferPointer.dereferenceable buffer with
                    | Some destination -> destination
                    | None ->
                        failwith
                            $"%s{operation}: fd %d{fd}: the kernel produced %d{bytes.Length} bytes for a buffer that names no storage. Every such buffer is answered or refused before the transfer (this is an interpreter bug)."

                writeCopiedOutThrough ctx operation destination bytes state

            state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim bytes.Length)) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*, int, long)"

    let private pWrite (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_PWrite(intptr_t fd, void* buffer, int32_t
        // bufferSize, int64_t fileOffset)` (pal_io.c:1859): `pwrite(2)` verbatim
        // with an EINTR retry, and — like `SystemNative_PRead`, and unlike
        // `SystemNative_Write` — no `Common_Write` wrapper, so no negative-size
        // guard of its own beyond a debug-only `assert`.
        //
        // This is the entry point the BCL's whole write path goes through:
        // `RandomAccess.WriteAtOffset` prefers it for any handle that supports
        // random access, and falls back to `SystemNative_Write` only on ENXIO or
        // ESPIPE (RandomAccess.Unix.cs:113).
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int64 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "SystemNative_PWrite"
            let fd = fdArgument operation instruction.Arguments.[0]
            let bufferSize = NativeCall.int32Argument operation instruction.Arguments.[2]
            let fileOffset = NativeCall.int64Argument operation instruction.Arguments.[3]

            // Refused before anything else, for the reason `SystemNative_PRead`
            // gives at length, and here rather than in the library because it is
            // this shim's cast that produces it: the C casts a negative size to
            // an unsigned ~4 GB count, and what a kernel then does depends on how
            // far the guest's buffer happens to be mapped — which PawPrint does
            // not model to that fidelity. CoreLib never sends one, every caller's
            // size coming from a span length.
            if bufferSize < 0 then
                failwith
                    $"%s{operation}: fd %d{fd} was given bufferSize %d{bufferSize}, which is negative. The C shim casts that to an unsigned ~4 GB count rather than rejecting it (unlike SystemNative_Write, which goes through Common_Write and answers ERANGE), and what a kernel then does is not a fact PawPrint can state. Pass a non-negative size."
            else

            let buffer = bufferPointerArgument operation "buffer" instruction.Arguments.[1]

            // The library says why no kernel answer exists; PawPrint says which
            // argument carried a buffer it cannot represent, and which managed
            // caller could have reached a limit of the model.
            let refusing (e : exn) : 'a =
                KernelRefusal.failAdvising
                    $"%s{operation}: fd %d{fd}"
                    (KernelRefusal.advising
                        [
                            BufferPointer.unmodelledHint buffer
                            "If the kernel says the file would be longer than it can represent: that is reachable from the BCL, since `RandomAccess.WriteAtOffset` passes the guest's own offset through, so a guest writing far past the end of a file gets here; represent file contents sparsely (issue #956) before answering it."
                            darwinRowAdvice state.Kernel.UnixPlatform
                        ])
                    e

            let progress =
                try
                    UnixReadWrite.pwrite
                        (state.Kernel.Caller ctx.Thread)
                        fd
                        (BufferPointer.toUserBuffer buffer)
                        (uint64 bufferSize)
                        fileOffset
                        state.Kernel.System
                with :? UnmodelledException as e ->
                    refusing e

            match progress with
            // Everything a `pwrite` answers before the copy changes nothing, so
            // there is no system to write back.
            | CallProgress.Answered (WriteAnswer.Failed error, _) ->
                withErrnoOnly ctx error state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim -1)) ctx.Thread
                |> NativeHandlerResult.completed
            | CallProgress.Answered (WriteAnswer.Completed written, _) ->
                // The zero-length no-op, and the buffer was never resolved.
                let written = shimTransferCount operation bufferSize written

                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim written)) ctx.Thread
                |> NativeHandlerResult.completed
            | CallProgress.NeedsCopyIn paused ->

            let range = PausedPWrite.copyRange paused

            // Only now are the guest's bytes extracted: the call answered every
            // question a `pwrite` settles without reading the buffer, so
            // resolving the pointer here is what a real kernel's `copy_from_user`
            // would do.
            let source =
                match BufferPointer.dereferenceable buffer with
                | Some source -> source
                | None ->
                    failwith
                        $"%s{operation}: fd %d{fd}: the kernel asked for %d{range.ByteCount} bytes from a buffer that names no storage. Every such buffer is answered or refused before the copy (this is an interpreter bug)."

            let bytes =
                readBytesThrough
                    ctx
                    operation
                    (bufferFieldAt ctx operation source range.FirstByte state)
                    range.ByteCount
                    state

            let written =
                try
                    UnixReadWrite.pwriteWithBytes bytes paused
                with :? UnmodelledException as e ->
                    refusing e

            match written with
            | WriteAnswer.Failed error, system ->
                withErrno ctx error system state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim -1)) ctx.Thread
                |> NativeHandlerResult.completed
            | WriteAnswer.Completed written, system ->
                let written = shimTransferCount operation bufferSize written

                withAnswered system state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim written)) ctx.Thread
                |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*, int, long)"

    /// The iovec count the shim's `GetAllowedVectorCount` (pal_io.c) hands the
    /// kernel for the caller's `vectorCount` of them: at most `IOV_MAX`, 1024 on
    /// both platforms, and on Darwin only as many as total `INT_MAX` bytes,
    /// which means reading their lengths.
    let private allowedVectorCount
        (ctx : NativeCallContext)
        (operation : string)
        (vectors : BufferPointer)
        (vectorCount : int)
        (state : IlMachineState)
        : int
        =
        let allowed = min vectorCount 1024

        match SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform with
        | SimulatedUnixFlavour.Linux -> allowed
        | SimulatedUnixFlavour.Darwin ->

        if allowed <= 0 then
            allowed
        else

        let array =
            match BufferPointer.dereferenceable vectors with
            | Some storage -> storage
            | None ->
                failwith
                    $"%s{operation}: `vectors` is %O{vectors}, which names no storage, with a vectorCount of %d{vectorCount}. Darwin's shim reads each vector's length itself, screening nothing, so a real run would fault; PawPrint does not model that fault. Pass a real array."

        let rec within (index : int) (total : uint64) : int =
            if index = allowed then
                allowed
            else

            let element = bufferFieldAt ctx operation array (16 * index) state
            // A `size_t` sum, which the C lets wrap.
            let total =
                total + uintptrCell ctx operation element 8 $"vectors[%d{index}].Count" state

            if total > uint64 System.Int32.MaxValue then
                index
            else
                within (index + 1) total

        within 0 0UL

    /// Store the bytes the kernel read into the iovecs `filled`, each of which is filled before the
    /// next takes a byte. One the read does not reach is not resolved.
    let private scatterIoVectors
        (ctx : NativeCallContext)
        (operation : string)
        (fd : int)
        (filled : IoVector<KernelAddress> seq)
        (bytes : CopyOutBytes)
        (state : IlMachineState)
        : IlMachineState
        =
        let moved = bytes.Length

        let state, stored =
            ((state, 0), filled)
            ||> Seq.fold (fun (state, stored) vector ->
                let taken = int (min vector.VectorLength (uint64 (moved - stored)))

                if taken = 0 then
                    state, stored
                else

                match vector.VectorBase with
                | UserBuffer.Mapped (KernelAddress.Guest storage) ->
                    let destination = ManagedPointerSource.Byref storage

                    // Before the range is built, as `writeCopiedOutThrough` has it.
                    requireBufferRoom ctx operation BufferTransfer.Into destination taken state

                    writeBytesThrough ctx operation destination (CopyOutBytes.range stored taken bytes) state,
                    stored + taken
                | other ->
                    failwith
                        $"%s{operation}: fd %d{fd}: the kernel read %d{taken} bytes into an iovec at %O{other}, which names no storage. Every such read is answered or refused before the transfer (this is an interpreter bug)."
            )

        if stored <> moved then
            failwith
                $"%s{operation}: fd %d{fd}: the kernel read %d{moved} bytes into iovecs with room for %d{stored} (this is a bug in the kernel library)."

        state

    let private pReadV (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int64_t SystemNative_PReadV(intptr_t fd, IOVector* vectors, int32_t
        // vectorCount, int64_t fileOffset)` (pal_io.c): an EINTR-retrying
        // `preadv(2)` of as many iovecs as `GetAllowedVectorCount` allows.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int64 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int64) ->
            let operation = "SystemNative_PReadV"
            let fd = fdArgument operation instruction.Arguments.[0]
            let vectors = bufferPointerArgument operation "vectors" instruction.Arguments.[1]
            let vectorCount = NativeCall.int32Argument operation instruction.Arguments.[2]
            let fileOffset = NativeCall.int64Argument operation instruction.Arguments.[3]

            let kernelCall (call : unit -> 'a) : 'a =
                try
                    call ()
                with :? UnmodelledException as e ->
                    KernelRefusal.failAdvising $"%s{operation}: fd %d{fd}" (BufferPointer.unmodelledHint vectors) e

            let allowed = allowedVectorCount ctx operation vectors vectorCount state

            let progress =
                kernelCall (fun () ->
                    UnixReadWrite.preadv
                        (state.Kernel.Caller ctx.Thread)
                        fd
                        (BufferPointer.toUserBuffer vectors)
                        allowed
                        fileOffset
                        state.Kernel.System
                )

            let filled, (answer, system) =
                match progress with
                | CallProgress.Answered answered -> ImmutableArray.Empty, answered
                | CallProgress.NeedsCopyIn paused ->
                    let copied =
                        ioVectorsAt
                            ctx
                            operation
                            "vectors"
                            (BufferPointer.toUserBuffer vectors)
                            (PausedPReadV.count paused)
                            state

                    copied, kernelCall (fun () -> UnixReadWrite.preadvWithVectors copied paused)

            match answer with
            | ReadFailed error ->
                withErrno ctx error system state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int64 (Int64Source.Verbatim -1L)) ctx.Thread
                |> NativeHandlerResult.completed
            | Moved bytes ->

            let moved = bytes.Length

            let state =
                withAnswered system state |> scatterIoVectors ctx operation fd filled bytes

            state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Int64 (Int64Source.Verbatim (int64 moved))) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "long (nint fd, IOVector* vectors, int vectorCount, long fileOffset)"

    let private pWriteV (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int64_t SystemNative_PWriteV(intptr_t fd, IOVector* vectors, int32_t
        // vectorCount, int64_t fileOffset)` (pal_io.c): as `SystemNative_PReadV`,
        // of `pwritev(2)`.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int64 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int64) ->
            let operation = "SystemNative_PWriteV"
            let fd = fdArgument operation instruction.Arguments.[0]
            let vectors = bufferPointerArgument operation "vectors" instruction.Arguments.[1]
            let vectorCount = NativeCall.int32Argument operation instruction.Arguments.[2]
            let fileOffset = NativeCall.int64Argument operation instruction.Arguments.[3]

            let kernelCall (call : unit -> 'a) : 'a =
                try
                    call ()
                with :? UnmodelledException as e ->
                    KernelRefusal.failAdvising
                        $"%s{operation}: fd %d{fd}"
                        (KernelRefusal.advising
                            [
                                BufferPointer.unmodelledHint vectors
                                "If the kernel says the file would be longer than it can represent: that is reachable from the BCL, since `RandomAccess.Write` passes the guest's own offset through; represent file contents sparsely (issue #956) before answering it."
                                darwinRowAdvice state.Kernel.UnixPlatform
                            ])
                        e

            let finish
                (answer : WriteAnswer, system : UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>)
                : NativeHandlerResult
                =
                match answer with
                | WriteAnswer.Failed error ->
                    withErrno ctx error system state
                    |> IlMachineState.pushToEvalStack' (EvalStackValue.Int64 (Int64Source.Verbatim -1L)) ctx.Thread
                    |> NativeHandlerResult.completed
                | WriteAnswer.Completed written ->
                    withAnswered system state
                    |> IlMachineState.pushToEvalStack' (EvalStackValue.Int64 (Int64Source.Verbatim written)) ctx.Thread
                    |> NativeHandlerResult.completed

            let allowed = allowedVectorCount ctx operation vectors vectorCount state

            let progress =
                kernelCall (fun () ->
                    UnixReadWrite.pwritev
                        (state.Kernel.Caller ctx.Thread)
                        fd
                        (BufferPointer.toUserBuffer vectors)
                        allowed
                        fileOffset
                        state.Kernel.System
                )

            match progress with
            | CallProgress.Answered answered -> finish answered
            | CallProgress.NeedsCopyIn paused ->

            let copied =
                ioVectorsAt
                    ctx
                    operation
                    "vectors"
                    (BufferPointer.toUserBuffer vectors)
                    (PausedPWriteV.count paused)
                    state

            match kernelCall (fun () -> UnixReadWrite.pwritevWithVectors copied paused) with
            | CallProgress.Answered answered -> finish answered
            | CallProgress.NeedsCopyIn paused ->

            let bytes =
                gatherIoVectors ctx operation (PausedPWriteVBytes.copyRanges paused) state

            kernelCall (fun () -> UnixReadWrite.pwritevWithBytes bytes paused) |> finish
        | _ -> NativeCall.refuseDeclaration ctx "long (nint fd, IOVector* vectors, int vectorCount, long fileOffset)"

    let private iNotifyInit (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `intptr_t SystemNative_INotifyInit(void)` (pal_io.c:1461):
        // `inotify_init1(IN_CLOEXEC)`, whose descriptor or -1-and-errno it
        // returns. Built without inotify, as every Darwin shim is, it sets
        // errno to ENOTSUP and returns -1 without a syscall, which is the
        // Darwin flavour's answer here; the library is never asked.
        | [], MethodReturnType.Returns (ConcreteIntPtr state.TypeSystem.ConcreteTypes) ->
            let fd, state =
                match SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform with
                | SimulatedUnixFlavour.Darwin -> -1L, withErrnoOnly ctx UnixError.ENOTSUP state
                | SimulatedUnixFlavour.Linux ->
                    match
                        UnixInotify.inotifyInit1
                            (state.Kernel.Caller ctx.Thread)
                            InotifyInitFlags.CloseOnExec
                            state.Kernel.System
                    with
                    | DescriptorAnswer.Returned fd, system -> int64 fd, withAnswered system state
                    | DescriptorAnswer.Failed error, system -> -1L, withErrno ctx error system state

            state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.NativeInt (NativeIntSource.Verbatim fd)) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "nint ()"

    let private iNotifyAddWatch (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_INotifyAddWatch(intptr_t fd, const char*
        // pathName, uint32_t mask)` (pal_io.c:1471): `inotify_add_watch(2)`,
        // whose watch descriptor or -1-and-errno it returns, with the mask
        // passed as it is (`NotifyEventsPal`). Its asserts that `fd` is not
        // negative and `pathName` not null are compiled out of the shipped
        // build, so either reaches the kernel, which screens the mask and the
        // descriptor before it copies the path in; the path is read only
        // then. Built without inotify it answers ENOTSUP, as
        // `SystemNative_INotifyInit` does, reading nothing.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.UInt32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "SystemNative_INotifyAddWatch"

            let answer, state =
                match SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform with
                | SimulatedUnixFlavour.Darwin -> -1, withErrnoOnly ctx UnixError.ENOTSUP state
                | SimulatedUnixFlavour.Linux ->

                let fd = fdArgument operation instruction.Arguments.[0]

                let mask =
                    NotifyEventsPal.toInotifyMask (NativeCall.uint32Argument operation instruction.Arguments.[2])

                let answer =
                    try
                        match
                            UnixInotify.inotifyAddWatch (state.Kernel.Caller ctx.Thread) fd mask state.Kernel.System
                        with
                        | CallProgress.Answered outcome -> outcome
                        | CallProgress.NeedsCopyIn paused ->
                            // Read only now: Linux answers a bad mask and every
                            // descriptor error without copying the path in, so
                            // the pointer may name memory this interpreter
                            // cannot read as bytes.
                            let path =
                                pathArgumentBytes ctx operation "pathName" instruction.Arguments.[1] state

                            UnixInotify.inotifyAddWatchWithPath path paused
                    with :? UnmodelledException as e ->
                        // A fact about CoreLib, from `TranslateFilters`: the
                        // only refused bit FileSystemWatcher ever asks for.
                        let advice =
                            if mask &&& InotifyEvent.bit InotifyEvent.Access <> 0u then
                                "FileSystemWatcher asks for IN_ACCESS exactly when its NotifyFilter includes NotifyFilters.LastAccess."
                            else
                                ""

                        KernelRefusal.failAdvising $"%s{operation}: fd %d{fd}, mask 0x%08x{mask}" advice e

                match answer with
                | SyscallAnswer.Completed watch, system -> int watch, withAnswered system state
                | SyscallAnswer.Failed error, system -> -1, withErrno ctx error system state

            state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim answer)) ctx.Thread
            |> NativeHandlerResult.completed
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "int (nint fd, byte* pathName, uint mask), where mask may be an enum over uint"

    let private iNotifyRemoveWatch (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_INotifyRemoveWatch(intptr_t fd, int32_t wd)`
        // (pal_io.c:1488): `inotify_rm_watch(2)`, returning 0 or
        // -1-and-errno. Its asserts that neither argument is negative are
        // compiled out of the shipped build. Built without inotify it answers
        // ENOTSUP, as `SystemNative_INotifyInit` does.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "SystemNative_INotifyRemoveWatch"

            let answer, state =
                match SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform with
                | SimulatedUnixFlavour.Darwin -> -1, withErrnoOnly ctx UnixError.ENOTSUP state
                | SimulatedUnixFlavour.Linux ->

                let fd = fdArgument operation instruction.Arguments.[0]
                let watch = NativeCall.int32Argument operation instruction.Arguments.[1]

                match UnixInotify.inotifyRmWatch (state.Kernel.Caller ctx.Thread) fd watch state.Kernel.System with
                | SyscallAnswer.Completed _, system -> 0, withAnswered system state
                | SyscallAnswer.Failed error, system -> -1, withErrno ctx error system state

            state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim answer)) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, int)"

    /// `Common_Read` (pal_io_common.h): a `read(2)` of `fd` into the `bufferSize` bytes at `buffer`,
    /// made again whenever a signal interrupts it. What the shim function does with a failure is
    /// `failed`'s to say, given the state with errno stored.
    let private readBuffer
        (ctx : NativeCallContext)
        (operation : string)
        (fd : int)
        (buffer : BufferPointer)
        (bufferSize : int)
        (failed : UnixError -> IlMachineState -> NativeHandlerResult)
        : NativeHandlerResult
        =
        let state = ctx.State

        // The counts, the short read at EOF, EBADF, EISDIR, EFAULT and the
        // untouched buffer when nothing transfers were measured identically on
        // Linux and macOS. The one place the platforms part company is *when*
        // the buffer is screened, and it is visible on single-fault inputs
        // rather than only on pathological ones (Linux / macOS):
        //
        //   read(f, (void*)-1, 5) at EOF          EFAULT / 0
        //   read(f, (void*)-1, 0)                 EFAULT / 0
        //   read(dir, (void*)-1, 5)               EFAULT / EISDIR
        //   read(f, 0xffffffffffff, 5) at EOF     EFAULT / 0
        //   read(f, 0x7fff00000000, 5) at EOF     0      / 0
        //   read(f, NULL, 5) at EOF               0      / 0
        //   read(badfd, (void*)-1, 5)             EBADF  / EBADF
        //
        // Linux's `vfs_read` runs `access_ok(buf, count)` between the
        // descriptor's access-mode check and the file operation, so its order is
        // fd -> readability -> address range -> kind -> window -> copy.
        // `SimulatedUnixPlatform.userBufferCheck` carries the rule, including
        // which ranges each platform accepts: the fourth and fifth rows above
        // straddle x86-64's `TASK_SIZE_MAX`, and an arm64 kernel accepts both.
        //
        // This handler follows that factoring rather than deciding readability
        // and the file operation together, so that the screen appears exactly
        // once.

        // The library says what it measured; PawPrint says which argument
        // carried a buffer it cannot represent, and which managed caller
        // could have reached the call, which is a fact about CoreLib.
        let refusing (buffer : BufferPointer) (e : exn) : 'a =
            let reachability =
                match UnixSystem.descriptorTarget state.Kernel.ProcessId fd state.Kernel.System with
                | Some (OpenFileTarget.Socket _) ->
                    "Nothing in the BCL reaches this: CoreLib reads a socket through `SystemNative_Receive`, `SafeSocketHandle` not being a `SafeFileHandle`, so this is a hand-rolled P/Invoke."
                | Some (OpenFileTarget.Directory _) ->
                    "CoreLib never reads a directory through `SystemNative_Read` (it enumerates with `SystemNative_OpenDir` and `SystemNative_ReadDir`, whose descriptor it never sees), so this is a hand-rolled P/Invoke reading a directory it has partly enumerated. Rewind it with `lseek(fd, 0, SEEK_SET)`, or read before enumerating."
                | Some (OpenFileTarget.File _)
                | Some (OpenFileTarget.CharacterDevice _)
                | Some (OpenFileTarget.Pipe _)
                | Some (OpenFileTarget.Fifo _)
                | Some (OpenFileTarget.Epoll _)
                | Some (OpenFileTarget.Kqueue _)
                | Some (OpenFileTarget.Inotify _)
                | None -> ""

            KernelRefusal.failAdvising
                $"%s{operation}: fd %d{fd}"
                (KernelRefusal.advising [ BufferPointer.unmodelledHint buffer ; reachability ])
                e

        // Answer the call from the library's outcome, which a first entry
        // and a re-entry after a sleep reach alike.
        let settle
            (buffer : BufferPointer)
            (outcome : ReadOutcome * UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>)
            : NativeHandlerResult
            =
            match outcome with
            | ReadOutcome.WouldBlock _, system ->
                // Park re-entrantly, as `SystemNative_Accept` does: the frame
                // stays and the caller's program counter still names the call,
                // so a wake re-enters this handler, which finishes the read from
                // the task's park and writes the bytes through the caller's own
                // pointer. Nothing is written before the kernel returns.
                state.MapKernel (EmulatedKernel.withUnix system)
                |> Scheduler.parkInSyscall ctx.Thread
                |> NativeHandlerResult.blockedRetainingFrame
            // A signal ended the sleep. `Common_Read` calls `read` again after
            // EINTR, and a restart calls again with no EINTR.
            | ReadOutcome.Interrupted, system -> callAgainAfterSignal ctx operation None system state
            | ReadOutcome.Answered (ReadFailed error), system -> withErrno ctx error system state |> failed error
            | ReadOutcome.Answered (Moved bytes), system ->

            // Empty means the read moved nothing *and did not touch the buffer*,
            // so the pointer must not be resolved: `read(f, NULL, 5)` at
            // end-of-file is 0 rather than EFAULT, and resolving it here would
            // turn that answer into a crash for a symbolic address.
            let state =
                if bytes.IsEmpty then
                    withAnswered system state
                else

                let destination =
                    match BufferPointer.dereferenceable buffer with
                    | Some destination -> destination
                    | None ->
                        failwith
                            $"%s{operation}: fd %d{fd}: the kernel produced %d{bytes.Length} bytes for a buffer that names no storage. Every such buffer is answered or refused before the transfer (this is an interpreter bug)."

                withAnswered system state
                |> writeCopiedOutThrough ctx operation destination bytes

            state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim bytes.Length)) ctx.Thread
            |> NativeHandlerResult.completed

        // A re-entry is told apart from a first entry by the record, as for
        // `SystemNative_Accept`: the kernel finishes the read from the park,
        // into the buffer the call was made with.
        match UnixThreadState.parkedIn (EmulatedKernel.taskOf ctx.Thread state.Kernel.Tasks) with
        | Some (ParkedSyscall.PipeRead _)
        | Some (ParkedSyscall.ConnectionRead _)
        | Some (ParkedSyscall.InotifyRead _)
        | Some (ParkedSyscall.DatagramReceive _) ->
            let outcome =
                try
                    UnixReadWrite.finishRead (state.Kernel.Caller ctx.Thread) state.Kernel.System
                with :? UnmodelledException as e ->
                    refusing buffer e

            settle buffer outcome
        | Some other ->
            // Unreachable: a task parked in another syscall is not running
            // IL. Refused rather than treated as a first entry, which would
            // park over the stale record and destroy the evidence.
            failwith
                $"%s{operation}: thread %O{ctx.Thread} entered a read while its task is parked in %A{other}. A task blocks in one syscall at a time, so that call's completion failed to clear its record (this is an interpreter bug)."
        | None ->

        // `Common_Read`'s own guard, and hence *ahead of the descriptor*:
        // the C returns before `ToFileDescriptor` is ever evaluated, so
        // `Read(badfd, buf, -1)` is EINVAL rather than EBADF. That ordering
        // is a fact about the shim rather than about any kernel, which is
        // why it is answered here: `UnixReadWrite.read` takes the kernel's
        // `size_t`, which no negative size ever becomes.
        //
        // EINVAL, not ERANGE: `Common_Write` answers ERANGE for the same
        // mistake, and the asymmetry is upstream's rather than a typo here
        // (pal_io_common.h:41-45 against :59-63).
        if bufferSize < 0 then
            withErrno ctx UnixError.EINVAL state.Kernel.System state
            |> failed UnixError.EINVAL
        else

        let outcome =
            try
                UnixReadWrite.read
                    (state.Kernel.Caller ctx.Thread)
                    fd
                    (BufferPointer.toUserBuffer buffer)
                    (uint64 bufferSize)
                    state.Kernel.System
            with :? UnmodelledException as e ->
                refusing buffer e

        settle buffer outcome

    /// `readBuffer`, of the descriptor, buffer and size that are `ctx`'s first three arguments.
    let private commonRead
        (ctx : NativeCallContext)
        (operation : string)
        (failed : UnixError -> IlMachineState -> NativeHandlerResult)
        : NativeHandlerResult
        =
        let arguments = ctx.Instruction.Arguments

        readBuffer
            ctx
            operation
            (fdArgument operation arguments.[0])
            (bufferPointerArgument operation "buffer" arguments.[1])
            (NativeCall.int32Argument operation arguments.[2])
            failed

    let private readStdin (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_ReadStdin(void* buffer, int32_t bufferSize)` (pal_console.c), whose body is
        // `Common_Read`'s, of STDIN_FILENO.
        | [ ConcretePointer _ ; ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "SystemNative_ReadStdin"

            readBuffer
                ctx
                operation
                0
                (bufferPointerArgument operation "buffer" instruction.Arguments.[0])
                (NativeCall.int32Argument operation instruction.Arguments.[1])
                (fun _ state ->
                    state
                    |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim -1)) ctx.Thread
                    |> NativeHandlerResult.completed
                )
        | _ -> NativeCall.refuseDeclaration ctx "int (byte*, int)"

    let private read (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let signature = ctx.Instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_Read(intptr_t fd, void* buffer, int32_t bufferSize)` (pal_io.c).
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            commonRead
                ctx
                "SystemNative_Read"
                (fun _ state ->
                    state
                    |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim -1)) ctx.Thread
                    |> NativeHandlerResult.completed
                )
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*, int)"

    let private lSeek (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int64_t SystemNative_LSeek(intptr_t fd, int64_t offset, int32_t
        // whence)` (pal_io.c:767): `lseek(2)`/`lseek64(2)` verbatim, with an
        // EINTR retry and no argument validation of its own.
        //
        // CoreLib declares `whence` as its `Interop.Sys.SeekWhence` enum
        // (Interop.LSeek.cs).
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int64
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int64) ->
            let operation = "SystemNative_LSeek"
            let fd = fdArgument operation instruction.Arguments.[0]
            let offset = NativeCall.int64Argument operation instruction.Arguments.[1]
            let whence = NativeCall.int32Argument operation instruction.Arguments.[2]

            let answer =
                try
                    UnixDescriptor.lseek (state.Kernel.Caller ctx.Thread) fd offset whence state.Kernel.System
                with :? UnmodelledException as e ->
                    // The kernel's half of the message is the library's, because
                    // it is what that library measured; which managed caller
                    // could have sent this is PawPrint's, because CoreLib is a
                    // fact about the client rather than about any kernel.
                    let reachability =
                        match UnixSystem.descriptorTarget state.Kernel.ProcessId fd state.Kernel.System with
                        | Some (OpenFileTarget.Directory _) ->
                            "No BCL caller reaches it: SafeFileHandle.Init raises UnauthorizedAccessException on opening a directory for reading (SafeFileHandle.Unix.cs:320-327), and directory enumeration goes through opendir/readdir, whose descriptor no CoreLib code asks for."
                        | _ when whence < 0 || whence > 2 ->
                            "CoreLib never sends a whence other than 0, 1 or 2 (Interop.Sys.SeekWhence), so this is a hand-rolled P/Invoke."
                        | _ -> ""

                    KernelRefusal.failAdvising $"%s{operation}: fd %d{fd}" reachability e

            match answer with
            | SyscallAnswer.Failed error, system ->
                withErrno ctx error system state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int64 (Int64Source.Verbatim -1L)) ctx.Thread
                |> NativeHandlerResult.completed
            | SyscallAnswer.Completed position, system ->
                withAnswered system state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int64 (Int64Source.Verbatim position)) ctx.Thread
                |> NativeHandlerResult.completed
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "long (nint fd, long offset, int whence), where whence may be an enum over int"

    let private readLink (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer _ ; ConcretePointer _ ; ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // `int32_t SystemNative_ReadLink(const char* path, char* buffer,
            // int32_t bufferSize)` (pal_io.c:1183): a `bufferSize <= 0` guard,
            // then `readlink(2)` verbatim.
            //
            // Both pointers are matched loosely, as `Stat`'s are: CoreLib
            // declares this `(ref byte, ref byte, int)` and a guest
            // hand-rolling the P/Invoke writes `(byte*, byte*, int)`, which
            // generate the same stub.
            //
            // **Truncation is not an error path.** `Interop.Sys.ReadLink`
            // starts with a 256-byte `stackalloc` and doubles through
            // `ArrayPool` while `result == buffer.Length`, so a short buffer is
            // how the BCL *sizes* its allocation; a handler that refused to
            // truncate would break `FileInfo.LinkTarget` for every target of
            // 256 bytes or more. `SymlinkTarget.toByteString` is already the bytes
            // this hands back, and already documented as such.
            //
            // The order below is the C's, and every step of it is observable
            // — `sourcesPure/SystemNativeReadLink.cs` passes inputs that two
            // adjacent checks would reject differently, so the errno names
            // which one ran first.
            let operation = "SystemNative_ReadLink"
            let bufferSize = NativeCall.int32Argument operation instruction.Arguments.[2]

            /// Set errno and return -1, as the C does on every failure path.
            let fail (error : UnixError) : NativeHandlerResult =
                let numbering = SimulatedUnixPlatform.rawErrnoNumbering state.Kernel.UnixPlatform

                state.MapKernel (
                    EmulatedKernel.withLastSystemError ctx.Thread (UnixError.toRawErrnoUnder numbering error)
                )
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim -1)) ctx.Thread
                |> NativeHandlerResult.completed

            if bufferSize <= 0 then
                // The shim's own guard, before `readlink` is called at all —
                // so this is EINVAL whatever the path is, including a path
                // that addresses nothing. It is also the *only* reason this
                // entry point is cross-platform here: measured, the raw
                // syscall answers 0 on macOS and EINVAL on Linux for
                // `bufsiz == 0`, and the guard means neither answer escapes.
                //
                // The C `assert`s `bufferSize >= 0` first, so a checked
                // build would abort on a negative size rather than reach this;
                // EINVAL is what a guest running against a retail runtime can
                // observe, exactly as for `SystemNative_GetCwd`.
                fail UnixError.EINVAL
            else

            // The kernel copies the pathname in before it looks at the buffer,
            // so a path that addresses nothing is EFAULT whatever the buffer is.
            let path = pathArgumentBytes ctx operation "path" instruction.Arguments.[0] state

            // The whole ordering below `bufferSize` and the pathname is the
            // library's, including the composition `NoFollowFinal` plus "and
            // then it had better be a symlink" that
            // `TestVirtualFileSystemAgainstHost`'s `modelOutcome` checks against
            // a real kernel over generated symlink trees. What is left here is
            // the wire format.
            let destination = bufferPointerArgument operation "buffer" instruction.Arguments.[1]

            let answer =
                try
                    UnixNamespace.readlink
                        (state.Kernel.Caller ctx.Thread)
                        path
                        (BufferPointer.toUserBuffer destination)
                        bufferSize
                        state.Kernel.System
                with :? UnmodelledException as e ->
                    KernelRefusal.failAdvising operation (BufferPointer.unmodelledHint destination) e

            match answer with
            | ReadLinkAnswer.Failed error -> fail error
            | ReadLinkAnswer.Reported written ->

            let storage =
                match BufferPointer.dereferenceable destination with
                | Some storage -> storage
                | None ->
                    failwith
                        $"%s{operation}: the kernel produced %d{written.Length} bytes for a buffer that names no storage. Every such buffer is answered or refused before the transfer (this is an interpreter bug)."

            // No terminator, and errno left alone: `readlink` writes exactly the
            // bytes it reports and reports success by a non-negative count, so a
            // NUL here would corrupt the byte after a target that exactly fits.
            writeBytesThrough ctx operation storage written state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim written.Length)) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (byte*, byte*, int)"

    let private setErrNo (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ], MethodReturnType.Void ->
            let error =
                NativeCall.int32Argument "SystemNative_SetErrNo" instruction.Arguments.[0]

            state.MapKernel (EmulatedKernel.withLastSystemError ctx.Thread (error))
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "void (int)"

    let private realPath (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let signature = ctx.Instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `char* SystemNative_RealPath(const char* path)` (pal_io.c): `realpath(path, NULL)`, whose
        // answer the caller frees. CoreLib declares it as `string RealPath(string)`, and its stub
        // passes and frees the C strings.
        | [ ConcretePointer _ ], MethodReturnType.Returns (ConcretePointer _) ->
            let operation = "SystemNative_RealPath"

            let complete (returned : ManagedPointerSource) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.ManagedPointer returned) ctx.Thread
                |> NativeHandlerResult.completed

            match bufferPointerArgument operation "path" ctx.Instruction.Arguments.[0] with
            // The shim asserts otherwise only in a checked build, and both libraries screen it.
            | BufferPointer.RawAddress 0UL ->
                withErrnoOnly ctx UnixError.EINVAL state |> complete ManagedPointerSource.Null
            | pointer ->

            let path =
                requireStorage operation "path" pointer
                |> NativeCall.readNullTerminatedBytes operation ctx.BaseClassTypes state
                |> ImmutableArray.CreateRange

            let answer, kernel =
                RealPath.resolve operation (darwinRowAdvice state.Kernel.UnixPlatform) ctx.Thread path state.Kernel

            let state = withAnswered kernel.System state

            match answer with
            | RealPathAnswer.Failed error -> withErrnoOnly ctx error state |> complete ManagedPointerSource.Null
            | RealPathAnswer.Resolved (resolved, errno) ->

            let terminated = resolved.Add 0uy

            // glibc copies the answer into a block of its size, and Darwin's writes it straight into
            // one of PATH_MAX bytes.
            let size =
                match SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform with
                | SimulatedUnixFlavour.Linux -> terminated.Length
                | SimulatedUnixFlavour.Darwin ->
                    PathLimits.pathMaxBytes (SimulatedUnixPlatform.pathLimits state.Kernel.UnixPlatform)

            let block, state =
                IlMachineState.allocateNativeMemory
                    MemoryBlockInitialization.Uninitialized
                    NativeBlockAlignment.malloc
                    size
                    state

            writeBytesThrough ctx operation block terminated state
            |> withErrnoOnSuccess ctx errno
            |> complete block
        | _ -> NativeCall.refuseDeclaration ctx "byte* (byte* path)"

    let private malloc (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteUIntPtr state.TypeSystem.ConcreteTypes ], MethodReturnType.Returns (ConcretePointer _) ->
            // C malloc returns an uninitialised block; mirror that here so guest
            // code that reads before writing sees the uninitialised fill rather
            // than luckily observing zeros. Sizes the
            // interpreter cannot satisfy round-trip as a null return so
            // CoreLib's `NativeMemory.Alloc` (and `Marshal.AllocHGlobal`)
            // can raise a catchable `OutOfMemoryException`.
            let ptrSrc, state =
                match allocationSizeArgument "SystemNative_Malloc" instruction.Arguments.[0] with
                | ValueNone -> ManagedPointerSource.Null, state
                | ValueSome size ->
                    IlMachineState.allocateNativeMemory
                        MemoryBlockInitialization.Uninitialized
                        NativeBlockAlignment.malloc
                        size
                        state

            state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.ManagedPointer ptrSrc) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "void* (nuint)"

    let private calloc (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteUIntPtr state.TypeSystem.ConcreteTypes ; ConcreteUIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcretePointer _) ->
            // C calloc multiplies count * size and zero-fills the block. If
            // either argument is unrepresentable or the product overflows the
            // interpreter's Int32 byte-offset model, return null so CoreLib
            // raises `OutOfMemoryException` (rather than aborting the host).
            let ptrSrc, state =
                match
                    allocationSizeArgument "SystemNative_Calloc (num)" instruction.Arguments.[0],
                    allocationSizeArgument "SystemNative_Calloc (size)" instruction.Arguments.[1]
                with
                | ValueNone, _
                | _, ValueNone -> ManagedPointerSource.Null, state
                | ValueSome count, ValueSome elementSize ->
                    // Multiply in int64 so we can detect overflow before
                    // truncating to the interpreter's Int32 byte-count model.
                    let total = int64 count * int64 elementSize

                    if total > int64 System.Int32.MaxValue then
                        ManagedPointerSource.Null, state
                    else
                        IlMachineState.allocateNativeMemory
                            MemoryBlockInitialization.ZeroInitialized
                            NativeBlockAlignment.malloc
                            (int total)
                            state

            state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.ManagedPointer ptrSrc) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "void* (nuint, nuint)"

    /// What `SystemNative_AlignedAlloc` and `SystemNative_AlignedRealloc` were asked for: the
    /// alignment to place the block at, which is `malloc`'s where that is larger than `alignment`, as
    /// in both C libraries, and the size as `allocationSizeArgument` gives it.
    ///
    /// CoreLib only ever passes an alignment that is a power of two no smaller than `sizeof(void*)`,
    /// and a size that is a multiple of it. Anything else is refused: the C libraries need not
    /// agree about it, and no caller has needed an answer.
    let private alignedRequestArguments
        (operation : string)
        (alignment : CliType)
        (size : CliType)
        : NativeBlockAlignment * int voption
        =
        let alignment =
            match allocationSizeArgument $"%s{operation} (alignment)" alignment with
            | ValueSome alignment when alignment >= 8 && System.Numerics.BitOperations.IsPow2 alignment -> alignment
            | ValueSome alignment ->
                failwith
                    $"%s{operation}: alignment %d{alignment} is not a power of two of at least sizeof(void*); CoreLib never passes one, and the C library's EINVAL answer is not modelled"
            | ValueNone ->
                failwith
                    $"%s{operation}: alignment %O{alignment} does not fit the interpreter's Int32 byte-count model; CoreLib passes one only with a size no smaller, which no caller has needed"

        let sizeBits = sizeArgument $"%s{operation} (size)" size

        // Measured with `aligned_alloc(64, 65)`: glibc 2.41 allocates, and Darwin answers EINVAL.
        if sizeBits % uint64<int> alignment <> 0UL then
            failwith
                $"%s{operation}: size %d{sizeBits} is not a multiple of the alignment %d{alignment}; CoreLib never passes one, and the C libraries need not agree about it (glibc allocates 65 bytes at an alignment of 64, and Darwin fails with EINVAL)"

        NativeBlockAlignment.ofBytes (max alignment NativeBlockAlignment.malloc.Bytes),
        allocationSizeArgument $"%s{operation} (size)" size

    let private alignedAlloc (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteUIntPtr state.TypeSystem.ConcreteTypes ; ConcreteUIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcretePointer _) ->
            // `void* SystemNative_AlignedAlloc(uintptr_t alignment, uintptr_t size)`
            // (pal_memory.c) is `aligned_alloc`, or `posix_memalign` where that is
            // missing: an uninitialised block, or null when the size cannot be
            // satisfied, as `SystemNative_Malloc` above.
            //
            // The alignment-mask model claims for the block only the 8-byte alignment
            // `malloc` guarantees (`ManagedPointerSource.tryContainerBase`): never
            // wrong, and a mask asking about the bits of a larger alignment is
            // refused, not answered.
            let operation = "SystemNative_AlignedAlloc"

            let alignment, size =
                alignedRequestArguments operation instruction.Arguments.[0] instruction.Arguments.[1]

            let ptrSrc, state =
                match size with
                | ValueNone -> ManagedPointerSource.Null, state
                | ValueSome size ->
                    IlMachineState.allocateNativeMemory MemoryBlockInitialization.Uninitialized alignment size state

            state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.ManagedPointer ptrSrc) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "void* (nuint, nuint)"

    /// Move the block `ptr` names to a new one of `newSize` bytes: what `realloc` and
    /// `SystemNative_AlignedRealloc` have in common. A null `ptr` names no block, so only allocates.
    /// A size that cannot be satisfied is a null result and ENOMEM, and leaves the old block as it was.
    let private reallocateBlock
        (ctx : NativeCallContext)
        (operation : string)
        (ptr : CliType)
        (alignment : NativeBlockAlignment)
        (newSize : int voption)
        (state : IlMachineState)
        : ManagedPointerSource * IlMachineState
        =
        let target =
            NativeCall.managedPointerOfPointerArgument operation "ptr" ptr
            |> NativeCall.tryResolveNativeHeapFreeTarget

        match target, newSize with
        | Error reason, _ -> failwith $"%s{operation}: %s{reason}"
        | Ok (Some block), ValueNone when not (NativeMemoryPool.isLive block (IlMachineState.getNativeMemoryPool state)) ->
            failwith $"%s{operation}: %O{block} is not a live native-heap block, so it cannot be reallocated"
        | Ok _, ValueNone -> ManagedPointerSource.Null, withErrnoOnly ctx UnixError.ENOMEM state
        | Ok None, ValueSome size ->
            IlMachineState.allocateNativeMemory MemoryBlockInitialization.Uninitialized alignment size state
        | Ok (Some block), ValueSome size -> IlMachineState.reallocateNativeMemory block alignment size state

    let private realloc (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer _ ; ConcreteUIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcretePointer _) ->
            // `void* SystemNative_Realloc(void* ptr, uintptr_t new_size)` (pal_memory.c) is
            // `realloc(ptr, new_size)`.
            let operation = "SystemNative_Realloc"

            let newSize =
                match allocationSizeArgument operation instruction.Arguments.[1] with
                | ValueSome 0 ->
                    failwith
                        $"%s{operation}: a size of 0 is not modelled: glibc frees the block and returns null, and Darwin returns a new empty block. CoreLib passes 1 instead"
                | newSize -> newSize

            let ptrSrc, state =
                reallocateBlock ctx operation instruction.Arguments.[0] NativeBlockAlignment.malloc newSize state

            state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.ManagedPointer ptrSrc) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "void* (void*, nuint)"

    let private alignedRealloc (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer _
            ConcreteUIntPtr state.TypeSystem.ConcreteTypes
            ConcreteUIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcretePointer _) ->
            // `void* SystemNative_AlignedRealloc(void* ptr, uintptr_t alignment, uintptr_t new_size)`
            // (pal_memory.c) is `SystemNative_AlignedAlloc`, a `memcpy` of the smaller of `new_size`
            // and `malloc_usable_size(ptr)`, and a `free`. The usable size may exceed the size that
            // was asked for, and so copy bytes past it; those hold garbage, as the bytes past the old
            // block's end do here.
            let operation = "SystemNative_AlignedRealloc"

            let alignment, newSize =
                alignedRequestArguments operation instruction.Arguments.[1] instruction.Arguments.[2]

            let ptrSrc, state =
                reallocateBlock ctx operation instruction.Arguments.[0] alignment newSize state

            state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.ManagedPointer ptrSrc) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "void* (void*, nuint, nuint)"

    let private dup (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcreteIntPtr state.TypeSystem.ConcreteTypes) ->
            // `intptr_t SystemNative_Dup(intptr_t oldfd)` (pal_io.c:351):
            // `fcntl(oldfd, F_DUPFD_CLOEXEC, 0)`, retried on EINTR, which the
            // call never answers here. So the lowest descriptor not in use,
            // sharing `oldFd`'s description, with FD_CLOEXEC. On EBADF it
            // returns -1 with errno set, so CoreLib's `Interop.CheckIo` raises an
            // IOException. `LastSystemError` holds the raw kernel errno; the BCL
            // converts it to the `Interop.Error` PAL enum via
            // `SystemNative_ConvertErrorPlatformToPal` before `CheckIo` switches
            // on it.
            let operation = "SystemNative_Dup"
            let oldFd = fdArgument operation instruction.Arguments.[0]

            let command =
                FcntlNumbering.duplicateCloseOnExec (SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform)

            let resultFd, state =
                let answer =
                    try
                        UnixDescriptor.fcntl (state.Kernel.Caller ctx.Thread) oldFd command 0 state.Kernel.System
                    with :? UnmodelledException as e ->
                        KernelRefusal.fail $"%s{operation}: fcntl(%d{oldFd}, F_DUPFD_CLOEXEC, 0) was refused" e

                match answer with
                | SyscallAnswer.Completed newFd, system -> newFd, withAnswered system state
                | SyscallAnswer.Failed error, system -> -1L, withErrno ctx error system state

            state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.NativeInt (NativeIntSource.Verbatim resultFd)) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "nint (nint)"

    let private close (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // `close(2)`: remove the fd from the per-process table and return 0.
            // On EBADF (fd not currently live) return -1 and set errno=EBADF, so
            // CoreLib's `Interop.CheckIo` raises an IOException, matching the
            // libc behaviour `Interop.Sys.Close` is written against. The native
            // shim silently retries EINTR (`pal_io.c` treats EINTR-on-close as
            // success); PawPrint doesn't model signals, so EINTR is unreachable
            // here. Per Unix convention, errno is left untouched on success.
            let operation = "SystemNative_Close"
            let fd = fdArgument operation instruction.Arguments.[0]

            let resultCode, state =
                match UnixDescriptor.close (state.Kernel.Caller ctx.Thread) fd state.Kernel.System with
                | SyscallAnswer.Completed _, system -> 0, withAnswered system state
                | SyscallAnswer.Failed error, system -> -1, withErrno ctx error system state

            state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim resultCode)) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (nint)"

    let private isAtomicNonInheritablePipeCreationSupported (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_IsAtomicNonInheritablePipeCreationSupported(void)`
        // (.NET 11's pal_io.c) is nothing but `return 1;` or `return 0;` under
        // `#if HAVE_PIPE2`: no errno and no state. CoreLib's binding marshals it
        // as a `bool`. `PipeFlagsPal.atomicNonInheritableCreation` records which
        // flavour's shim has `pipe2`.
        //
        // Its one reader, `Process.Start`'s `PrepareStandardHandles`, takes
        // `ProcessUtils.s_processStartLock` for writing around its pipe creation
        // when this answers 0, so that no child started meanwhile inherits a
        // pipe before `FD_CLOEXEC` is set on it.
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let supported = PipeFlagsPal.atomicNonInheritableCreation state.Kernel.UnixPlatform

            pushInt32 (if supported then 1 else 0) ctx
        | _ -> NativeCall.refuseDeclaration ctx "int ()"

    let private pipe (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_Pipe(int32_t pipeFds[2], int32_t flags)`
        // (pal_io.c): the runtime's flag screen, `pipe2`, and then, on .NET 11,
        // `O_NONBLOCK` on each end the flags name. CoreLib declares
        // the flags as its `Interop.Sys.PipeFlags` enum.
        | [ ConcretePointer _ ; NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "SystemNative_Pipe"
            let flags = NativeCall.int32Argument operation instruction.Arguments.[1]

            match
                PipeFlagsPal.decode
                    (EmulatedRuntime.ofCoreLib ctx.BaseClassTypes.Corelib)
                    state.Kernel.UnixPlatform
                    flags
            with
            | None ->
                // The shim's `default` arm: EINVAL without reaching the kernel,
                // and so without looking at the array.
                withErrnoOnly ctx UnixError.EINVAL state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim -1)) ctx.Thread
                |> NativeHandlerResult.completed
            | Some request ->

            let pipeFds = bufferPointerArgument operation "pipeFds" instruction.Arguments.[0]

            let answer =
                try
                    UnixPipe.pipe2
                        (state.Kernel.Caller ctx.Thread)
                        request.Pipe2Flags
                        (BufferPointer.toUserBuffer pipeFds)
                        state.Kernel.System
                with :? UnmodelledException as e ->
                    KernelRefusal.failAdvising
                        operation
                        (KernelRefusal.advising
                            [
                                BufferPointer.unmodelledHint pipeFds
                                "CoreLib passes a two-int array of its own, so a refusal of anything else is a hand-rolled P/Invoke's."
                            ])
                        e

            match answer with
            | Pipe2Answer.Failed error, system ->
                withErrno ctx error system state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim -1)) ctx.Thread
                |> NativeHandlerResult.completed
            | Pipe2Answer.Created (readFd, writeFd), system ->

            let destination =
                match BufferPointer.dereferenceable pipeFds with
                | Some destination -> destination
                | None ->
                    failwith
                        $"%s{operation}: the kernel made a pipe for an array that names no storage. Every such array is answered or refused before the pipe is made (this is an interpreter bug)."

            // The shim's nonblocking step: the read end, then the write end
            // only if the read end's succeeded. On a failure it closes both
            // ends, ignoring what the closes answer, and fails with the
            // `fcntl`'s errno; `pipe2` has filled the array by then, so it
            // names the closed descriptors either way.
            let caller = state.Kernel.Caller ctx.Thread

            let nonBlocking =
                [
                    if request.NonBlockingRead then
                        yield readFd
                    if request.NonBlockingWrite then
                        yield writeFd
                ]
                |> List.fold
                    (fun outcome fd ->
                        match outcome with
                        | Error _ -> outcome
                        | Ok system ->
                            // The system comes back on the failing arm too,
                            // as `SystemNative_FcntlSetIsNonBlocking`'s does.
                            match UnixDescriptor.setNonBlocking caller fd true system with
                            | SetNonBlockingAnswer.Set, system -> Ok system
                            | SetNonBlockingAnswer.Failed error, system -> Error (error, system)
                    )
                    (Ok system)

            let resultCode, state =
                match nonBlocking with
                | Ok system -> 0, withAnswered system state
                | Error (error, system) ->
                    let system =
                        [ readFd ; writeFd ]
                        |> List.fold (fun system fd -> UnixDescriptor.close caller fd system |> snd) system

                    -1, withErrno ctx error system state

            let bytes = Array.zeroCreate<byte> 8
            BinaryPrimitives.WriteInt32LittleEndian (bytes.AsSpan (0, 4), readFd)
            BinaryPrimitives.WriteInt32LittleEndian (bytes.AsSpan (4, 4), writeFd)

            state
            |> writeBytesThrough ctx operation destination (ImmutableArray.Create<byte> bytes)
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim resultCode)) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (int* pipeFds, int flags), where flags may be an enum over int"

    let private fcntlSetFD (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ; NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // `int32_t SystemNative_FcntlSetFD(intptr_t fd, int32_t flags)`
            // (pal_io.c:609): `fcntl(fd, F_SETFD, ConvertOpenFlags(flags))`,
            // retried on EINTR, which the call never answers here. The argument
            // goes through the *open* flags' conversion, PAL to platform, -1
            // for a word it does not know; the kernel then keeps the bits of it
            // that are descriptor flags. Returns 0, or -1-and-errno.
            let operation = "SystemNative_FcntlSetFD"
            let fd = fdArgument operation instruction.Arguments.[0]
            let palFlags = NativeCall.int32Argument operation instruction.Arguments.[1]

            let argument =
                OpenFlagsPal.decode
                    (EmulatedRuntime.ofCoreLib ctx.BaseClassTypes.Corelib)
                    state.Kernel.UnixPlatform
                    palFlags
                |> Option.defaultValue -1

            let code, state =
                let answer =
                    try
                        UnixDescriptor.fcntl
                            (state.Kernel.Caller ctx.Thread)
                            fd
                            FcntlNumbering.SetDescriptorFlags
                            argument
                            state.Kernel.System
                    with :? UnmodelledException as e ->
                        KernelRefusal.fail $"%s{operation}: fcntl(%d{fd}, F_SETFD, 0x%x{argument}) was refused" e

                match answer with
                | SyscallAnswer.Completed _, system -> 0, withAnswered system state
                | SyscallAnswer.Failed error, system -> -1, withErrno ctx error system state

            state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim code)) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (nint fd, int flags), where flags may be an enum over int"

    let private fcntlGetFD (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // `int32_t SystemNative_FcntlGetFD(intptr_t fd)` (pal_io.c:616):
            // `fcntl(fd, F_GETFD)`, the descriptor's flags, or -1-and-errno.
            // `SafeSocketHandle` reads it as it closes a socket that a call is
            // still using: a descriptor without FD_CLOEXEC, which another
            // process may share, is left alone.
            let operation = "SystemNative_FcntlGetFD"
            let fd = fdArgument operation instruction.Arguments.[0]

            let code, state =
                let answer =
                    try
                        UnixDescriptor.fcntl
                            (state.Kernel.Caller ctx.Thread)
                            fd
                            FcntlNumbering.GetDescriptorFlags
                            0
                            state.Kernel.System
                    with :? UnmodelledException as e ->
                        KernelRefusal.fail $"%s{operation}: fcntl(%d{fd}, F_GETFD) was refused" e

                match answer with
                | SyscallAnswer.Completed flags, system -> int flags, withAnswered system state
                | SyscallAnswer.Failed error, system -> -1, withErrno ctx error system state

            state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim code)) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (nint)"

    /// The guest's answer to a call that returns what the system call did, or -1 and an errno.
    let private completeSyscall
        (ctx : NativeCallContext)
        (answer : SyscallAnswer)
        (system : UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>)
        (state : IlMachineState)
        : NativeHandlerResult
        =
        let code, state =
            match answer with
            | SyscallAnswer.Completed code -> Checked.int32<int64> code, withAnswered system state
            | SyscallAnswer.Failed error -> -1, withErrno ctx error system state

        state
        |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim code)) ctx.Thread
        |> NativeHandlerResult.completed

    let private fSync (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // `int32_t SystemNative_FSync(intptr_t fd)` (pal_io.c): an EINTR-retrying `fsync(2)`,
            // which on Darwin is only what follows an `fcntl(F_FULLFSYNC)` that failed. If the
            // `fsync` then succeeds, errno still holds the first call's failure.
            let operation = "SystemNative_FSync"
            let fd = fdArgument operation instruction.Arguments.[0]
            let caller = state.Kernel.Caller ctx.Thread

            let answer, system, state =
                try
                    let fsync
                        (system : UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>)
                        (state : IlMachineState)
                        =
                        UnixDescriptor.fsync caller fd system, system, state

                    match SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform with
                    | SimulatedUnixFlavour.Linux -> fsync state.Kernel.System state
                    | SimulatedUnixFlavour.Darwin ->
                        match UnixDescriptor.fcntl caller fd FcntlNumbering.DarwinFullSync 0 state.Kernel.System with
                        | SyscallAnswer.Completed _ as answer, system -> answer, system, state
                        | SyscallAnswer.Failed error, system -> withErrno ctx error system state |> fsync system
                with :? UnmodelledException as e ->
                    KernelRefusal.fail $"%s{operation}: fd %d{fd}" e

            completeSyscall ctx answer system state
        | _ -> NativeCall.refuseDeclaration ctx "int (nint)"

    let private sync (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Void ->
            // `void SystemNative_Sync(void)` (pal_io.c): `sync(2)`, which cannot fail and reports
            // nothing. This machine never loses power, so there is nothing for it to save.
            NativeHandlerResult.completed state
        | _ -> NativeCall.refuseDeclaration ctx "void ()"

    let private fAllocate (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int64
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int64 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // `int32_t SystemNative_FAllocate(intptr_t fd, int64_t offset, int64_t length)`
            // (pal_io.c): on Linux `fallocate(FALLOC_FL_KEEP_SIZE)`, and on Darwin
            // `fcntl(F_PREALLOCATE)`, each behind an EINTR retry. The shipped release build
            // compiles out its assertion that `offset` is 0. `SafeFileHandle.Init` calls it for a
            // file created with a preallocation size.
            let operation = "SystemNative_FAllocate"
            let fd = fdArgument operation instruction.Arguments.[0]
            let offset = NativeCall.int64Argument operation instruction.Arguments.[1]
            let length = NativeCall.int64Argument operation instruction.Arguments.[2]
            let caller = state.Kernel.Caller ctx.Thread

            let answer, system =
                try
                    match SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform with
                    | SimulatedUnixFlavour.Linux ->
                        let keepSize = 1
                        UnixDescriptor.fallocate caller fd keepSize offset length state.Kernel.System
                    | SimulatedUnixFlavour.Darwin when offset <> 0L ->
                        failwith
                            $"%s{operation}: offset %d{offset}: PawPrint does not know what Darwin's F_PREALLOCATE makes of an offset other than 0 from the end of the file's storage"
                    | SimulatedUnixFlavour.Darwin -> UnixDescriptor.preallocate caller fd length state.Kernel.System
                with :? UnmodelledException as e ->
                    KernelRefusal.fail $"%s{operation}: fd %d{fd}, offset %d{offset}, length %d{length}" e

            completeSyscall ctx answer system state
        | _ -> NativeCall.refuseDeclaration ctx "int (nint fd, long offset, long length)"

    let private lockFileRegion (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int64
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int64
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int16 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // `int32_t SystemNative_LockFileRegion(intptr_t fd, int64_t offset, int64_t length,
            // int16_t lockType)` (pal_io.c): an EINTR-retrying `fcntl(F_SETLK)` of bytes counted
            // from the start of the file. `FileStream.Lock` and `FileStream.Unlock` call it, but
            // not on an Apple platform, where they throw instead.
            let operation = "SystemNative_LockFileRegion"
            let offset = NativeCall.int64Argument operation instruction.Arguments.[1]
            let length = lazy (NativeCall.int64Argument operation instruction.Arguments.[2])

            // Ahead of the descriptor, which the C has not looked at yet, as it has not at the length
            // when the offset is negative.
            if offset < 0L || length.Force () < 0L then
                withErrnoOnly ctx UnixError.EINVAL state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim -1)) ctx.Thread
                |> NativeHandlerResult.completed
            else

            let fd = fdArgument operation instruction.Arguments.[0]
            let length = length.Force ()

            let lock =
                {
                    Type =
                        NativeCall.int16Argument operation instruction.Arguments.[3]
                        |> RecordLockPal.toPlatform (SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform)
                    Whence = 0s
                    Start = offset
                    Length = length
                }

            let answer, system =
                try
                    UnixDescriptor.setRecordLock
                        (state.Kernel.Caller ctx.Thread)
                        fd
                        (RecordLockPointer.Readable lock)
                        state.Kernel.System
                with
                | :? UnmodelledException
                | :? PlatformNotSupportedException as e ->
                    KernelRefusal.fail $"%s{operation}: fd %d{fd}, offset %d{offset}, length %d{length}" e

            completeSyscall ctx answer system state
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "int (nint fd, long offset, long length, short lockType), where lockType may be an enum over short"

    /// `SystemNative_FcntlGetPipeSz` and `SystemNative_FcntlSetPipeSz` (pal_io.c): an
    /// EINTR-retrying `fcntl(2)` of Linux's `command`, for which Darwin's headers have no name, so
    /// its shim answers `ENOTSUP` whatever the descriptor.
    let private pipeSizeCall
        (ctx : NativeCallContext)
        (operation : string)
        (command : int)
        (argument : int)
        : NativeHandlerResult
        =
        let state = ctx.State

        let answer, system =
            match SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform with
            | SimulatedUnixFlavour.Darwin -> SyscallAnswer.Failed UnixError.ENOTSUP, state.Kernel.System
            | SimulatedUnixFlavour.Linux ->
                let fd = fdArgument operation ctx.Instruction.Arguments.[0]

                try
                    UnixDescriptor.fcntl (state.Kernel.Caller ctx.Thread) fd command argument state.Kernel.System
                with :? UnmodelledException as e ->
                    KernelRefusal.fail $"%s{operation}: fd %d{fd}, argument %d{argument}" e

        completeSyscall ctx answer system state

    let private fcntlGetPipeSz (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            pipeSizeCall ctx "SystemNative_FcntlGetPipeSz" FcntlNumbering.LinuxGetPipeSize 0
        | _ -> NativeCall.refuseDeclaration ctx "int (nint)"

    let private fcntlSetPipeSz (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "SystemNative_FcntlSetPipeSz"

            NativeCall.int32Argument operation instruction.Arguments.[1]
            |> pipeSizeCall ctx operation FcntlNumbering.LinuxSetPipeSize
        | _ -> NativeCall.refuseDeclaration ctx "int (nint fd, int size)"

    let private fcntlSetIsNonBlocking (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32 | ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Boolean) ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // `int32_t SystemNative_FcntlSetIsNonBlocking(intptr_t fd,
            // int32_t isNonBlocking)` (pal_io.c:655): `fcntl(F_GETFL)`, toggle
            // `O_NONBLOCK`, `fcntl(F_SETFL)`, which is
            // `UnixDescriptor.setNonBlocking`. Returns 0, or -1-and-errno; any
            // nonzero second argument sets. The modelled targets draw two
            // errnos: EBADF from `F_GETFL` on a dead descriptor, and Darwin's
            // ENOTTY from `F_SETFL` on a kqueue.
            //
            // CoreLib declares the second parameter `int`. A guest may declare it
            // `bool`, which CoreCLR marshals by default as a four-byte `BOOL`.
            let operation = "SystemNative_FcntlSetIsNonBlocking"
            let fd = fdArgument operation instruction.Arguments.[0]

            let isNonBlocking =
                match CliType.unwrapPrimitiveLikeDeep instruction.Arguments.[1] with
                | CliType.Bool b -> b <> 0uy
                | _ -> NativeCall.int32Argument operation instruction.Arguments.[1] <> 0

            let complete (code : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim code)) ctx.Thread
                |> NativeHandlerResult.completed

            let answer, unix =
                UnixDescriptor.setNonBlocking (state.Kernel.Caller ctx.Thread) fd isNonBlocking state.Kernel.System

            // The system comes back on the failing arm too: on one flavour the
            // event port's bit toggles and the call reports a failure anyway.
            let state = state.MapKernel (EmulatedKernel.withUnix unix)

            match answer with
            | SetNonBlockingAnswer.Set -> complete 0 state
            | SetNonBlockingAnswer.Failed error -> withErrnoOnly ctx error state |> complete (-1)
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "int (nint fd, int isNonBlocking), where isNonBlocking may be a bool, or may be an enum over int"

    let private fcntlGetIsNonBlocking (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ; ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // `int32_t SystemNative_FcntlGetIsNonBlocking(intptr_t fd,
            // int32_t* isNonBlocking)` (pal_io.c:677). A NULL out-pointer is
            // answered with `Error_EFAULT` — the PAL *enum* value, from a
            // function whose other answers are 0 or -1-and-errno; faithful to
            // the C, odd as it is. On failure the C stores 0 through the
            // pointer before returning -1, and the only failure the modelled
            // targets can produce is EBADF.
            let operation = "SystemNative_FcntlGetIsNonBlocking"

            let outArgument =
                bufferPointerArgument operation "isNonBlocking" instruction.Arguments.[1]

            let complete (code : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim code)) ctx.Thread
                |> NativeHandlerResult.completed

            // The NULL screen precedes everything, including any look at `fd`:
            // the C tests the pointer before its first `fcntl`, so a null
            // pointer with a nonsensical descriptor is EFAULT, not EBADF.
            match outArgument with
            | BufferPointer.RawAddress 0UL -> complete (UnixErrorPal.toPal UnixError.EFAULT) state
            | _ ->

            let fd = fdArgument operation instruction.Arguments.[0]
            let outCell = requireStorage operation "isNonBlocking" outArgument

            let store (value : int) (state : IlMachineState) : IlMachineState =
                let bytes = Array.zeroCreate<byte> 4
                BinaryPrimitives.WriteInt32LittleEndian (System.Span<byte> bytes, value)
                writeBytesThrough ctx operation outCell (ImmutableArray.CreateRange bytes) state

            // `fcntl(F_GETFL)`, and its `O_NONBLOCK`.
            match UnixDescriptor.isNonBlocking (state.Kernel.Caller ctx.Thread) fd state.Kernel.System with
            | None ->
                // The C stores 0 through the pointer before returning -1, and the
                // only failure the modelled targets can produce is EBADF.
                withErrnoOnly ctx UnixError.EBADF state |> store 0 |> complete (-1)
            | Some isNonBlocking -> state |> store (if isNonBlocking then 1 else 0) |> complete 0
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, int*)"

    let private socket (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_Socket(int32_t addressFamily, int32_t socketType,
        // int32_t protocolType, intptr_t* createdSocket)` (pal_networking.c:2812).
        //
        // CoreLib declares the first three parameters `int`, and a guest may
        // declare them as `AddressFamily`, `SocketType` and `ProtocolType`.
        //
        // Returns a PAL `Interop.Error` rather than -1-and-errno. The C's own
        // pre-syscall screens set no errno; a failed `socket(2)` sets it, and
        // the shim leaves it set.
        | [ NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32
            ConcretePointer _ ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "SystemNative_Socket"

            let palAddressFamily = NativeCall.int32Argument operation instruction.Arguments.[0]
            let palSocketType = NativeCall.int32Argument operation instruction.Arguments.[1]
            let palProtocolType = NativeCall.int32Argument operation instruction.Arguments.[2]

            let createdSocketArgument =
                bufferPointerArgument operation "createdSocket" instruction.Arguments.[3]

            match createdSocketArgument with
            | BufferPointer.RawAddress 0UL ->
                // The wrapper's first screen, ahead of every conversion, and it
                // stores nothing — the `*createdSocket = -1` assignments below
                // belong to the three conversion failures, not to this.
                state
                |> IlMachineState.pushToEvalStack'
                    (EvalStackValue.Int32 (Int32Source.Verbatim (UnixErrorPal.toPal UnixError.EFAULT)))
                    ctx.Thread
                |> NativeHandlerResult.completed
            | _ ->

            match BufferPointer.dereferenceable createdSocketArgument with
            | None ->
                // Deliberately *not* EFAULT, for the reason
                // `SystemNative_CreateSocketEventPort` gives: a non-null address
                // naming no storage passes the wrapper's null check, so the real
                // code runs on and faults storing through it — a SIGSEGV that
                // kills the process, not an error code the guest can catch.
                failwith
                    $"%s{operation}: `createdSocket` is %O{createdSocketArgument}, which is not null but names no storage. The C screens only `createdSocket == NULL`, so a real run would store through this address and fault; PawPrint does not model that fault. Pass a real out-parameter."
            | Some createdSocket ->

            // `*createdSocket = <fd>`, as an `intptr_t`: eight bytes, little-endian
            // on both architectures PawPrint models.
            let storeCreatedSocket (value : int64) (state : IlMachineState) : IlMachineState =
                let bytes = Array.zeroCreate<byte> 8
                BinaryPrimitives.WriteInt64LittleEndian (Span<byte> bytes, value)
                writeBytesThrough ctx operation createdSocket (ImmutableArray.CreateRange bytes) state

            let completeWith (palError : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
                |> NativeHandlerResult.completed

            match
                SocketArgumentsPal.socketArguments
                    state.Kernel.UnixPlatform
                    palAddressFamily
                    palSocketType
                    palProtocolType
            with
            | Error screen ->
                // Each of the three screens stores -1 before returning, so a
                // caller that ignores the return code sees an invalid handle
                // rather than whatever was in the variable. No syscall ran, so
                // errno is untouched.
                state
                |> storeCreatedSocket -1L
                |> completeWith (UnixErrorPal.toPal (SocketArgumentScreen.error screen))
            | Ok (domain, socketType, protocol) ->

            let created =
                try
                    UnixSocket.socket (state.Kernel.Caller ctx.Thread) domain socketType protocol state.Kernel.System
                with :? UnmodelledException as e ->
                    KernelRefusal.fail
                        $"%s{operation}: PAL address family %d{palAddressFamily}, type %d{palSocketType} and protocol %d{palProtocolType} pass every screen the native shim applies, so a real run would call socket(%d{domain}, 0x%x{socketType}, %d{protocol}), and WoofWare.PosixKernel has no answer"
                        e

            match created with
            | DescriptorAnswer.Failed error, unix ->
                // `*createdSocket = socket(...)` stores the failed call's -1,
                // and `socket(2)` leaves its errno for `Marshal.GetLastSystemError`
                // to read; the shim returns the PAL conversion of it.
                state
                |> withErrno ctx error unix
                |> storeCreatedSocket -1L
                |> completeWith (UnixErrorPal.toPal error)
            | DescriptorAnswer.Returned fd, unix ->

            // `#ifndef SOCK_CLOEXEC`, which is Darwin: `fcntl(fd, F_SETFD,
            // FD_CLOEXEC)`, its failure ignored. On Linux the type carried
            // SOCK_CLOEXEC.
            let unix =
                match SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform with
                | SimulatedUnixFlavour.Linux -> unix
                | SimulatedUnixFlavour.Darwin ->
                    let answer =
                        try
                            UnixDescriptor.fcntl
                                (state.Kernel.Caller ctx.Thread)
                                fd
                                FcntlNumbering.SetDescriptorFlags
                                FcntlNumbering.CloseOnExec
                                unix
                        with :? UnmodelledException as e ->
                            KernelRefusal.fail $"%s{operation}: fcntl(%d{fd}, F_SETFD, FD_CLOEXEC) was refused" e

                    match answer with
                    | _, unix -> unix

            state.MapKernel (EmulatedKernel.withUnix unix)
            |> storeCreatedSocket (int64 fd)
            |> completeWith UnixErrorPal.palSuccess
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "int (int addressFamily, int socketType, int protocolType, nint* createdSocket), which may return an enum over int, and where addressFamily, socketType and protocolType may each be an enum over int"

    let private bind (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_Bind(intptr_t socket, int32_t protocolType,
        // uint8_t* socketAddress, int32_t socketAddressLen)`
        // (pal_networking.c:1760).
        //
        // The C screens a null blob and a negative length, then, when its
        // `protocolType` argument is PT_TCP, calls
        // `setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &1, sizeof(int))` and ignores
        // the answer, and then calls `bind(2)`. Both screens precede
        // `ToFileDescriptor`, so they beat EBADF.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "SystemNative_Bind"
            let fd = fdArgument operation instruction.Arguments.[0]
            let palProtocolType = NativeCall.int32Argument operation instruction.Arguments.[1]
            let declaredLength = NativeCall.int32Argument operation instruction.Arguments.[3]

            let addressArgument =
                bufferPointerArgument operation "socketAddress" instruction.Arguments.[2]

            let complete (palError : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
                |> NativeHandlerResult.completed

            match addressArgument with
            | BufferPointer.RawAddress 0UL -> complete (UnixErrorPal.toPal UnixError.EFAULT) state
            | _ ->

            if declaredLength < 0 then
                complete (UnixErrorPal.toPal UnixError.EFAULT) state
            else

            let platform = state.Kernel.UnixPlatform

            let failFromSyscall (error : UnixError) (state : IlMachineState) : NativeHandlerResult =
                let raw =
                    UnixError.toRawErrnoUnder (SimulatedUnixPlatform.rawErrnoNumbering platform) error

                state.MapKernel (EmulatedKernel.withLastSystemError ctx.Thread raw)
                |> complete (UnixErrorPal.toPal error)

            // The library says why no kernel answer exists; PawPrint says which
            // argument carried a buffer it cannot represent, and how a guest
            // could be holding such a socket, which is a fact about CoreLib
            // rather than about any kernel.
            let refusing (e : exn) : 'a =
                let reachedBy =
                    match socketOf fd state.Kernel with
                    | Some socket when socket.Domain = SocketDomain.Unix ->
                        "That belongs with the filesystem work (issue #956), not here."
                    | Some _
                    | None -> ""

                KernelRefusal.failAdvising
                    $"%s{operation}: fd %d{fd}"
                    (KernelRefusal.advising [ BufferPointer.unmodelledHint addressArgument ; reachedBy ])
                    e

            // The shim's `setsockopt`. Its value is the shim's own stack `int`,
            // so the value buffer is real storage holding 1 and its length is
            // `sizeof(int)`. The shim ignores the answer, but a failure still
            // sets errno. Every descriptor on which this `setsockopt` fails is
            // one on which the `bind(2)` below fails too and overwrites errno,
            // so no guest can yet read the value recorded here.
            let state =
                if not (SocketArgumentsPal.isTcpProtocolType palProtocolType) then
                    state
                else

                let level = SimulatedUnixPlatform.socketOptionLevel platform
                let optionName = SimulatedUnixPlatform.reuseAddressOption platform
                let sizeOfInt = 4u
                let unix = state.Kernel.System

                // Linux refuses the option on a connected socket in TIME_WAIT,
                // which a PT_TCP bind of one reaches; the bind itself then
                // answers EINVAL.
                let answer =
                    try
                        match
                            UnixSocket.setsockopt
                                (state.Kernel.Caller ctx.Thread)
                                fd
                                level
                                optionName
                                (UserBuffer.Mapped KernelAddress.ByValue)
                                sizeOfInt
                                unix
                        with
                        | CallProgress.Answered answer -> answer
                        | CallProgress.NeedsCopyIn paused ->
                            UnixSocket.setsockoptWithValue
                                (ImmutableArray.CreateRange (SimulatedUnixPlatform.encodeCInt platform 1))
                                paused
                    with :? UnmodelledException as e ->
                        KernelRefusal.fail
                            $"%s{operation}: fd %d{fd}: the shim sets SO_REUSEADDR through its own stack buffer before bind(2), and that was refused"
                            e

                match answer with
                | SetSockOptAnswer.Set, unix -> state.MapKernel (EmulatedKernel.withUnix unix)
                | SetSockOptAnswer.Failed error, unix ->
                    let raw =
                        UnixError.toRawErrnoUnder (SimulatedUnixPlatform.rawErrnoNumbering platform) error

                    state.MapKernel (
                        EmulatedKernel.withUnix unix
                        >> EmulatedKernel.withLastSystemError ctx.Thread raw
                    )

            // `bind(2)`'s buffer, not the wrapper's: the C never dereferences it
            // itself, so an address naming no storage faults in the *kernel* and
            // comes back as EFAULT rather than killing the process, which is what
            // the kernel answers before the copy. The opposite of
            // `SystemNative_CreateSocketEventPort`'s out-parameter, which the
            // wrapper itself dereferences and `requireStorage` refuses for.
            let answer, unix =
                try
                    match
                        UnixSocket.bind
                            (state.Kernel.Caller ctx.Thread)
                            fd
                            (BufferPointer.toUserBuffer addressArgument)
                            (uint32 declaredLength)
                            state.Kernel.System
                    with
                    // The kernel never touches the buffer on this path, so
                    // nothing is read.
                    | CallProgress.Answered answer -> answer
                    | CallProgress.NeedsCopyIn paused ->
                        let range = PausedBind.copyRange paused

                        UnixSocket.bindWithAddress
                            (copiedSockaddr ctx operation addressArgument range.ByteCount state)
                            paused
                with :? UnmodelledException as e ->
                    refusing e

            let state = state.MapKernel (EmulatedKernel.withUnix unix)

            match answer with
            | BindAnswer.Failed error -> failFromSyscall error state
            | BindAnswer.Bound _ -> complete UnixErrorPal.palSuccess state
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "int (nint socket, int protocolType, byte* socketAddress, int socketAddressLen), which may return an enum over int, and where protocolType may be an enum over int"

    let private listen (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_Listen(intptr_t socket, int32_t backlog)`
        // (pal_networking.c:1892). No screens of its own: it is `listen(2)`,
        // which is why this handler is nothing but the errno write.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "SystemNative_Listen"
            let fd = fdArgument operation instruction.Arguments.[0]
            let backlog = NativeCall.int32Argument operation instruction.Arguments.[1]

            let complete (palError : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
                |> NativeHandlerResult.completed

            let answer, unix =
                try
                    UnixSocket.listen (state.Kernel.Caller ctx.Thread) fd backlog state.Kernel.System
                with :? UnmodelledException as e ->
                    // The library says why no kernel answer exists; PawPrint
                    // says how a guest could be holding such a socket, which
                    // is a fact about CoreLib rather than about any kernel.
                    let reachedBy =
                        match socketOf fd state.Kernel with
                        | Some socket when socket.Domain = SocketDomain.Inet6 ->
                            "A managed guest reaches an IPv6 listener by listening on an IPv6 or dual-mode `Socket`, such as one bound to IPAddress.IPv6Any; one bound to an IPv4 address is an IPv4 socket, which listens."
                        | Some socket when socket.Domain = SocketDomain.Unix ->
                            "That belongs with the filesystem work (issue #956), not here."
                        | Some _
                        | None -> ""

                    KernelRefusal.failAdvising $"%s{operation}: fd %d{fd}" reachedBy e

            let state = state.MapKernel (EmulatedKernel.withUnix unix)

            match answer with
            | ListenAnswer.Listening _ -> complete UnixErrorPal.palSuccess state
            | ListenAnswer.Failed error ->
                // `listen(2)`'s own answers, so each leaves the platform errno
                // for a `SetLastError=true` caller: measured 9 for a closed
                // descriptor on both, and 95 on Linux against 102 on Darwin for
                // a datagram socket.
                let raw =
                    UnixError.toRawErrnoUnder (SimulatedUnixPlatform.rawErrnoNumbering state.Kernel.UnixPlatform) error

                state.MapKernel (EmulatedKernel.withLastSystemError ctx.Thread raw)
                |> complete (UnixErrorPal.toPal error)
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, int), which may return an enum over int"

    let private accept (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_Accept(intptr_t socket, uint8_t* socketAddress,
        // int32_t* socketAddressLen, intptr_t* acceptedSocket)`
        // (pal_networking.c:1705).
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ; ConcretePointer _ ; ConcretePointer _ ; ConcretePointer _ ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "SystemNative_Accept"

            let addressArgument =
                bufferPointerArgument operation "socketAddress" instruction.Arguments.[1]

            let lengthArgument =
                bufferPointerArgument operation "socketAddressLen" instruction.Arguments.[2]

            let acceptedArgument =
                bufferPointerArgument operation "acceptedSocket" instruction.Arguments.[3]

            let complete (palError : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
                |> NativeHandlerResult.completed

            // Answer the call from the library's outcome. `declaredLength` is the
            // shim's own `socklen_t addrLen`, which it copies out of
            // `*socketAddressLen` before calling `accept4` and writes back after:
            // the kernel reads and writes that local, never the guest's cell.
            // The library says why no kernel answer exists; PawPrint says which
            // argument carried a buffer it cannot represent, and how a guest
            // could be holding such a socket, which is a fact about CoreLib
            // rather than about any kernel. Every answer the C gets stores
            // through `acceptedSocket`, so a stray pointer there is reported
            // ahead of the refusal, as it is ahead of any answer.
            let refusing (fd : int) (e : exn) : 'a =
                requireStorage operation "acceptedSocket" acceptedArgument
                |> ignore<ManagedPointerSource>

                let reachedBy =
                    match socketOf fd state.Kernel with
                    | Some socket when socket.Domain = SocketDomain.Inet6 ->
                        "A managed guest reaches this by accepting on an IPv6 or dual-mode `Socket`, which cannot be listening here: `SystemNative_Listen` refuses an IPv6 socket."
                    | Some socket when socket.Domain = SocketDomain.Unix ->
                        "That belongs with the filesystem work (issue #956), not here."
                    | Some _
                    | None -> ""

                let unmapped =
                    match addressArgument with
                    | BufferPointer.RawAddress _ -> $"`socketAddress` is %O{addressArgument}; pass a real buffer."
                    | BufferPointer.Storage _
                    | BufferPointer.Symbolic _
                    | BufferPointer.Unstatable _ -> ""

                KernelRefusal.failAdvising
                    $"%s{operation}: fd %d{fd}"
                    (KernelRefusal.advising [ BufferPointer.unmodelledHint addressArgument ; unmapped ; reachedBy ])
                    e

            let settle
                (fd : int)
                (declaredLength : int)
                (outcome : AcceptOutcome * UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>)
                : NativeHandlerResult
                =
                // The C touches both of these only once `accept4` has returned,
                // so a call that sleeps must not resolve them: a guest whose
                // accept never returns never faults on a stray pointer.
                let lengthCell = lazy (requireStorage operation "socketAddressLen" lengthArgument)

                // Resolved ahead of every answer the kernel returns: each of them
                // stores through `acceptedSocket` -- the C writes -1 there on
                // every syscall failure, before returning the PAL error -- so a
                // stray pointer is the SIGSEGV `requireStorage` explains,
                // whichever answer it would have accompanied. The address buffer
                // is different: the kernel writes it only on *success*, so it is
                // resolved below and only when there is something to write.
                let acceptedCell = lazy (requireStorage operation "acceptedSocket" acceptedArgument)

                // A sleep, or a signal ending one, returns nothing to the C, which
                // either is still in `accept4` or calls it again.
                match outcome with
                | AcceptOutcome.WouldBlock _, _
                | AcceptOutcome.Interrupted, _ -> ()
                | AcceptOutcome.Failed _, _
                | AcceptOutcome.DroppedConnection _, _
                | AcceptOutcome.Accepted _, _ -> acceptedCell.Force () |> ignore<ManagedPointerSource>

                let failFromSyscall (error : UnixError) (state : IlMachineState) : NativeHandlerResult =
                    let raw =
                        UnixError.toRawErrnoUnder
                            (SimulatedUnixPlatform.rawErrnoNumbering state.Kernel.UnixPlatform)
                            error

                    let bytes = Array.zeroCreate<byte> 8
                    BinaryPrimitives.WriteInt64LittleEndian (Span<byte> bytes, -1L)

                    writeBytesThrough ctx operation (acceptedCell.Force ()) (ImmutableArray.CreateRange bytes) state
                    |> fun state -> state.MapKernel (EmulatedKernel.withLastSystemError ctx.Thread raw)
                    |> complete (UnixErrorPal.toPal error)

                match outcome with
                // A signal ended the sleep. The shim's `accept4` loop calls again
                // after EINTR, and a restart calls again with no EINTR.
                | AcceptOutcome.Interrupted, system ->
                    callAgainAfterSignal
                        ctx
                        operation
                        (Some (NativeLocals.AcceptAddressLength declaredLength))
                        system
                        state
                | AcceptOutcome.Failed error, system ->
                    // A first call's failure changes nothing, but a finishing
                    // call's clears the task's park: under Darwin, an accept a
                    // close has ended answers ECONNABORTED from its park.
                    state.MapKernel (EmulatedKernel.withUnix system) |> failFromSyscall error
                | AcceptOutcome.DroppedConnection error, system ->
                    // Only a negative length drops a connection, and the shim
                    // answers that itself before calling `accept4`, so no
                    // guest reaches this. Answered as the kernel answers all
                    // the same: the connection has gone, which the system
                    // records.
                    state.MapKernel (EmulatedKernel.withUnix system) |> failFromSyscall error
                | AcceptOutcome.WouldBlock _, system ->
                    // Park re-entrantly, as `SystemNative_Poll` does: the native
                    // frame stays and the caller's program counter still names the
                    // call, so a wake re-enters this handler, which finishes the
                    // call from the task's park record and writes the answer
                    // through the caller's own pointers. Nothing is written before
                    // the kernel returns, as the C writes nothing either.
                    state.MapKernel (EmulatedKernel.withUnix system)
                    |> Scheduler.parkInSyscall ctx.Thread
                    |> NativeHandlerResult.blockedRetainingFrame
                | AcceptOutcome.Accepted (acceptedFd, address), unix ->

                let copiedOut, reportedLength =
                    match address with
                    | PeerAddressCopy.Written (copiedOut, reportedLength) -> copiedOut, reportedLength
                    | PeerAddressCopy.NotRequested ->
                        failwith
                            $"%s{operation}: the kernel accepted fd %d{acceptedFd} without writing the peer address, which it does only for a NULL destination, yet the shim screens a NULL destination out before calling accept (this is an interpreter bug)."

                let unix =
                    match SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform with
                    // `accept4(..., SOCK_CLOEXEC)` made the socket with
                    // FD_CLOEXEC set, and without O_NONBLOCK, which Linux's
                    // accepted socket never inherits; the shim does nothing
                    // more to it. A signal the thread owes is taken as the call
                    // returns, with the socket already as the shim leaves it.
                    | SimulatedUnixFlavour.Linux -> unix
                    | SimulatedUnixFlavour.Darwin ->

                    // The shim sets both flags with `fcntl` after `accept`
                    // returns, which a signal owed on that return would follow.
                    if UnixSignal.owesReturn (state.Kernel.Caller ctx.Thread) unix then
                        failwith
                            $"%s{operation}: thread %O{ctx.Thread}'s accept took a connection, fd %d{acceptedFd}, with a signal to deliver, but under Darwin such a signal interrupts the call and the connection stays queued (this is a bug in the kernel library)."

                    // `fcntl(F_SETFD, FD_CLOEXEC)`, closing the socket if that
                    // fails, which it cannot on a socket the kernel has just
                    // made.
                    let unix =
                        match
                            UnixDescriptor.fcntl
                                (state.Kernel.Caller ctx.Thread)
                                acceptedFd
                                FcntlNumbering.SetDescriptorFlags
                                FcntlNumbering.CloseOnExec
                                unix
                        with
                        | SyscallAnswer.Completed _, unix -> unix
                        | other ->
                            failwith
                                $"%s{operation}: setting FD_CLOEXEC on the accepted socket, fd %d{acceptedFd}, answered %A{other}; fcntl(F_SETFD) fails on no open descriptor (this is an interpreter bug)."

                    // `#if !defined(__linux__)`: "On macOS and FreeBSD new socket
                    // inherits flags from accepting fd. Our socket code expects new
                    // socket to be in blocking mode by default"
                    // (pal_networking.c:1736). The shim closes the accepted
                    // socket if the `fcntl` fails, which it cannot on a socket the
                    // kernel has just made.
                    match UnixDescriptor.setNonBlocking (state.Kernel.Caller ctx.Thread) acceptedFd false unix with
                    | SetNonBlockingAnswer.Set, unix -> unix
                    | SetNonBlockingAnswer.Failed error, _ ->
                        failwith
                            $"%s{operation}: clearing O_NONBLOCK on the accepted socket, fd %d{acceptedFd}, failed with %O{error}; fcntl(F_SETFL) fails on no socket (this is an interpreter bug)."

                let state = state.MapKernel (EmulatedKernel.withUnix unix)

                let state =
                    if copiedOut.IsEmpty then
                        // A call that writes nothing never resolves the destination,
                        // which is why a declared length of zero succeeds through a
                        // pointer naming no storage.
                        state
                    else
                        let storage =
                            match BufferPointer.dereferenceable addressArgument with
                            | Some storage -> storage
                            | None ->
                                failwith
                                    $"%s{operation}: `socketAddress` is %O{addressArgument}, which names no storage, yet the library accepted a connection rather than refusing the copy-out. This is an interpreter bug."

                        writeBytesThrough ctx operation storage copiedOut state

                let reported = Array.zeroCreate<byte> 4
                BinaryPrimitives.WriteInt32LittleEndian (System.Span<byte> reported, reportedLength)

                let acceptedBytes = Array.zeroCreate<byte> 8
                BinaryPrimitives.WriteInt64LittleEndian (System.Span<byte> acceptedBytes, int64 acceptedFd)

                state
                |> writeBytesThrough ctx operation (lengthCell.Force ()) (ImmutableArray.CreateRange reported)
                |> writeBytesThrough ctx operation (acceptedCell.Force ()) (ImmutableArray.CreateRange acceptedBytes)
                |> complete UnixErrorPal.palSuccess

            // A re-entry is told apart from a first entry by the record, not by
            // anything about the frame: the wake leaves the call site exactly as
            // the park found it. It runs none of the shim's screens and reads
            // nothing from the guest's length cell, which the guest may have
            // written since: the shim screened and copied it before `accept4`
            // slept, and the park holds the copy.
            match UnixThreadState.parkedIn (EmulatedKernel.taskOf ctx.Thread state.Kernel.Tasks) with
            | Some (ParkedSyscall.Accept parked) ->
                let fd = fdArgument operation instruction.Arguments.[0]

                let outcome =
                    try
                        UnixConnection.finishAccept (state.Kernel.Caller ctx.Thread) state.Kernel.System
                    with :? UnmodelledException as e ->
                        refusing fd e

                let declaredLength =
                    match parked.DeclaredLength with
                    | Some declaredLength -> int declaredLength
                    | None ->
                        // The shim answers a NULL `socketAddress` with
                        // Error_EFAULT before calling `accept4`, so every
                        // accept it parks named a destination.
                        failwith
                            $"%s{operation}: thread %O{ctx.Thread}'s accept on fd %d{fd} was parked with no declared length, which only a NULL destination has, yet the shim screens a NULL destination out before calling accept (this is an interpreter bug)."

                settle fd declaredLength outcome
            | Some (ParkedSyscall.EpollWait _)
            | Some (ParkedSyscall.Kevent _)
            | Some (ParkedSyscall.Flock _)
            | Some (ParkedSyscall.Poll _)
            | Some (ParkedSyscall.KqueuePoll _)
            | Some (ParkedSyscall.PipeRead _)
            | Some (ParkedSyscall.SendFile _)
            | Some (ParkedSyscall.PipeWrite _)
            | Some ParkedSyscall.SigSuspend
            | Some (ParkedSyscall.Sleep _)
            | Some (ParkedSyscall.Select _)
            | Some (ParkedSyscall.SignalWait _)
            | Some (ParkedSyscall.DatagramReceive _)
            | Some (ParkedSyscall.DatagramSend _)
            | Some (ParkedSyscall.Connect _)
            | Some (ParkedSyscall.FifoOpen _)
            | Some (ParkedSyscall.InotifyRead _)
            | Some (ParkedSyscall.ConnectionRead _)
            | Some (ParkedSyscall.ConnectionWrite _)
            | Some (ParkedSyscall.Futex _) ->
                // Unreachable: a task parked in another syscall is not running
                // IL. Refused rather than treated as a first entry, which would
                // park over the stale record and destroy the evidence.
                failwith
                    $"%s{operation}: thread %O{ctx.Thread} entered an accept while its task is parked in %A{UnixThreadState.parkedIn (EmulatedKernel.taskOf ctx.Thread state.Kernel.Tasks)}. A task blocks in one syscall at a time, so that call's completion failed to clear its record (this is an interpreter bug)."
            | None ->

            // The wrapper's own screens, which precede the descriptor lookup —
            // even decoding the fd, whose argument may be a pointer no fd
            // integer could equal — and store nothing: any of the three
            // pointers NULL, or a negative `*socketAddressLen`, is
            // `Error_EFAULT` directly.
            match addressArgument, lengthArgument, acceptedArgument with
            | BufferPointer.RawAddress 0UL, _, _
            | _, BufferPointer.RawAddress 0UL, _
            | _, _, BufferPointer.RawAddress 0UL -> complete (UnixErrorPal.toPal UnixError.EFAULT) state
            | _, _, _ ->

            let lengthCell = requireStorage operation "socketAddressLen" lengthArgument

            // The shim copies the cell into its own `addrLen` once, before its
            // `accept4` loop, so a call made again after a signal uses that copy.
            let declaredLength =
                match ctx.Instruction.NativeLocals with
                | Some (NativeLocals.AcceptAddressLength declaredLength) -> declaredLength
                | Some (NativeLocals.PollEntries _)
                | Some (NativeLocals.MessageHeader _)
                | Some (NativeLocals.VectoredTransferLoop _)
                | Some NativeLocals.SocketEventWaitLoop
                | Some NativeLocals.AwaitingReturnToUser
                | Some (NativeLocals.ReturnedToUser _)
                | Some (NativeLocals.MonitorSleep _) ->
                    failwith
                        $"%s{operation}: thread %O{ctx.Thread}'s accept frame keeps another call's locals (this is an interpreter bug)."
                | None ->
                    BinaryPrimitives.ReadInt32LittleEndian (
                        (readBytesThrough ctx operation lengthCell 4 state).AsSpan ()
                    )

            // The shim's own screen, which answers a negative length before it
            // calls `accept4`. The kernel never sees one from here: Linux would
            // have taken the connection and answered EINVAL, and Darwin read
            // the word as a length of more than two gigabytes.
            if declaredLength < 0 then
                complete (UnixErrorPal.toPal UnixError.EFAULT) state
            else

            let fd = fdArgument operation instruction.Arguments.[0]

            let outcome =
                try
                    UnixConnection.accept
                        (state.Kernel.Caller ctx.Thread)
                        fd
                        (BufferPointer.toUserBuffer addressArgument)
                        (Some (uint32 declaredLength))
                        (SocketArgumentsPal.acceptFlags state.Kernel.UnixPlatform)
                        state.Kernel.System
                with :? UnmodelledException as e ->
                    refusing fd e

            settle fd declaredLength outcome
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*, int*, nint*), which may return an enum over int"

    /// The shim's `connect(2)` of `fd` to the `declaredLength` bytes at
    /// `addressArgument`, which has passed its screens, from `state`.
    let private connectTo
        (ctx : NativeCallContext)
        (operation : string)
        (fd : int)
        (addressArgument : BufferPointer)
        (declaredLength : int)
        (state : IlMachineState)
        : NativeHandlerResult
        =
        let complete (palError : int) (state : IlMachineState) : NativeHandlerResult =
            state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
            |> NativeHandlerResult.completed

        let platform = state.Kernel.UnixPlatform

        let failFromSyscall (error : UnixError) (state : IlMachineState) : NativeHandlerResult =
            let raw =
                UnixError.toRawErrnoUnder (SimulatedUnixPlatform.rawErrnoNumbering platform) error

            state.MapKernel (EmulatedKernel.withLastSystemError ctx.Thread raw)
            |> complete (UnixErrorPal.toPal error)

        // The library says which unmeasured or unmodelled input it will
        // not answer across; PawPrint says which argument carried a buffer
        // it cannot represent, and how a guest could be holding such a
        // socket, which is a fact about CoreLib rather than about any
        // kernel. A guest reaches every other refusal through the
        // ordinary `Socket.Connect`.
        let refusing (e : exn) : 'a =
            let reachedBy =
                match socketOf fd state.Kernel with
                | Some socket when socket.Domain = SocketDomain.Unix ->
                    "That belongs with the filesystem work (issue #956), not here."
                | Some _
                | None -> ""

            KernelRefusal.failAdvising
                $"%s{operation}: fd %d{fd}"
                (KernelRefusal.advising [ BufferPointer.unmodelledHint addressArgument ; reachedBy ])
                e

        let answer (outcome : SyscallOutcome) (state : IlMachineState) : NativeHandlerResult =
            match outcome with
            // A successful connect leaves errno alone.
            | SyscallOutcome.Answered (SyscallAnswer.Completed _) -> complete UnixErrorPal.palSuccess state
            | SyscallOutcome.Answered (SyscallAnswer.Failed error) -> failFromSyscall error state
            | SyscallOutcome.WouldBlock condition ->
                failwith
                    $"%s{operation}: thread %O{ctx.Thread}'s connect would sleep until %A{condition}, and PawPrint does not yet park a thread in a connect."
            | SyscallOutcome.Interrupted ->
                failwith
                    $"%s{operation}: thread %O{ctx.Thread}'s connect was interrupted by a signal, which only a finishing call answers, and a first connect is not one (this is a bug in the kernel library)."

        // The call stops before the kernel copies the caller's sockaddr,
        // so the pointer is resolved only then: a call whose copy takes no
        // bytes never touches it, so a pointer PawPrint cannot dereference
        // is only a problem when bytes actually move.
        let outcome, unix =
            try
                match
                    UnixConnection.connect
                        (state.Kernel.Caller ctx.Thread)
                        fd
                        (BufferPointer.toUserBuffer addressArgument)
                        (uint32 declaredLength)
                        state.Kernel.System
                with
                | CallProgress.Answered answered -> answered
                | CallProgress.NeedsCopyIn paused ->
                    let range = PausedConnect.copyRange paused

                    UnixConnection.connectWithAddress
                        (copiedSockaddr ctx operation addressArgument range.ByteCount state)
                        paused
            with :? UnmodelledException as e ->
                refusing e

        // The system comes back on the failing arms too: several of
        // connect's failures latch a phase change first.
        answer outcome (state.MapKernel (EmulatedKernel.withUnix unix))

    let private connect (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_Connect(intptr_t socket, uint8_t* socketAddress,
        // int32_t socketAddressLen)` (pal_networking.c:1785):
        //
        //     if (socketAddress == NULL || socketAddressLen < 0) return Error_EFAULT;
        //     while ((err = connect(fd, ..., (socklen_t)socketAddressLen)) < 0 && errno == EINTR);
        //
        // so both screens precede even the fd decode, and everything else is
        // `connect(2)`'s own ladder — `UnixConnection.connect`, which holds the
        // measured per-flavour table.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "SystemNative_Connect"

            let addressArgument =
                bufferPointerArgument operation "socketAddress" instruction.Arguments.[1]

            let declaredLength = NativeCall.int32Argument operation instruction.Arguments.[2]

            let complete (palError : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
                |> NativeHandlerResult.completed

            match addressArgument with
            | BufferPointer.RawAddress 0UL -> complete (UnixErrorPal.toPal UnixError.EFAULT) state
            | _ ->

            if declaredLength < 0 then
                complete (UnixErrorPal.toPal UnixError.EFAULT) state
            else

            connectTo
                ctx
                operation
                (fdArgument operation instruction.Arguments.[0])
                addressArgument
                declaredLength
                state
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*, int), which may return an enum over int"

    let private connectx (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_Connectx(intptr_t socket, uint8_t* socketAddress, int32_t
        // socketAddressLen, uint8_t* data, int32_t dataLen, int32_t tfo, int* sent)`
        // (pal_networking.c). A null `socketAddress` or `sent`, or a negative
        // `socketAddressLen`, is EFAULT. Then on Darwin:
        //
        //     size_t length = 0;
        //     while ((err = connectx(fd, &eps, SAE_ASSOCID_ANY, tfo != 0 ? CONNECT_DATA_IDEMPOTENT : 0, dataLen > 0 ? &iovec : NULL, dataLen > 0 ? 1 : 0, &length, NULL)) < 0 && errno == EINTR);
        //     *sent = (int)length;
        //
        // and on Linux:
        //
        //     if (getsockopt(fd, IPPROTO_TCP, TCP_FASTOPEN, &enabled, &len) == 0 && enabled != 0)
        //         setsockopt(fd, IPPROTO_TCP, TCP_FASTOPEN_CONNECT, &enabled, len);
        //     sent = 0;
        //     return SystemNative_Connect(socket, socketAddress, socketAddressLen);
        //
        // which clears its own copy of the pointer, and leaves the caller's `*sent`
        // alone. CoreLib calls it for a ConnectAsync that has data to send.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _ ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "SystemNative_Connectx"

            let addressArgument =
                bufferPointerArgument operation "socketAddress" instruction.Arguments.[1]

            let declaredLength = NativeCall.int32Argument operation instruction.Arguments.[2]
            let sentArgument = bufferPointerArgument operation "sent" instruction.Arguments.[6]

            let complete (palError : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
                |> NativeHandlerResult.completed

            match addressArgument, sentArgument with
            | BufferPointer.RawAddress 0UL, _
            | _, BufferPointer.RawAddress 0UL -> complete (UnixErrorPal.toPal UnixError.EFAULT) state
            | _ when declaredLength < 0 -> complete (UnixErrorPal.toPal UnixError.EFAULT) state
            | _ ->

            let fd = fdArgument operation instruction.Arguments.[0]
            let platform = state.Kernel.UnixPlatform
            let caller = state.Kernel.Caller ctx.Thread

            let kernelCall (call : unit -> 'a) : 'a =
                try
                    call ()
                with :? UnmodelledException as e ->
                    KernelRefusal.failAdvising
                        $"%s{operation}: fd %d{fd}"
                        "CoreLib reaches this with the data given to a Socket.ConnectAsync; connecting first and then sending needs none of it."
                        e

            match SimulatedUnixPlatform.fastOpenOption platform with
            | Some fastOpen ->
                let answer, system =
                    kernelCall (fun () ->
                        match
                            UnixSocket.getsockopt
                                caller
                                fd
                                (SimulatedUnixPlatform.tcpOptionLevel platform)
                                fastOpen
                                (UserBuffer.Mapped KernelAddress.ByValue)
                                (UserBuffer.Mapped KernelAddress.ByValue)
                                state.Kernel.System
                        with
                        | CallProgress.Answered answered -> answered
                        | CallProgress.NeedsCopyIn paused -> UnixSocket.getsockoptWithLength 4u paused
                    )

                let state =
                    match answer with
                    // Its errno stays, if the connect succeeds.
                    | GetSockOptAnswer.Failed (error, _) -> withErrno ctx error system state
                    | GetSockOptAnswer.Reported (GetSockOptStores.LengthThenValue value)
                    | GetSockOptAnswer.Reported (GetSockOptStores.ValueThenLength value) ->
                        if value |> Seq.exists (fun b -> b <> 0uy) then
                            failwith
                                $"%s{operation}: fd %d{fd} has TCP_FASTOPEN on, and the shim would turn TCP_FASTOPEN_CONNECT on, which the kernel does not model."

                        withAnswered system state

                connectTo ctx operation fd addressArgument declaredLength state
            | None ->

            let dataLength = NativeCall.int32Argument operation instruction.Arguments.[4]

            let vectors =
                if dataLength <= 0 then
                    ImmutableArray.Empty
                else
                    ImmutableArray.Create
                        {
                            VectorBase =
                                bufferPointerArgument operation "data" instruction.Arguments.[3]
                                |> BufferPointer.toUserBuffer
                            VectorLength = uint64 dataLength
                        }

            // `CONNECT_DATA_IDEMPOTENT`, for a caller that wants TCP Fast Open.
            let flags =
                if NativeCall.int32Argument operation instruction.Arguments.[5] <> 0 then
                    0x2u
                else
                    0u

            let answer, system =
                kernelCall (fun () ->
                    match
                        UnixConnectx.connectx
                            caller
                            fd
                            (BufferPointer.toUserBuffer addressArgument)
                            (uint32 declaredLength)
                            flags
                            (if vectors.IsEmpty then
                                 UserBuffer.Unmapped 0UL
                             else
                                 UserBuffer.Mapped KernelAddress.ByValue)
                            (uint32 vectors.Length)
                            (UserBuffer.Mapped KernelAddress.ByValue)
                            state.Kernel.System
                    with
                    | CallProgress.Answered answered -> answered
                    | CallProgress.NeedsCopyIn paused ->

                    let address =
                        copiedSockaddr
                            ctx
                            operation
                            addressArgument
                            (PausedConnectxArguments.addressRange paused).ByteCount
                            state

                    match UnixConnectx.connectxWithArguments address vectors paused with
                    | CallProgress.Answered answered -> answered
                    | CallProgress.NeedsCopyIn paused ->

                    let bytes =
                        PausedConnectxData.copyRanges paused
                        |> Seq.map (fun (buffer, range) ->
                            match buffer with
                            | _ when range.ByteCount = 0 -> ImmutableArray.Empty
                            | UserBuffer.Mapped (KernelAddress.Guest storage) ->
                                let storage = ManagedPointerSource.Byref storage

                                readBytesThrough
                                    ctx
                                    operation
                                    (bufferFieldAt ctx operation storage range.FirstByte state)
                                    range.ByteCount
                                    state
                            | other ->
                                failwith
                                    $"%s{operation}: fd %d{fd}: the kernel would copy %d{range.ByteCount} bytes from %O{other}, which names no storage, though it refuses such a buffer first (this is a bug in the kernel library)."
                        )
                        |> ImmutableArray.CreateRange

                    UnixConnectx.connectxWithBytes bytes paused
                )

            let sent =
                let bytes = Array.zeroCreate<byte> 4

                // The shim's own `length` starts at 0.
                let length = answer.BytesTaken |> Option.map int |> Option.defaultValue 0
                BinaryPrimitives.WriteInt32LittleEndian (Span<byte> bytes, length)
                ImmutableArray.CreateRange bytes

            let storeSent (state : IlMachineState) : IlMachineState =
                writeBytesThrough ctx operation (requireStorage operation "sent" sentArgument) sent state

            match answer.Outcome with
            | SyscallAnswer.Completed _ -> withAnswered system state |> storeSent |> complete UnixErrorPal.palSuccess
            | SyscallAnswer.Failed error ->
                withErrno ctx error system state
                |> storeSent
                |> complete (UnixErrorPal.toPal error)
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "int (nint, byte*, int, byte*, int, int, int*), which may return an enum over int"

    let private getSockName (operation : string) (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_GetSockName(intptr_t socket, uint8_t* socketAddress,
        // int32_t* socketAddressLen)` (pal_networking.c:1871), and
        // `SystemNative_GetPeerName` (pal_networking.c:1851), whose C is the same
        // but for the syscall it makes.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ; ConcretePointer _ ; ConcretePointer _ ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let fd = fdArgument operation instruction.Arguments.[0]

            let syscall =
                match operation with
                | "SystemNative_GetSockName" -> UnixSocket.getsockname
                | "SystemNative_GetPeerName" -> UnixSocket.getpeername
                | other -> failwith $"%s{other}: matched the socket-name arm, which handles two entry points only"

            let addressArgument =
                bufferPointerArgument operation "socketAddress" instruction.Arguments.[1]

            let lengthArgument =
                bufferPointerArgument operation "socketAddressLen" instruction.Arguments.[2]

            let complete (palError : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
                |> NativeHandlerResult.completed

            match addressArgument, lengthArgument with
            | BufferPointer.RawAddress 0UL, _
            | _, BufferPointer.RawAddress 0UL -> complete (UnixErrorPal.toPal UnixError.EFAULT) state
            | _, _ ->

            // The length pointer is dereferenced by the C itself, so it refuses
            // rather than answering EFAULT. This is the opposite of the address
            // blob beside it, which the shim passes through untouched and whose
            // bad address is therefore the kernel's own EFAULT.
            let lengthCell = requireStorage operation "socketAddressLen" lengthArgument

            let declaredLength =
                BinaryPrimitives.ReadInt32LittleEndian ((readBytesThrough ctx operation lengthCell 4 state).AsSpan ())

            // The shim's own screen (`pal_networking.c:1853` and `:1873`), which
            // answers a negative length before it makes the syscall. The kernel never
            // sees one from here: Linux would answer EINVAL, and Darwin read the
            // word as a length of more than two gigabytes.
            if declaredLength < 0 then
                complete (UnixErrorPal.toPal UnixError.EFAULT) state
            else

            let failFromSyscall (error : UnixError) (state : IlMachineState) : NativeHandlerResult =
                state.MapKernel (
                    EmulatedKernel.withLastSystemError
                        ctx.Thread
                        (UnixError.toRawErrnoUnder
                            (SimulatedUnixPlatform.rawErrnoNumbering state.Kernel.UnixPlatform)
                            error)
                )
                |> complete (UnixErrorPal.toPal error)

            let answer =
                try
                    syscall
                        (state.Kernel.Caller ctx.Thread)
                        fd
                        (BufferPointer.toUserBuffer addressArgument)
                        (uint32 declaredLength)
                        state.Kernel.System
                with :? UnmodelledException as e ->
                    // The library says why no kernel answer exists; PawPrint
                    // says how a guest could be holding such a socket, which
                    // is a fact about CoreLib rather than about any kernel.
                    let reachedBy =
                        match socketOf fd state.Kernel with
                        | Some socket when socket.Domain = SocketDomain.Unix ->
                            "That belongs with the filesystem work (issue #956), not here."
                        | Some socket when socket.Domain = SocketDomain.Inet6 && socket.Kind <> SocketKind.Stream ->
                            "A managed guest reaches this through an IPv6 `Socket` of `SocketType.Dgram`."
                        | Some _
                        | None -> ""

                    KernelRefusal.failAdvising
                        $"%s{operation}: fd %d{fd}"
                        (KernelRefusal.advising [ BufferPointer.unmodelledHint addressArgument ; reachedBy ])
                        e

            match answer with
            | GetSockNameAnswer.Failed (error, _lengthOverwritten) ->
                // `lengthOverwritten` is dropped, and that is what the shim does
                // rather than an omission: it passes the syscall a local
                // `socklen_t` and copies it back to the caller only when the call
                // succeeded, so Linux's store of the untruncated length lands on
                // the shim's stack and dies there. A client speaking raw POSIX
                // would have to honour it.
                failFromSyscall error state
            | GetSockNameAnswer.Reported (copiedOut, reportedLength) ->

            let state =
                if copiedOut.IsEmpty then
                    // A call that writes nothing never resolves the destination,
                    // which is why a declared length of zero succeeds through a
                    // pointer naming no storage.
                    state
                else
                    let storage =
                        match BufferPointer.dereferenceable addressArgument with
                        | Some storage -> storage
                        | None ->
                            failwith
                                $"%s{operation}: `socketAddress` is %O{addressArgument}, which names no storage, yet the library answered with %d{copiedOut.Length} bytes to write rather than EFAULT. This is an interpreter bug."

                    writeBytesThrough ctx operation storage copiedOut state

            let reported = Array.zeroCreate<byte> 4
            BinaryPrimitives.WriteInt32LittleEndian (System.Span<byte> reported, reportedLength)

            state
            |> writeBytesThrough ctx operation lengthCell (ImmutableArray.CreateRange reported)
            |> complete UnixErrorPal.palSuccess
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*, int*), which may return an enum over int"

    let private getSocketErrorOption (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_GetSocketErrorOption(intptr_t socket, int32_t* error)`
        // (pal_networking.c:1904): `getsockopt(SOL_SOCKET, SO_ERROR)` through the
        // shim's own stack `int` and `socklen_t`, with the error it reads stored
        // through `error` in the PAL's numbering.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ; ConcretePointer _ ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "SystemNative_GetSocketErrorOption"

            let errorArgument =
                bufferPointerArgument operation "error" instruction.Arguments.[1]

            let complete (palError : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
                |> NativeHandlerResult.completed

            // The shim's own screen, ahead of the descriptor: no syscall, so no
            // errno either.
            match errorArgument with
            | BufferPointer.RawAddress 0UL -> complete (UnixErrorPal.toPal UnixError.EFAULT) state
            | _ ->

            let fd = fdArgument operation instruction.Arguments.[0]
            let unix = state.Kernel.System
            let platform = state.Kernel.UnixPlatform
            let level = SimulatedUnixPlatform.socketOptionLevel platform
            let optionName = SimulatedUnixPlatform.socketErrorOption platform

            // Both of `getsockopt`'s buffers are the shim's own locals, and the
            // length cell holds `sizeof(int)`.
            let answer =
                try
                    match
                        UnixSocket.getsockopt
                            (state.Kernel.Caller ctx.Thread)
                            fd
                            level
                            optionName
                            (UserBuffer.Mapped KernelAddress.ByValue)
                            (UserBuffer.Mapped KernelAddress.ByValue)
                            unix
                    with
                    | CallProgress.Answered answer -> answer
                    | CallProgress.NeedsCopyIn paused -> UnixSocket.getsockoptWithLength 4u paused
                with :? UnmodelledException as e ->
                    KernelRefusal.fail
                        $"%s{operation}: fd %d{fd}: the shim's getsockopt(SO_ERROR) through its own stack buffers was refused"
                        e

            match answer with
            | GetSockOptAnswer.Failed (error, _lengthOverwritten), unix ->
                // The system comes back on a failure too: a call that fails
                // after reading the option has still taken a pending refusal.
                // The length cell is the shim's own local, so nothing the
                // kernel left in it reaches the caller.
                let errno =
                    UnixError.toRawErrnoUnder (SimulatedUnixPlatform.rawErrnoNumbering platform) error

                state.MapKernel (
                    EmulatedKernel.withUnix unix
                    >> EmulatedKernel.withLastSystemError ctx.Thread errno
                )
                |> complete (UnixErrorPal.toPal error)
            | GetSockOptAnswer.Reported stores, unix ->

            // Both of the kernel's stores land in the shim's own locals, which
            // cannot overlap, so their order changes nothing.
            let copied =
                match stores with
                | GetSockOptStores.ValueThenLength copied
                | GetSockOptStores.LengthThenValue copied -> copied

            // The shim asserts that the kernel reported a whole `int`.
            if copied.Length <> 4 then
                failwith
                    $"%s{operation}: fd %d{fd}: getsockopt(SO_ERROR) reported a length of %d{copied.Length} for the shim's four-byte cell. This is an interpreter bug."

            let socketErrno = SimulatedUnixPlatform.decodeCInt platform copied 0

            let errorCell = requireStorage operation "error" errorArgument
            let bytes = Array.zeroCreate<byte> 4

            BinaryPrimitives.WriteInt32LittleEndian (
                System.Span<byte> bytes,
                UnixErrorPal.ofRawErrnoUnder (SimulatedUnixPlatform.rawErrnoNumbering platform) socketErrno
            )

            state.MapKernel (EmulatedKernel.withUnix unix)
            |> writeBytesThrough ctx operation errorCell (ImmutableArray.CreateRange bytes)
            |> complete UnixErrorPal.palSuccess
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, int*), which may return an enum over int"

    let private shutdown (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_Shutdown(intptr_t socket, int32_t
        // socketShutdown)` (pal_networking.c), which is `Common_Shutdown`
        // (pal_networking_common.h):
        //
        //     switch (socketShutdown) { case SocketShutdown_SHUT_READ: how = SHUT_RD; ...
        //                               default: return Error_EINVAL; }
        //     int err = shutdown(fd, how);
        //     return err == 0 ? Error_SUCCESS : ConvertErrorPlatformToPal(errno);
        //
        // so the conversion's EINVAL precedes even the descriptor, and makes no
        // call (`SocketShutdownPal`). CoreLib declares the argument as
        // `SocketShutdown`.
        //
        // CoreLib reaches this from `Socket.Shutdown`, which ignores ENOTCONN
        // on a socket that was connected, and so from `NetworkStream`'s and
        // Kestrel's disposal of a connection.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ; NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32 ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "SystemNative_Shutdown"
            let palHow = NativeCall.int32Argument operation instruction.Arguments.[1]

            let complete (palError : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
                |> NativeHandlerResult.completed

            match SocketShutdownPal.toPlatform palHow with
            | None -> complete (UnixErrorPal.toPal UnixError.EINVAL) state
            | Some how ->

            let fd = fdArgument operation instruction.Arguments.[0]

            let answer =
                try
                    UnixConnection.shutdown (state.Kernel.Caller ctx.Thread) fd how state.Kernel.System
                with :? UnmodelledException as e ->
                    KernelRefusal.failAdvising
                        $"%s{operation}: fd %d{fd}"
                        (match socketOf fd state.Kernel with
                         | Some socket when SocketPhase.isListening socket.Phase ->
                             "A managed guest reaches this by calling Socket.Shutdown on a listening Socket."
                         | Some socket when socket.Domain = SocketDomain.Unix ->
                             "That belongs with the filesystem work (issue #956), not here."
                         | Some socket when socket.Kind = SocketKind.Datagram ->
                             "A managed guest reaches this by calling Socket.Shutdown on a UDP Socket after Connect."
                         | Some socket when (SocketPhase.connectionEnd socket.Phase).IsNone ->
                             "A managed guest reaches this by calling Socket.Shutdown on a Socket that never connected, which a real Linux kernel answers ENOTCONN to while leaving the socket changed."
                         | Some _
                         | None -> "")
                        e

            match answer with
            | ShutdownAnswer.Shut, system -> withAnswered system state |> complete UnixErrorPal.palSuccess
            | ShutdownAnswer.Failed error, system ->
                withErrno ctx error system state |> complete (UnixErrorPal.toPal error)
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "int (nint socket, int socketShutdown), which may return an enum over int, and where socketShutdown may be an enum over int"

    let private disconnect (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_Disconnect(intptr_t socket)` (pal_networking.c):
        // Linux's `connect(AF_UNSPEC)`, an abortive close, falling back to
        // `shutdown(SHUT_RDWR)`; Darwin's `disconnectx`, a FIN, falling back
        // likewise. Refused by name: neither is modelled, and CoreLib calls it
        // only from `SafeSocketHandle.TryUnblockSocket`, when a close races a
        // synchronous call that holds the socket.
        | _, _ ->
            failwith
                "SystemNative_Disconnect: not modelled. The shim disconnects a socket with Linux's connect(AF_UNSPEC), which resets a TCP connection, or with Darwin's disconnectx, which sends a FIN, each falling back to shutdown(SHUT_RDWR); this kernel models neither the reset of an open socket nor disconnectx. CoreLib calls it only from SafeSocketHandle.TryUnblockSocket, when a Socket is closed while a synchronous call on another thread still holds it."

    let private receive (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_Receive(intptr_t socket, void* buffer, int32_t
        // bufferLen, int32_t flags, int32_t* received)` (pal_networking.c):
        //
        //     if (buffer == NULL || bufferLen < 0 || received == NULL) return Error_EFAULT;
        //     if (!ConvertSocketFlagsPalToPlatform(flags, &socketFlags)) return Error_ENOTSUP;
        //     while ((res = recv(fd, buffer, (size_t)bufferLen, socketFlags)) < 0 && errno == EINTR);
        //     if (res != -1) { *received = (int32_t)res; return Error_SUCCESS; }
        //     *received = 0;
        //     return SystemNative_ConvertErrorPlatformToPal(errno);
        //
        // so both screens precede even the descriptor, and store nothing.
        // CoreLib declares the flags as `SocketFlags`.
        //
        // CoreLib reaches this from an asynchronous receive, and from a
        // receive on a socket whose `Blocking` is false; a synchronous receive
        // on a blocking socket goes through `SystemNative_ReceiveMessage`.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32
            ConcretePointer _ ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "SystemNative_Receive"
            let buffer = bufferPointerArgument operation "buffer" instruction.Arguments.[1]
            let bufferLen = NativeCall.int32Argument operation instruction.Arguments.[2]
            let palFlags = NativeCall.int32Argument operation instruction.Arguments.[3]

            let receivedArgument =
                bufferPointerArgument operation "received" instruction.Arguments.[4]

            let complete (palError : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
                |> NativeHandlerResult.completed

            let storeReceived (count : int) (state : IlMachineState) : IlMachineState =
                let bytes = Array.zeroCreate<byte> 4
                BinaryPrimitives.WriteInt32LittleEndian (Span<byte> bytes, count)

                writeBytesThrough
                    ctx
                    operation
                    (requireStorage operation "received" receivedArgument)
                    (ImmutableArray.CreateRange bytes)
                    state

            // The library says why no answer exists; PawPrint says how a guest
            // could have reached it. CoreLib's own receives make the socket
            // non-blocking before they first wait, so a receive that slept is a
            // hand-rolled P/Invoke.
            let refusing (fd : int) (finishing : bool) (e : exn) : 'a =
                let slept =
                    if finishing then
                        "CoreLib's own receives make the socket non-blocking before they first wait, so a receive that slept is a hand-rolled P/Invoke."
                    else
                        ""

                KernelRefusal.failAdvising
                    $"%s{operation}: fd %d{fd}"
                    (KernelRefusal.advising [ transferAdvice "Receive" fd buffer (Some palFlags) state.Kernel ; slept ])
                    e

            // Answer the call from the library's outcome, which a first entry
            // and a re-entry after a sleep reach alike.
            let settle (fd : int) (outcome : ReadOutcome * UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>) =
                match outcome with
                | ReadOutcome.WouldBlock _, system ->
                    // Park re-entrantly, as `SystemNative_Read` does: a wake
                    // re-enters this handler, which finishes the call from the
                    // task's park and writes through the caller's own pointers.
                    state.MapKernel (EmulatedKernel.withUnix system)
                    |> Scheduler.parkInSyscall ctx.Thread
                    |> NativeHandlerResult.blockedRetainingFrame
                // A signal ended the sleep: the shim calls `recv` again after
                // EINTR, and a restart calls again with no EINTR.
                | ReadOutcome.Interrupted, system -> callAgainAfterSignal ctx operation None system state
                | ReadOutcome.Answered (ReadFailed error), system ->
                    withErrno ctx error system state
                    |> storeReceived 0
                    |> complete (UnixErrorPal.toPal error)
                | ReadOutcome.Answered (Moved bytes), system ->
                    // Empty means the call touched no buffer, so the pointer is
                    // not resolved.
                    let state =
                        if bytes.IsEmpty then
                            withAnswered system state
                        else
                            let destination =
                                match BufferPointer.dereferenceable buffer with
                                | Some destination -> destination
                                | None ->
                                    failwith
                                        $"%s{operation}: fd %d{fd}: the kernel produced %d{bytes.Length} bytes for a buffer that names no storage. Every such buffer is answered or refused before the transfer (this is an interpreter bug)."

                            withAnswered system state
                            |> writeCopiedOutThrough ctx operation destination bytes

                    state |> storeReceived bytes.Length |> complete UnixErrorPal.palSuccess

            // A re-entry is told apart from a first entry by the record, as for
            // `SystemNative_Read`: the kernel finishes the call from the park,
            // into the buffer it was made with.
            match UnixThreadState.parkedIn (EmulatedKernel.taskOf ctx.Thread state.Kernel.Tasks) with
            | Some (ParkedSyscall.ConnectionRead _)
            | Some (ParkedSyscall.DatagramReceive _) ->
                let fd = fdArgument operation instruction.Arguments.[0]

                let outcome =
                    try
                        UnixReadWrite.finishRead (state.Kernel.Caller ctx.Thread) state.Kernel.System
                    with :? UnmodelledException as e ->
                        refusing fd true e

                settle fd outcome
            | Some other ->
                // Unreachable: a task parked in another syscall is not running
                // IL. Refused rather than treated as a first entry, which would
                // park over the stale record and destroy the evidence.
                failwith
                    $"%s{operation}: thread %O{ctx.Thread} entered a receive while its task is parked in %A{other}. A task blocks in one syscall at a time, so that call's completion failed to clear its record (this is an interpreter bug)."
            | None ->

            match buffer, receivedArgument with
            | BufferPointer.RawAddress 0UL, _
            | _, BufferPointer.RawAddress 0UL -> complete (UnixErrorPal.toPal UnixError.EFAULT) state
            | _ when bufferLen < 0 -> complete (UnixErrorPal.toPal UnixError.EFAULT) state
            | _ ->

            let platform = state.Kernel.UnixPlatform

            match SocketFlagsPal.toPlatform (SimulatedUnixPlatform.flavour platform) palFlags with
            | None -> complete (UnixErrorPal.toPal UnixError.ENOTSUP) state
            | Some flags ->

            let fd = fdArgument operation instruction.Arguments.[0]

            let outcome =
                try
                    UnixReadWrite.recv
                        (state.Kernel.Caller ctx.Thread)
                        fd
                        (BufferPointer.toUserBuffer buffer)
                        (uint64 bufferLen)
                        flags
                        state.Kernel.System
                with :? UnmodelledException as e ->
                    refusing fd false e

            settle fd outcome
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "int (nint socket, byte* buffer, int bufferLen, int flags, int* received), which may return an enum over int, and where flags may be an enum over int"

    let private send (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_Send(intptr_t socket, void* buffer, int32_t
        // bufferLen, int32_t flags, int32_t* sent)` (pal_networking.c): the
        // same screens as `SystemNative_Receive`, then
        //
        //     while ((res = send(fd, buffer, (size_t)bufferLen, socketFlags)) < 0 && errno == EINTR);
        //
        // (on Darwin also retrying EPROTOTYPE up to three times, which this
        // kernel never answers), storing the count or 0 through `sent` as
        // `Receive` stores through `received`. A blocking send with no room
        // for the rest sleeps, and the kernel finishes it on a later re-entry,
        // as `SystemNative_Write`'s. A send to a connection that was reset
        // answers EPIPE and raises SIGPIPE, which the runtime ignores; CoreLib
        // passes no MSG_NOSIGNAL, the shim admitting none.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32
            ConcretePointer _ ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "SystemNative_Send"
            let buffer = bufferPointerArgument operation "buffer" instruction.Arguments.[1]
            let bufferLen = NativeCall.int32Argument operation instruction.Arguments.[2]
            let palFlags = NativeCall.int32Argument operation instruction.Arguments.[3]
            let sentArgument = bufferPointerArgument operation "sent" instruction.Arguments.[4]

            let complete (palError : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
                |> NativeHandlerResult.completed

            let storeSent (count : int) (state : IlMachineState) : IlMachineState =
                let bytes = Array.zeroCreate<byte> 4
                BinaryPrimitives.WriteInt32LittleEndian (Span<byte> bytes, count)

                writeBytesThrough
                    ctx
                    operation
                    (requireStorage operation "sent" sentArgument)
                    (ImmutableArray.CreateRange bytes)
                    state

            // The library says why no kernel answer exists; PawPrint says how a
            // guest got there. CoreLib's own sends make the socket non-blocking
            // before they first wait, so a send that slept is a hand-rolled
            // P/Invoke.
            let refusing (fd : int) (finishing : bool) (e : exn) : 'a =
                let slept =
                    if finishing then
                        "CoreLib's own sends make the socket non-blocking before they first wait, so a send that slept is a hand-rolled P/Invoke."
                    else
                        ""

                KernelRefusal.failAdvising
                    $"%s{operation}: fd %d{fd}"
                    (KernelRefusal.advising [ transferAdvice "Send" fd buffer (Some palFlags) state.Kernel ; slept ])
                    e

            /// What `fate` leaves the guest with, as `SystemNative_Write`'s
            /// `finish` does, storing through `sent`.
            let finish
                (fd : int)
                (fate : ProcessFate<WriteOutcome<ThreadId>, ThreadId, NativeSignalHandler, KernelAddress>)
                =
                let answered
                    (answer : WriteAnswer)
                    (system : UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>)
                    =
                    match answer with
                    | WriteAnswer.Failed error ->
                        withErrno ctx error system state
                        |> storeSent 0
                        |> complete (UnixErrorPal.toPal error)
                    | WriteAnswer.Completed written ->
                        withAnswered system state
                        |> storeSent (shimTransferCount operation bufferLen written)
                        |> complete UnixErrorPal.palSuccess

                match fate with
                | ProcessFate.Continues (WriteOutcome.Interrupted, system) ->
                    callAgainAfterSignal ctx operation None system state
                | ProcessFate.Continues (WriteOutcome.WouldBlock _, system) ->
                    state.MapKernel (EmulatedKernel.withUnix system)
                    |> Scheduler.parkInSyscall ctx.Thread
                    |> NativeHandlerResult.blockedRetainingFrame
                | ProcessFate.Continues (WriteOutcome.Returns answer, system) -> answered answer system
                | ProcessFate.Continues (WriteOutcome.ReturnsRaising (answer, raised), system) ->
                    // Delivered as `kill`'s are, through `SignalDispatch`,
                    // which delivers only to the main thread.
                    match
                        NativeLibc.screenRaisedSignal
                            state.Kernel.UnixPlatform
                            (state.Kernel.Caller ctx.Thread)
                            state.Kernel.Leader
                            state.Kernel.PosixSignalShim
                            state.Kernel.System
                            raised
                            system
                    with
                    | Some refusal ->
                        failwith
                            $"%s{operation}: fd %d{fd}: the send raised %O{raised.Signal}, which is not modelled: %s{UnmodelledSelfSignal.describe refusal}"
                    | None -> answered answer system
                | ProcessFate.ProcessEnded (ended, remaining) ->
                    match EndedProcess.termination ended with
                    | ProcessTermination.Signaled _ ->
                        ExecutionResult.SignalTerminated (
                            state,
                            {
                                Ended = ended
                                Remaining = remaining
                            }
                        )
                        |> NativeHandlerResult.ofExecutionResult
                    | ProcessTermination.Exited _ ->
                        failwith
                            $"%s{operation}: fd %d{fd}: a send ended the process with an exit status (%O{EndedProcess.termination ended}), which only an exit can"

            // The bytes of the caller's buffer from `offset` on, `count` of
            // them, which the kernel has said it will read.
            let extract (fd : int) (offset : int) (count : int) : ImmutableArray<byte> =
                let source =
                    match BufferPointer.dereferenceable buffer with
                    | Some source -> source
                    | None ->
                        failwith
                            $"%s{operation}: fd %d{fd}: the kernel asked for %d{count} bytes from a buffer that names no storage. Every such buffer is answered or refused before the transfer (this is an interpreter bug)."

                readBytesThrough ctx operation (bufferFieldAt ctx operation source offset state) count state

            // A re-entry is told apart from a first entry by the record, as for
            // `SystemNative_Write`, which finishes a send as it finishes a write.
            match UnixThreadState.parkedIn (EmulatedKernel.taskOf ctx.Thread state.Kernel.Tasks) with
            | Some (ParkedSyscall.ConnectionWrite _) ->
                let fd = fdArgument operation instruction.Arguments.[0]

                let progress =
                    try
                        UnixReadWrite.finishWrite (state.Kernel.Caller ctx.Thread) state.Kernel.System
                    with :? UnmodelledException as e ->
                        refusing fd true e

                match progress with
                | CallProgress.Answered fate -> finish fd fate
                | CallProgress.NeedsCopyIn paused ->
                    // From the storage the send slept holding, which the kernel
                    // names.
                    let bytes =
                        readAtKernelAddress
                            ctx
                            operation
                            (PausedWrite.buffer paused)
                            (PausedWrite.copyRange paused)
                            state

                    let fate =
                        try
                            UnixReadWrite.writeWithBytes bytes paused
                        with :? UnmodelledException as e ->
                            refusing fd true e

                    match fate with
                    | fate, None -> finish fd fate
                    | _, Some delivery ->
                        failwith
                            $"%s{operation}: fd %d{fd}: a send delivered %d{delivery.Bytes.Length} bytes out of the machine through %O{delivery.Endpoint}, but only a pipe's write does, and a send is of a socket (this is a bug in the kernel library)."
            | Some other ->
                failwith
                    $"%s{operation}: thread %O{ctx.Thread} entered a send while its task is parked in %A{other}. A task blocks in one syscall at a time, so that call's completion failed to clear its record (this is an interpreter bug)."
            | None ->

            match buffer, sentArgument with
            | BufferPointer.RawAddress 0UL, _
            | _, BufferPointer.RawAddress 0UL -> complete (UnixErrorPal.toPal UnixError.EFAULT) state
            | _ when bufferLen < 0 -> complete (UnixErrorPal.toPal UnixError.EFAULT) state
            | _ ->

            match SocketFlagsPal.toPlatform (SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform) palFlags with
            | None -> complete (UnixErrorPal.toPal UnixError.ENOTSUP) state
            | Some flags ->

            let fd = fdArgument operation instruction.Arguments.[0]

            let progress =
                try
                    UnixReadWrite.send
                        (state.Kernel.Caller ctx.Thread)
                        fd
                        (BufferPointer.toUserBuffer buffer)
                        (uint64 bufferLen)
                        flags
                        state.Kernel.System
                with :? UnmodelledException as e ->
                    refusing fd false e

            match progress with
            | CallProgress.Answered (ProcessFate.Continues (WriteOutcome.Interrupted, _) as fate) ->
                failwith
                    $"%s{operation}: fd %d{fd}: a send that never slept answered %A{fate}; only a finishing call is interrupted (this is a bug in the kernel library)."
            | CallProgress.Answered fate -> finish fd fate
            // The bytes the connection takes now are read now; a blocking send
            // with room for only part of them sleeps, and the rest is read only
            // as the connection takes it.
            | CallProgress.NeedsCopyIn paused ->
                let range = PausedSend.copyRange paused

                let fate =
                    try
                        UnixReadWrite.sendWithBytes (extract fd range.FirstByte range.ByteCount) paused
                    with :? UnmodelledException as e ->
                        refusing fd false e

                finish fd fate
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "int (nint socket, byte* buffer, int bufferLen, int flags, int* sent), which may return an enum over int, and where flags may be an enum over int"

    let private sendFile (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_SendFile(intptr_t out_fd, intptr_t in_fd, int64_t offset, int64_t
        // count, int64_t* sent)` (pal_networking.c), which returns the PAL's error. Built for
        // Linux it is
        //
        //     while ((res = sendfile(outfd, infd, &offtOffset, (size_t)count)) < 0 && errno == EINTR);
        //
        // storing the count, or 0 for a failure, through `sent`. Built for Darwin it stores 0
        // there first, and then loops, each call given what is left of `count` in a cell of the
        // shim's own, `len`, and every one of them the offset it was itself given:
        //
        //     off_t len = count;
        //     ssize_t res = sendfile(infd, outfd, offtOffset, &len, NULL, 0);
        //     if (res != -1) { *sent += len; return Error_SUCCESS; }
        //     if (errno == EAGAIN || errno == EINTR)
        //     {
        //         *sent += len; offset += len; count -= len;
        //         if (count == 0) return Error_SUCCESS;
        //         if (errno == EINTR) continue;
        //     }
        //     return SystemNative_ConvertErrorPlatformToPal(errno);
        //
        // So a call made again after EINTR sends the file's first bytes a second time. And one the
        // kernel restarts reads its count from `len`, by then how many bytes it had sent, so it
        // sends that many from the first offset, or the rest of the file if it had sent none:
        // https://github.com/dotnet/runtime/issues/139898. That is a bug of the shim's, and
        // PawPrint refuses a call that a signal interrupts on Darwin.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int64
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int64
            ConcretePointer _ ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "SystemNative_SendFile"
            let outFd = fdArgument operation instruction.Arguments.[0]
            let inFd = fdArgument operation instruction.Arguments.[1]
            let offset = NativeCall.int64Argument operation instruction.Arguments.[2]
            let count = NativeCall.int64Argument operation instruction.Arguments.[3]
            let sentArgument = bufferPointerArgument operation "sent" instruction.Arguments.[4]
            let flavour = SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform

            let complete (palError : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
                |> NativeHandlerResult.completed

            let storeSent (count : int64) (state : IlMachineState) : IlMachineState =
                let bytes = Array.zeroCreate<byte> 8
                BinaryPrimitives.WriteInt64LittleEndian (Span<byte> bytes, count)

                writeBytesThrough
                    ctx
                    operation
                    (requireUnscreenedStorage operation "sent" sentArgument)
                    (ImmutableArray.CreateRange bytes)
                    state

            // `*sent += len`, of whatever the caller's cell holds by then.
            let addSent (count : int64) (state : IlMachineState) : IlMachineState =
                let held =
                    readBytesThrough ctx operation (requireUnscreenedStorage operation "sent" sentArgument) 8 state

                storeSent (BinaryPrimitives.ReadInt64LittleEndian (held.AsSpan ()) + count) state

            let kernelCall
                (call : unit -> ProcessFate<SendFileOutcome<ThreadId>, ThreadId, NativeSignalHandler, KernelAddress>)
                =
                try
                    call ()
                with :? UnmodelledException as e ->
                    KernelRefusal.fail $"%s{operation}: from fd %d{inFd} to fd %d{outFd}" e

            /// What `fate` leaves the guest with, of a call made in `state`.
            let finish
                (state : IlMachineState)
                (fate : ProcessFate<SendFileOutcome<ThreadId>, ThreadId, NativeSignalHandler, KernelAddress>)
                : NativeHandlerResult
                =
                let answered
                    (answer : SendFileAnswer)
                    (system : UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>)
                    : NativeHandlerResult
                    =
                    match flavour, answer with
                    | SimulatedUnixFlavour.Linux, SendFileAnswer.Completed sent ->
                        withAnswered system state |> storeSent sent |> complete UnixErrorPal.palSuccess
                    | SimulatedUnixFlavour.Linux, SendFileAnswer.Failed (error, _) ->
                        withErrno ctx error system state
                        |> storeSent 0L
                        |> complete (UnixErrorPal.toPal error)
                    | SimulatedUnixFlavour.Darwin, SendFileAnswer.Completed sent ->
                        withAnswered system state |> addSent sent |> complete UnixErrorPal.palSuccess
                    | SimulatedUnixFlavour.Darwin, SendFileAnswer.Failed (UnixError.EAGAIN, sent) ->
                        let state = withErrno ctx UnixError.EAGAIN system state |> addSent sent

                        if count = sent then
                            complete UnixErrorPal.palSuccess state
                        else
                            complete (UnixErrorPal.toPal UnixError.EAGAIN) state
                    | SimulatedUnixFlavour.Darwin, SendFileAnswer.Failed (error, _) ->
                        withErrno ctx error system state |> complete (UnixErrorPal.toPal error)

                match fate with
                | ProcessFate.Continues (SendFileOutcome.Interrupted sent, system) ->
                    match flavour with
                    | SimulatedUnixFlavour.Linux -> callAgainAfterSignal ctx operation None system state
                    | SimulatedUnixFlavour.Darwin ->
                        failwith
                            $"%s{operation}: from fd %d{inFd} to fd %d{outFd}: a signal interrupted the call when it had sent %d{sent} of %d{count} bytes. On macOS, .NET then sends the wrong bytes of the file, which is a known bug (https://github.com/dotnet/runtime/issues/139898) that PawPrint does not reproduce."
                | ProcessFate.Continues (SendFileOutcome.WouldBlock _, system) ->
                    // Park re-entrantly, as `SystemNative_Send` does: the kernel holds the file and
                    // the rest of the call.
                    state.MapKernel (EmulatedKernel.withUnix system)
                    |> Scheduler.parkInSyscall ctx.Thread
                    |> NativeHandlerResult.blockedRetainingFrame
                | ProcessFate.Continues (SendFileOutcome.Returns answer, system) -> answered answer system
                | ProcessFate.Continues (SendFileOutcome.ReturnsRaising (answer, raised), system) ->
                    // Delivered as a send's is.
                    match
                        NativeLibc.screenRaisedSignal
                            state.Kernel.UnixPlatform
                            (state.Kernel.Caller ctx.Thread)
                            state.Kernel.Leader
                            state.Kernel.PosixSignalShim
                            state.Kernel.System
                            raised
                            system
                    with
                    | Some refusal ->
                        failwith
                            $"%s{operation}: from fd %d{inFd} to fd %d{outFd}: the call raised %O{raised.Signal}, which is not modelled: %s{UnmodelledSelfSignal.describe refusal}"
                    | None -> answered answer system
                | ProcessFate.ProcessEnded (ended, remaining) ->
                    match EndedProcess.termination ended with
                    | ProcessTermination.Signaled _ ->
                        ExecutionResult.SignalTerminated (
                            state,
                            {
                                Ended = ended
                                Remaining = remaining
                            }
                        )
                        |> NativeHandlerResult.ofExecutionResult
                    | ProcessTermination.Exited _ ->
                        failwith
                            $"%s{operation}: from fd %d{inFd} to fd %d{outFd}: a sendfile ended the process with an exit status (%O{EndedProcess.termination ended}), which only an exit can"

            match UnixThreadState.parkedIn (EmulatedKernel.taskOf ctx.Thread state.Kernel.Tasks) with
            | Some (ParkedSyscall.SendFile _) ->
                kernelCall (fun () -> UnixReadWrite.finishSendFile (state.Kernel.Caller ctx.Thread) state.Kernel.System)
                |> finish state
            | None ->
                let state =
                    match flavour with
                    | SimulatedUnixFlavour.Linux -> state
                    | SimulatedUnixFlavour.Darwin -> storeSent 0L state

                kernelCall (fun () ->
                    UnixReadWrite.sendfile (state.Kernel.Caller ctx.Thread) outFd inFd offset count state.Kernel.System
                )
                |> finish state
            | Some other ->
                failwith
                    $"%s{operation}: thread %O{ctx.Thread} entered it with its task parked in %A{other}, which no path through it leaves (this is an interpreter bug)."
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "int (nint out_fd, nint in_fd, long offset, long count, long* sent), which may return an enum over int"

    /// Where the shim's `MessageHeader` (`pal_networking.h`) keeps each field: three
    /// pointers, and then four `int32_t`s.
    [<RequireQualifiedAccess>]
    module private MessageHeaderField =
        let socketAddress : int = 0
        let vectors : int = 8
        let controlBuffer : int = 16
        let socketAddressLen : int = 24
        let vectorCount : int = 28
        let controlBufferLen : int = 32
        let flags : int = 36

    /// The `int32_t` `offset` bytes into the caller's storage `structure`,
    /// which `name` says to a reader of a refusal.
    let private int32Cell
        (ctx : NativeCallContext)
        (operation : string)
        (structure : ManagedPointerSource)
        (offset : int)
        (name : string)
        (state : IlMachineState)
        : int
        =
        match storageCell ctx operation structure offset (CliType.Numeric (CliNumericType.Int32 0)) state with
        | CliType.Numeric (CliNumericType.Int32 value) -> value
        | other -> failwith $"%s{operation}: `%s{name}` read as %O{other}, not an int32_t"

    /// The `msg_iovlen` that the shim's `ConvertMessageHeaderToMsghdr` gives a call
    /// through the descriptor in the first argument, for an `IOVectorCount` of
    /// `vectorCount`.
    let private cutVectorCount
        (ctx : NativeCallContext)
        (operation : string)
        (vectorCount : int)
        (state : IlMachineState)
        : int
        =
        // IOV_MAX is 1024 on both flavours. Past it, the shim cuts the count
        // to IOV_MAX for a stream socket, which it asks `getsockopt(SO_TYPE)`
        // about: a socket's kind is what that reports, and a descriptor that
        // is not a socket fails the query, so is not cut.
        if vectorCount > 1024 then
            match socketOf (fdArgument operation ctx.Instruction.Arguments.[0]) state.Kernel with
            | Some description when description.Kind = SocketKind.Stream -> 1024
            | Some _
            | None -> vectorCount
        else
            vectorCount

    /// What `SystemNative_SendMessage` and `SystemNative_ReceiveMessage` do
    /// before they call the kernel: the flavour's flag word and the `struct
    /// msghdr` they call it with, or the error they return without storing
    /// anything. `count` is the caller's `sent` or `received`.
    let private convertMessageHeader
        (ctx : NativeCallContext)
        (operation : string)
        (messageHeader : BufferPointer)
        (count : BufferPointer)
        (palFlags : int)
        : Result<int * MessageHeader<KernelAddress>, UnixError>
        =
        let state = ctx.State

        match messageHeader, count with
        | BufferPointer.RawAddress 0UL, _
        | _, BufferPointer.RawAddress 0UL -> Error UnixError.EFAULT
        | _ ->

        // The C's `||` reads each length only if those before it passed.
        let caller = requireStorage operation "messageHeader" messageHeader

        let socketAddressLen =
            int32Cell ctx operation caller MessageHeaderField.socketAddressLen "SocketAddressLen" state

        if socketAddressLen < 0 then
            Error UnixError.EFAULT
        else

        let controlBufferLen =
            int32Cell ctx operation caller MessageHeaderField.controlBufferLen "ControlBufferLen" state

        if controlBufferLen < 0 then
            Error UnixError.EFAULT
        else

        let vectorCount =
            int32Cell ctx operation caller MessageHeaderField.vectorCount "IOVectorCount" state

        if vectorCount < 0 then
            Error UnixError.EFAULT
        else

        match SocketFlagsPal.toPlatform (SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform) palFlags with
        | None -> Error UnixError.ENOTSUP
        | Some flags ->

        let vectorCount = cutVectorCount ctx operation vectorCount state

        let pointerAt (offset : int) (name : string) : UserBuffer<KernelAddress> =
            pointerCell ctx operation caller offset name state |> BufferPointer.toUserBuffer

        let header : MessageHeader<KernelAddress> =
            {
                MessageName = pointerAt MessageHeaderField.socketAddress "SocketAddress"
                MessageNameLength = uint32 socketAddressLen
                MessageVectors = pointerAt MessageHeaderField.vectors "IOVectors"
                MessageVectorCount = uint64 vectorCount
                MessageControl = pointerAt MessageHeaderField.controlBuffer "ControlBuffer"
                MessageControlLength = uint64 (uint32 controlBufferLen)
            }

        Ok (flags, header)

    let private sendMessage (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_SendMessage(intptr_t socket, MessageHeader*
        // messageHeader, int32_t flags, int64_t* sent)` (pal_networking.c):
        //
        //     if (messageHeader == NULL || sent == NULL || messageHeader->SocketAddressLen < 0 ||
        //         messageHeader->ControlBufferLen < 0 || messageHeader->IOVectorCount < 0)
        //         return Error_EFAULT;
        //     ... ConvertSocketFlagsPalToPlatform, or Error_ENOTSUP ...
        //     struct msghdr header;
        //     ConvertMessageHeaderToMsghdr(&header, messageHeader, fd);
        //     while ((res = sendmsg(fd, &header, socketFlags)) < 0 && errno == EINTR);
        //
        // (on Darwin also retrying EPROTOTYPE up to three times), storing the
        // count or 0 through `sent`. The `struct msghdr` is the shim's own,
        // converted once from the caller's `MessageHeader`: its name, iovec array
        // and control buffer are the caller's pointers, which the kernel copies
        // from on each call, and its iovec count is cut to IOV_MAX for a stream
        // socket. CoreLib reaches this for a `Socket.Send` of a list of buffers,
        // and for a send with a destination (`Socket.SendTo`). A blocking send
        // with no room for all its bytes sleeps, and the kernel finishes it on a
        // later re-entry from the iovecs it was made with.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32
            ConcretePointer _ ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "SystemNative_SendMessage"

            let headerArgument =
                bufferPointerArgument operation "messageHeader" instruction.Arguments.[1]

            let palFlags = NativeCall.int32Argument operation instruction.Arguments.[2]
            let sentArgument = bufferPointerArgument operation "sent" instruction.Arguments.[3]

            let complete (palError : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
                |> NativeHandlerResult.completed

            // `*sent = res`, as an `int64_t`.
            let storeSent (count : int64) (state : IlMachineState) : IlMachineState =
                let bytes = Array.zeroCreate<byte> 8
                BinaryPrimitives.WriteInt64LittleEndian (Span<byte> bytes, count)

                writeBytesThrough
                    ctx
                    operation
                    (requireStorage operation "sent" sentArgument)
                    (ImmutableArray.CreateRange bytes)
                    state

            // The library says why no kernel answer exists; PawPrint says how a
            // guest got there. CoreLib's own sends make the socket non-blocking
            // before they first wait, so a send that slept is a hand-rolled
            // P/Invoke.
            let refusing (fd : int) (finishing : bool) (e : exn) : 'a =
                let slept =
                    if finishing then
                        "CoreLib's own sends make the socket non-blocking before they first wait, so a send that slept is a hand-rolled P/Invoke."
                    else
                        ""

                KernelRefusal.failAdvising
                    $"%s{operation}: fd %d{fd}"
                    (KernelRefusal.advising
                        [ transferAdvice "Send" fd headerArgument (Some palFlags) state.Kernel ; slept ])
                    e

            let kernelCall (fd : int) (finishing : bool) (call : unit -> 'a) : 'a =
                try
                    call ()
                with :? UnmodelledException as e ->
                    refusing fd finishing e

            /// What `fate` leaves the guest with, as `SystemNative_Send`'s
            /// `finish` does, storing through `sent`. `header` is the shim's
            /// converted header, which a call made again after a signal, or a
            /// sleep, keeps.
            let finish
                (fd : int)
                (header : MessageHeader<KernelAddress>)
                (fate : ProcessFate<WriteOutcome<ThreadId>, ThreadId, NativeSignalHandler, KernelAddress>)
                =
                let answered
                    (answer : WriteAnswer)
                    (system : UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>)
                    =
                    match answer with
                    | WriteAnswer.Failed UnixError.EPROTOTYPE when
                        SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform = SimulatedUnixFlavour.Darwin
                        ->
                        failwith
                            $"%s{operation}: fd %d{fd}: sendmsg answered EPROTOTYPE, on which Darwin's shim calls it again up to three times, which PawPrint does not model (this kernel was not expected to answer it)."
                    | WriteAnswer.Failed error ->
                        withErrno ctx error system state
                        |> storeSent 0L
                        |> complete (UnixErrorPal.toPal error)
                    | WriteAnswer.Completed written ->
                        if written < 0L then
                            failwith
                                $"%s{operation}: fd %d{fd}: the kernel reported sending %d{written} bytes (this is a bug in the kernel library)."

                        withAnswered system state
                        |> storeSent written
                        |> complete UnixErrorPal.palSuccess

                let locals = Some (NativeLocals.MessageHeader header)

                match fate with
                | ProcessFate.Continues (WriteOutcome.Interrupted, system) ->
                    callAgainAfterSignal ctx operation locals system state
                | ProcessFate.Continues (WriteOutcome.WouldBlock _, system) ->
                    // Park re-entrantly, keeping the converted header for a call
                    // a signal makes the shim issue again.
                    state.MapKernel (EmulatedKernel.withUnix system)
                    |> IlMachineState.mapFrame
                        ctx.Thread
                        state.ThreadState.[ctx.Thread].ActiveMethodState
                        (MethodState.withNativeLocals locals)
                    |> Scheduler.parkInSyscall ctx.Thread
                    |> NativeHandlerResult.blockedRetainingFrame
                | ProcessFate.Continues (WriteOutcome.Returns answer, system) -> answered answer system
                | ProcessFate.Continues (WriteOutcome.ReturnsRaising (answer, raised), system) ->
                    // Delivered as `kill`'s are, through `SignalDispatch`,
                    // which delivers only to the main thread.
                    match
                        NativeLibc.screenRaisedSignal
                            state.Kernel.UnixPlatform
                            (state.Kernel.Caller ctx.Thread)
                            state.Kernel.Leader
                            state.Kernel.PosixSignalShim
                            state.Kernel.System
                            raised
                            system
                    with
                    | Some refusal ->
                        failwith
                            $"%s{operation}: fd %d{fd}: the send raised %O{raised.Signal}, which is not modelled: %s{UnmodelledSelfSignal.describe refusal}"
                    | None -> answered answer system
                | ProcessFate.ProcessEnded (ended, remaining) ->
                    match EndedProcess.termination ended with
                    | ProcessTermination.Signaled _ ->
                        ExecutionResult.SignalTerminated (
                            state,
                            {
                                Ended = ended
                                Remaining = remaining
                            }
                        )
                        |> NativeHandlerResult.ofExecutionResult
                    | ProcessTermination.Exited _ ->
                        failwith
                            $"%s{operation}: fd %d{fd}: a send ended the process with an exit status (%O{EndedProcess.termination ended}), which only an exit can"

            // Each copy the kernel stops for, in its flavour's order, up to the
            // call's answer.
            let rec advance
                (fd : int)
                (header : MessageHeader<KernelAddress>)
                (progress :
                    CallProgress<
                        SendMsgCopy<ThreadId, NativeSignalHandler, KernelAddress>,
                        ProcessFate<WriteOutcome<ThreadId>, ThreadId, NativeSignalHandler, KernelAddress>
                     >)
                =
                match progress with
                | CallProgress.Answered fate -> finish fd header fate
                | CallProgress.NeedsCopyIn (SendMsgCopy.Name paused) ->
                    let name =
                        readAtKernelAddress ctx operation header.MessageName (PausedSendMsgName.copyRange paused) state

                    kernelCall fd false (fun () -> UnixReadWrite.sendmsgWithName name paused)
                    |> advance fd header
                | CallProgress.NeedsCopyIn (SendMsgCopy.Vectors paused) ->
                    let vectors =
                        ioVectorsAt
                            ctx
                            operation
                            "IOVectors"
                            header.MessageVectors
                            (PausedSendMsgVectors.count paused)
                            state

                    kernelCall fd false (fun () -> UnixReadWrite.sendmsgWithVectors vectors paused)
                    |> advance fd header
                | CallProgress.NeedsCopyIn (SendMsgCopy.Bytes paused) ->
                    let bytes =
                        gatherIoVectors ctx operation (PausedSendMsgBytes.copyRanges paused) state

                    kernelCall fd false (fun () -> UnixReadWrite.sendmsgWithBytes bytes paused)
                    |> finish fd header

            // The shim's `sendmsg`, of its own converted header.
            let send (fd : int) (flags : int) (header : MessageHeader<KernelAddress>) =
                let progress =
                    kernelCall
                        fd
                        false
                        (fun () ->
                            UnixReadWrite.sendmsg
                                (state.Kernel.Caller ctx.Thread)
                                fd
                                (UserBuffer.Mapped KernelAddress.ByValue)
                                flags
                                state.Kernel.System
                        )

                match progress with
                | CallProgress.Answered (ProcessFate.Continues (WriteOutcome.Interrupted, _) as fate) ->
                    failwith
                        $"%s{operation}: fd %d{fd}: a sendmsg that never slept answered %A{fate}; only a finishing call is interrupted (this is a bug in the kernel library)."
                | CallProgress.Answered fate -> finish fd header fate
                | CallProgress.NeedsCopyIn paused ->
                    kernelCall fd false (fun () -> UnixReadWrite.sendmsgWithHeader header paused)
                    |> advance fd header

            // A re-entry is told apart from a first entry by the record, as for
            // `SystemNative_Send`: the kernel finishes the call from the park,
            // from the iovecs it was made with.
            match UnixThreadState.parkedIn (EmulatedKernel.taskOf ctx.Thread state.Kernel.Tasks) with
            | Some (ParkedSyscall.ConnectionWrite parked) when parked.Call.IsSendMsg ->
                let fd = fdArgument operation instruction.Arguments.[0]

                let header =
                    match ctx.Instruction.NativeLocals with
                    | Some (NativeLocals.MessageHeader header) -> header
                    | other ->
                        failwith
                            $"%s{operation}: thread %O{ctx.Thread} re-entered a sleeping sendmsg whose frame keeps %A{other}, not the header it was made with (this is an interpreter bug)."

                match
                    kernelCall
                        fd
                        true
                        (fun () -> UnixReadWrite.finishSendMsg (state.Kernel.Caller ctx.Thread) state.Kernel.System)
                with
                | CallProgress.Answered fate -> finish fd header fate
                | CallProgress.NeedsCopyIn paused ->
                    // From the iovecs the send slept holding, which the kernel
                    // names.
                    let bytes =
                        gatherIoVectors ctx operation (PausedSendMsgBytes.copyRanges paused) state

                    kernelCall fd true (fun () -> UnixReadWrite.sendmsgWithBytes bytes paused)
                    |> finish fd header
            | Some other ->
                failwith
                    $"%s{operation}: thread %O{ctx.Thread} entered a sendmsg while its task is parked in %A{other}. A task blocks in one syscall at a time, so that call's completion failed to clear its record (this is an interpreter bug)."
            | None ->

            match ctx.Instruction.NativeLocals with
            // A signal ended a sleep: the shim calls `sendmsg` again with the
            // header it converted before its loop.
            | Some (NativeLocals.MessageHeader header) ->
                let fd = fdArgument operation instruction.Arguments.[0]

                match SocketFlagsPal.toPlatform (SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform) palFlags with
                | Some flags -> send fd flags header
                | None ->
                    failwith
                        $"%s{operation}: SocketFlags 0x%x{palFlags} converted before the shim's loop, but not when it made the call again (this is an interpreter bug)."
            | Some (NativeLocals.AcceptAddressLength _)
            | Some (NativeLocals.PollEntries _)
            | Some (NativeLocals.VectoredTransferLoop _)
            | Some NativeLocals.SocketEventWaitLoop
            | Some NativeLocals.AwaitingReturnToUser
            | Some (NativeLocals.ReturnedToUser _)
            | Some (NativeLocals.MonitorSleep _) ->
                failwith
                    $"%s{operation}: thread %O{ctx.Thread}'s sendmsg frame keeps another call's locals (this is an interpreter bug)."
            | None ->

            match convertMessageHeader ctx operation headerArgument sentArgument palFlags with
            | Error error -> complete (UnixErrorPal.toPal error) state
            | Ok (flags, header) -> send (fdArgument operation instruction.Arguments.[0]) flags header
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "int (nint socket, MessageHeader* messageHeader, int flags, long* sent), which may return an enum over int, and where flags may be an enum over int"

    let private receiveMessage (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_ReceiveMessage(intptr_t socket, MessageHeader*
        // messageHeader, int32_t flags, int64_t* received)` (pal_networking.c):
        // the screens and the conversion of `SystemNative_SendMessage`, then
        //
        //     while ((res = recvmsg(fd, &header, socketFlags)) < 0 && errno == EINTR);
        //     messageHeader->SocketAddressLen = Min((int32_t)header.msg_namelen, messageHeader->SocketAddressLen);
        //     messageHeader->ControlBufferLen = Min((int32_t)header.msg_controllen, messageHeader->ControlBufferLen);
        //     messageHeader->Flags = ConvertSocketFlagsPlatformToPal(header.msg_flags);
        //
        // whatever `recvmsg` answered, and the count or 0 through `received`.
        // The `struct msghdr` is the shim's own, so what the kernel writes to it
        // reaches the caller only by these lines.
        //
        // CoreLib reaches this for a synchronous receive on a blocking socket,
        // which sleeps in the kernel here, and for a receive of a list of
        // buffers or one that reports its source.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32
            ConcretePointer _ ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "SystemNative_ReceiveMessage"

            let headerArgument =
                bufferPointerArgument operation "messageHeader" instruction.Arguments.[1]

            let palFlags = NativeCall.int32Argument operation instruction.Arguments.[2]

            let receivedArgument =
                bufferPointerArgument operation "received" instruction.Arguments.[3]

            let flavour = SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform

            let complete (palError : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
                |> NativeHandlerResult.completed

            // The library says why no kernel answer exists; PawPrint says how a
            // guest got there.
            let kernelCall (fd : int) (call : unit -> 'a) : 'a =
                try
                    call ()
                with :? UnmodelledException as e ->
                    KernelRefusal.failAdvising
                        $"%s{operation}: fd %d{fd}"
                        (transferAdvice "Receive" fd headerArgument (Some palFlags) state.Kernel)
                        e

            // What the shim does once its loop ends, with `msg_namelen`,
            // `msg_controllen` and `msg_flags` as its header holds them by then,
            // and `recvmsg`'s count, or 0 for a call that failed.
            let writeBack
                (nameLength : uint32)
                (controlLength : uint64)
                (messageFlags : int)
                (count : int64)
                (state : IlMachineState)
                : IlMachineState
                =
                let caller = requireStorage operation "messageHeader" headerArgument

                let storeInt32 (offset : int) (value : int) (state : IlMachineState) : IlMachineState =
                    let bytes = Array.zeroCreate<byte> 4
                    BinaryPrimitives.WriteInt32LittleEndian (Span<byte> bytes, value)

                    writeBytesThrough
                        ctx
                        operation
                        (bufferFieldAt ctx operation caller offset state)
                        (ImmutableArray.CreateRange bytes)
                        state

                // The caller's length is read again here: the bytes received may
                // have landed on it.
                let storeLesser (offset : int) (name : string) (length : int) (state : IlMachineState) =
                    storeInt32 offset (min length (int32Cell ctx operation caller offset name state)) state

                let received = Array.zeroCreate<byte> 8
                BinaryPrimitives.WriteInt64LittleEndian (Span<byte> received, count)

                state
                |> storeLesser MessageHeaderField.socketAddressLen "SocketAddressLen" (int nameLength)
                |> storeLesser MessageHeaderField.controlBufferLen "ControlBufferLen" (int controlLength)
                |> storeInt32 MessageHeaderField.flags (SocketFlagsPal.ofPlatform flavour messageFlags)
                |> writeBytesThrough
                    ctx
                    operation
                    (requireStorage operation "received" receivedArgument)
                    (ImmutableArray.CreateRange received)

            /// What `outcome` leaves the guest with. `header` is the shim's
            /// converted header, which a call made again after a signal, or a
            /// sleep, keeps, and `vectors` the iovecs the call was made with.
            let settle
                (fd : int)
                (header : MessageHeader<KernelAddress>)
                (vectors : IoVector<KernelAddress> seq)
                (
                    outcome : RecvMsgOutcome<KernelAddress>,
                    system : UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>
                )
                : NativeHandlerResult
                =
                // The bytes the kernel copied to storage `buffer`, which is not
                // resolved for none.
                let store
                    (buffer : UserBuffer<KernelAddress>)
                    (bytes : ImmutableArray<byte>)
                    (state : IlMachineState)
                    : IlMachineState
                    =
                    if bytes.IsEmpty then
                        state
                    else

                    match buffer with
                    | UserBuffer.Mapped (KernelAddress.Guest storage) ->
                        writeBytesThrough ctx operation (ManagedPointerSource.Byref storage) bytes state
                    | other ->
                        failwith
                            $"%s{operation}: fd %d{fd}: the kernel copied %d{bytes.Length} bytes to %O{other}, which names no storage. Every such copy is answered or refused before it is made (this is an interpreter bug)."

                let scatter (filled : ImmutableArray<ImmutableArray<byte>>) (state : IlMachineState) : IlMachineState =
                    let vectors = List.ofSeq vectors

                    if filled.Length <> vectors.Length then
                        failwith
                            $"%s{operation}: fd %d{fd}: the kernel filled %d{filled.Length} iovecs of a call made with %d{vectors.Length} (this is an interpreter bug)."

                    (state, vectors, filled)
                    |||> Seq.fold2 (fun state vector bytes -> store vector.VectorBase bytes state)

                let locals = Some (NativeLocals.MessageHeader header)

                match outcome with
                | RecvMsgOutcome.WouldBlock _ ->
                    // Park re-entrantly, keeping the converted header for a call
                    // a signal makes the shim issue again.
                    withAnswered system state
                    |> IlMachineState.mapFrame
                        ctx.Thread
                        state.ThreadState.[ctx.Thread].ActiveMethodState
                        (MethodState.withNativeLocals locals)
                    |> Scheduler.parkInSyscall ctx.Thread
                    |> NativeHandlerResult.blockedRetainingFrame
                | RecvMsgOutcome.Interrupted -> callAgainAfterSignal ctx operation locals system state
                | RecvMsgOutcome.Answered (RecvMsgAnswer.Failed error) ->
                    withErrno ctx error system state
                    |> writeBack header.MessageNameLength header.MessageControlLength 0 0L
                    |> complete (UnixErrorPal.toPal error)
                | RecvMsgOutcome.Answered (RecvMsgAnswer.FailedAfterReceiving (error, filled, control, lengthOverwritten)) ->
                    withErrno ctx error system state
                    |> scatter filled
                    |> store header.MessageControl control
                    |> writeBack
                        (Option.defaultValue header.MessageNameLength lengthOverwritten)
                        header.MessageControlLength
                        0
                        0L
                    |> complete (UnixErrorPal.toPal error)
                | RecvMsgOutcome.Answered (RecvMsgAnswer.Received (filled, returned, written)) ->
                    let name, nameLength =
                        match written.Name with
                        | PeerAddressCopy.Written (copiedOut, reportedLength) -> copiedOut, uint32 reportedLength
                        | PeerAddressCopy.NotRequested -> ImmutableArray.Empty, header.MessageNameLength

                    let controlLength =
                        Option.defaultValue header.MessageControlLength written.ControlLength

                    let storeName = store header.MessageName name
                    let storeControl = store header.MessageControl written.Control

                    // The name and the control message land after the bytes, in the
                    // order `MessageHeaderWrite` gives, and the shim's own header
                    // takes the rest, so `Restored` has nothing to put back.
                    let storeBoth =
                        match flavour with
                        | SimulatedUnixFlavour.Linux -> storeControl >> storeName
                        | SimulatedUnixFlavour.Darwin -> storeName >> storeControl

                    withAnswered system state
                    |> scatter filled
                    |> storeBoth
                    |> writeBack nameLength controlLength written.Flags returned
                    |> complete UnixErrorPal.palSuccess

            // The kernel reads `msg_namelen` again once it has received, which
            // is the shim's own, so nothing the call stores can have changed it.
            let finish
                (fd : int)
                (header : MessageHeader<KernelAddress>)
                (vectors : IoVector<KernelAddress> seq)
                (progress :
                    CallProgress<
                        PausedRecvMsgNameLength<ThreadId, NativeSignalHandler, KernelAddress>,
                        RecvMsgOutcome<KernelAddress> * UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>
                     >)
                : NativeHandlerResult
                =
                match progress with
                | CallProgress.Answered answered -> settle fd header vectors answered
                | CallProgress.NeedsCopyIn paused ->
                    kernelCall fd (fun () -> UnixReadWrite.recvmsgWithNameLength header.MessageNameLength paused)
                    |> settle fd header vectors

            // The shim's `recvmsg`, of its own converted header.
            let receive (fd : int) (flags : int) (header : MessageHeader<KernelAddress>) : NativeHandlerResult =
                match
                    kernelCall
                        fd
                        (fun () ->
                            UnixReadWrite.recvmsg
                                (state.Kernel.Caller ctx.Thread)
                                fd
                                (UserBuffer.Mapped KernelAddress.ByValue)
                                flags
                                state.Kernel.System
                        )
                with
                | CallProgress.Answered answered -> settle fd header Seq.empty answered
                | CallProgress.NeedsCopyIn paused ->

                match kernelCall fd (fun () -> UnixReadWrite.recvmsgWithHeader header paused) with
                | CallProgress.Answered answered -> settle fd header Seq.empty answered
                | CallProgress.NeedsCopyIn (RecvMsgCopy.NameLength paused) ->
                    finish fd header Seq.empty (CallProgress.NeedsCopyIn paused)
                | CallProgress.NeedsCopyIn (RecvMsgCopy.Vectors paused) ->
                    let vectors =
                        ioVectorsAt
                            ctx
                            operation
                            "IOVectors"
                            header.MessageVectors
                            (PausedRecvMsgVectors.count paused)
                            state

                    kernelCall fd (fun () -> UnixReadWrite.recvmsgWithVectors vectors paused)
                    |> finish fd header vectors

            let keptHeader () : MessageHeader<KernelAddress> option =
                match instruction.NativeLocals with
                | None -> None
                | Some (NativeLocals.MessageHeader header) -> Some header
                | Some other ->
                    failwith
                        $"%s{operation}: thread %O{ctx.Thread}'s recvmsg frame keeps another call's locals, %A{other} (this is an interpreter bug)."

            // A re-entry is told apart from a first entry by the record: the
            // kernel finishes the call from the park, into the iovecs it was
            // made with.
            let resume (held : TransferBuffer<KernelAddress>) : NativeHandlerResult =
                let fd = fdArgument operation instruction.Arguments.[0]

                match keptHeader (), held with
                | Some header, TransferBuffer.Vectors vectors ->
                    kernelCall
                        fd
                        (fun () -> UnixReadWrite.finishRecvMsg (state.Kernel.Caller ctx.Thread) state.Kernel.System)
                    |> finish fd header vectors
                | header, held ->
                    failwith
                        $"%s{operation}: thread %O{ctx.Thread} re-entered a sleeping recvmsg whose frame keeps %A{header} and whose park holds %A{held}, not the header and the iovecs it was made with (this is an interpreter bug)."

            match UnixThreadState.parkedIn (EmulatedKernel.taskOf ctx.Thread state.Kernel.Tasks) with
            | Some (ParkedSyscall.ConnectionRead parked) when parked.Message.IsSome -> resume parked.Buffer
            | Some (ParkedSyscall.DatagramReceive parked) when (ParkedDatagramReceive.message parked).IsSome ->
                resume (ParkedDatagramReceive.buffer parked)
            | Some other ->
                failwith
                    $"%s{operation}: thread %O{ctx.Thread} entered a recvmsg while its task is parked in %A{other}. A task blocks in one syscall at a time, so that call's completion failed to clear its record (this is an interpreter bug)."
            | None ->

            match keptHeader () with
            // A signal ended a sleep: the shim calls `recvmsg` again with the
            // header it converted before its loop.
            | Some header ->
                match SocketFlagsPal.toPlatform flavour palFlags with
                | Some flags -> receive (fdArgument operation instruction.Arguments.[0]) flags header
                | None ->
                    failwith
                        $"%s{operation}: SocketFlags 0x%x{palFlags} converted before the shim's loop, but not when it made the call again (this is an interpreter bug)."
            | None ->

            match convertMessageHeader ctx operation headerArgument receivedArgument palFlags with
            | Error error -> complete (UnixErrorPal.toPal error) state
            | Ok (flags, header) -> receive (fdArgument operation instruction.Arguments.[0]) flags header
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "int (nint socket, MessageHeader* messageHeader, int flags, long* received), which may return an enum over int, and where flags may be an enum over int"

    let private tryGetIPPacketInformation (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_TryGetIPPacketInformation(MessageHeader*
        // messageHeader, int32_t isIPv4, IPPacketInformation* packetInfo)`
        // (pal_networking.c): 0 for a null pointer; otherwise, of the first control
        // message in the header's `ControlBuffer` that holds a packet's
        // information of the family asked for, stores the address the packet was
        // sent to and the interface it came by, and answers 1; or answers 0 having
        // stored nothing. It makes no system call that can succeed: converting the
        // header asks the kind of socket -1 if there are more than IOV_MAX iovecs,
        // which leaves EBADF in errno.
        | [ ConcretePointer _ ; ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ; ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "SystemNative_TryGetIPPacketInformation"

            let headerArgument =
                bufferPointerArgument operation "messageHeader" instruction.Arguments.[0]

            let isIPv4 = NativeCall.int32Argument operation instruction.Arguments.[1] <> 0

            let informationArgument =
                bufferPointerArgument operation "packetInfo" instruction.Arguments.[2]

            let complete (found : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim found)) ctx.Thread
                |> NativeHandlerResult.completed

            match headerArgument, informationArgument with
            | BufferPointer.RawAddress 0UL, _
            | _, BufferPointer.RawAddress 0UL -> complete 0 state
            | _ ->

            let flavour = SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform
            let caller = requireStorage operation "messageHeader" headerArgument

            let state =
                if int32Cell ctx operation caller MessageHeaderField.vectorCount "IOVectorCount" state > 1024 then
                    withErrnoOnly ctx UnixError.EBADF state
                else
                    state

            let controlLength =
                int32Cell ctx operation caller MessageHeaderField.controlBufferLen "ControlBufferLen" state
                |> uint32

            let control = pointerCell ctx operation caller 16 "ControlBuffer" state

            let bytesAt (offset : int) (count : int) (state : IlMachineState) : ImmutableArray<byte> =
                let storage = requireStorage operation "ControlBuffer" control
                readBytesThrough ctx operation (bufferFieldAt ctx operation storage offset state) count state

            // Each field is read only once the C would read it, as a message may
            // not all exist.
            let lengthAt (offset : int) : uint64 =
                bytesAt offset (ControlMessagePal.lengthSize flavour) state
                |> ControlMessagePal.parseLength flavour

            let intAt (offset : int) : int =
                BinaryPrimitives.ReadInt32LittleEndian ((bytesAt offset 4 state).AsSpan ())

            let level, messageType = ControlMessagePal.packetInformation flavour isIPv4

            // The offset of the message, and its length.
            let rec find (offset : int option) : (int * uint64) option =
                match offset with
                | None -> None
                | Some offset ->
                    let length = lengthAt offset

                    if length = 0UL then
                        None
                    elif
                        intAt (offset + ControlMessagePal.levelOffset flavour) = level
                        && intAt (offset + ControlMessagePal.typeOffset flavour) = messageType
                    then
                        Some (offset, length)
                    else
                        ControlMessagePal.next flavour controlLength offset length |> find

            let found =
                match control with
                | BufferPointer.RawAddress 0UL -> None
                | _ -> find (ControlMessagePal.first flavour controlLength)

            let size =
                if isIPv4 then
                    SimulatedUnixPlatform.internetPacketInformationSize
                else
                    SimulatedUnixPlatform.internetV6PacketInformationSize

            match found with
            // The message is judged by its whole length, header included.
            | Some (offset, length) when length >= uint64 size ->
                if ControlMessagePal.mayBeDisputed flavour controlLength offset length then
                    failwith
                        $"%s{operation}: the control message at %d{offset} holds the packet information asked for, but says it is %d{length} bytes long, which with its padding runs past the end of the %d{controlLength} bytes of control buffer. Whether Linux's shim finds such a message can depend on the version of glibc it was built with."

                let store (at : int) (bytes : ImmutableArray<byte>) (state : IlMachineState) : IlMachineState =
                    let information = requireStorage operation "packetInfo" informationArgument
                    writeBytesThrough ctx operation (bufferFieldAt ctx operation information at state) bytes state

                // Each part is read once those before it are stored, which may be
                // on top of it.
                let copy (from : int) (count : int) (into : int) (state : IlMachineState) : IlMachineState =
                    let bytes =
                        bytesAt (offset + ControlMessagePal.headerSize flavour + from) count state

                    store into bytes state

                // `IPPacketInformation` is an `IPAddress`, whose 16 bytes of
                // address, `IsIPv6` and `ScopeId` it stores no more of than this,
                // and the interface's index at 24. `struct in_pktinfo` is the index,
                // an address of the machine's own and the packet's destination, and
                // `struct in6_pktinfo` the destination and then the index.
                if isIPv4 then
                    state |> copy 8 4 0 |> copy 0 4 24 |> complete 1
                else
                    state
                    |> copy 0 16 0
                    |> store 16 (ImmutableArray.Create<byte> (1uy, 0uy, 0uy, 0uy))
                    |> copy 16 4 24
                    |> complete 1
            | Some _
            | None -> complete 0 state
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "int (MessageHeader* messageHeader, int isIPv4, IPPacketInformation* packetInfo)"

    let private getBytesAvailable (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_GetBytesAvailable(intptr_t socket, int32_t*
        // available)` (pal_networking.c): `ioctl(FIONREAD)` into the shim's own
        // `int`, with an EINTR retry, stored through `available`, or 0 there
        // and the PAL error on failure. A null `available` is EFAULT before the
        // descriptor is looked at. CoreLib's `Socket.Available` calls it.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ; ConcretePointer _ ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "SystemNative_GetBytesAvailable"

            let availableArgument =
                bufferPointerArgument operation "available" instruction.Arguments.[1]

            let complete (palError : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
                |> NativeHandlerResult.completed

            let store (count : int) (state : IlMachineState) : IlMachineState =
                let bytes = Array.zeroCreate<byte> 4
                BinaryPrimitives.WriteInt32LittleEndian (Span<byte> bytes, count)

                writeBytesThrough
                    ctx
                    operation
                    (requireStorage operation "available" availableArgument)
                    (ImmutableArray.CreateRange bytes)
                    state

            match availableArgument with
            | BufferPointer.RawAddress 0UL -> complete (UnixErrorPal.toPal UnixError.EFAULT) state
            | _ ->

            let fd = fdArgument operation instruction.Arguments.[0]

            // The ioctl writes the shim's own stack `int`, which is mapped.
            let answer, system =
                try
                    UnixDescriptor.bytesAvailable
                        (state.Kernel.Caller ctx.Thread)
                        fd
                        (UserBuffer.Mapped KernelAddress.ByValue)
                        state.Kernel.System
                with :? UnmodelledException as e ->
                    KernelRefusal.failAdvising
                        $"%s{operation}: fd %d{fd}"
                        "CoreLib's Socket.Available asks this of the socket it holds; one that is not connected reaches this."
                        e

            let state = state.MapKernel (EmulatedKernel.withUnix system)

            match answer with
            | BytesAvailableAnswer.Failed error ->
                withErrnoOnly ctx error state |> store 0 |> complete (UnixErrorPal.toPal error)
            | BytesAvailableAnswer.Reported count -> state |> store count |> complete UnixErrorPal.palSuccess
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, int*), which may return an enum over int"

    let private getAtOutOfBandMark (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_GetAtOutOfBandMark(intptr_t socket, int32_t*
        // atMark)` (pal_networking.c): `ioctl(SIOCATMARK)` into the shim's own
        // `int`, with an EINTR retry, stored through `atMark`, or 0 there and the
        // PAL error on failure. A null `atMark` is EFAULT before the descriptor is
        // looked at. CoreLib's `Socket.IOControl` calls it for SIOCATMARK.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ; ConcretePointer _ ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "SystemNative_GetAtOutOfBandMark"

            let atMarkArgument =
                bufferPointerArgument operation "atMark" instruction.Arguments.[1]

            let complete (palError : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
                |> NativeHandlerResult.completed

            let store (mark : int) (state : IlMachineState) : IlMachineState =
                let bytes = Array.zeroCreate<byte> 4
                BinaryPrimitives.WriteInt32LittleEndian (Span<byte> bytes, mark)

                writeBytesThrough
                    ctx
                    operation
                    (requireStorage operation "atMark" atMarkArgument)
                    (ImmutableArray.CreateRange bytes)
                    state

            match atMarkArgument with
            | BufferPointer.RawAddress 0UL -> complete (UnixErrorPal.toPal UnixError.EFAULT) state
            | _ ->

            let fd = fdArgument operation instruction.Arguments.[0]

            // The ioctl writes the shim's own stack `int`, which is mapped.
            let answer =
                try
                    UnixDescriptor.outOfBandMark
                        (state.Kernel.Caller ctx.Thread)
                        fd
                        (UserBuffer.Mapped KernelAddress.ByValue)
                        state.Kernel.System
                with :? UnmodelledException as e ->
                    KernelRefusal.failAdvising
                        $"%s{operation}: fd %d{fd}"
                        "CoreLib's Socket.IOControl asks this of the socket it holds, for IOControlCode.OobDataRead; one that is not TCP reaches this."
                        e

            match answer with
            | OutOfBandMarkAnswer.Failed error ->
                withErrnoOnly ctx error state |> store 0 |> complete (UnixErrorPal.toPal error)
            | OutOfBandMarkAnswer.Reported mark -> state |> store mark |> complete UnixErrorPal.palSuccess
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, int*), which may return an enum over int"

    let private receiveSocketError (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_ReceiveSocketError(intptr_t socket, MessageHeader*
        // messageHeader)` (pal_networking.c). On Darwin it makes no call: it stores a
        // `SocketAddressLen` of 0 and answers ENOTSUP, with errno set to it. On Linux:
        //
        //     char buffer[sizeof(struct sock_extended_err) + sizeof(struct sockaddr_storage)];
        //     messageHeader->ControlBufferLen = sizeof(buffer);
        //     messageHeader->ControlBuffer = (void*)buffer;
        //     ... converts the header, giving it an iovec of the shim's own if it has none
        //     while ((res = recvmsg(fd, &header, SocketFlags_MSG_DONTWAIT | SocketFlags_MSG_ERRQUEUE)) < 0 && errno == EINTR);
        //     ... looks for an ICMP error among the control messages
        //     messageHeader->SocketAddressLen = 0;
        //
        // The two flags are .NET's own numbers, not converted: 0x2000 is Linux's
        // MSG_ERRQUEUE too, but 0x1000 is its MSG_RST. The kernel's error queues are
        // always empty, so the call always fails.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ; ConcretePointer _ ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "SystemNative_ReceiveSocketError"

            let headerArgument =
                bufferPointerArgument operation "messageHeader" instruction.Arguments.[1]

            let caller = requireUnscreenedStorage operation "messageHeader" headerArgument

            let storeInt32 (offset : int) (value : int) (state : IlMachineState) : IlMachineState =
                let bytes = Array.zeroCreate<byte> 4
                BinaryPrimitives.WriteInt32LittleEndian (Span<byte> bytes, value)

                writeBytesThrough
                    ctx
                    operation
                    (bufferFieldAt ctx operation caller offset state)
                    (ImmutableArray.CreateRange bytes)
                    state

            let failed (error : UnixError) (state : IlMachineState) : NativeHandlerResult =
                withErrnoOnly ctx error state
                |> storeInt32 MessageHeaderField.socketAddressLen 0
                |> IlMachineState.pushToEvalStack'
                    (EvalStackValue.Int32 (Int32Source.Verbatim (UnixErrorPal.toPal error)))
                    ctx.Thread
                |> NativeHandlerResult.completed

            match SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform with
            | SimulatedUnixFlavour.Darwin -> failed UnixError.ENOTSUP state
            | SimulatedUnixFlavour.Linux ->

            let fd = fdArgument operation instruction.Arguments.[0]

            // `sizeof(struct sock_extended_err) + sizeof(struct sockaddr_storage)`.
            let controlLength = 16 + 128

            // The address of the shim's `buffer`, which is gone once it returns: a
            // guest that follows it has a bug, and this is no address of anything.
            let danglingControl =
                let bytes = Array.zeroCreate<byte> 8
                BinaryPrimitives.WriteUInt64LittleEndian (Span<byte> bytes, 0x7FFF_FFFF_0000UL)
                ImmutableArray.CreateRange bytes

            let state =
                state
                |> storeInt32 MessageHeaderField.controlBufferLen controlLength
                |> fun state ->
                    writeBytesThrough
                        ctx
                        operation
                        (bufferFieldAt ctx operation caller MessageHeaderField.controlBuffer state)
                        danglingControl
                        state

            let int32At (offset : int) (name : string) : int =
                int32Cell ctx operation caller offset name state

            let pointerAt (offset : int) (name : string) : UserBuffer<KernelAddress> =
                pointerCell ctx operation caller offset name state |> BufferPointer.toUserBuffer

            let vectorCount = int32At MessageHeaderField.vectorCount "IOVectorCount"
            let vectors = pointerAt MessageHeaderField.vectors "IOVectors"

            // The iovec the shim gives a header that has none: `struct icmphdr`.
            let ownVector =
                if vectorCount = 0 || vectors = UserBuffer.Unmapped 0UL then
                    Some
                        {
                            VectorBase = UserBuffer.Mapped KernelAddress.ByValue
                            VectorLength = 8UL
                        }
                else
                    None

            let header : MessageHeader<KernelAddress> =
                {
                    MessageName = pointerAt MessageHeaderField.socketAddress "SocketAddress"
                    MessageNameLength = uint32 (int32At MessageHeaderField.socketAddressLen "SocketAddressLen")
                    MessageVectors =
                        (match ownVector with
                         | Some _ -> UserBuffer.Mapped KernelAddress.ByValue
                         | None -> vectors)
                    MessageVectorCount =
                        (match ownVector with
                         | Some _ -> 1UL
                         | None -> uint64 (cutVectorCount ctx operation vectorCount state))
                    MessageControl = UserBuffer.Mapped KernelAddress.ByValue
                    MessageControlLength = uint64 controlLength
                }

            let outcome, system =
                try
                    match
                        UnixReadWrite.recvmsg
                            (state.Kernel.Caller ctx.Thread)
                            fd
                            (UserBuffer.Mapped KernelAddress.ByValue)
                            0x3000
                            state.Kernel.System
                    with
                    | CallProgress.Answered answered -> answered
                    | CallProgress.NeedsCopyIn paused ->

                    match UnixReadWrite.recvmsgWithHeader header paused with
                    | CallProgress.Answered answered -> answered
                    | CallProgress.NeedsCopyIn (RecvMsgCopy.NameLength _) ->
                        failwith
                            $"%s{operation}: fd %d{fd}: the kernel received a message from an error queue, which it keeps none in (this is a bug in the kernel library)."
                    | CallProgress.NeedsCopyIn (RecvMsgCopy.Vectors paused) ->
                        let copied =
                            match ownVector with
                            | Some vector -> ImmutableArray.Create vector
                            | None ->
                                ioVectorsAt
                                    ctx
                                    operation
                                    "IOVectors"
                                    header.MessageVectors
                                    (PausedRecvMsgVectors.count paused)
                                    state

                        match UnixReadWrite.recvmsgWithVectors copied paused with
                        | CallProgress.Answered answered -> answered
                        | CallProgress.NeedsCopyIn _ ->
                            failwith
                                $"%s{operation}: fd %d{fd}: the kernel received a message from an error queue, which it keeps none in (this is a bug in the kernel library)."
                with :? UnmodelledException as e ->
                    KernelRefusal.failAdvising
                        $"%s{operation}: fd %d{fd}"
                        "CoreLib's Ping alone calls this, on a raw or ICMP socket, which the kernel does not make; so this is a hand-rolled P/Invoke."
                        e

            match outcome with
            | RecvMsgOutcome.Answered (RecvMsgAnswer.Failed error) ->
                state.MapKernel (EmulatedKernel.withUnix system) |> failed error
            | other ->
                failwith
                    $"%s{operation}: fd %d{fd}: a receive from an error queue came to %A{other}, though the kernel keeps no message in one and such a receive never waits (this is a bug in the kernel library)."
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, MessageHeader*), which may return an enum over int"

    /// A `SystemNative_*` socket entry point's return: `palError`, with 0 for success.
    let private returnPalError
        (ctx : NativeCallContext)
        (palError : int)
        (state : IlMachineState)
        : NativeHandlerResult
        =
        state
        |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
        |> NativeHandlerResult.completed

    /// `setsockopt(fd, level, name, value, optionLength)`, where `level` and `name` are the
    /// platform's own numbers and `optionLength` is not negative, and then the shim's return.
    let private setsockoptAt
        (ctx : NativeCallContext)
        (operation : string)
        (fd : int)
        (level : int)
        (name : int)
        (valueArgument : BufferPointer)
        (optionLength : int)
        : NativeHandlerResult
        =
        let state = ctx.State
        let platform = state.Kernel.UnixPlatform
        let complete = returnPalError ctx
        let unix = state.Kernel.System
        let value = BufferPointer.toUserBuffer valueArgument

        let answer =
            try
                match
                    UnixSocket.setsockopt
                        (state.Kernel.Caller ctx.Thread)
                        fd
                        level
                        name
                        value
                        (uint32 optionLength)
                        unix
                with
                | CallProgress.Answered answer -> answer
                | CallProgress.NeedsCopyIn paused ->
                    let storage =
                        match BufferPointer.dereferenceable valueArgument with
                        | Some storage -> storage
                        | None ->
                            failwith
                                $"%s{operation}: `optionValue` is %O{valueArgument}, which names no storage, yet the library reached the copy rather than answering EFAULT. This is an interpreter bug."

                    let range = PausedSetSockOpt.copyRange paused

                    UnixSocket.setsockoptWithValue
                        (readBytesThrough
                            ctx
                            operation
                            (bufferFieldAt ctx operation storage range.FirstByte state)
                            range.ByteCount
                            state)
                        paused
            with :? UnmodelledException as e ->
                KernelRefusal.failAdvising $"%s{operation}: fd %d{fd}" (BufferPointer.unmodelledHint valueArgument) e

        match answer with
        | SetSockOptAnswer.Set, unix ->
            state.MapKernel (EmulatedKernel.withUnix unix)
            |> complete UnixErrorPal.palSuccess
        | SetSockOptAnswer.Failed error, unix ->
            let errno =
                UnixError.toRawErrnoUnder (SimulatedUnixPlatform.rawErrnoNumbering platform) error

            state.MapKernel (
                EmulatedKernel.withUnix unix
                >> EmulatedKernel.withLastSystemError ctx.Thread errno
            )
            |> complete (UnixErrorPal.toPal error)

    /// `getsockopt(fd, level, name, value, &declared)`, where `level` and `name` are the platform's
    /// own numbers and `declared` is what `lengthCell` holds, and then the shim's return. On success
    /// the length the kernel gives goes to `lengthCell`, and otherwise nothing does.
    let private getsockoptAt
        (ctx : NativeCallContext)
        (operation : string)
        (fd : int)
        (level : int)
        (name : int)
        (valueArgument : BufferPointer)
        (lengthCell : ManagedPointerSource)
        (declared : int)
        : NativeHandlerResult
        =
        let state = ctx.State
        let platform = state.Kernel.UnixPlatform
        let complete = returnPalError ctx
        let unix = state.Kernel.System
        let value = BufferPointer.toUserBuffer valueArgument

        // The length cell is the shim's own `socklen_t`, so it is real
        // storage holding what the caller's held.
        let answer =
            try
                match
                    UnixSocket.getsockopt
                        (state.Kernel.Caller ctx.Thread)
                        fd
                        level
                        name
                        value
                        (UserBuffer.Mapped KernelAddress.ByValue)
                        unix
                with
                | CallProgress.Answered answer -> answer
                | CallProgress.NeedsCopyIn paused -> UnixSocket.getsockoptWithLength (uint32 declared) paused
            with :? UnmodelledException as e ->
                KernelRefusal.failAdvising $"%s{operation}: fd %d{fd}" (BufferPointer.unmodelledHint valueArgument) e

        match answer with
        | GetSockOptAnswer.Failed (error, _lengthOverwritten), unix ->
            // The shim copies its `socklen_t` back only on success, so
            // whatever the kernel left in it dies on the shim's stack.
            let errno =
                UnixError.toRawErrnoUnder (SimulatedUnixPlatform.rawErrnoNumbering platform) error

            state.MapKernel (
                EmulatedKernel.withUnix unix
                >> EmulatedKernel.withLastSystemError ctx.Thread errno
            )
            |> complete (UnixErrorPal.toPal error)
        | GetSockOptAnswer.Reported stores, unix ->

        // The kernel's length store lands in the shim's own `socklen_t`,
        // which no guest buffer overlaps, and the shim copies it to
        // `optionLen` only after the call; so the order of the kernel's
        // two stores changes nothing the guest sees.
        let copied =
            match stores with
            | GetSockOptStores.ValueThenLength copied
            | GetSockOptStores.LengthThenValue copied -> copied

        let state = state.MapKernel (EmulatedKernel.withUnix unix)

        let state =
            if copied.IsEmpty then
                state
            else
                match BufferPointer.dereferenceable valueArgument with
                | Some storage -> writeBytesThrough ctx operation storage copied state
                | None ->
                    failwith
                        $"%s{operation}: `optionValue` is %O{valueArgument}, which names no storage, yet the library answered with %d{copied.Length} bytes to write rather than EFAULT. This is an interpreter bug."

        let length = Array.zeroCreate<byte> 4
        BinaryPrimitives.WriteInt32LittleEndian (System.Span<byte> length, copied.Length)

        state
        |> writeBytesThrough ctx operation lengthCell (ImmutableArray.CreateRange length)
        |> complete UnixErrorPal.palSuccess

    let private setSockOpt (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_SetSockOpt(intptr_t socket, int32_t socketOptionLevel,
        // int32_t socketOptionName, uint8_t* optionValue, int32_t optionLen)`
        // (pal_networking.c:2397): the shim's screens, its own handling of
        // `SO_REUSEADDR`, then `setsockopt(2)` at the POSIX option
        // `TryGetPlatformSocketOption` names, through the caller's buffer.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32
            ConcretePointer _
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32 ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "SystemNative_SetSockOpt"
            let palLevel = NativeCall.int32Argument operation instruction.Arguments.[1]
            let palName = NativeCall.int32Argument operation instruction.Arguments.[2]

            let valueArgument =
                bufferPointerArgument operation "optionValue" instruction.Arguments.[3]

            let optionLength = NativeCall.int32Argument operation instruction.Arguments.[4]

            let complete (palError : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
                |> NativeHandlerResult.completed

            // The shim's own screen, ahead of the descriptor: no syscall, so no
            // errno.
            match valueArgument with
            | BufferPointer.RawAddress 0UL -> complete (UnixErrorPal.toPal UnixError.EFAULT) state
            | _ when optionLength < 0 -> complete (UnixErrorPal.toPal UnixError.EFAULT) state
            | _ ->

            let fd = fdArgument operation instruction.Arguments.[0]
            let platform = state.Kernel.UnixPlatform

            if
                palLevel = SocketOptionPal.SolSocket
                && (palName = SocketOptionPal.ReuseAddress
                    || palName = SocketOptionPal.ExclusiveAddressUse)
            then
                // The shim's own path: a length other than an `int32`'s is
                // EINVAL, as is an exclusive-use value other than 0 or 1, and
                // then it sets SO_REUSEPORT before SO_REUSEADDR.
                if optionLength <> 4 then
                    complete (UnixErrorPal.toPal UnixError.EINVAL) state
                else

                let value =
                    readBytesThrough ctx operation (requireStorage operation "optionValue" valueArgument) 4 state

                let value = BinaryPrimitives.ReadInt32LittleEndian (value.AsSpan ())

                if palName = SocketOptionPal.ExclusiveAddressUse && value <> 0 && value <> 1 then
                    complete (UnixErrorPal.toPal UnixError.EINVAL) state
                else
                    failwith
                        $"%s{operation}: fd %d{fd}: managed option %d{palName} at SOL_SOCKET: the shim sets SO_REUSEPORT and then SO_REUSEADDR, and the kernel does not model SO_REUSEPORT."
            else

            match SocketOptionPal.decode palLevel palName with
            | ShimSocketOption.NotSupported -> complete (UnixErrorPal.toPal UnixError.ENOTSUP) state
            | ShimSocketOption.Unmodelled description ->
                failwith $"%s{operation}: fd %d{fd}: managed option %d{palName} at level %d{palLevel}: %s{description}."
            | ShimSocketOption.Kernel option ->

            let level, name = SocketOptionPal.numbered platform option
            setsockoptAt ctx operation fd level name valueArgument optionLength
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "int (nint socket, int socketOptionLevel, int socketOptionName, byte* optionValue, int optionLen), which may return an enum over int, and where socketOptionLevel, socketOptionName and optionLen may each be an enum over int"

    let private getSockOpt (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_GetSockOpt(intptr_t socket, int32_t socketOptionLevel,
        // int32_t socketOptionName, uint8_t* optionValue, int32_t* optionLen)`
        // (pal_networking.c:2252): the shim's screens and special cases, then
        // `getsockopt(2)` through the caller's value buffer and a `socklen_t` of
        // the shim's own, copied back to `optionLen` on success.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32
            ConcretePointer _
            ConcretePointer _ ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "SystemNative_GetSockOpt"
            let palLevel = NativeCall.int32Argument operation instruction.Arguments.[1]
            let palName = NativeCall.int32Argument operation instruction.Arguments.[2]

            let valueArgument =
                bufferPointerArgument operation "optionValue" instruction.Arguments.[3]

            let lengthArgument =
                bufferPointerArgument operation "optionLen" instruction.Arguments.[4]

            let complete (palError : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
                |> NativeHandlerResult.completed

            match lengthArgument with
            | BufferPointer.RawAddress 0UL -> complete (UnixErrorPal.toPal UnixError.EFAULT) state
            | _ ->

            // The C dereferences the length pointer itself, after its null
            // screen.
            let lengthCell = requireStorage operation "optionLen" lengthArgument

            let declared =
                BinaryPrimitives.ReadInt32LittleEndian ((readBytesThrough ctx operation lengthCell 4 state).AsSpan ())

            if declared < 0 then
                complete (UnixErrorPal.toPal UnixError.EFAULT) state
            else

            let fd = fdArgument operation instruction.Arguments.[0]
            let platform = state.Kernel.UnixPlatform

            if
                palLevel = SocketOptionPal.SolSocket
                && (palName = SocketOptionPal.ReuseAddress
                    || palName = SocketOptionPal.ExclusiveAddressUse)
            then
                if declared <> 4 then
                    complete (UnixErrorPal.toPal UnixError.EINVAL) state
                else
                    failwith
                        $"%s{operation}: fd %d{fd}: managed option %d{palName} at SOL_SOCKET: the shim reads SO_REUSEPORT, which the kernel does not model."
            elif
                palLevel = SocketOptionPal.SolSocket
                && palName = SocketOptionPal.AcceptConnection
                && SimulatedUnixPlatform.flavour platform = SimulatedUnixFlavour.Darwin
            then
                if declared <> 4 then
                    complete (UnixErrorPal.toPal UnixError.EINVAL) state
                else
                    failwith
                        $"%s{operation}: fd %d{fd}: SO_ACCEPTCONN under Darwin: the shim asks proc_pidfdinfo(PROC_PIDFDSOCKETINFO), which PawPrint does not model."
            else

            match SocketOptionPal.decode palLevel palName with
            | ShimSocketOption.NotSupported -> complete (UnixErrorPal.toPal UnixError.ENOTSUP) state
            | ShimSocketOption.Unmodelled description ->
                failwith $"%s{operation}: fd %d{fd}: managed option %d{palName} at level %d{palLevel}: %s{description}."
            | ShimSocketOption.Kernel option ->

            let level, name = SocketOptionPal.numbered platform option
            getsockoptAt ctx operation fd level name valueArgument lengthCell declared
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "int (nint socket, int socketOptionLevel, int socketOptionName, byte* optionValue, int* optionLen), which may return an enum over int, and where socketOptionLevel and socketOptionName may each be an enum over int"

    let private getSocketType (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_GetSocketType(intptr_t socket, int32_t* addressFamily,
        // int32_t* socketType, int32_t* protocolType, int32_t* isListening)`
        // (pal_networking.c): what a socket says it is, in the PAL's numbering, -1
        // standing for whatever that has no number for. `new Socket(SafeSocketHandle)`
        // calls it.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePointer _
            ConcretePointer _
            ConcretePointer _ ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "SystemNative_GetSocketType"

            let outs =
                [ "addressFamily" ; "socketType" ; "protocolType" ; "isListening" ]
                |> List.mapi (fun i name -> name, bufferPointerArgument operation name instruction.Arguments.[i + 1])

            if outs |> List.exists (fun (_, out) -> out = BufferPointer.RawAddress 0UL) then
                returnPalError ctx (UnixErrorPal.toPal UnixError.EFAULT) state
            else

            let fd = fdArgument operation instruction.Arguments.[0]
            let platform = state.Kernel.UnixPlatform

            let refusing (call : unit -> 'a) : 'a =
                try
                    call ()
                with :? UnmodelledException as e ->
                    KernelRefusal.fail $"%s{operation}: fd %d{fd}" e

            /// Store what the socket said, each number the platform's, or `None`
            /// where it did not say.
            let store
                (family : int option)
                (socketType : int option)
                (protocol : int option)
                (listening : bool)
                (state : IlMachineState)
                : NativeHandlerResult
                =
                let cells = outs |> List.map (fun (name, out) -> requireStorage operation name out)

                let write (cell : ManagedPointerSource) (value : int) (state : IlMachineState) : IlMachineState =
                    let bytes = Array.zeroCreate<byte> 4
                    BinaryPrimitives.WriteInt32LittleEndian (Span<byte> bytes, value)
                    writeBytesThrough ctx operation cell (ImmutableArray.CreateRange bytes) state

                let orUnknown : int option -> int = Option.defaultValue -1

                let state =
                    state
                    |> write
                        cells.[0]
                        (family
                         |> Option.bind (SocketArgumentsPal.addressFamilyPlatformToPal platform)
                         |> orUnknown)
                    |> write
                        cells.[1]
                        (socketType
                         |> Option.bind SocketArgumentsPal.socketTypePlatformToPal
                         |> orUnknown)

                // The C reads the family back from the caller's own cell, which the
                // socket type's may overlap.
                let palFamily =
                    BinaryPrimitives.ReadInt32LittleEndian (
                        (readBytesThrough ctx operation cells.[0] 4 state).AsSpan ()
                    )

                state
                |> write
                    cells.[2]
                    (protocol
                     |> Option.bind (SocketArgumentsPal.protocolTypePlatformToPal platform palFamily)
                     |> orUnknown)
                |> write cells.[3] (if listening then 1 else 0)
                |> returnPalError ctx UnixErrorPal.palSuccess

            let acceptsConnections = SimulatedUnixPlatform.acceptsConnectionsOption platform

            match SimulatedUnixPlatform.flavour platform with
            | SimulatedUnixFlavour.Darwin ->
                match
                    refusing (fun () ->
                        UnixSocket.procPidFdSocketInfo (state.Kernel.Caller ctx.Thread) fd state.Kernel.System
                    )
                with
                | ProcSocketInfoAnswer.Failed error ->
                    // Whatever went wrong, the shim says EFAULT.
                    withErrnoOnly ctx error state
                    |> returnPalError ctx (UnixErrorPal.toPal UnixError.EFAULT)
                | ProcSocketInfoAnswer.Reported info ->
                    store
                        (Some info.SoiFamily)
                        (Some info.SoiType)
                        (Some info.SoiProtocol)
                        (info.SoiOptions &&& acceptsConnections <> 0)
                        state
            | SimulatedUnixFlavour.Linux ->

            /// `getsockopt(fd, SOL_SOCKET, name)` into an `int` of the shim's own.
            /// One that fails leaves its errno, and the shim carries on.
            let ask (name : int) (state : IlMachineState) : int option * IlMachineState =
                let answer, unix =
                    refusing (fun () ->
                        match
                            UnixSocket.getsockopt
                                (state.Kernel.Caller ctx.Thread)
                                fd
                                (SimulatedUnixPlatform.socketOptionLevel platform)
                                name
                                (UserBuffer.Mapped KernelAddress.ByValue)
                                (UserBuffer.Mapped KernelAddress.ByValue)
                                state.Kernel.System
                        with
                        | CallProgress.Answered answer -> answer
                        | CallProgress.NeedsCopyIn paused -> UnixSocket.getsockoptWithLength 4u paused
                    )

                match answer with
                | GetSockOptAnswer.Failed (error, _) -> None, withErrno ctx error unix state
                | GetSockOptAnswer.Reported (GetSockOptStores.ValueThenLength copied)
                | GetSockOptAnswer.Reported (GetSockOptStores.LengthThenValue copied) ->
                    if copied.Length <> 4 then
                        failwith
                            $"%s{operation}: fd %d{fd}: getsockopt of option %d{name} reported %d{copied.Length} bytes for an int. This is an interpreter bug."

                    Some (BinaryPrimitives.ReadInt32LittleEndian (copied.AsSpan ())), withAnswered unix state

            let numberOf (name : string) (option : int option) : int =
                match option with
                | Some option -> option
                | None -> failwith $"%s{operation}: %O{platform} is a Linux flavour without %s{name}"

            let family, state =
                ask (numberOf "SO_DOMAIN" (SimulatedUnixPlatform.socketDomainOption platform)) state

            let socketType, state = ask (SimulatedUnixPlatform.socketTypeOption platform) state

            let protocol, state =
                ask (numberOf "SO_PROTOCOL" (SimulatedUnixPlatform.socketProtocolOption platform)) state

            let listening, state = ask acceptsConnections state
            store family socketType protocol (listening |> Option.exists (fun value -> value <> 0)) state
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "int (nint socket, int* addressFamily, int* socketType, int* protocolType, int* isListening), which may return an enum over int"

    let private setRawSockOpt (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_SetRawSockOpt(intptr_t socket, int32_t socketOptionLevel,
        // int32_t socketOptionName, uint8_t* optionValue, int32_t optionLen)` (pal_networking.c):
        // the shim's screens, then `setsockopt(2)` of the caller's own numbers.
        // `Socket.SetRawSocketOption` calls it.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32
            ConcretePointer _
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32 ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "SystemNative_SetRawSockOpt"
            let level = NativeCall.int32Argument operation instruction.Arguments.[1]
            let name = NativeCall.int32Argument operation instruction.Arguments.[2]

            let valueArgument =
                bufferPointerArgument operation "optionValue" instruction.Arguments.[3]

            let optionLength = NativeCall.int32Argument operation instruction.Arguments.[4]

            // The shim's own screen, ahead of the descriptor: no syscall, so no
            // errno.
            match valueArgument with
            | BufferPointer.RawAddress 0UL -> returnPalError ctx (UnixErrorPal.toPal UnixError.EFAULT) state
            | _ when optionLength < 0 -> returnPalError ctx (UnixErrorPal.toPal UnixError.EFAULT) state
            | _ ->

            let fd = fdArgument operation instruction.Arguments.[0]
            setsockoptAt ctx operation fd level name valueArgument optionLength
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "int (nint socket, int socketOptionLevel, int socketOptionName, byte* optionValue, int optionLen), which may return an enum over int, and where socketOptionLevel, socketOptionName and optionLen may each be an enum over int"

    let private getRawSockOpt (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_GetRawSockOpt(intptr_t socket, int32_t socketOptionLevel,
        // int32_t socketOptionName, uint8_t* optionValue, int32_t* optionLen)` (pal_networking.c):
        // the shim's screens, then `getsockopt(2)` of the caller's own numbers.
        // `Socket.GetRawSocketOption` calls it.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32
            ConcretePointer _
            ConcretePointer _ ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "SystemNative_GetRawSockOpt"
            let level = NativeCall.int32Argument operation instruction.Arguments.[1]
            let name = NativeCall.int32Argument operation instruction.Arguments.[2]

            let valueArgument =
                bufferPointerArgument operation "optionValue" instruction.Arguments.[3]

            match bufferPointerArgument operation "optionLen" instruction.Arguments.[4] with
            | BufferPointer.RawAddress 0UL -> returnPalError ctx (UnixErrorPal.toPal UnixError.EFAULT) state
            | lengthArgument ->

            let lengthCell = requireStorage operation "optionLen" lengthArgument

            let declared =
                BinaryPrimitives.ReadInt32LittleEndian ((readBytesThrough ctx operation lengthCell 4 state).AsSpan ())

            if declared < 0 then
                returnPalError ctx (UnixErrorPal.toPal UnixError.EFAULT) state
            else

            let fd = fdArgument operation instruction.Arguments.[0]
            getsockoptAt ctx operation fd level name valueArgument lengthCell declared
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "int (nint socket, int socketOptionLevel, int socketOptionName, byte* optionValue, int* optionLen), which may return an enum over int, and where socketOptionLevel and socketOptionName may each be an enum over int"

    /// `setsockopt(2)`, made by the shim for `operation`, of an option at `level`
    /// and `name` whose value is `value`, a local of the shim's own, and whose
    /// length is its size.
    let private setsockoptOfLocal
        (ctx : NativeCallContext)
        (operation : string)
        (fd : int)
        (level : int)
        (name : int)
        (value : byte[])
        =
        let state = ctx.State

        try
            match
                UnixSocket.setsockopt
                    (state.Kernel.Caller ctx.Thread)
                    fd
                    level
                    name
                    (UserBuffer.Mapped KernelAddress.ByValue)
                    (uint32 value.Length)
                    state.Kernel.System
            with
            | CallProgress.Answered answer -> answer
            | CallProgress.NeedsCopyIn paused ->
                let range = PausedSetSockOpt.copyRange paused

                UnixSocket.setsockoptWithValue (ImmutableArray.Create (value, range.FirstByte, range.ByteCount)) paused
        with :? UnmodelledException as e ->
            KernelRefusal.fail
                $"%s{operation}: fd %d{fd}: the shim's setsockopt of option %d{name} at level %d{level} was refused"
                e

    let private setLingerOption (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_SetLingerOption(intptr_t socket, LingerOption* option)`
        // (pal_networking.c:1360): the shim's screens, then `setsockopt(2)` of a
        // `struct linger` of its own at `SocketOptionPal.lingerOptionNumbered`.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ; ConcretePointer _ ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "SystemNative_SetLingerOption"

            let optionArgument =
                bufferPointerArgument operation "option" instruction.Arguments.[1]

            let complete (palError : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
                |> NativeHandlerResult.completed

            match optionArgument with
            | BufferPointer.RawAddress 0UL -> complete (UnixErrorPal.toPal UnixError.EFAULT) state
            | _ ->

            let platform = state.Kernel.UnixPlatform

            let option =
                readBytesThrough ctx operation (requireStorage operation "option" optionArgument) 8 state
                |> SocketOptionPal.decodeLingerOption

            if
                option.OnOff <> 0
                && (option.Seconds < 0 || option.Seconds > SocketOptionPal.maxLingerSeconds platform)
            then
                complete (UnixErrorPal.toPal UnixError.EINVAL) state
            else

            let fd = fdArgument operation instruction.Arguments.[0]
            let level, name = SocketOptionPal.lingerOptionNumbered platform

            let lingerValue =
                Array.append
                    (SimulatedUnixPlatform.encodeCInt platform option.OnOff)
                    (SimulatedUnixPlatform.encodeCInt platform option.Seconds)

            let answer = setsockoptOfLocal ctx operation fd level name lingerValue

            match answer with
            | SetSockOptAnswer.Set, unix ->
                state.MapKernel (EmulatedKernel.withUnix unix)
                |> complete UnixErrorPal.palSuccess
            | SetSockOptAnswer.Failed error, unix ->
                let errno =
                    UnixError.toRawErrnoUnder (SimulatedUnixPlatform.rawErrnoNumbering platform) error

                let state =
                    state.MapKernel (
                        EmulatedKernel.withUnix unix
                        >> EmulatedKernel.withLastSystemError ctx.Thread errno
                    )

                if error = UnixError.EINVAL && SocketOptionPal.lingerSwallowsInvalid platform then
                    complete UnixErrorPal.palSuccess state
                else
                    complete (UnixErrorPal.toPal error) state
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, LingerOption*), which may return an enum over int"

    /// `SystemNative_SetReceiveTimeout` or `SystemNative_SetSendTimeout`, named
    /// `operation`, which set `option`.
    let private setTimeout
        (operation : string)
        (option : KernelSocketOption)
        (ctx : NativeCallContext)
        : NativeHandlerResult
        =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_SetReceiveTimeout(intptr_t socket, int32_t millisecondsTimeout)`
        // and `SystemNative_SetSendTimeout` (`SetTimeoutOption`,
        // pal_networking.c:1397): EINVAL for a negative timeout, ahead of the
        // descriptor and leaving errno alone, then `setsockopt(2)` of a
        // `struct timeval` of the shim's own.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ; NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32 ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let milliseconds = NativeCall.int32Argument operation instruction.Arguments.[1]

            let complete (error : UnixError option) (state : IlMachineState) : NativeHandlerResult =
                let palError =
                    match error with
                    | None -> UnixErrorPal.palSuccess
                    | Some error -> UnixErrorPal.toPal error

                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
                |> NativeHandlerResult.completed

            if milliseconds < 0 then
                complete (Some UnixError.EINVAL) state
            else

            let platform = state.Kernel.UnixPlatform
            let fd = fdArgument operation instruction.Arguments.[0]
            let level, name = SocketOptionPal.numbered platform option

            match setsockoptOfLocal ctx operation fd level name (SocketOptionPal.encodeTimeout milliseconds) with
            | SetSockOptAnswer.Set, unix -> state.MapKernel (EmulatedKernel.withUnix unix) |> complete None
            | SetSockOptAnswer.Failed error, unix ->
                let errno =
                    UnixError.toRawErrnoUnder (SimulatedUnixPlatform.rawErrnoNumbering platform) error

                state.MapKernel (
                    EmulatedKernel.withUnix unix
                    >> EmulatedKernel.withLastSystemError ctx.Thread errno
                )
                |> complete (Some error)
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, int), either of whose ints may be an enum over int"

    let private getLingerOption (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_GetLingerOption(intptr_t socket, LingerOption* option)`
        // (pal_networking.c:1331): `getsockopt(2)` of a `struct linger` of the
        // shim's own at `SocketOptionPal.lingerOptionNumbered`, copied into the
        // caller's `LingerOption`.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ; ConcretePointer _ ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "SystemNative_GetLingerOption"

            let optionArgument =
                bufferPointerArgument operation "option" instruction.Arguments.[1]

            let complete (palError : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
                |> NativeHandlerResult.completed

            match optionArgument with
            | BufferPointer.RawAddress 0UL -> complete (UnixErrorPal.toPal UnixError.EFAULT) state
            | _ ->

            let fd = fdArgument operation instruction.Arguments.[0]
            let platform = state.Kernel.UnixPlatform
            let level, name = SocketOptionPal.lingerOptionNumbered platform
            let unix = state.Kernel.System

            let answer =
                try
                    match
                        UnixSocket.getsockopt
                            (state.Kernel.Caller ctx.Thread)
                            fd
                            level
                            name
                            (UserBuffer.Mapped KernelAddress.ByValue)
                            (UserBuffer.Mapped KernelAddress.ByValue)
                            unix
                    with
                    | CallProgress.Answered answer -> answer
                    | CallProgress.NeedsCopyIn paused -> UnixSocket.getsockoptWithLength 8u paused
                with :? UnmodelledException as e ->
                    KernelRefusal.fail
                        $"%s{operation}: fd %d{fd}: the shim's getsockopt into its own struct linger was refused"
                        e

            match answer with
            | GetSockOptAnswer.Failed (error, _), unix ->
                let errno =
                    UnixError.toRawErrnoUnder (SimulatedUnixPlatform.rawErrnoNumbering platform) error

                state.MapKernel (
                    EmulatedKernel.withUnix unix
                    >> EmulatedKernel.withLastSystemError ctx.Thread errno
                )
                |> complete (UnixErrorPal.toPal error)
            | GetSockOptAnswer.Reported stores, unix ->

            // Both of the kernel's stores land in the shim's own locals, which
            // cannot overlap, so their order changes nothing.
            let copied =
                match stores with
                | GetSockOptStores.ValueThenLength copied
                | GetSockOptStores.LengthThenValue copied -> copied

            if copied.Length <> 8 then
                failwith
                    $"%s{operation}: fd %d{fd}: getsockopt reported %d{copied.Length} bytes for the shim's eight-byte struct linger. This is an interpreter bug."

            let option =
                {
                    OnOff = SimulatedUnixPlatform.decodeCInt platform copied 0
                    Seconds = SimulatedUnixPlatform.decodeCInt platform copied 4
                }

            state.MapKernel (EmulatedKernel.withUnix unix)
            |> writeBytesThrough
                ctx
                operation
                (requireStorage operation "option" optionArgument)
                (ImmutableArray.CreateRange (SocketOptionPal.encodeLingerOption option))
            |> complete UnixErrorPal.palSuccess
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, LingerOption*), which may return an enum over int"

    let private createSocketEventPort (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer _ ], MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            // `int32_t SystemNative_CreateSocketEventPort(intptr_t* port)`
            // (pal_networking.c:3429). `epoll_create1(EPOLL_CLOEXEC)` on Linux
            // and `kqueue()` on Darwin, both of which hand back an ordinary
            // descriptor onto an anonymous kernel object.
            //
            // Returns a PAL `Interop.Error` rather than -1-and-errno, so
            // `LastSystemError` is not touched: the sole managed caller,
            // `SocketAsyncEngine`, switches on the returned value.
            //
            // The wrapper's own failure is its null screen; a port that would
            // reach the kernel library's descriptor bound is refused, which
            // fails the run.
            let operation = "SystemNative_CreateSocketEventPort"

            let portArgument = bufferPointerArgument operation "port" instruction.Arguments.[0]

            match portArgument with
            | BufferPointer.RawAddress 0UL ->
                // The wrapper's *only* screen is `port == NULL`, and it answers
                // before creating anything, so no descriptor leaks here.
                state
                |> IlMachineState.pushToEvalStack'
                    (EvalStackValue.Int32 (Int32Source.Verbatim (UnixErrorPal.toPal UnixError.EFAULT)))
                    ctx.Thread
                |> NativeHandlerResult.completed
            | _ ->

            match BufferPointer.dereferenceable portArgument with
            | None ->
                // Deliberately *not* EFAULT. A non-null address naming no
                // storage passes the wrapper's null check, so the real code
                // creates the descriptor and then faults on its unconditional
                // `*port = fd` store — a SIGSEGV that kills the process, not an
                // error code the guest can catch. Answering EFAULT here would
                // turn that crash into a plausible wrong answer and let the
                // guest continue with a descriptor table the real run would
                // never have reached.
                failwith
                    $"%s{operation}: `port` is %O{portArgument}, which is not null but names no storage. The C wrapper screens only `port == NULL`, so a real run would create the descriptor and then fault storing through this address; PawPrint does not model that fault. Pass a real out-parameter."
            | Some port ->

            let created, system =
                match SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform with
                | SimulatedUnixFlavour.Linux ->
                    UnixPoll.epollCreate1
                        (state.Kernel.Caller ctx.Thread)
                        EpollCreateFlags.CloseOnExec
                        state.Kernel.System
                | SimulatedUnixFlavour.Darwin -> UnixKqueue.kqueue (state.Kernel.Caller ctx.Thread) state.Kernel.System

            // The inner function's `*port = -1` and the PAL conversion of its
            // errno, or the descriptor and `Error_SUCCESS`.
            let fd, palError, state =
                match created with
                | DescriptorAnswer.Returned fd -> fd, UnixErrorPal.palSuccess, withAnswered system state
                | DescriptorAnswer.Failed error -> -1, UnixErrorPal.toPal error, withErrno ctx error system state

            // `*port = fd`, as an `intptr_t`: eight bytes on every platform
            // PawPrint models, little-endian on both x64 and arm64. The C
            // performs this store unconditionally, on the error path too, where
            // it writes the inner function's -1.
            let bytes = Array.zeroCreate<byte> 8
            BinaryPrimitives.WriteInt64LittleEndian (Span<byte> bytes, int64 fd)

            writeBytesThrough ctx operation port (ImmutableArray.CreateRange bytes) state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (nint*), which may return an enum over int"

    let private closeSocketEventPort (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            // `int32_t SystemNative_CloseSocketEventPort(intptr_t port)`
            // (pal_networking.c:3442), which is `close(2)` on the descriptor and
            // nothing else. It does *not* check that the descriptor names a
            // port, so closing an ordinary file through it succeeds — modelled
            // here by deferring to the same registry operation
            // `SystemNative_Close` uses.
            //
            // The C maps both success and EINTR to `Error_SUCCESS`; PawPrint
            // delivers no signals during a close, so EINTR is unreachable and
            // EBADF is the only failure.
            //
            // The PAL code is the return value, but `close(2)` itself still sets
            // `errno` on the way past — so a guest that declared this entry point
            // `SetLastError = true`, or that reads `Marshal.GetLastSystemError`
            // after a raw P/Invoke, must see EBADF rather than whatever was there
            // before. Same failure path as `SystemNative_Close`, and errno is
            // left untouched on success by the same Unix convention.
            let operation = "SystemNative_CloseSocketEventPort"
            let fd = fdArgument operation instruction.Arguments.[0]

            let error, state =
                match UnixDescriptor.close (state.Kernel.Caller ctx.Thread) fd state.Kernel.System with
                | SyscallAnswer.Completed _, system -> UnixErrorPal.palSuccess, withAnswered system state
                | SyscallAnswer.Failed error, system -> UnixErrorPal.toPal error, withErrno ctx error system state

            state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim error)) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (nint), which may return an enum over int"

    let private createSocketEventBuffer (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ; ConcretePointer _ ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            // `int32_t SystemNative_CreateSocketEventBuffer(int32_t count,
            // SocketEvent** buffer)` (pal_networking.c:3447):
            //
            //     if (buffer == NULL || count < 0) return Error_EFAULT;
            //     size_t bufferSize;
            //     if (!multiply_s(SocketEventBufferElementSize, (size_t)count, &bufferSize) ||
            //         (*buffer = (SocketEvent*)malloc(bufferSize)) == NULL)
            //         return Error_ENOMEM;
            //     return Error_SUCCESS;
            //
            // The two EFAULT conditions answer identically, so no input can
            // distinguish the order they are tested in and there is nothing here to
            // order. The element type of `buffer` is matched with a wildcard for the
            // same reason `SystemNative_WaitForSocketEvents` does it: CoreLib says
            // `SocketEvent**`, a hand-rolled P/Invoke says `byte**` or `void**`, and
            // what is stored through it is a pointer either way.
            let operation = "SystemNative_CreateSocketEventBuffer"

            let requestedCount = NativeCall.int32Argument operation instruction.Arguments.[0]

            let bufferArgument =
                bufferPointerArgument operation "buffer" instruction.Arguments.[1]

            // EFAULT is the wrapper's only answer, and it answers before the
            // allocation, so neither of the two arms below can leak a block.
            let refuseBeforeAllocating () : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack'
                    (EvalStackValue.Int32 (Int32Source.Verbatim (UnixErrorPal.toPal UnixError.EFAULT)))
                    ctx.Thread
                |> NativeHandlerResult.completed

            match bufferArgument with
            | BufferPointer.RawAddress 0UL -> refuseBeforeAllocating ()
            | _ ->

            if requestedCount < 0 then
                refuseBeforeAllocating ()
            else

            match BufferPointer.dereferenceable bufferArgument with
            | None ->
                // Deliberately not EFAULT, for the reason `CreateSocketEventPort`
                // records of its own out-parameter: the wrapper screens only
                // `buffer == NULL`, so a non-null address naming no storage reaches
                // the unconditional store and faults there. That is a SIGSEGV, not an
                // error code the guest can catch.
                failwith
                    $"%s{operation}: `buffer` is %O{bufferArgument}, which is not null but names no storage. The C wrapper screens only `buffer == NULL`, so a real run would allocate and then fault storing through this address; PawPrint does not model that fault. Pass a real out-parameter."
            | Some destination ->

            // `*buffer = ptr`, routed the way the guest's own `stind.i` would route it
            // rather than as eight synthesised bytes: a pointer has no byte image here,
            // and the guest reads the slot back with `ldind.i`, which wants a native-int
            // cell carrying the pointer's provenance. `AppContextSeed.allocatePointerArray`
            // records the same value shape for the same reason.
            //
            // Room for the eight bytes the C stores is required first, so a guest that
            // passed the address of a single byte is told so rather than having a pointer
            // cell dropped over a one-byte location.
            let storePointer (pointer : ManagedPointerSource) (state : IlMachineState) : IlMachineState =
                requireBufferRoom ctx operation BufferTransfer.Into destination 8 state

                IlMachineState.writeIndirectPrimitiveStore
                    ctx.BaseClassTypes
                    state
                    (ManagedPointerSource.requireAddressed destination)
                    (CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.ofManagedPointer pointer)))

            let stride = SocketEventsPal.socketEventBufferElementSize state.Kernel.UnixPlatform

            // In `int64`, because the point is to decide whether the product fits the
            // interpreter's `int32` byte-offset model before anything truncates it.
            let extent = int64 requestedCount * int64 stride

            if extent > int64 System.Int32.MaxValue then
                // A native block is addressed by an `int32` byte offset, so this
                // request has no block to hand back. Reported as the allocation
                // failure it is, which is what `SystemNative_Malloc` and
                // `SystemNative_Calloc` already do with a size the interpreter cannot
                // represent, and ENOMEM is one of this entry point's own two answers.
                //
                // Note this is a divergence rather than a limit the real thing shares:
                // `multiply_s` cannot overflow a 64-bit `size_t` for any `int32` count,
                // and a `malloc` of tens of gigabytes succeeds by overcommit (measured:
                // `malloc(16 * INT_MAX)` returns a block on this host). So every count
                // above `Int32.MaxValue / stride` succeeds on a real runtime and fails
                // here.
                //
                // Which of the C's two ENOMEM routes this is decides two things. Whether
                // `*buffer` is written: the `multiply_s` route short-circuits before the
                // store and leaves the caller's value alone, while the
                // `malloc`-returned-NULL route has already stored. And whether `errno`
                // moves: `multiply_s` is arithmetic and touches nothing, while a failed
                // `malloc` sets `errno` to ENOMEM on both platforms modelled here
                // (measured: `malloc(SIZE_MAX)` leaves errno 12 where it was 7 before).
                //
                // This is the `malloc` route — the product is representable, it is the
                // block that is not — so the out-parameter is nulled and `errno` is set.
                // The PAL code is the return value, as for
                // `SystemNative_CloseSocketEventPort`, but a guest that declared this
                // entry point `SetLastError = true`, or that reads
                // `Marshal.GetLastSystemError` after a raw P/Invoke, still sees what libc
                // would have left behind. ENOMEM's raw number is 12 under both
                // numberings, so no flavour decision arises.
                let state = storePointer ManagedPointerSource.Null state

                withErrnoOnly ctx UnixError.ENOMEM state
                |> IlMachineState.pushToEvalStack'
                    (EvalStackValue.Int32 (Int32Source.Verbatim (UnixErrorPal.toPal UnixError.ENOMEM)))
                    ctx.Thread
                |> NativeHandlerResult.completed
            else

            // Uninitialised, as `malloc` hands it over: a guest that reads an element
            // before `WaitForSocketEvents` has filled it sees the uninitialised fill
            // rather than luckily reading zeros.
            //
            // `count == 0` allocates a zero-byte block, which is a distinct non-null
            // pointer that cannot be dereferenced. C permits `malloc(0)` to answer
            // NULL instead, but both libcs PawPrint is ever compared against hand back
            // a unique pointer (measured on Darwin, documented for glibc).
            let allocated, state =
                IlMachineState.allocateNativeMemory
                    MemoryBlockInitialization.Uninitialized
                    NativeBlockAlignment.malloc
                    (int extent)
                    state

            storePointer allocated state
            |> IlMachineState.pushToEvalStack'
                (EvalStackValue.Int32 (Int32Source.Verbatim UnixErrorPal.palSuccess))
                ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (int, SocketEvent**), which may return an enum over int"

    let private freeSocketEventBuffer (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer _ ], MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            // `int32_t SystemNative_FreeSocketEventBuffer(SocketEvent* buffer)`
            // (pal_networking.c:3464), which is `free(buffer)` and then
            // `return Error_SUCCESS` — no screen of any kind, so `free(NULL)`'s
            // documented no-op is the only reason a null argument is safe.
            //
            // Implemented alongside the create half rather than after it: the sole
            // managed caller's own failure path (`SocketAsyncEngine.FreeNativeResources`,
            // reached from the constructor's catch) releases the buffer, so a guest
            // that got as far as allocating one can already reach this.
            //
            // A pointer naming no live native block is a `failwith` rather than the
            // C's unconditional SUCCESS, which is the same choice `SystemNative_Free`
            // makes: the real `free` would corrupt its heap and report success, and
            // PawPrint reports the corruption instead.
            let operation = "SystemNative_FreeSocketEventBuffer"

            let ptr =
                NativeCall.managedPointerOfPointerArgument operation "buffer" instruction.Arguments.[0]

            let state =
                match NativeCall.tryResolveNativeHeapFreeTarget ptr with
                | Ok None -> state
                | Ok (Some block) -> IlMachineState.freeNativeMemory block state
                | Error reason -> failwith $"%s{operation}: %s{reason}"

            state
            |> IlMachineState.pushToEvalStack'
                (EvalStackValue.Int32 (Int32Source.Verbatim UnixErrorPal.palSuccess))
                ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (SocketEvent*), which may return an enum over int"

    let private tryChangeSocketEventRegistration (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcreteIntPtr state.TypeSystem.ConcreteTypes
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32
            (ConcreteIntPtr state.TypeSystem.ConcreteTypes | ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UIntPtr | ConcretePointer _) ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            // `int32_t SystemNative_TryChangeSocketEventRegistration(intptr_t
            // port, intptr_t socket, int32_t currentEvents, int32_t newEvents,
            // uintptr_t data)` (pal_networking.c:3471):
            //
            //     const int32_t SupportedEvents = SA_READ | SA_WRITE | SA_READCLOSE | SA_CLOSE | SA_ERROR;
            //     if ((currentEvents & ~SupportedEvents) != 0 || (newEvents & ~SupportedEvents) != 0)
            //         return Error_EINVAL;
            //     if (currentEvents == newEvents) return Error_SUCCESS;
            //     return TryChangeSocketEventRegistrationInner(portFd, socketFd, ..., data);
            //
            // CoreLib declares the event arguments as its `SocketEvents` enum, and
            // `data` as `IntPtr`; a guest may say `UIntPtr`, as the C does, or
            // `void*`.
            let operation = "SystemNative_TryChangeSocketEventRegistration"

            let currentEvents = NativeCall.int32Argument operation instruction.Arguments.[2]
            let newEvents = NativeCall.int32Argument operation instruction.Arguments.[3]

            let complete (palError : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
                |> NativeHandlerResult.completed

            // The wrapper's two screens. Both answer in user space having run
            // no syscall — errno keeps whatever it held — and both precede any
            // *use* of the descriptor arguments (`ToFileDescriptor` is a cast,
            // not a lookup), so the fds are decoded only past them: a guest
            // may pass a pointer as `port` beside equal masks, and the real
            // wrapper truncates it unread.
            if
                currentEvents &&& ~~~SocketEventsPal.supported <> 0
                || newEvents &&& ~~~SocketEventsPal.supported <> 0
            then
                complete (UnixErrorPal.toPal UnixError.EINVAL) state
            elif currentEvents = newEvents then
                complete UnixErrorPal.palSuccess state
            else

            // Past the wrapper: the call consults its descriptors now.
            let portFd = fdArgument operation instruction.Arguments.[0]
            let targetFd = fdArgument operation instruction.Arguments.[1]

            // `uintptr_t data`, held verbatim for delivery in
            // `SocketEvent.Data` when an event fires; CoreLib passes
            // `SocketAsyncContext.GlobalContextIndex`, a small integer, and a
            // hand-rolled `void*` import arrives as a runtime pointer whose
            // verbatim bit pattern is just as storable. Decoded *leniently*:
            // `epoll_ctl` treats `data` as opaque and its failures never read
            // it, so an undecodable value — one with provenance PawPrint
            // cannot materialise to eight bytes — must not abort a call that
            // was going to answer EBADF/EPERM/EEXIST/ENOENT anyway. The
            // `Error` here aborts below, only once the registration is known
            // to commit.
            let data : Result<uint64, string> =
                match CliType.unwrapPrimitiveLikeDeep instruction.Arguments.[4] with
                | CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim value)) -> Ok (uint64 value)
                | CliType.RuntimePointer (CliRuntimePointer.Verbatim value) -> Ok (uint64 value)
                | CliType.RuntimePointer (CliRuntimePointer.Managed ManagedPointerSource.Null) -> Ok 0UL
                | other ->
                    Error
                        $"%s{operation}: `data` is %O{other}, which is not a verbatim bit pattern. The stored value is delivered back verbatim in SocketEvent.Data when an event fires, and PawPrint cannot materialise a provenance-tracked value to the eight bytes a real kernel would hold. Pass an integer-valued IntPtr."

            // An undecodable `data` flows in as a zero placeholder: it can
            // never be stored, because the commit path below aborts on `Error`
            // before the new table escapes.
            let placeholder =
                match data with
                | Ok value -> value
                | Error _ -> 0UL

            match SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform with
            | SimulatedUnixFlavour.Darwin ->
                // `kevent(port, changes, n, NULL, 0, NULL)`, with the changelist
                // `SocketEventsPal.keventChanges` transcribes; the shim's EINTR
                // loop never turns, a call with no events to take never sleeping.
                // With no room in the eventlist, any receipt is dropped and a
                // failing change ends the call, the changes before it applied.
                let changes =
                    SocketEventsPal.keventChanges
                        (EmulatedRuntime.ofCoreLib ctx.BaseClassTypes.Corelib)
                        targetFd
                        currentEvents
                        newEvents
                        placeholder

                let kevent (changes : Kevent list) =
                    UnixKqueue.kevent
                        (state.Kernel.Caller ctx.Thread)
                        portFd
                        (List.length changes)
                        changes
                        0
                        (UserBuffer.Unmapped 0UL)
                        TimespecArgument.Null
                        state.Kernel.System

                // An `EV_ADD` commits exactly when the changelist up to and
                // including it succeeds, the eventlist having no room for a
                // failure to be echoed into. Only then would the real kernel
                // store the caller's `data`, and the zero placeholder must not
                // survive into the table in its place.
                match data with
                | Error message when
                    changes
                    |> List.indexed
                    |> List.exists (fun (index, change) ->
                        change.Flags &&& KeventFlags.Add <> 0us
                        && (
                            match kevent (List.truncate (index + 1) changes) with
                            | KeventOutcome.Answered [], _ -> true
                            | _ -> false
                        )
                    )
                    ->
                    failwith message
                | Error _
                | Ok _ ->

                match kevent changes with
                | KeventOutcome.Failed error, system ->
                    let numbering = SimulatedUnixPlatform.rawErrnoNumbering state.Kernel.UnixPlatform

                    state.MapKernel (
                        EmulatedKernel.withUnix system
                        >> EmulatedKernel.withLastSystemError ctx.Thread (UnixError.toRawErrnoUnder numbering error)
                    )
                    |> complete (UnixErrorPal.toPal error)
                | KeventOutcome.Answered [], system ->
                    // A successful `kevent` leaves errno alone. An ADD of a ready
                    // filter has queued its registration inside the kernel change,
                    // and if a waiter is parked on the kqueue, `Program`'s
                    // readiness sweep wakes it before the next scheduling decision.
                    state.MapKernel (EmulatedKernel.withUnix system)
                    |> complete UnixErrorPal.palSuccess
                | outcome, _ ->
                    failwith
                        $"%s{operation}: kevent with no room for events answered %A{outcome}, where it returns at once with none (this is an interpreter bug)."
            | SimulatedUnixFlavour.Linux ->

            match
                SocketEventsPal.tryChangeSocketEventRegistration
                    (state.Kernel.Caller ctx.Thread)
                    portFd
                    targetFd
                    currentEvents
                    newEvents
                    placeholder
                    state.Kernel.System
            with
            | EpollCtlAnswer.Failed reason, _ ->
                // The syscall failed, so it set errno on the way past.
                let unixError = EpollCtlError.toErrno reason

                withErrnoOnly ctx unixError state |> complete (UnixErrorPal.toPal unixError)
            | EpollCtlAnswer.Changed, system ->
                match data with
                | Error message when newEvents <> 0 ->
                    // A non-empty new mask made this an ADD or a MOD (the
                    // equal-mask screen rules out both masks being empty),
                    // and it committed, so the real
                    // kernel would now store the caller's bits; this is the
                    // first point at which the value matters, and the zero
                    // placeholder above must not survive into the table.
                    failwith message
                | Error _
                | Ok _ ->

                // A successful `epoll_ctl` leaves errno alone. An ADD or MOD
                // of an already-ready target has made the registration
                // pending inside the kernel change, and if a waiter is
                // parked on the port, `Program`'s readiness sweep wakes it
                // before the next scheduling decision.
                state.MapKernel (EmulatedKernel.withUnix system)
                |> complete UnixErrorPal.palSuccess
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "int (nint port, nint socket, int currentEvents, int newEvents, nint data), which may return an enum over int, and where currentEvents and newEvents may each be an enum over int, and data may be nuint or a pointer"

    let private waitForSocketEvents (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            // `int32_t SystemNative_WaitForSocketEvents(intptr_t port,
            // SocketEvent* buffer, int32_t* count)` (pal_networking.c:3492):
            //
            //     if (buffer == NULL || count == NULL || *count < 0) return Error_EFAULT;
            //     return WaitForSocketEventsInner(ToFileDescriptor(port), buffer, count);
            //
            // and the inner function is `epoll_wait(port, events, *count, -1)`
            // under epoll or `kevent(port, NULL, 0, events, *count, NULL)` under
            // kqueue — an *infinite* timeout in both cases, with the EINTR retry
            // in the loop condition, so a signal ends a wait only for the loop
            // to make it again, past the wrapper's screens.
            //
            // The buffer's element type is matched with a wildcard: CoreLib
            // declares it `SocketEvent*` (Interop.SocketEvent.cs), and a guest
            // hand-rolling the P/Invoke will say `byte*` or `void*`. Nothing here
            // addresses an element, only the byte range they span, so the pointee
            // type is not consulted.
            //
            // Five of the eight rows of this entry point's contract differ between
            // the two flavours. Past the wrapper's own screens, each kernel's
            // ladder is its library call's: `UnixPoll.epollWait` and
            // `UnixKqueue.kevent`.
            let operation = "SystemNative_WaitForSocketEvents"

            // `port` is deliberately *not* decoded yet, and neither is `count`
            // classified: the wrapper's screen is `buffer == NULL || count == NULL
            // || *count < 0`, which short-circuits, and only then reaches
            // `ToFileDescriptor(port)`. So a guest may legally pass a `port` that is
            // no number at all — a function pointer, a type handle — alongside a null
            // buffer, and the answer is EFAULT rather than anything about a
            // descriptor. `fdArgument` refuses such a value, which is right, so it
            // must not run until the call is known to consult the argument.
            let buffer = bufferPointerArgument operation "buffer" instruction.Arguments.[1]

            let flavour = SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform

            // The wrapper's own three rows. It answers them in user space, having
            // run no syscall — so `errno` keeps whatever it already held, and
            // `*count` is left exactly as the caller set it.
            let refuseBeforeSyscall () : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack'
                    (EvalStackValue.Int32 (Int32Source.Verbatim (UnixErrorPal.toPal UnixError.EFAULT)))
                    ctx.Thread
                |> NativeHandlerResult.completed

            match buffer with
            | BufferPointer.RawAddress 0UL -> refuseBeforeSyscall ()
            | _ ->

            let countPointer = bufferPointerArgument operation "count" instruction.Arguments.[2]

            match countPointer with
            | BufferPointer.RawAddress 0UL -> refuseBeforeSyscall ()
            | _ ->

            let countCell =
                match BufferPointer.dereferenceable countPointer with
                | Some cell -> cell
                | None ->
                    // Deliberately not EFAULT. `*count` is dereferenced by the
                    // wrapper itself, in user space, so a non-null address naming
                    // no storage is a SIGSEGV that kills the process rather than
                    // an error code the guest can catch — the same reasoning
                    // `SystemNative_CreateSocketEventPort` applies to its own
                    // out-parameter store.
                    failwith
                        $"%s{operation}: `count` is %O{countPointer}, which is not null but names no storage. The C wrapper dereferences it in user space, so a real run would fault; PawPrint does not model that fault. Pass a real in-out parameter."

            // A row the syscall reached and failed. Two consequences beyond the
            // returned PAL code: the inner function writes its flavour's sentinel
            // through `count`, and the syscall set `errno` on the way past — which
            // a guest declaring this entry point `SetLastError = true` can read
            // back, exactly as for `SystemNative_CloseSocketEventPort`.
            let failFromSyscallIn (state : IlMachineState) (error : UnixError) : NativeHandlerResult =
                let sentinel =
                    // `*count = 0` under epoll and `*count = -1` under kqueue,
                    // both unconditional in their own error branch.
                    match flavour with
                    | SimulatedUnixFlavour.Linux -> 0
                    | SimulatedUnixFlavour.Darwin -> -1

                let numbering = SimulatedUnixPlatform.rawErrnoNumbering state.Kernel.UnixPlatform
                let bytes = Array.zeroCreate<byte> 4
                BinaryPrimitives.WriteInt32LittleEndian (Span<byte> bytes, sentinel)

                writeBytesThrough ctx operation countCell (ImmutableArray.CreateRange bytes) state
                |> fun state ->
                    state.MapKernel (
                        EmulatedKernel.withLastSystemError ctx.Thread (UnixError.toRawErrnoUnder numbering error)
                    )
                |> IlMachineState.pushToEvalStack'
                    (EvalStackValue.Int32 (Int32Source.Verbatim (UnixErrorPal.toPal error)))
                    ctx.Thread
                |> NativeHandlerResult.completed

            let failFromSyscall (error : UnixError) : NativeHandlerResult = failFromSyscallIn state error

            // What one `epoll_wait` returning does: write each event the kernel
            // delivered in the PAL's `SocketEvent` shape, which is
            // `SocketEventsPal.delivered`, and the count through `count`.
            let deliver (delivered : (uint64 * uint32) list) (state : IlMachineState) : NativeHandlerResult =
                let bufferPointer =
                    match BufferPointer.dereferenceable buffer with
                    | Some pointer -> pointer
                    | None ->
                        failwith
                            $"%s{operation}: the kernel delivered events to the event buffer %O{buffer}, which names no storage. The kernel refuses a delivery to any buffer but a mapped one, so this buffer's classification disagrees with its pointer (this is an interpreter bug)."

                let elementSize =
                    SocketEventsPal.socketEventBufferElementSize state.Kernel.UnixPlatform

                let bytes = Array.zeroCreate<byte> (List.length delivered * elementSize)

                delivered
                |> List.iteri (fun i (data, reported) ->
                    let palEvents = SocketEventsPal.delivered reported

                    BinaryPrimitives.WriteUInt64LittleEndian (Span<byte> (bytes, i * elementSize, 8), data)

                    BinaryPrimitives.WriteInt32LittleEndian (Span<byte> (bytes, i * elementSize + 8, 4), palEvents)
                // The trailing four bytes of each element are the struct's
                // explicit padding, already zero.
                )

                let countBytes = Array.zeroCreate<byte> 4
                BinaryPrimitives.WriteInt32LittleEndian (Span<byte> countBytes, List.length delivered)

                // A successful wait leaves errno alone.
                state
                |> writeBytesThrough ctx operation bufferPointer (ImmutableArray.CreateRange bytes)
                |> writeBytesThrough ctx operation countCell (ImmutableArray.CreateRange countBytes)
                |> IlMachineState.pushToEvalStack'
                    (EvalStackValue.Int32 (Int32Source.Verbatim UnixErrorPal.palSuccess))
                    ctx.Thread
                |> NativeHandlerResult.completed

            // Park re-entrantly: leave the native frame on the stack and the
            // caller's program counter naming the call, so that a wake —
            // the driver's sweep flipping this thread back to Runnable once
            // `UnixWait.wake` wakes it — re-enters this handler, which finishes
            // the call from the task's park record and writes the event batch
            // through the caller's own `buffer`, rather than the wake having to
            // reach into a frame it does not own from some other thread's step.
            let refusing (e : exn) : 'a =
                KernelRefusal.failAdvising
                    operation
                    (KernelRefusal.advising
                        [ BufferPointer.unmodelledHint buffer ; $"The event buffer was %O{buffer}." ])
                    e

            let settle
                (outcome : EpollWaitOutcome)
                (system : UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>)
                : NativeHandlerResult
                =
                match outcome with
                // A signal ended the sleep, and the shim's `epoll_wait` and
                // `kevent` loops call again after EINTR.
                | EpollWaitOutcome.Interrupted ->
                    callAgainAfterSignal ctx operation (Some NativeLocals.SocketEventWaitLoop) system state
                | EpollWaitOutcome.Failed error -> failFromSyscall error
                | EpollWaitOutcome.Answered delivered ->
                    deliver delivered (state.MapKernel (EmulatedKernel.withUnix system))
                | EpollWaitOutcome.WouldBlock _ ->
                    state.MapKernel (EmulatedKernel.withUnix system)
                    |> Scheduler.parkInSyscall ctx.Thread
                    |> NativeHandlerResult.blockedRetainingFrame

            // What one `kevent` returning does, as `settle` is for `epoll_wait`.
            let settleKevent
                (outcome : KeventOutcome)
                (system : UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>)
                : NativeHandlerResult
                =
                match outcome with
                | KeventOutcome.Interrupted ->
                    callAgainAfterSignal ctx operation (Some NativeLocals.SocketEventWaitLoop) system state
                // EBADF from a finishing call, whose system no longer holds the
                // park, as well as from a first one, whose system is unchanged.
                | KeventOutcome.Failed error ->
                    failFromSyscallIn (state.MapKernel (EmulatedKernel.withUnix system)) error
                | KeventOutcome.Answered [] ->
                    // A count of zero or less, which `kevent` answers with no
                    // events at once. The wrapper's "we should never see 0
                    // events" assertion is compiled out of the shipped release
                    // build, so it falls through, writes `*count = 0` and reports
                    // success. `errno` is untouched, the syscall having not
                    // failed.
                    let bytes = Array.zeroCreate<byte> 4
                    BinaryPrimitives.WriteInt32LittleEndian (Span<byte> bytes, 0)

                    state.MapKernel (EmulatedKernel.withUnix system)
                    |> writeBytesThrough ctx operation countCell (ImmutableArray.CreateRange bytes)
                    |> IlMachineState.pushToEvalStack'
                        (EvalStackValue.Int32 (Int32Source.Verbatim UnixErrorPal.palSuccess))
                        ctx.Thread
                    |> NativeHandlerResult.completed
                | KeventOutcome.Answered events ->
                    // `kevent` writes a 32-byte `struct kevent` per event from the
                    // start of the buffer, and the shim then converts each in place,
                    // in order, into a 16-byte `SocketEvent`: the `udata`, the
                    // `SocketEvents` mask (`SocketEventsPal.ofKevent`), and four
                    // bytes of padding its `memset` zeroes. The conversions overwrite
                    // the first half of what `kevent` wrote, and the second half
                    // stays as `kevent` left it, which a caller can read past
                    // `*count`. So the buffer gets both, every byte of the events
                    // `kevent` wrote.
                    let keventSize = 32
                    let socketEventSize = 16
                    let image = Array.zeroCreate<byte> (List.length events * keventSize)

                    events
                    |> List.iteri (fun j event ->
                        let at = j * keventSize
                        BinaryPrimitives.WriteUInt64LittleEndian (Span<byte> (image, at, 8), event.Ident)
                        BinaryPrimitives.WriteInt16LittleEndian (Span<byte> (image, at + 8, 2), event.Filter)
                        BinaryPrimitives.WriteUInt16LittleEndian (Span<byte> (image, at + 10, 2), event.Flags)
                        BinaryPrimitives.WriteUInt32LittleEndian (Span<byte> (image, at + 12, 4), event.FilterFlags)
                        BinaryPrimitives.WriteInt64LittleEndian (Span<byte> (image, at + 16, 8), event.Data)
                        BinaryPrimitives.WriteUInt64LittleEndian (Span<byte> (image, at + 24, 8), event.UserData)
                    )

                    events
                    |> List.iteri (fun i event ->
                        let at = i * socketEventSize
                        BinaryPrimitives.WriteUInt64LittleEndian (Span<byte> (image, at, 8), event.UserData)

                        BinaryPrimitives.WriteInt32LittleEndian (
                            Span<byte> (image, at + 8, 4),
                            SocketEventsPal.ofKevent event.Filter event.Flags
                        )

                        (Span<byte> (image, at + 12, 4)).Clear ()
                    )

                    let bufferPointer =
                        match BufferPointer.dereferenceable buffer with
                        | Some pointer -> pointer
                        | None ->
                            failwith
                                $"%s{operation}: the kernel delivered events to the event buffer %O{buffer}, which names no storage. The kernel refuses a delivery to any buffer but a mapped one, so this buffer's classification disagrees with its pointer (this is an interpreter bug)."

                    let countBytes = Array.zeroCreate<byte> 4
                    BinaryPrimitives.WriteInt32LittleEndian (Span<byte> countBytes, List.length events)

                    // A successful wait leaves errno alone.
                    state.MapKernel (EmulatedKernel.withUnix system)
                    |> writeBytesThrough ctx operation bufferPointer (ImmutableArray.CreateRange image)
                    |> writeBytesThrough ctx operation countCell (ImmutableArray.CreateRange countBytes)
                    |> IlMachineState.pushToEvalStack'
                        (EvalStackValue.Int32 (Int32Source.Verbatim UnixErrorPal.palSuccess))
                        ctx.Thread
                    |> NativeHandlerResult.completed
                | KeventOutcome.Echoed changes
                | KeventOutcome.FailedAfterEchoing (_, changes) ->
                    failwith
                        $"%s{operation}: kevent echoed %d{List.length changes} changes, but the shim's wait passes no changelist (this is an interpreter bug)."
                | KeventOutcome.WouldBlock _ ->
                    state.MapKernel (EmulatedKernel.withUnix system)
                    |> Scheduler.parkInSyscall ctx.Thread
                    |> NativeHandlerResult.blockedRetainingFrame

            // A woken thread re-enters this handler from the top, but the
            // syscall was already *entered*: the port identity and maxevents
            // it captured outlive anything the guest has done to the
            // arguments since — the count cell can be overwritten, and the
            // fd the wait was called through can be closed (the park holds the
            // description, so it outlives even its last descriptor until the
            // wait returns; under Darwin the close of the descriptor a kevent
            // was entered through also drains the kqueue, which ends the wait).
            // So a re-entry consults no screen and no descriptor table: the
            // kernel finishes the call from the park.
            match UnixThreadState.parkedIn (EmulatedKernel.taskOf ctx.Thread state.Kernel.Tasks) with
            | Some (ParkedSyscall.EpollWait _) ->
                let outcome, system =
                    try
                        UnixPoll.finishEpollWait (state.Kernel.Caller ctx.Thread) state.Kernel.System
                    with :? UnmodelledException as e ->
                        refusing e

                settle outcome system
            | Some (ParkedSyscall.Kevent _) ->
                let outcome, system =
                    try
                        UnixKqueue.finishKevent (state.Kernel.Caller ctx.Thread) state.Kernel.System
                    with :? UnmodelledException as e ->
                        refusing e

                settleKevent outcome system
            | Some (ParkedSyscall.Flock _) ->
                // Unreachable, and refused rather than treated as a first entry
                // for the reason `SystemNative_FLock`'s mirror of this gives: a
                // task parked in an `flock` is not running IL, so this can only
                // mean the acquisition's completion failed to clear its record,
                // and parking over it would destroy the evidence.
                failwith
                    $"%s{operation}: thread %O{ctx.Thread} entered a socket wait while its task is parked in an flock. A task blocks in one syscall at a time, so the acquisition's completion failed to clear its record (this is an interpreter bug)."
            | Some (ParkedSyscall.Poll _)
            | Some (ParkedSyscall.KqueuePoll _) ->
                // Unreachable, for the same reason.
                failwith
                    $"%s{operation}: thread %O{ctx.Thread} entered a socket wait while its task is parked in a poll. A task blocks in one syscall at a time, so the poll's completion failed to clear its record (this is an interpreter bug)."
            | Some (ParkedSyscall.Accept _) ->
                // Unreachable, for the same reason.
                failwith
                    $"%s{operation}: thread %O{ctx.Thread} entered a socket wait while its task is parked in an accept. A task blocks in one syscall at a time, so the accept's completion failed to clear its record (this is an interpreter bug)."
            | Some (ParkedSyscall.PipeRead _ as other)
            | Some (ParkedSyscall.SendFile _ as other)
            | Some (ParkedSyscall.PipeWrite _ as other)
            | Some (ParkedSyscall.SigSuspend as other)
            | Some (ParkedSyscall.Sleep _ as other)
            | Some (ParkedSyscall.Select _ as other)
            | Some (ParkedSyscall.SignalWait _ as other)
            | Some (ParkedSyscall.DatagramReceive _ as other)
            | Some (ParkedSyscall.DatagramSend _ as other)
            | Some (ParkedSyscall.Connect _ as other)
            | Some (ParkedSyscall.FifoOpen _ as other)
            | Some (ParkedSyscall.InotifyRead _ as other)
            | Some (ParkedSyscall.ConnectionRead _ as other)
            | Some (ParkedSyscall.ConnectionWrite _ as other)
            | Some (ParkedSyscall.Futex _ as other) ->
                // Unreachable, for the same reason.
                failwith
                    $"%s{operation}: thread %O{ctx.Thread} entered a socket wait while its task is parked in %A{other}. A task blocks in one syscall at a time, so that call's completion failed to clear its record (this is an interpreter bug)."
            | None ->

            let requestedCount =
                let bytes = readBytesThrough ctx operation countCell 4 state
                BinaryPrimitives.ReadInt32LittleEndian (bytes.AsSpan ())

            // A call `WaitForSocketEventsInner`'s loop makes again runs no
            // screen of the wrapper's: the syscall reads `*count` again, and
            // answers a negative itself.
            if
                requestedCount < 0
                && ctx.Instruction.NativeLocals <> Some NativeLocals.SocketEventWaitLoop
            then
                // EFAULT, which is the wrapper's own choice and neither kernel's:
                // `epoll_wait` answers EINVAL for a non-positive `maxevents`, and
                // never sees this value.
                refuseBeforeSyscall ()
            else

            // Past the wrapper, so the call really does consult `port` now.
            let fd = fdArgument operation instruction.Arguments.[0]
            let system = state.Kernel.System

            match flavour with
            | SimulatedUnixFlavour.Linux ->
                // `epoll_wait(port, events, *count, -1)`: the shim always waits
                // for ever.
                let outcome, system =
                    try
                        UnixPoll.epollWait
                            (state.Kernel.Caller ctx.Thread)
                            fd
                            requestedCount
                            (BufferPointer.toUserBuffer buffer)
                            -1
                            system
                    with :? UnmodelledException as e ->
                        refusing e

                settle outcome system
            | SimulatedUnixFlavour.Darwin ->

            // `kevent(port, NULL, 0, events, *count, NULL)`: no changes, and the
            // shim always waits for ever.
            let outcome, system =
                try
                    UnixKqueue.kevent
                        (state.Kernel.Caller ctx.Thread)
                        fd
                        0
                        []
                        requestedCount
                        (BufferPointer.toUserBuffer buffer)
                        TimespecArgument.Null
                        system
                with :? UnmodelledException as e ->
                    refusing e

            settleKevent outcome system
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, SocketEvent*, int*), which may return an enum over int"

    let private select (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_Select(int* readFds, int readFdsCount, int* writeFds,
        // int writeFdsCount, int* errorFds, int errorFdsCount, int32_t microseconds,
        // int maxFd, int* triggered)` (pal_networking.c), which on Linux answers
        // ENOTSUP and does nothing else. On Darwin:
        //
        //     ... an fd_set for each list, NULL for one with a count of 0
        //     *triggered = select(maxFd + 1, readSetPtr, writeSetPtr, errorSetPtr, microseconds < 0 ? NULL : &timeout);
        //     if (*triggered < 0) return ConvertErrorPlatformToPal(errno);
        //     for each entry of each list: *(readFds + i) = __DARWIN_FD_ISSET(*(readFds + i), readSetPtr);
        //
        // with no retry on EINTR. CoreLib's `Socket.Select` calls it on macOS, and
        // polls instead on Linux.
        | [ ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _ ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "SystemNative_Select"

            let complete (palError : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
                |> NativeHandlerResult.completed

            match SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform with
            | SimulatedUnixFlavour.Linux -> complete (UnixErrorPal.toPal UnixError.ENOTSUP) state
            | SimulatedUnixFlavour.Darwin ->

            let int32Argument (index : int) : int =
                NativeCall.int32Argument operation instruction.Arguments.[index]

            let maxFd = int32Argument 7

            // `maxFd + 1` would overflow.
            if maxFd = Int32.MaxValue then
                complete (UnixErrorPal.toPal UnixError.EINVAL) state
            else

            let microseconds = int32Argument 6

            // Each list's storage, which the C looks at only for a list with entries,
            // and its count.
            let lists : (string * ManagedPointerSource option * int) list =
                [ "readFds", 0 ; "writeFds", 2 ; "errorFds", 4 ]
                |> List.map (fun (name, index) ->
                    let count = int32Argument (index + 1)

                    let storage =
                        if count <= 0 then
                            None
                        else
                            bufferPointerArgument operation name instruction.Arguments.[index]
                            |> requireUnscreenedStorage operation name
                            |> Some

                    name, storage, count
                )

            let int32Bytes (value : int) : ImmutableArray<byte> =
                let bytes = Array.zeroCreate<byte> 4
                BinaryPrimitives.WriteInt32LittleEndian (Span<byte> bytes, value)
                ImmutableArray.CreateRange bytes

            let storeTriggered (value : int) (state : IlMachineState) : IlMachineState =
                writeBytesThrough
                    ctx
                    operation
                    (bufferPointerArgument operation "triggered" instruction.Arguments.[8]
                     |> requireUnscreenedStorage operation "triggered")
                    (int32Bytes value)
                    state

            // The descriptor in entry `index` of a list as it stands: the C reads each
            // once to build the set, and again to look its bit up afterwards.
            let descriptorAt
                (name : string)
                (storage : ManagedPointerSource)
                (index : int)
                (state : IlMachineState)
                : int
                =
                let bytes =
                    readBytesThrough ctx operation (bufferFieldAt ctx operation storage (4 * index) state) 4 state

                let fd = BinaryPrimitives.ReadInt32LittleEndian (bytes.AsSpan ())

                if fd < 0 || fd > maxFd then
                    failwith
                        $"%s{operation}: %s{name}[%d{index}] is %d{fd}, which is not between 0 and maxFd, %d{maxFd}. The C sets or reads a bit of its fd_set for it, which can lie outside the set. CoreLib passes the highest descriptor it was given, so this is a hand-rolled P/Invoke."

                fd

            let failed (error : UnixError) (state : IlMachineState) : NativeHandlerResult =
                state |> storeTriggered -1 |> complete (UnixErrorPal.toPal error)

            let reported (count : int) (sets : SelectSets) (state : IlMachineState) : NativeHandlerResult =
                let answered = [ sets.ReadSet ; sets.WriteSet ; sets.ErrorSet ]

                (storeTriggered count state, List.zip lists answered)
                ||> List.fold (fun state ((name, storage, listed), set) ->
                    match storage with
                    | None -> state
                    | Some storage ->

                    (state, List.init listed id)
                    ||> List.fold (fun state index ->
                        let fd = descriptorAt name storage index state

                        // The macro's value is the bit where it lies in its word, not 1.
                        let isSet = fd / 8 < set.Length && (set.[fd / 8] >>> (fd % 8)) &&& 1uy = 1uy

                        writeBytesThrough
                            ctx
                            operation
                            (bufferFieldAt ctx operation storage (4 * index) state)
                            (int32Bytes (if isSet then 1 <<< (fd % 32) else 0))
                            state
                    )
                )
                |> complete UnixErrorPal.palSuccess

            let withLocals (locals : NativeLocals option) (state : IlMachineState) : IlMachineState =
                IlMachineState.mapFrame
                    ctx.Thread
                    state.ThreadState.[ctx.Thread].ActiveMethodState
                    (MethodState.withNativeLocals locals)
                    state

            let caller = state.Kernel.Caller ctx.Thread

            let kernelCall (call : unit -> 'a) : 'a =
                try
                    call ()
                with :? UnmodelledException as e ->
                    KernelRefusal.failAdvising
                        operation
                        "CoreLib's Socket.Select reaches this with the sockets it was given; one that is a Unix-domain socket is refused."
                        e

            let makeCall () : SelectOutcome * UnixSystem<ThreadId, NativeSignalHandler, KernelAddress> =
                let pointer (_, _, count) : UserBuffer<KernelAddress> =
                    if count = 0 then
                        UserBuffer.Unmapped 0UL
                    else
                        UserBuffer.Mapped KernelAddress.ByValue

                let timeout =
                    if microseconds < 0 then
                        TimevalArgument.Null
                    else
                        TimevalArgument.Readable (int64 (microseconds / 1_000_000), microseconds % 1_000_000)

                // The shim's own sets, on its stack or its heap. It reads every list to fill
                // them before the call, so a list it could not read is refused whatever
                // the call would answer.
                let listed =
                    lists
                    |> List.map (fun (name, storage, count) ->
                        match storage with
                        | None -> name, [], count
                        | Some storage ->
                            name, List.init count (fun index -> descriptorAt name storage index state), count
                    )

                let setOf (bytes : int) (_, descriptors, count) : ImmutableArray<byte> =
                    if count = 0 then
                        ImmutableArray.Empty
                    else

                    let set = Array.zeroCreate<byte> bytes

                    for fd in descriptors do
                        set.[fd / 8] <- set.[fd / 8] ||| (1uy <<< (fd % 8))

                    ImmutableArray.CreateRange set

                match listed with
                | [ read ; write ; error ] ->
                    match
                        UnixSelect.select
                            caller
                            (maxFd + 1)
                            (pointer read)
                            (pointer write)
                            (pointer error)
                            timeout
                            state.Kernel.System
                    with
                    | CallProgress.Answered answered -> answered
                    | CallProgress.NeedsCopyIn paused ->
                        let bytes = PausedSelect.setBytes paused

                        UnixSelect.selectWithSets
                            {
                                ReadSet = setOf bytes read
                                WriteSet = setOf bytes write
                                ErrorSet = setOf bytes error
                            }
                            paused
                | _ -> failwith $"%s{operation}: the call has three lists (this is an interpreter bug)."

            let settle
                (outcome : SelectOutcome, system : UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>)
                : NativeHandlerResult
                =
                match outcome with
                | SelectOutcome.Answered (SelectAnswer.Reported (count, sets)) ->
                    withAnswered system state |> reported count sets
                | SelectOutcome.Answered (SelectAnswer.Failed error) -> withErrno ctx error system state |> failed error
                | SelectOutcome.WouldBlock _ ->
                    // Park re-entrantly, as `SystemNative_Poll` does: a wake re-enters this
                    // handler, which finishes the call from the task's park record.
                    withAnswered system state
                    |> Scheduler.parkInSyscall ctx.Thread
                    |> NativeHandlerResult.blockedRetainingFrame
                | SelectOutcome.Interrupted ->
                    // Only the leader takes a signal (`SignalDispatch.poll`), so only the
                    // leader returns to user mode, which ends the call.
                    if ctx.Thread <> state.Kernel.Leader then
                        failwith
                            $"%s{operation}: a signal interrupted thread %O{ctx.Thread}'s select, but PawPrint returns only the leader %O{state.Kernel.Leader} to user mode. Nothing PawPrint answers directs a signal at any other thread (this is an interpreter bug)."

                    withAnswered system state
                    |> withLocals (Some NativeLocals.AwaitingReturnToUser)
                    |> NativeHandlerResult.reenterRetainingFrame

            match instruction.NativeLocals with
            // The shim makes the call once, so the `EINTR` that a signal ends it with is
            // the guest's to see.
            | Some (NativeLocals.ReturnedToUser InterruptedCall.FailsWithEintr) ->
                state
                |> withLocals None
                |> withErrnoOnly ctx UnixError.EINTR
                |> failed UnixError.EINTR
            | Some locals ->
                failwith
                    $"%s{operation}: thread %O{ctx.Thread}'s select frame keeps %A{locals}, and a select either has not returned to user mode since a signal interrupted it or failed with EINTR as it did (this is an interpreter bug)."
            | None ->

            match UnixThreadState.parkedIn (EmulatedKernel.taskOf ctx.Thread state.Kernel.Tasks) with
            | Some (ParkedSyscall.Select _) ->
                kernelCall (fun () -> UnixSelect.finishSelect caller state.Kernel.System)
                |> settle
            | Some other ->
                failwith
                    $"%s{operation}: thread %O{ctx.Thread} entered a select while its task is parked in %A{other}. A task blocks in one syscall at a time, so that call's completion failed to clear its record (this is an interpreter bug)."
            | None -> kernelCall makeCall |> settle
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "int (int*, int, int*, int, int*, int, int, int, int*), which may return an enum over int"

    let private poll (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _ ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            // `int32_t SystemNative_Poll(PollEvent* pollEvents, uint32_t
            // eventCount, int32_t milliseconds, uint32_t* triggered)`
            // (pal_io.c:1109), whose whole body is `Common_Poll`
            // (pal_io_common.h:143):
            //
            //     if (pollEvents == NULL || triggered == NULL) return Error_EFAULT;
            //     if (milliseconds < -1)                       return Error_EINVAL;
            //     ... convert each entry's Events, poll(2), convert each revents
            //     *triggered = (uint32_t)rv;
            //     return Error_SUCCESS;
            //
            // Both the buffer and the count pointer are matched with a wildcard
            // pointee: CoreLib declares them `PollEvent*` and `uint*`, and a
            // guest hand-rolling the P/Invoke will say `byte*` or `void*`.
            // Element bytes are addressed individually, so the pointee type is
            // never consulted.
            let operation = "SystemNative_Poll"

            let complete (palError : int) (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim palError)) ctx.Thread
                |> NativeHandlerResult.completed

            // The wrapper's two screens, in its order. Both are answered in user
            // space having run no syscall, so `errno` keeps whatever it held and
            // `*triggered` is left exactly as the caller set it — the C returns
            // before assigning it.
            //
            // The null check deliberately precedes any use of `eventCount`, which
            // is the one row where this entry point and libc `poll(2)` disagree:
            // `poll(NULL, 0, 0)` succeeds with `rv = 0` on both kernels, while
            // `SystemNative_Poll(NULL, 0, …)` answers EFAULT.
            let pollEvents =
                bufferPointerArgument operation "pollEvents" instruction.Arguments.[0]

            let triggeredPointer =
                bufferPointerArgument operation "triggered" instruction.Arguments.[3]

            match pollEvents, triggeredPointer with
            | BufferPointer.RawAddress 0UL, _
            | _, BufferPointer.RawAddress 0UL -> complete (UnixErrorPal.toPal UnixError.EFAULT) state
            | _ ->

            let milliseconds = NativeCall.int32Argument operation instruction.Arguments.[2]

            if milliseconds < -1 then
                complete (UnixErrorPal.toPal UnixError.EINVAL) state
            else

            let eventCount = NativeCall.uint32Argument operation instruction.Arguments.[1]

            // Resolved only when at least one entry is actually read. With
            // `eventCount = 0` the C dereferences `pollEvents` nowhere — the
            // copy-in loop is its only reader, and it does not run — so any
            // non-null bit pattern is legal there: the call succeeds and stores
            // zero through `triggered`. `SocketPal.Select` reaches exactly that
            // shape when every list it was given is empty.
            let entriesStorage : ManagedPointerSource option =
                if eventCount = 0u then
                    None
                else
                    Some (requireStorage operation "pollEvents" pollEvents)

            // `struct PollEvent` is `{ int32 FileDescriptor; int16 Events; int16
            // TriggeredEvents; }` (Interop.Poll.Structs.cs) — eight bytes, no
            // padding on either architecture PawPrint models. The layout is the
            // PAL's own transcription rather than a kernel fact, which is why it
            // stays here: `struct pollfd` is `{ int; short; short }` too, but a
            // kernel never sees this array.
            let entryStride = 8
            let eventsOffset = 4
            let triggeredEventsOffset = 6

            let totalBytes = int64 eventCount * int64 entryStride

            if totalBytes > int64 Int32.MaxValue then
                // An interpreter limit rather than a kernel one, and named as
                // such.
                //
                // A real `poll(2)` bounds `nfds` by RLIMIT_NOFILE (measured,
                // pollnfds.c: EINVAL above it). The kernel library assumes only
                // that the limit is at least its descriptor bound, which is far
                // below a count this large.
                failwith
                    $"%s{operation}: eventCount %d{eventCount} spans %d{totalBytes} bytes, which overflows the int32 byte offsets PawPrint's address space uses. This is a limit of the interpreter rather than a kernel refusal to reproduce."
            else

            // Write back only `TriggeredEvents`. The C leaves `FileDescriptor`
            // and `Events` alone (it asserts they are unchanged), so PawPrint
            // must not touch those bytes either.
            let answer (reported : int16 list) (triggeredCount : int) (state : IlMachineState) : NativeHandlerResult =
                let state =
                    match entriesStorage with
                    | None -> state
                    | Some entriesStorage ->

                    reported
                    |> List.indexed
                    |> List.fold
                        (fun state (i, reported) ->
                            let bytes = Array.zeroCreate<byte> 2

                            BinaryPrimitives.WriteInt16LittleEndian (Span<byte> bytes, reported)

                            writeBytesThrough
                                ctx
                                operation
                                (bufferFieldAt
                                    ctx
                                    operation
                                    entriesStorage
                                    (i * entryStride + triggeredEventsOffset)
                                    state)
                                (ImmutableArray.CreateRange bytes)
                                state
                        )
                        state

                let triggeredBytes = Array.zeroCreate<byte> 4
                BinaryPrimitives.WriteUInt32LittleEndian (Span<byte> triggeredBytes, uint32 triggeredCount)

                writeBytesThrough
                    ctx
                    operation
                    (requireStorage operation "triggered" triggeredPointer)
                    (ImmutableArray.CreateRange triggeredBytes)
                    state
                |> complete UnixErrorPal.palSuccess

            // `entries` are the `struct pollfd`s the call was made with, which
            // `Common_Poll` makes it again with.
            // The library says why no kernel answer exists; PawPrint says which
            // guest call asked, and what a guest could do instead, as it can
            // tell from the entries and the timeout.
            let polling
                (entries : PollEntry list)
                (call : unit -> PollOutcome * UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>)
                : PollOutcome * UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>
                =
                try
                    call ()
                with :? UnmodelledException as e ->
                    let eventQueue =
                        entries
                        |> List.exists (fun (entry : PollEntry) ->
                            match UnixSystem.descriptorTarget state.Kernel.ProcessId entry.Fd state.Kernel.System with
                            | Some (OpenFileTarget.Epoll _)
                            | Some (OpenFileTarget.Kqueue _)
                            | Some (OpenFileTarget.Inotify _) -> true
                            | Some _
                            | None -> false
                        )

                    KernelRefusal.failAdvising
                        operation
                        (KernelRefusal.advising
                            [
                                if eventQueue then
                                    "No managed caller polls an event queue: CoreLib polls only sockets (System.Net.Sockets), a standard stream (ConsolePal.Write) and an inotify descriptor (FileSystemWatcher, a kind PawPrint does not model), so this is a hand-rolled P/Invoke."
                                else
                                    ""
                                // The wrapper answers EINVAL for every timeout
                                // below -1 before it reaches the kernel.
                                if milliseconds < -1 then
                                    "This is a hand-rolled P/Invoke."
                                else
                                    ""
                                if milliseconds > 0 then
                                    "If the kernel says the deadline is past its clock: PawPrint's virtual clock stops far short of that horizon, so the guest has been jumping it with long timed waits."
                                else
                                    ""
                            ])
                        e

            let settle
                (entries : PollEntry list)
                (outcome : PollOutcome * UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>)
                : NativeHandlerResult
                =
                match outcome with
                | PollOutcome.Answered (reported, triggeredCount), system ->
                    answer reported triggeredCount (state.MapKernel (EmulatedKernel.withUnix system))
                // A signal ended the sleep, and `Common_Poll`'s loop calls again
                // after EINTR, with the same timeout in full.
                | PollOutcome.Interrupted, system ->
                    callAgainAfterSignal ctx operation (Some (NativeLocals.PollEntries entries)) system state
                // Any other failure is `poll(2)`'s own, which `Common_Poll`
                // returns converted, having stored 0 through `triggered` and left
                // every entry's `TriggeredEvents` alone, with `errno` as the
                // kernel left it: under Darwin, EINVAL for more entries than
                // OPEN_MAX.
                | PollOutcome.Failed error, system ->
                    withErrno ctx error system state
                    |> writeBytesThrough
                        ctx
                        operation
                        (requireStorage operation "triggered" triggeredPointer)
                        (ImmutableArray.CreateRange (Array.zeroCreate<byte> 4))
                    |> complete (UnixErrorPal.toPal error)
                | PollOutcome.WouldBlock _, system ->
                    // Park re-entrantly, as `SystemNative_WaitForSocketEvents`
                    // does: the native frame stays and the caller's program counter
                    // still names the call, so a wake re-enters this handler, which
                    // finishes the call from the task's park record and writes the
                    // answer through the caller's own buffer.
                    state.MapKernel (EmulatedKernel.withUnix system)
                    |> Scheduler.parkInSyscall ctx.Thread
                    |> NativeHandlerResult.blockedRetainingFrame

            // A re-entry is told apart from a first entry by the record, not by
            // anything about the frame: the wake leaves the call site exactly as
            // the park found it. It reads no entry from the caller's array, which
            // the guest may have written since: the shim copied the array into
            // its own `struct pollfd`s before sleeping, so the call finishes on
            // what it was entered with.
            match UnixThreadState.parkedIn (EmulatedKernel.taskOf ctx.Thread state.Kernel.Tasks) with
            | Some (ParkedSyscall.Poll parked) ->
                if List.length parked.Entries <> int eventCount then
                    failwith
                        $"%s{operation}: thread %O{ctx.Thread} re-entered a poll of %d{eventCount} entries, but its park records %d{List.length parked.Entries}. A re-entry runs the same call with the same arguments (this is an interpreter bug)."

                let entries =
                    parked.Entries
                    |> List.map (fun entry ->
                        match entry with
                        // A negative descriptor's events are never read.
                        | ParkedPollEntry.Ignored fd ->
                            {
                                PollEntry.Fd = fd
                                Events = 0s
                            }
                        | ParkedPollEntry.Watched (fd, _, events) ->
                            {
                                PollEntry.Fd = fd
                                Events = events
                            }
                    )

                settle
                    entries
                    (polling
                        entries
                        (fun () -> PollEventsPal.finish (state.Kernel.Caller ctx.Thread) state.Kernel.System))
            | Some (ParkedSyscall.KqueuePoll parked) ->
                if List.length parked.Entries <> int eventCount then
                    failwith
                        $"%s{operation}: thread %O{ctx.Thread} re-entered a poll of %d{eventCount} entries, but its park records %d{List.length parked.Entries}. A re-entry runs the same call with the same arguments (this is an interpreter bug)."

                settle
                    parked.Entries
                    (polling
                        parked.Entries
                        (fun () -> PollEventsPal.finish (state.Kernel.Caller ctx.Thread) state.Kernel.System))
            | Some (ParkedSyscall.EpollWait _)
            | Some (ParkedSyscall.Kevent _)
            | Some (ParkedSyscall.Flock _)
            | Some (ParkedSyscall.Accept _)
            | Some (ParkedSyscall.PipeRead _)
            | Some (ParkedSyscall.SendFile _)
            | Some (ParkedSyscall.PipeWrite _)
            | Some ParkedSyscall.SigSuspend
            | Some (ParkedSyscall.Sleep _)
            | Some (ParkedSyscall.Select _)
            | Some (ParkedSyscall.SignalWait _)
            | Some (ParkedSyscall.DatagramReceive _)
            | Some (ParkedSyscall.DatagramSend _)
            | Some (ParkedSyscall.Connect _)
            | Some (ParkedSyscall.FifoOpen _)
            | Some (ParkedSyscall.InotifyRead _)
            | Some (ParkedSyscall.ConnectionRead _)
            | Some (ParkedSyscall.ConnectionWrite _)
            | Some (ParkedSyscall.Futex _) ->
                // Unreachable: a task parked in another syscall is not running
                // IL. Refused rather than treated as a first entry, which would
                // park over the stale record and destroy the evidence.
                failwith
                    $"%s{operation}: thread %O{ctx.Thread} entered a poll while its task is parked in %A{UnixThreadState.parkedIn (EmulatedKernel.taskOf ctx.Thread state.Kernel.Tasks)}. A task blocks in one syscall at a time, so that call's completion failed to clear its record (this is an interpreter bug)."
            | None ->

            let system = state.Kernel.System

            match ctx.Instruction.NativeLocals with
            // Made again after a signal: with the `struct pollfd`s the C converted
            // before its loop, whatever the caller's array holds now.
            | Some (NativeLocals.PollEntries entries) ->
                settle
                    entries
                    (polling
                        entries
                        (fun () ->
                            PollEventsPal.pollConverted
                                (state.Kernel.Caller ctx.Thread)
                                (UserBuffer.Mapped KernelAddress.ByValue)
                                entries
                                milliseconds
                                system
                        ))
            | Some (NativeLocals.AcceptAddressLength _)
            | Some (NativeLocals.MessageHeader _)
            | Some (NativeLocals.VectoredTransferLoop _)
            | Some NativeLocals.SocketEventWaitLoop
            | Some NativeLocals.AwaitingReturnToUser
            | Some (NativeLocals.ReturnedToUser _)
            | Some (NativeLocals.MonitorSleep _) ->
                failwith
                    $"%s{operation}: thread %O{ctx.Thread}'s poll frame keeps another call's locals (this is an interpreter bug)."
            | None ->

            // Decode every entry before answering, exactly as the C fills its
            // whole `struct pollfd` array before calling `poll(2)`. Each is the
            // descriptor and the PAL `Events`, which `PollEventsPal.convert`
            // converts.
            let entries : (int * int16) list =
                match entriesStorage with
                | None -> []
                | Some entriesStorage ->

                requireBufferRoom ctx operation BufferTransfer.OutOf entriesStorage (int totalBytes) state

                List.init
                    (int eventCount)
                    (fun i ->
                        let fdBytes =
                            readBytesThrough
                                ctx
                                operation
                                (bufferFieldAt ctx operation entriesStorage (i * entryStride) state)
                                4
                                state

                        let eventsBytes =
                            readBytesThrough
                                ctx
                                operation
                                (bufferFieldAt ctx operation entriesStorage (i * entryStride + eventsOffset) state)
                                2
                                state

                        BinaryPrimitives.ReadInt32LittleEndian (fdBytes.AsSpan ()),
                        BinaryPrimitives.ReadInt16LittleEndian (eventsBytes.AsSpan ())
                    )

            let entries = PollEventsPal.convert entries

            settle
                entries
                (polling
                    entries
                    (fun () ->
                        PollEventsPal.pollConverted
                            (state.Kernel.Caller ctx.Thread)
                            (UserBuffer.Mapped KernelAddress.ByValue)
                            entries
                            milliseconds
                            system
                    ))
        | _ -> NativeCall.refuseDeclaration ctx "int (PollEvent*, uint, int, uint*), which may return an enum over int"

    /// The errno that an `ioctl(2)` only a terminal answers, `tcgetattr(3)`'s among them, fails with on `fd`.
    ///
    /// Measured (macOS 27.3; Linux 6.18.5): TIOCGWINSZ and `tcgetattr` fail alike on a closed descriptor and
    /// on every kind of object the kernel models.
    let private terminalErrno (ctx : NativeCallContext) (operation : string) (fd : int) : UnixError =
        let kernel = ctx.State.Kernel

        match UnixDescriptor.terminalAttributes (kernel.Caller ctx.Thread) fd kernel.System with
        | TerminalAttributesAnswer.NotATerminal error -> error
        | TerminalAttributesAnswer.Attributes _ ->
            failwith $"%s{operation}: the kernel says fd %d{fd} is a terminal, and PawPrint models none."

    let private isATty (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // `int32_t SystemNative_IsATty(intptr_t fd)` (pal_console.c:43)
            // delegates to libc `isatty(3)`, which is `tcgetattr` reduced to 1
            // or 0. Nothing the kernel models is a terminal, so this always
            // returns 0, with the kernel's errno for why. CoreLib's only
            // consumer is `ConsolePal.Unix.cs:IsHandleRedirected`, which
            // therefore sees every standard stream as redirected.
            //
            // The BCL's `[LibraryImport]` wrapper for IsATty does not read the
            // errno back, but a guest that calls the entry point directly may
            // observe it through `Marshal.GetLastSystemError`.
            let operation = "SystemNative_IsATty"

            let error =
                terminalErrno ctx operation (fdArgument operation instruction.Arguments.[0])

            // In the simulated flavour's own numbering: Darwin's EOPNOTSUPP for a
            // Unix-domain socket is a number Linux gives another error.
            withErrnoOnly ctx error state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim 0)) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (nint)"

    // The shim's console code (pal_console.c) keeps its state in globals that a terminal alone can change from
    // their first values: `g_hasTty` is false, `g_terminalConfigured` is false and `g_signalForBreak` is true.
    // `ConfigureTerminal` therefore always sets errno to ENOTTY and does nothing.

    let private getWindowSize (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_GetWindowSize(intptr_t fd, WinSize* windowSize)`: `ioctl(TIOCGWINSZ)`, whose
        // failure zeroes the four `uint16_t`s of the struct.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ; ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "SystemNative_GetWindowSize"

            let windowSize =
                bufferPointerArgument operation "windowSize" instruction.Arguments.[1]
                |> requireUnscreenedStorage operation "windowSize"

            let error =
                terminalErrno ctx operation (fdArgument operation instruction.Arguments.[0])

            withErrnoOnly ctx error state
            |> writeBytesThrough ctx operation windowSize (ImmutableArray.CreateRange (Array.zeroCreate<byte> 8))
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim -1)) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, WinSize*)"

    let private getControlCharacters (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `void SystemNative_GetControlCharacters(int32_t* controlCharacterNames, uint8_t*
        // controlCharacterValues, int32_t controlCharacterLength, uint8_t* posixDisableValue)`: every value is
        // `_POSIX_VDISABLE`, and `tcgetattr` of standard input, made if there are any, says no better.
        | [ ConcretePointer _
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Byte)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Byte) ],
          MethodReturnType.Void ->
            let operation = "SystemNative_GetControlCharacters"
            let length = NativeCall.int32Argument operation instruction.Arguments.[2]

            if length < 0 then
                failwith
                    $"%s{operation}: controlCharacterLength is %d{length}, which the C reads as a size_t of nearly 2^64, and would write past its array. CoreLib passes an array's length, so this is a hand-rolled P/Invoke."

            let disabled =
                match SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform with
                | SimulatedUnixFlavour.Linux -> 0uy
                | SimulatedUnixFlavour.Darwin -> 0xFFuy

            let store (name : string) (index : int) (count : int) (state : IlMachineState) : IlMachineState =
                if count = 0 then
                    state
                else

                let destination =
                    bufferPointerArgument operation name instruction.Arguments.[index]
                    |> requireUnscreenedStorage operation name

                requireBufferRoom ctx operation BufferTransfer.Into destination count state
                CellAwareMemOps.fill ctx.BaseClassTypes operation state destination disabled count

            let state =
                state
                |> store "posixDisableValue" 3 1
                |> store "controlCharacterValues" 1 length

            if length = 0 then
                state
            else
                withErrnoOnly ctx (terminalErrno ctx operation 0) state
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "void (int*, byte*, int, byte*)"

    let private getSignalForBreak (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let signature = ctx.Instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // `int32_t SystemNative_GetSignalForBreak(void)`: `g_signalForBreak`.
            pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int ()"

    let private setSignalForBreak (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let signature = ctx.Instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // `int32_t SystemNative_SetSignalForBreak(int32_t signalForBreak)`: 0, since `ConfigureTerminal`
            // failed, whatever is asked for.
            withErrnoOnly ctx UnixError.ENOTTY state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim 0)) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (int)"

    let private stdinReady (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let signature = ctx.Instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // `int32_t SystemNative_StdinReady(void)`: `ConfigureTerminal`, and then whether a `poll(2)` of
            // standard input for POLLIN, which does not wait, reports anything of it.
            let operation = "SystemNative_StdinReady"
            let palReadable = 0x0001s

            let outcome, system =
                try
                    // The shim's `struct pollfd` is a local of its own, whose address no guest sees.
                    PollEventsPal.pollConverted
                        (state.Kernel.Caller ctx.Thread)
                        (UserBuffer.Mapped KernelAddress.ByValue)
                        (PollEventsPal.convert [ 0, palReadable ])
                        0
                        state.Kernel.System
                with :? UnmodelledException as e ->
                    KernelRefusal.fail operation e

            match outcome with
            | PollOutcome.Answered (_, count) ->
                withAnswered system state
                |> withErrnoOnly ctx UnixError.ENOTTY
                |> IlMachineState.pushToEvalStack'
                    (EvalStackValue.Int32 (Int32Source.Verbatim (if count > 0 then 1 else 0)))
                    ctx.Thread
                |> NativeHandlerResult.completed
            | PollOutcome.Failed _
            | PollOutcome.Interrupted
            | PollOutcome.WouldBlock _ ->
                failwith
                    $"%s{operation}: a poll of one descriptor that waits for nothing answered %A{outcome} (this is a bug in the kernel library)."
        | _ -> NativeCall.refuseDeclaration ctx "int ()"

    // The shim also records that a read of the console is going on, which it consults only before configuring
    // a terminal and before writing the string that `SystemNative_SetKeypadXmit` gives it.

    let private initializeConsoleBeforeRead (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let signature = ctx.Instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Byte
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Byte ],
          MethodReturnType.Void ->
            // `void SystemNative_InitializeConsoleBeforeRead(uint8_t minChars, uint8_t decisecondsTimeout)`.
            withErrnoOnly ctx UnixError.ENOTTY state |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "void (byte, byte)"

    let private uninitializeConsoleAfterRead (ctx : NativeCallContext) : NativeHandlerResult =
        let signature = ctx.Instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `void SystemNative_UninitializeConsoleAfterRead(void)`.
        | [], MethodReturnType.Void -> NativeHandlerResult.completed ctx.State
        | _ -> NativeCall.refuseDeclaration ctx "void ()"

    let private configureTerminalForChildProcess (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let signature = ctx.Instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ], MethodReturnType.Void ->
            // `void SystemNative_ConfigureTerminalForChildProcess(int32_t childUsesTerminal)`: configures a
            // terminal only if this process has done so before.
            NativeHandlerResult.completed state
        | _ -> NativeCall.refuseDeclaration ctx "void (int)"

    /// Refuses `operation`, which matters only where there is a terminal. `effect` is what it would do.
    let private onlyForATerminal (operation : string) (effect : string) (_ : NativeCallContext) : NativeHandlerResult =
        failwith
            $"%s{operation}: not modelled. It %s{effect}. System.Console calls it only when a standard stream is a terminal, and PawPrint models none, so this is a hand-rolled P/Invoke."

    let private uninitializeTerminal (ctx : NativeCallContext) : NativeHandlerResult =
        let signature = ctx.Instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Void ->
            // `void SystemNative_UninitializeTerminal(void)`: puts back what `ConfigureTerminal` changed.
            NativeHandlerResult.completed ctx.State
        | _ -> NativeCall.refuseDeclaration ctx "void ()"

    /// What a write's `fate` leaves the guest with: the call's result and its
    /// effect; the thread asleep, or making the call again after a signal, with
    /// `locals` its frame's; or the process killed by the signal the write
    /// raised, from which the call never returns. `delivered` is what the write
    /// delivered out of the machine, to a pipe PawPrint drains.
    ///
    /// `returned` is what the shim function returns for a count the write
    /// answers, or `None` if it returns nothing, and `failed` what it does with a
    /// failure, given the state with errno stored.
    let private settleWrite
        (ctx : NativeCallContext)
        (operation : string)
        (fd : int)
        (locals : NativeLocals option)
        (returned : int64 -> EvalStackValue option)
        (failed : UnixError -> IlMachineState -> NativeHandlerResult)
        (state : IlMachineState)
        (
            fate : ProcessFate<WriteOutcome<ThreadId>, ThreadId, NativeSignalHandler, KernelAddress>,
            delivered : Delivery option
        )
        : NativeHandlerResult
        =
        // A signal the write raised is delivered as `kill`'s are, through
        // `SignalDispatch`, which delivers only to the main thread.
        let screenRaised
            (raised : PendingSignal<ThreadId>)
            (after : UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>)
            : unit
            =
            match
                NativeLibc.screenRaisedSignal
                    state.Kernel.UnixPlatform
                    (state.Kernel.Caller ctx.Thread)
                    state.Kernel.Leader
                    state.Kernel.PosixSignalShim
                    state.Kernel.System
                    raised
                    after
            with
            | Some refusal ->
                failwith
                    $"%s{operation}: fd %d{fd}: the write raised %O{raised.Signal}, which is not modelled: %s{UnmodelledSelfSignal.describe refusal}"
            | None -> ()

        // The host's own view of what the guest printed, which is
        // PawPrint's business rather than the kernel's: the kernel
        // answers what reached the pipes PawPrint drains, and this is
        // what makes it appear on a console.
        let delivering (state : IlMachineState) : StepEffect * IlMachineState =
            match delivered with
            | None -> StepEffect.NoEffect, state
            | Some delivery ->
                let entry, kernel = EmulatedKernel.recordDelivery delivery state.Kernel
                StepEffect.WroteToFd (entry.Role, entry.Bytes), state.WithKernel kernel

        // Only a write that returns has an effect to carry the output
        // to the host.
        let undelivered (outcome : string) : unit =
            match delivered with
            | None -> ()
            | Some delivery ->
                failwith
                    $"%s{operation}: fd %d{fd}: a write that %s{outcome} delivered %d{delivery.Bytes.Length} bytes out of the machine through %O{delivery.Endpoint}; a pipe PawPrint drains takes every byte at once (this is a bug in the kernel library)."

        let answered
            (answer : WriteAnswer)
            (system : UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>)
            : NativeHandlerResult
            =
            match answer with
            | WriteAnswer.Failed error ->
                undelivered "failed"
                withErrno ctx error system state |> failed error
            | WriteAnswer.Completed written ->
                let effect, state = withAnswered system state |> delivering

                let state =
                    match returned written with
                    | Some value -> IlMachineState.pushToEvalStack' value ctx.Thread state
                    | None -> state

                NativeHandlerResult.completedWith effect state

        match fate with
        // A signal ended the sleep with nothing written. `Common_Write`
        // calls `write` again after EINTR, and a restart calls again
        // with no EINTR.
        | ProcessFate.Continues (WriteOutcome.Interrupted, system) ->
            undelivered "a signal interrupted"
            callAgainAfterSignal ctx operation locals system state
        | ProcessFate.Continues (WriteOutcome.WouldBlock _, system) ->
            undelivered "sleeps"

            // Park re-entrantly, as `SystemNative_Read` does: a wake
            // re-enters this handler, which finishes the write from the
            // task's park, reading the rest of the caller's buffer as the
            // pipe takes it.
            state.MapKernel (EmulatedKernel.withUnix system)
            |> Scheduler.parkInSyscall ctx.Thread
            |> NativeHandlerResult.blockedRetainingFrame
        | ProcessFate.Continues (WriteOutcome.Returns answer, system) -> answered answer system
        | ProcessFate.Continues (WriteOutcome.ReturnsRaising (answer, raised), system) ->
            screenRaised raised system
            answered answer system
        | ProcessFate.ProcessEnded (ended, remaining) ->
            undelivered "ended the process"

            match EndedProcess.termination ended with
            | ProcessTermination.Signaled _ ->
                ExecutionResult.SignalTerminated (
                    state,
                    {
                        Ended = ended
                        Remaining = remaining
                    }
                )
                |> NativeHandlerResult.ofExecutionResult
            | ProcessTermination.Exited _ ->
                failwith
                    $"%s{operation}: fd %d{fd}: a write ended the process with an exit status (%O{EndedProcess.termination ended}), which only an exit can"

    /// A `write(2)` to `fd` of the `bufferSize` bytes, not negative, at `buffer`, made again whenever a
    /// signal interrupts it. `screen` sees each outcome before anything comes of it, with what the write
    /// delivered out of the machine, and can refuse it.
    /// `returned` and `failed` are as `settleWrite` takes them.
    let private writeBuffer
        (ctx : NativeCallContext)
        (operation : string)
        (fd : int)
        (buffer : BufferPointer)
        (bufferSize : int)
        (returned : int64 -> EvalStackValue option)
        (screen : WriteOutcome<ThreadId> -> Delivery option -> unit)
        (failed : UnixError -> IlMachineState -> NativeHandlerResult)
        : NativeHandlerResult
        =
        let state = ctx.State

        // The C path:
        //   * call real `write(2)`   -> may return short, may EINTR (retried)
        // A blocking write into a pipe, or to a connected stream socket,
        // with no room for the rest of it sleeps, and the kernel finishes
        // it on a later re-entry; a signal can end that sleep with EINTR,
        // which the C retries, or with the count already written. A
        // socket with no peer answers its own errno. A write into a pipe with no
        // reader, into a Linux stream socket with no peer, or into a
        // connection that was reset, answers EPIPE and raises SIGPIPE, which PawPrint's
        // startup ignores, as CoreCLR's does, so the guest sees the EPIPE
        // alone unless it has given the signal a disposition of its own.
        //
        // The library says why no answer exists; PawPrint says which managed
        // caller could have reached it, as it can tell from what `fd` names.
        let refusing (buffer : BufferPointer) (e : exn) : 'a =
            let reachability =
                match UnixSystem.descriptorTarget state.Kernel.ProcessId fd state.Kernel.System with
                | Some (OpenFileTarget.Socket _) ->
                    "Nothing in the BCL reaches this: CoreLib writes to a socket through `SystemNative_Send`, `SafeSocketHandle` not being a `SafeFileHandle`, so this is a hand-rolled P/Invoke."
                | Some (OpenFileTarget.File _) ->
                    KernelRefusal.advising
                        [
                            "If the kernel says the file would be longer than it can represent: write less, or raise the model's file-length limit (issue #956)."
                            darwinRowAdvice state.Kernel.UnixPlatform
                        ]
                | Some (OpenFileTarget.CharacterDevice _) ->
                    "Reachable from the BCL: a FileStream write of more than a page to /dev/urandom while a signal is pending for the writing thread."
                | Some _
                | None -> ""

            KernelRefusal.failAdvising
                $"%s{operation}: fd %d{fd}"
                (KernelRefusal.advising
                    [
                        BufferPointer.unmodelledHint buffer
                        reachability
                        if ProcessId.toInt32 state.Kernel.ProcessId = 1 then
                            "If the kernel names the init process: configure a process ID other than 1 (KernelConfig.ProcessId)."
                        else
                            ""
                        "If the kernel says which task would take SIGPIPE is not modelled: PawPrint delivers a process's signals to its main thread only (SignalDispatch), so a guest that catches SIGPIPE must not block it on its main thread while another thread does not."
                    ])
                e

        let finish
            (
                fate : ProcessFate<WriteOutcome<ThreadId>, ThreadId, NativeSignalHandler, KernelAddress>,
                delivered : Delivery option
            )
            : NativeHandlerResult
            =
            match fate with
            | ProcessFate.Continues (outcome, _) -> screen outcome delivered
            | _ -> ()

            settleWrite ctx operation fd None returned failed state (fate, delivered)

        // The bytes of the caller's buffer from `offset` on, `count` of them,
        // which the kernel has said it will read. Classification is total;
        // it is the *extraction* that waits for the kernel to ask.
        let extract (buffer : BufferPointer) (offset : int) (count : int) : ImmutableArray<byte> =
            let source =
                match BufferPointer.dereferenceable buffer with
                | Some source -> source
                | None ->
                    failwith
                        $"%s{operation}: fd %d{fd}: the kernel asked for %d{count} bytes from a buffer that names no storage. Every such buffer is answered or refused before the transfer (this is an interpreter bug)."

            readBytesThrough ctx operation (bufferFieldAt ctx operation source offset state) count state

        // A re-entry is told apart from a first entry by the record, as for
        // `SystemNative_Read`. The kernel says how much more of the buffer
        // it takes now, and the rest is read from the guest only then, as a
        // real write copies it only as room appears.
        match UnixThreadState.parkedIn (EmulatedKernel.taskOf ctx.Thread state.Kernel.Tasks) with
        | Some (ParkedSyscall.PipeWrite _)
        | Some (ParkedSyscall.ConnectionWrite _) ->
            let progress =
                try
                    UnixReadWrite.finishWrite (state.Kernel.Caller ctx.Thread) state.Kernel.System
                with :? UnmodelledException as e ->
                    refusing buffer e

            match progress with
            | CallProgress.Answered fate -> finish (fate, None)
            | CallProgress.NeedsCopyIn paused ->
                // From the storage the call slept holding, which the kernel
                // names.
                let bytes =
                    readAtKernelAddress ctx operation (PausedWrite.buffer paused) (PausedWrite.copyRange paused) state

                let written =
                    try
                        UnixReadWrite.writeWithBytes bytes paused
                    with :? UnmodelledException as e ->
                        refusing buffer e

                finish written
        | Some other ->
            // Unreachable: a task parked in another syscall is not running
            // IL. Refused rather than treated as a first entry, which would
            // park over the stale record and destroy the evidence.
            failwith
                $"%s{operation}: thread %O{ctx.Thread} entered a write while its task is parked in %A{other}. A task blocks in one syscall at a time, so that call's completion failed to clear its record (this is an interpreter bug)."
        | None ->

        // The buffer is looked into only once the kernel says it would be
        // read: `Common_Write` performs no dereference for a zero size, so
        // `SystemNative_Write((IntPtr)1, (byte*)123, 0)` must succeed here as
        // it does on the real CLR.
        let progress =
            try
                UnixReadWrite.write
                    (state.Kernel.Caller ctx.Thread)
                    fd
                    (BufferPointer.toUserBuffer buffer)
                    (uint64 bufferSize)
                    state.Kernel.System
            with :? UnmodelledException as e ->
                refusing buffer e

        match progress with
        | CallProgress.Answered (ProcessFate.Continues (WriteOutcome.Interrupted, _) as fate) ->
            failwith
                $"%s{operation}: fd %d{fd}: a write that never slept answered %A{fate}; only a finishing call is interrupted (this is a bug in the kernel library)."
        | CallProgress.Answered fate -> finish (fate, None)
        // The bytes the object takes now are read now; a blocking write into
        // a pipe with room for only part of them sleeps, and the rest is
        // read only as the pipe takes it.
        | CallProgress.NeedsCopyIn paused ->

        let range = PausedWrite.copyRange paused
        let bytes = extract buffer range.FirstByte range.ByteCount

        let written =
            try
                UnixReadWrite.writeWithBytes bytes paused
            with :? UnmodelledException as e ->
                refusing buffer e

        finish written

    /// `Common_Write` (pal_io_common.h), of the descriptor, buffer and size that are `ctx`'s first
    /// three arguments: a `write(2)` made again whenever a signal interrupts it. What the shim
    /// function does with a failure is `failed`'s to say, given the state with errno stored.
    let private commonWrite
        (ctx : NativeCallContext)
        (operation : string)
        (failed : UnixError -> IlMachineState -> NativeHandlerResult)
        : NativeHandlerResult
        =
        let arguments = ctx.Instruction.Arguments
        let bufferSize = NativeCall.int32Argument operation arguments.[2]

        if bufferSize < 0 then
            // `Common_Write`'s own guard, which refuses before any
            // dereference of `buffer`. ERANGE, where `Common_Read`
            // answers EINVAL for the same mistake: the asymmetry is
            // upstream's rather than a typo here (pal_io_common.h:41-45
            // against :59-63). CoreLib's own callers never pass a
            // negative size, so this is a guest-misuse path; surfaced
            // through errno rather than a crash so the guest's own error
            // reporting runs.
            withErrnoOnly ctx UnixError.ERANGE ctx.State |> failed UnixError.ERANGE
        else
            writeBuffer
                ctx
                operation
                (fdArgument operation arguments.[0])
                (bufferPointerArgument operation "buffer" arguments.[1])
                bufferSize
                (fun written ->
                    Some (EvalStackValue.Int32 (Int32Source.Verbatim (shimTransferCount operation bufferSize written)))
                )
                (fun _ _ -> ())
                failed

    /// `SystemNative_Log` and `SystemNative_LogError` (pal_log.c), which write to `stdout` and `stderr`, here
    /// `fd`, through the C library, and report nothing:
    ///
    ///     fwrite(buffer, 1, (size_t)length, stdout);
    ///     fflush(stdout);
    let private log (operation : string) (fd : int) (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Byte)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Void ->
            let length = NativeCall.int32Argument operation instruction.Arguments.[1]

            if length < 0 then
                failwith
                    $"%s{operation}: the length is %d{length}, which the C reads as a size_t of nearly 2^64, and would read past its buffer. CoreLib passes an array's length, so this is a hand-rolled P/Invoke."
            elif length = 0 then
                NativeHandlerResult.completed state
            else

            // `fwrite` copies a short buffer itself, so a bad one is a fault here and not an EFAULT, and is so
            // whatever the write then answers.
            let buffer = bufferPointerArgument operation "buffer" instruction.Arguments.[0]

            requireBufferRoom
                ctx
                operation
                BufferTransfer.OutOf
                (requireUnscreenedStorage operation "buffer" buffer)
                length
                state

            let flavour = SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform

            // Measured with .NET's own calls in C (macOS 27.3; glibc 2.41; musl 1.2.5). On Linux a write that
            // fails leaves its errno, and what it did not write is dropped. Darwin's C library keeps that in
            // the stream, and writes it with the next call; and the first time it writes to a character
            // device it leaves ENOTTY in errno. (The kernel opens no such device under Darwin yet.)
            let target =
                UnixSystem.descriptorTarget state.Kernel.ProcessId fd state.Kernel.System

            match flavour, target with
            | _, Some (OpenFileTarget.Socket _) ->
                failwith
                    $"%s{operation}: fd %d{fd} is a socket. The C library writes a long buffer in pieces, which a datagram socket sends one by one, and PawPrint does not model the pieces."
            | SimulatedUnixFlavour.Darwin, Some (OpenFileTarget.CharacterDevice _) ->
                failwith
                    $"%s{operation}: fd %d{fd} is a character device. Darwin's C library asks whether it is a terminal the first time it writes there, which leaves an errno, and PawPrint keeps no record of the first time."
            | _ ->

            // PIPE_BUF, which no C library's buffer for a pipe is shorter than. A longer write may be made in
            // pieces, which can take more of a pipe than the whole does.
            let oneWrite =
                match flavour with
                | SimulatedUnixFlavour.Linux -> 4096
                | SimulatedUnixFlavour.Darwin -> 512

            writeBuffer
                ctx
                operation
                fd
                buffer
                length
                (fun written ->
                    if written <> int64 length then
                        failwith
                            $"%s{operation}: fd %d{fd} took %d{written} bytes of %d{length}. The C library writes the rest again, and what it does when that fails is not modelled."

                    None
                )
                (fun outcome delivered ->
                    match outcome with
                    | WriteOutcome.WouldBlock _
                    | WriteOutcome.Interrupted ->
                        failwith
                            $"%s{operation}: fd %d{fd} has no room for all %d{length} bytes, so the call would sleep holding the C library's lock on the stream, for which every other call on it waits. PawPrint does not model the lock."
                    | WriteOutcome.Returns _
                    | WriteOutcome.ReturnsRaising _ ->
                        match target with
                        // A pipe that PawPrint drains takes every piece.
                        | Some (OpenFileTarget.Pipe _)
                        | Some (OpenFileTarget.Fifo _) when length > oneWrite && delivered.IsNone ->
                            failwith
                                $"%s{operation}: fd %d{fd} is a pipe, and the C library may write %d{length} bytes in pieces, as it does not %d{oneWrite} or fewer. What the pieces leave in the pipe can differ from what one write does, and PawPrint does not model them."
                        | _ -> ()
                )
                (fun error state ->
                    match flavour with
                    | SimulatedUnixFlavour.Linux -> NativeHandlerResult.completed state
                    | SimulatedUnixFlavour.Darwin ->
                        failwith
                            $"%s{operation}: fd %d{fd}: the write failed with %O{error}. Darwin's C library keeps the bytes and writes them with the next call, which PawPrint does not model."
                )
        | _ -> NativeCall.refuseDeclaration ctx "void (byte*, int)"

    /// `SystemNative_SNPrintF_1I` and `SystemNative_SNPrintF_1S` (pal_string.c): `vsnprintf` of one argument,
    /// or -1 for a negative size. CoreLib calls them for a terminfo string's formats.
    ///
    /// `argument` gives the argument, and where any of it was read from, with how many bytes were.
    let private snPrintF
        (operation : string)
        (argument : PrintOperand -> PrintArgument * (ManagedPointerSource * int) option)
        (ctx : NativeCallContext)
        : NativeHandlerResult
        =
        let state = ctx.State
        let arguments = ctx.Instruction.Arguments
        let size = NativeCall.int32Argument operation arguments.[1]

        let complete (value : int) (state : IlMachineState) : NativeHandlerResult =
            state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim value)) ctx.Thread
            |> NativeHandlerResult.completed

        if size < 0 then
            complete -1 state
        else

        let formatStorage =
            bufferPointerArgument operation "format" arguments.[2]
            |> requireUnscreenedStorage operation "format"

        let format =
            NativeCall.readNullTerminatedBytes operation ctx.BaseClassTypes state formatStorage
            |> ImmutableArray.CreateRange

        let text =
            PrintFormat.parse format
            |> Result.bind (fun parsed ->
                let argument, source = argument (PrintFormat.operand parsed)

                PrintFormat.render (SimulatedUnixPlatform.flavour state.Kernel.UnixPlatform) parsed argument
                |> Result.map (fun text -> text, source)
            )

        match text with
        | Error reason ->
            failwith
                $"%s{operation}: PawPrint does not format \"%s{System.Text.Encoding.UTF8.GetString (format.AsSpan ())}\": %s{reason}."
        | Ok (text, source) ->
            let stored = PrintFormat.stored size text

            if stored.IsEmpty then
                complete text.Length state
            else

            let destination =
                bufferPointerArgument operation "string" arguments.[0]
                |> requireUnscreenedStorage operation "string"

            let resolve (pointer : ManagedPointerSource) : StorageLocation.LocationResolution =
                StorageLocation.resolve ctx.BaseClassTypes state pointer

            // `vsnprintf` leaves copying between overlapping objects undefined.
            for name, (pointer, count) in
                [
                    yield "format", (formatStorage, format.Length + 1)
                    yield! source |> Option.map (fun source -> "str", source) |> Option.toList
                ] do
                match StorageLocation.rangeOverlap (resolve destination) stored.Length (resolve pointer) count with
                | StorageLocation.RangeOverlap.Disjoint -> ()
                | StorageLocation.RangeOverlap.Overlapping _ ->
                    failwith
                        $"%s{operation}: the %d{stored.Length} bytes stored at `string` overlap the %d{count} read from `%s{name}`, which C leaves undefined."
                | StorageLocation.RangeOverlap.Undecidable shared ->
                    failwith
                        $"%s{operation}: `string` and `%s{name}` both lie in %A{shared}, and PawPrint cannot tell whether what is stored overlaps what is read, which C leaves undefined."

            writeBytesThrough ctx operation destination stored state |> complete text.Length

    let private snPrintFInteger (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let signature = ctx.Instruction.ExecutingMethod.Signature
        let operation = "SystemNative_SNPrintF_1I"

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Byte)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Byte)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            snPrintF
                operation
                (fun _ ->
                    PrintArgument.Integer (NativeCall.int32Argument operation ctx.Instruction.Arguments.[3]), None
                )
                ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (byte*, int, byte*, int)"

    let private snPrintFString (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let signature = ctx.Instruction.ExecutingMethod.Signature
        let operation = "SystemNative_SNPrintF_1S"

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Byte)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Byte)
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Byte) ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            snPrintF
                operation
                (fun operand ->
                    // Read as far as the conversion reads it, since with a precision it needs no terminator.
                    match operand with
                    | PrintOperand.Nothing
                    | PrintOperand.Integer
                    | PrintOperand.Text (Some 0) -> PrintArgument.Text ImmutableArray.Empty, None
                    | PrintOperand.Text limit ->
                        let storage =
                            bufferPointerArgument operation "str" ctx.Instruction.Arguments.[3]
                            |> requireUnscreenedStorage operation "str"

                        match limit with
                        | Some limit ->
                            let bytes =
                                NativeCall.readNullTerminatedBytesWithin
                                    operation
                                    ctx.BaseClassTypes
                                    state
                                    storage
                                    limit

                            PrintArgument.Text (ImmutableArray.CreateRange bytes),
                            Some (storage, min limit (bytes.Length + 1))
                        | None ->
                            let bytes =
                                NativeCall.readNullTerminatedBytes operation ctx.BaseClassTypes state storage

                            PrintArgument.Text (ImmutableArray.CreateRange bytes), Some (storage, bytes.Length + 1)
                )
                ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (byte*, int, byte*, byte*)"

    let private write (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let signature = ctx.Instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_Write(intptr_t fd, const void* buffer, int32_t bufferSize)` (pal_io.c).
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Byte)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            commonWrite
                ctx
                "SystemNative_Write"
                (fun _ state ->
                    state
                    |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim -1)) ctx.Thread
                    |> NativeHandlerResult.completed
                )
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*, int)"

    /// `SystemNative_ReadFromNonblocking` and `SystemNative_WriteToNonblocking` (.NET 11's
    /// pal_io.c), whose loop is `transfer`, and if that fails with `EAGAIN` a `poll(2)` of the
    /// descriptor for `palEvents` without a timeout, and then `transfer` again. A poll that reports a
    /// hang-up or an error and none of `palEvents` ends the call as `closed` says.
    ///
    /// `minusOne` is the -1 the function returns, and `locals` what its frame keeps while it is in the
    /// loop, given the `struct pollfd` it is waiting in the `poll` with, if it is.
    let private transferOnceReady
        (ctx : NativeCallContext)
        (operation : string)
        (palEvents : int16)
        (minusOne : EvalStackValue)
        (locals : PollEntry list option -> NativeLocals option)
        (closed : IlMachineState -> NativeHandlerResult)
        (transfer :
            NativeCallContext -> string -> (UnixError -> IlMachineState -> NativeHandlerResult) -> NativeHandlerResult)
        : NativeHandlerResult
        =
        requireNet11Export ctx operation

        let fd = fdArgument operation ctx.Instruction.Arguments.[0]
        let palHangUp = 0x0010s
        let palError = 0x0008s

        // The shim makes a `PollEvent` of its own, whose address no guest sees.
        let entries = PollEventsPal.convert [ fd, palEvents ]

        let polled
            (call :
                UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>
                    -> PollOutcome * UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>)
            (state : IlMachineState)
            : PollOutcome * UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>
            =
            try
                call state.Kernel.System
            with :? UnmodelledException as e ->
                KernelRefusal.fail $"%s{operation}: fd %d{fd}: waiting for it to be ready" e

        let poll (state : IlMachineState) : PollOutcome * UnixSystem<ThreadId, NativeSignalHandler, KernelAddress> =
            polled
                (PollEventsPal.pollConverted
                    (state.Kernel.Caller ctx.Thread)
                    (UserBuffer.Mapped KernelAddress.ByValue)
                    entries
                    -1)
                state

        let settle
            (ready : IlMachineState -> NativeHandlerResult)
            (state : IlMachineState)
            (outcome : PollOutcome, system : UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>)
            : NativeHandlerResult
            =
            match outcome with
            | PollOutcome.Answered ([ reported ], _) ->
                let state = withAnswered system state

                if reported &&& (palHangUp ||| palError) <> 0s && reported &&& palEvents = 0s then
                    closed state
                else
                    ready state
            | PollOutcome.Answered (reported, _) ->
                failwith
                    $"%s{operation}: fd %d{fd}: a poll of one descriptor answered %A{reported} (this is a bug in the kernel library)."
            | PollOutcome.WouldBlock _ ->
                // Park re-entrantly, as `SystemNative_Poll` does: a wake re-enters this handler,
                // which finishes the poll from the task's park.
                withAnswered system state
                |> Scheduler.parkInSyscall ctx.Thread
                |> NativeHandlerResult.blockedRetainingFrame
            // `Common_Poll` polls again after EINTR, before any other transfer.
            | PollOutcome.Interrupted -> callAgainAfterSignal ctx operation (locals (Some entries)) system state
            | PollOutcome.Failed error ->
                failwith
                    $"%s{operation}: fd %d{fd}: a poll of one descriptor failed with %O{error}, which none does (this is a bug in the kernel library)."

        // The shim tries again at once, and will find what it just did until another thread changes
        // that: a Linux UDP socket with no port, for one, is ready to write to, though a write is
        // EAGAIN while every port it could be given is taken.
        let spin (state : IlMachineState) : NativeHandlerResult =
            state
            |> IlMachineState.mapFrame
                ctx.Thread
                state.ThreadState.[ctx.Thread].ActiveMethodState
                (MethodState.withNativeLocals (locals None))
            |> NativeHandlerResult.yieldedRetainingFrame

        let attempt (state : IlMachineState) : NativeHandlerResult =
            transfer
                { ctx with
                    State = state
                }
                operation
                (fun error state ->
                    match error with
                    | UnixError.EAGAIN -> settle spin state (poll state)
                    | _ ->
                        state
                        |> IlMachineState.pushToEvalStack' minusOne ctx.Thread
                        |> NativeHandlerResult.completed
                )

        let state = ctx.State

        match
            UnixThreadState.parkedIn (EmulatedKernel.taskOf ctx.Thread state.Kernel.Tasks), ctx.Instruction.NativeLocals
        with
        | Some (ParkedSyscall.Poll _), _
        | Some (ParkedSyscall.KqueuePoll _), _ ->
            settle attempt state (polled (PollEventsPal.finish (state.Kernel.Caller ctx.Thread)) state)
        | None, Some (NativeLocals.PollEntries _)
        | None,
          Some (NativeLocals.VectoredTransferLoop {
                                                      Polling = true
                                                  }) -> settle attempt state (poll state)
        // A first call, or one asleep in the transfer itself, or interrupted there: the
        // descriptor is a blocking one.
        | _ -> attempt state

    let private readFromNonblocking (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let signature = ctx.Instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_ReadFromNonblocking(intptr_t fd, void* buffer, int32_t bufferSize)`
        // (.NET 11's pal_io.c). `RandomAccess` calls it for a handle opened for asynchronous reads,
        // from a thread pool thread.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // Every writer has closed, with nothing left to read: the end of the file.
            let closed (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim 0)) ctx.Thread
                |> NativeHandlerResult.completed

            let palReadable = 0x0001s

            transferOnceReady
                ctx
                "SystemNative_ReadFromNonblocking"
                palReadable
                (EvalStackValue.Int32 (Int32Source.Verbatim -1))
                (Option.map NativeLocals.PollEntries)
                closed
                commonRead
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*, int)"

    let private writeToNonblocking (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let signature = ctx.Instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t SystemNative_WriteToNonblocking(intptr_t fd, const void* buffer, int32_t
        // bufferSize)` (.NET 11's pal_io.c). `RandomAccess` calls it for a handle opened for
        // asynchronous writes, from a thread pool thread.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // The last reader has closed. No write says so, so no SIGPIPE is raised.
            let closed (state : IlMachineState) : NativeHandlerResult =
                withErrnoOnly ctx UnixError.EPIPE state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim -1)) ctx.Thread
                |> NativeHandlerResult.completed

            let palWritable = 0x0004s

            transferOnceReady
                ctx
                "SystemNative_WriteToNonblocking"
                palWritable
                (EvalStackValue.Int32 (Int32Source.Verbatim -1))
                (Option.map NativeLocals.PollEntries)
                closed
                commonWrite
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*, int)"

    /// `SystemNative_ReadV` and `SystemNative_WriteV`'s arguments, `(intptr_t fd, IOVector* vectors,
    /// int32_t vectorCount)`, with how many of the iovecs the shim's `GetAllowedVectorCount` allowed
    /// before its loop, which a re-entry keeps.
    let private vectoredArguments (ctx : NativeCallContext) (operation : string) : int * BufferPointer * int =
        let arguments = ctx.Instruction.Arguments
        let vectors = bufferPointerArgument operation "vectors" arguments.[1]

        let allowed =
            match ctx.Instruction.NativeLocals with
            | Some (NativeLocals.VectoredTransferLoop loop) -> loop.Allowed
            | None ->
                allowedVectorCount ctx operation vectors (NativeCall.int32Argument operation arguments.[2]) ctx.State
            | Some other ->
                failwith
                    $"%s{operation}: the frame holds %A{other}, which another native function keeps (this is an interpreter bug)."

        fdArgument operation arguments.[0], vectors, allowed

    /// `transferOnceReady`'s `locals` for a function that `vectoredArguments` allowed `allowed` iovecs.
    let private vectoredLocals (allowed : int) (polling : PollEntry list option) : NativeLocals option =
        Some (
            NativeLocals.VectoredTransferLoop
                {
                    Allowed = allowed
                    Polling = polling.IsSome
                }
        )

    /// `state` with `locals` in the frame of the native function it is running.
    let private withLocals (ctx : NativeCallContext) (locals : NativeLocals option) : IlMachineState =
        ctx.State
        |> IlMachineState.mapFrame
            ctx.Thread
            ctx.State.ThreadState.[ctx.Thread].ActiveMethodState
            (MethodState.withNativeLocals locals)

    /// `readv(2)`, made again whenever a signal interrupts it, for `transferOnceReady`.
    let private vectoredRead
        (vectors : BufferPointer)
        (allowed : int)
        (ctx : NativeCallContext)
        (operation : string)
        (failed : UnixError -> IlMachineState -> NativeHandlerResult)
        : NativeHandlerResult
        =
        let state = ctx.State
        let fd = fdArgument operation ctx.Instruction.Arguments.[0]
        let caller = state.Kernel.Caller ctx.Thread

        let kernelCall (call : unit -> 'a) : 'a =
            try
                call ()
            with :? UnmodelledException as e ->
                KernelRefusal.failAdvising $"%s{operation}: fd %d{fd}" (BufferPointer.unmodelledHint vectors) e

        // `filled` are the iovecs the call was made with, wherever the array points by now.
        let settle
            (filled : IoVector<KernelAddress> seq)
            (outcome : ReadOutcome, system : UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>)
            : NativeHandlerResult
            =
            match outcome with
            | ReadOutcome.WouldBlock _ ->
                withAnswered system state
                |> Scheduler.parkInSyscall ctx.Thread
                |> NativeHandlerResult.blockedRetainingFrame
            | ReadOutcome.Interrupted -> callAgainAfterSignal ctx operation (vectoredLocals allowed None) system state
            | ReadOutcome.Answered (ReadFailed error) -> withErrno ctx error system state |> failed error
            | ReadOutcome.Answered (Moved bytes) ->
                withAnswered system state
                |> scatterIoVectors ctx operation fd filled bytes
                |> IlMachineState.pushToEvalStack'
                    (EvalStackValue.Int64 (Int64Source.Verbatim (int64 bytes.Length)))
                    ctx.Thread
                |> NativeHandlerResult.completed

        let finish (held : TransferBuffer<KernelAddress>) : NativeHandlerResult =
            match held with
            | TransferBuffer.Vectors held ->
                kernelCall (fun () -> UnixReadWrite.finishRead caller state.Kernel.System)
                |> settle held
            | TransferBuffer.Single buffer ->
                failwith
                    $"%s{operation}: fd %d{fd}: the thread sleeps in a read of one buffer, %A{buffer}, which this function does not make (this is an interpreter bug)."

        match UnixThreadState.parkedIn (EmulatedKernel.taskOf ctx.Thread state.Kernel.Tasks) with
        | Some (ParkedSyscall.PipeRead read) -> finish read.Buffer
        | Some (ParkedSyscall.ConnectionRead read) -> finish read.Buffer
        | Some (ParkedSyscall.DatagramReceive receive) -> finish (ParkedDatagramReceive.buffer receive)
        | Some other ->
            failwith
                $"%s{operation}: thread %O{ctx.Thread} entered a read while its task is parked in %A{other}. A task blocks in one syscall at a time, so that call's completion failed to clear its record (this is an interpreter bug)."
        | None ->

        match
            kernelCall (fun () ->
                UnixReadWrite.readv caller fd (BufferPointer.toUserBuffer vectors) allowed state.Kernel.System
            )
        with
        | CallProgress.Answered answered -> settle Seq.empty answered
        | CallProgress.NeedsCopyIn paused ->

        let copied =
            ioVectorsAt ctx operation "vectors" (BufferPointer.toUserBuffer vectors) (PausedReadV.count paused) state

        kernelCall (fun () -> UnixReadWrite.readvWithVectors copied paused)
        |> settle copied

    /// `writev(2)`, made again whenever a signal interrupts it, for `transferOnceReady`.
    let private vectoredWrite
        (vectors : BufferPointer)
        (allowed : int)
        (ctx : NativeCallContext)
        (operation : string)
        (failed : UnixError -> IlMachineState -> NativeHandlerResult)
        : NativeHandlerResult
        =
        let state = ctx.State
        let fd = fdArgument operation ctx.Instruction.Arguments.[0]
        let caller = state.Kernel.Caller ctx.Thread

        let kernelCall (call : unit -> 'a) : 'a =
            try
                call ()
            with :? UnmodelledException as e ->
                KernelRefusal.failAdvising
                    $"%s{operation}: fd %d{fd}"
                    (KernelRefusal.advising
                        [
                            BufferPointer.unmodelledHint vectors
                            "If the kernel says the file would be longer than it can represent: represent file contents sparsely (issue #956) before answering it."
                            darwinRowAdvice state.Kernel.UnixPlatform
                        ])
                    e

        let finish =
            settleWrite
                ctx
                operation
                fd
                (vectoredLocals allowed None)
                (fun written -> Some (EvalStackValue.Int64 (Int64Source.Verbatim written)))
                failed
                state

        // The bytes the object takes now are read now; the rest only as it takes them.
        let resume (paused : PausedWriteVBytes<ThreadId, NativeSignalHandler, KernelAddress>) : NativeHandlerResult =
            let bytes =
                gatherIoVectors ctx operation (PausedWriteVBytes.copyRanges paused) state

            kernelCall (fun () -> UnixReadWrite.writevWithBytes bytes paused) |> finish

        match UnixThreadState.parkedIn (EmulatedKernel.taskOf ctx.Thread state.Kernel.Tasks) with
        | Some (ParkedSyscall.PipeWrite _)
        | Some (ParkedSyscall.ConnectionWrite _) ->
            match kernelCall (fun () -> UnixReadWrite.finishWriteV caller state.Kernel.System) with
            | CallProgress.Answered fate -> finish (fate, None)
            | CallProgress.NeedsCopyIn paused -> resume paused
        | Some other ->
            failwith
                $"%s{operation}: thread %O{ctx.Thread} entered a write while its task is parked in %A{other}. A task blocks in one syscall at a time, so that call's completion failed to clear its record (this is an interpreter bug)."
        | None ->

        match
            kernelCall (fun () ->
                UnixReadWrite.writev caller fd (BufferPointer.toUserBuffer vectors) allowed state.Kernel.System
            )
        with
        | CallProgress.Answered fate -> finish (fate, None)
        | CallProgress.NeedsCopyIn paused ->

        let copied =
            ioVectorsAt ctx operation "vectors" (BufferPointer.toUserBuffer vectors) (PausedWriteV.count paused) state

        match kernelCall (fun () -> UnixReadWrite.writevWithVectors copied paused) with
        | CallProgress.Answered fate -> finish (fate, None)
        | CallProgress.NeedsCopyIn paused -> resume paused

    let private vectoredMinusOne : EvalStackValue =
        EvalStackValue.Int64 (Int64Source.Verbatim -1L)

    let private readV (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let signature = ctx.Instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int64_t SystemNative_ReadV(intptr_t fd, IOVector* vectors, int32_t vectorCount)` (.NET 11's
        // pal_io.c): `readv(2)` in the loop of `SystemNative_ReadFromNonblocking`. `RandomAccess`
        // calls it to read into several buffers from a file that cannot seek.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int64) ->
            let operation = "SystemNative_ReadV"
            requireNet11Export ctx operation
            let _, vectors, allowed = vectoredArguments ctx operation

            // Every writer has closed, with nothing left to read: the end of the file.
            let closed (state : IlMachineState) : NativeHandlerResult =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int64 (Int64Source.Verbatim 0L)) ctx.Thread
                |> NativeHandlerResult.completed

            let ctx =
                match ctx.Instruction.NativeLocals with
                | Some _ -> ctx
                | None ->
                    { ctx with
                        State = withLocals ctx (vectoredLocals allowed None)
                    }

            let palReadable = 0x0001s

            transferOnceReady
                ctx
                operation
                palReadable
                vectoredMinusOne
                (vectoredLocals allowed)
                closed
                (vectoredRead vectors allowed)
        | _ -> NativeCall.refuseDeclaration ctx "long (nint fd, IOVector* vectors, int vectorCount)"

    let private writeV (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let signature = ctx.Instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int64_t SystemNative_WriteV(intptr_t fd, IOVector* vectors, int32_t vectorCount)` (.NET
        // 11's pal_io.c): `writev(2)` in the loop of `SystemNative_WriteToNonblocking`.
        // `RandomAccess` calls it to write several buffers to a file that cannot seek.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int64) ->
            let operation = "SystemNative_WriteV"
            requireNet11Export ctx operation
            let _, vectors, allowed = vectoredArguments ctx operation

            // The last reader has closed. No write says so, so no SIGPIPE is raised.
            let closed (state : IlMachineState) : NativeHandlerResult =
                withErrnoOnly ctx UnixError.EPIPE state
                |> IlMachineState.pushToEvalStack' vectoredMinusOne ctx.Thread
                |> NativeHandlerResult.completed

            let ctx =
                match ctx.Instruction.NativeLocals with
                | Some _ -> ctx
                | None ->
                    { ctx with
                        State = withLocals ctx (vectoredLocals allowed None)
                    }

            let palWritable = 0x0004s

            transferOnceReady
                ctx
                operation
                palWritable
                vectoredMinusOne
                (vectoredLocals allowed)
                closed
                (vectoredWrite vectors allowed)
        | _ -> NativeCall.refuseDeclaration ctx "long (nint fd, IOVector* vectors, int vectorCount)"

    let private getNonCryptographicallySecureRandomBytes (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Byte)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Void ->
            // minipal's non-secure path: see `MinipalRandom`.
            let operation = "SystemNative_GetNonCryptographicallySecureRandomBytes"

            let state =
                let buffer, length = randomBytesDestination ctx operation

                // Every byte asked for is touched on either flavour, since the
                // mask is XORed over the whole buffer, but only once the secure
                // read under it has returned, which it may never do.
                let room = establishedRandomBytesRoom ctx state buffer length

                let fill, kernel =
                    MinipalRandom.systemNativeNonSecureRandomBytes operation ctx.Thread length room state.Kernel

                let state = state.MapKernel (fun _ -> kernel)

                match fill with
                | NonSecureRandomFill.Overran moved ->
                    requireBufferRoom ctx operation BufferTransfer.Into buffer moved state

                    failwith
                        $"%s{operation}: minipal would write %d{moved} bytes, more than the room PawPrint established for its buffer, yet that room admits them (this is a bug in PawPrint)."
                | NonSecureRandomFill.Filled bytes -> writeRandomBytes ctx operation buffer bytes state
                | NonSecureRandomFill.OverExisting (written, mask, error) ->
                    // As the shim does it: the secure read has written its prefix
                    // into the buffer before it failed, and the XOR then runs over
                    // the buffer as it stands, that prefix and the guest's own
                    // bytes past it.
                    let state = writeRandomBytes ctx operation buffer written state

                    let existing =
                        if length = 0 then
                            ImmutableArray.Empty
                        else
                            readBytesThrough ctx operation buffer length state

                    let bytes = Seq.map2 (^^^) existing mask |> ImmutableArray.CreateRange

                    writeRandomBytes ctx operation buffer bytes state |> withErrnoOnly ctx error

            state |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "void (byte*, int)"

    let private getCryptographicallySecureRandomBytes (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Byte)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // The shim is `minipal_get_cryptographically_secure_random_bytes`,
            // which asks the kernel: see `MinipalRandom` for how, per flavour.
            //
            // The bytes are emphatically not cryptographically secure: anyone
            // who knows the seed knows them. Nothing inside a deterministic
            // interpreter can be, and a guest whose security depends on it must
            // not run here.
            //
            // Unlike its non-crypto sibling this entry point reports status:
            // `Interop.GetCryptographicallySecureRandomBytes` branches on the
            // result with `brfalse` and throws `CryptographicException` for
            // anything non-zero. On Linux minipal's read fails when a guest has
            // closed or replaced its descriptor, and this then reports -1 with
            // the read's errno, as the shim does. Malformed arguments abort loudly inside
            // `randomBytesDestination` rather than being reported as entropy
            // failure, because a negative length, a null destination, or one too
            // small for the bytes that move, is a guest/interpreter bug, not the
            // condition `CryptographicException` is meant to describe.
            let operation = "SystemNative_GetCryptographicallySecureRandomBytes"

            let state, result =
                let buffer, length = randomBytesDestination ctx operation

                // What must fit is what minipal's reads move, which is nothing
                // when the first one fails, as it does once the guest has closed
                // minipal's descriptor. So a buffer with too little room is
                // passed down, and refused only once a read would overrun it,
                // before its bytes are built.
                let room = establishedRandomBytesRoom ctx state buffer length

                let fill, kernel =
                    MinipalRandom.systemNativeSecureRandomBytes operation ctx.Thread length room state.Kernel

                let state = state.MapKernel (fun _ -> kernel)

                match fill with
                | SecureRandomFill.Filled bytes -> writeRandomBytes ctx operation buffer bytes state, 0
                | SecureRandomFill.Failed (written, error) ->
                    writeRandomBytes ctx operation buffer written state |> withErrnoOnly ctx error, -1
                | SecureRandomFill.Overran moved ->
                    requireBufferRoom ctx operation BufferTransfer.Into buffer moved state

                    failwith
                        $"%s{operation}: minipal's reads moved %d{moved} bytes, more than the room the buffer was found to have, yet the range check let them through (this is a bug in PawPrint)."

            state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim result)) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (byte*, int)"

    let private free (operation : string) (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer _ ], MethodReturnType.Void ->
            // Both are `free(ptr)` (pal_memory.c): an aligned block is freed like
            // any other.
            let ptr =
                NativeCall.managedPointerOfPointerArgument operation "ptr" instruction.Arguments.[0]

            // `free(NULL)` is a documented no-op. CoreLib's NativeMemory.Free
            // already filters null before reaching the P/Invoke, but
            // Marshal.FreeHGlobal does not, so honour the C semantics here too.
            let state =
                match NativeCall.tryResolveNativeHeapFreeTarget ptr with
                | Ok None -> state
                | Ok (Some block) -> IlMachineState.freeNativeMemory block state
                | Error reason -> failwith $"%s{operation}: %s{reason}"

            NativeHandlerResult.completed state
        | _ -> NativeCall.refuseDeclaration ctx "void (void*)"

    let private initializeTerminalAndSignalHandling (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // The real native side asks `tcgetattr(STDIN_FILENO)` whether
            // standard input is a terminal (`InitializeTerminalCore`), then
            // makes its signal pipe and starts a dedicated signal-dispatch
            // thread (`pthread_create(..., SignalHandlerLoop, ...)`). Nothing
            // the kernel models is a terminal, so the first step only ever
            // learns why not, and leaves that in errno; the pipe is a real
            // pipe in the kernel model, and the dispatcher a parked thread that
            // `SignalDispatch` wakes when the pipe has a signal in it. The call
            // is idempotent: once it has succeeded, a later one changes
            // nothing, errno included, as the BCL's several initialisers rely
            // on. It answers 0, with errno set, if the pipe cannot be made.
            //
            // Measured on Darwin 27.0.0 and Linux 6.18.5 with .NET 10
            // (terminal-init-errno.cs): with standard input a pipe, the first
            // call answers 1 and leaves errno ENOTTY, through a SetLastError
            // import and without one, and a second leaves errno alone.
            let operation = "SystemNative_InitializeTerminalAndSignalHandling"

            let state =
                if PosixSignalShim.isInitialized state.Kernel.PosixSignalShim then
                    state
                else

                match UnixDescriptor.terminalAttributes (state.Kernel.Caller ctx.Thread) 0 state.Kernel.System with
                | TerminalAttributesAnswer.NotATerminal error -> withErrnoOnly ctx error state
                | TerminalAttributesAnswer.Attributes _ ->
                    failwith
                        $"%s{operation}: the kernel says standard input is a terminal, which `InitializeTerminalCore` would configure, and PawPrint models no terminal."

            let state, result =
                match initializeSignalHandling operation ctx.Thread state with
                | Ok state -> state, 1
                | Error error -> withErrnoOnly ctx error state, 0

            state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim result)) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int ()"

    let private getPlatformSignalNumber (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // Real native code keys off the <signal.h> it was compiled
            // against; PawPrint keys off the configured platform's, so the
            // answer is a fact about `KernelConfig.UnixPlatform` rather than
            // about the host running the simulation, and a Darwin guest is
            // handed 20 for `PosixSignal.SIGCHLD` where a Linux one is handed
            // 17. `PosixSignalPal.platformSignalNumber` is the C side's rule
            // exactly: the enum's members map to their signo, a positive
            // number within `GetSignalMax()` is echoed back uninterpreted,
            // and everything else answers 0, which
            // `PosixSignalRegistration.Register` reports as
            // `PlatformNotSupportedException`.
            let raw =
                NativeCall.int32Argument "SystemNative_GetPlatformSignalNumber" instruction.Arguments.[0]

            let numbering = SimulatedUnixPlatform.signalNumbering state.Kernel.UnixPlatform

            let runtime = EmulatedRuntime.ofCoreLib ctx.BaseClassTypes.Corelib

            pushInt32 (PosixSignalPal.platformSignalNumber runtime numbering raw) ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (int signal), where signal may be an enum over int"

    let private enablePosixSignalHandling (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // `InstallSignalHandler`, then the per-signo registration bit
            // (`PosixSignalShim.enable`). The handler dictionary itself lives
            // on the simulated managed heap (maintained by
            // `PosixSignalRegistration`'s `s_registrations`); this arm installs
            // System.Native's handler in the kernel's disposition table,
            // saving what it replaces, or leaves an ignored signal ignored, as
            // the shim does.
            let operation = "SystemNative_EnablePosixSignalHandling"
            let signo = NativeCall.int32Argument operation instruction.Arguments.[0]
            let numbering = SimulatedUnixPlatform.signalNumbering state.Kernel.UnixPlatform

            // Real native code calls `sigaction(signo, ...)`, which fails with
            // `EINVAL` for a number the kernel has no signal for (Darwin's 32),
            // for SIGKILL and SIGSTOP, and — in glibc's wrapper rather than
            // the kernel — for the 32 and 33 glibc reserves for itself.
            // `InstallSignalHandler` then returns false and the shim
            // propagates 0 with that errno, which
            // `PosixSignalRegistration.Register` reads via
            // `Marshal.GetLastSystemError` to throw an `IOException`. We
            // mirror exactly that: leave the disposition alone, set errno,
            // push 0. Not a loud failure — this is a documented
            // BCL-observable failure mode, not a simulator bug.
            let refused (error : UnixError) (state : IlMachineState) : NativeHandlerResult =
                withErrnoOnly ctx error state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim 0)) ctx.Thread
                |> NativeHandlerResult.completed

            match signalWithinShimRange operation numbering signo with
            // Darwin's 32, which `sigaction` refuses as it refuses any number
            // that is no signal.
            | ValueNone -> refused UnixError.EINVAL state
            | ValueSome signal ->

            let installed, shim =
                PosixSignalShim.enable
                    numbering
                    signal
                    (state.Kernel.Caller ctx.Thread)
                    state.Kernel.System
                    state.Kernel.PosixSignalShim

            match installed with
            | Error error ->
                state.MapKernel (fun kernel ->
                    { kernel with
                        PosixSignalShim = shim
                    }
                )
                |> refused error
            | Ok system ->
                state.MapKernel (fun kernel ->
                    { EmulatedKernel.withUnix system kernel with
                        PosixSignalShim = shim
                    }
                )
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim 1)) ctx.Thread
                |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (int)"

    let private setPosixSignalHandler (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteFunctionPointer _ ], MethodReturnType.Void ->
            // The BCL calls this exactly once from
            // `PosixSignalRegistration.Initialize` with `&OnPosixSignal`,
            // a function-pointer-typed `delegate* unmanaged<int, PosixSignal, int>`.
            // Real native code stashes the raw pointer into a global
            // (`g_posixSignalHandler`) and the signal-handling thread later
            // invokes it after a signal is queued. PawPrint records the
            // managed identity of the target method on `PosixSignalShim`,
            // and `SignalDispatch` reads it back at dispatch time.
            let state, handler =
                signalCallbackArgument ctx "SystemNative_SetPosixSignalHandler" instruction.Arguments.[0] state

            state.MapKernel (fun kernel ->
                { kernel with
                    PosixSignalShim = PosixSignalShim.setHandler handler kernel.PosixSignalShim
                }
            )
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "void (delegate* unmanaged<int, PosixSignal, int>)"

    let private registerForSigChld (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteFunctionPointer _ ], MethodReturnType.Void ->
            // System.Diagnostics.Process's one-time initialisation, with
            // `&OnSigChild`: the shim records the callback, which its
            // dispatcher calls for each SIGCHLD to reap the children the
            // class started, and installs its handler for SIGCHLD. PawPrint
            // models no child process, and `SignalDispatch` refuses a SIGCHLD
            // that reaches the dispatcher once the callback is recorded.
            let operation = "SystemNative_RegisterForSigChld"

            let state, callback =
                signalCallbackArgument ctx operation instruction.Arguments.[0] state

            let numbering = SimulatedUnixPlatform.signalNumbering state.Kernel.UnixPlatform

            let installed, shim =
                PosixSignalShim.registerForSigChld
                    numbering
                    callback
                    (state.Kernel.Caller ctx.Thread)
                    state.Kernel.System
                    state.Kernel.PosixSignalShim

            match installed with
            // The shim only asserts that its handler is installed, and
            // `sigaction` lets SIGCHLD be caught on every flavour.
            | Error error ->
                failwith $"%s{operation}: sigaction refused System.Native's handler for SIGCHLD with %O{error}"
            | Ok system ->
                state.MapKernel (fun kernel ->
                    { EmulatedKernel.withUnix system kernel with
                        PosixSignalShim = shim
                    }
                )
                |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "void (delegate* unmanaged<int, int, int>)"

    let private setDelayedSigChildConsoleConfigurationHandler (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteFunctionPointer _ ], MethodReturnType.Void ->
            // The terminal reconfiguration that the shim runs on a SIGCHLD's
            // non-cancelled handling when the child-reaping callback asked
            // for it; it never runs here, because that callback never does.
            let state, callback =
                signalCallbackArgument
                    ctx
                    "SystemNative_SetDelayedSigChildConsoleConfigurationHandler"
                    instruction.Arguments.[0]
                    state

            state.MapKernel (fun kernel ->
                { kernel with
                    PosixSignalShim =
                        PosixSignalShim.setDelayedSigChldConsoleConfiguration callback kernel.PosixSignalShim
                }
            )
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "void (delegate* unmanaged<void>)"

    let private handleNonCanceledPosixSignalNative (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ], MethodReturnType.Void ->
            // The BCL's managed `OnPosixSignal` calls this from a
            // thread-pool worker after all registered handlers have run and
            // none called `PosixSignalContext.Cancel = true`.
            let operation = "SystemNative_HandleNonCanceledPosixSignal"
            let signo = NativeCall.int32Argument operation instruction.Arguments.[0]

            match handleNonCanceledPosixSignal operation ctx.Thread signo state with
            | NonCanceledPosixSignal.Continues state -> NativeHandlerResult.completed state
            | NonCanceledPosixSignal.ContinuesWithErrno (state, error) ->
                withErrnoOnly ctx error state |> NativeHandlerResult.completed
            | NonCanceledPosixSignal.Terminated (state, ended) ->
                ExecutionResult.SignalTerminated (state, ended)
                |> NativeHandlerResult.ofExecutionResult
        | _ -> NativeCall.refuseDeclaration ctx "void (int)"

    let private disablePosixSignalHandling (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ], MethodReturnType.Void ->
            // Mirror image of `SystemNative_EnablePosixSignalHandling`: clear
            // the per-signo registration bit and `RestoreSignalHandler`, which
            // puts back the disposition the shim saved when it installed its
            // handler, unless something else of the shim's still needs the
            // signal: of what PawPrint models, that is SIGCHLD once
            // System.Diagnostics.Process has registered its callback (see
            // `PosixSignalShim.disable`). The restore is
            // unchecked, so where `sigaction` refuses it — a number the
            // kernel has no signal for, or a signal nobody may catch — the
            // shim carries on with EINVAL in errno, and that is what a guest
            // reads back.
            let operation = "SystemNative_DisablePosixSignalHandling"
            let signo = NativeCall.int32Argument operation instruction.Arguments.[0]
            let numbering = SimulatedUnixPlatform.signalNumbering state.Kernel.UnixPlatform

            match signalWithinShimRange operation numbering signo with
            | ValueNone ->
                // Darwin's 32: nothing can have enabled it, so there is
                // nothing to restore.
                withErrnoOnly ctx UnixError.EINVAL state |> NativeHandlerResult.completed
            | ValueSome signal ->
                let system, shim, refused =
                    PosixSignalShim.disable
                        numbering
                        signal
                        (state.Kernel.Caller ctx.Thread)
                        state.Kernel.System
                        state.Kernel.PosixSignalShim

                let state =
                    state.MapKernel (fun kernel ->
                        { EmulatedKernel.withUnix system kernel with
                            PosixSignalShim = shim
                        }
                    )

                match refused with
                | None -> state
                | Some error -> withErrnoOnly ctx error state
                |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "void (int)"

    /// The `libSystem.Native` entry points this module implements, keyed by the native each implements.
    let handlers : (NativeIdentity * KeyedNativeHandler) list =
        [
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_LChflags"), lChflags
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_FChflags"), fChflags
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_LChflagsCanSetHiddenFlag"), hiddenFlagSupport
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_CanGetHiddenFlag"), hiddenFlagSupport
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetSocketAddressSizes"), getSocketAddressSizes
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetDomainSocketSizes"), getDomainSocketSizes
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetControlMessageBufferSize"),
            getControlMessageBufferSize
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetAddressFamily"), getAddressFamily
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_SetAddressFamily"), setAddressFamily
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetPort"), getPort
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_SetPort"), setPort
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetIPv4Address"), getIPv4Address
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_SetIPv4Address"), setIPv4Address
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetIPv6Address"), getIPv6Address
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_SetIPv6Address"), setIPv6Address
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetMaximumAddressSize"), getMaximumAddressSize
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_PlatformSupportsDualModeIPv4PacketInfo"),
            platformSupportsDualModeIPv4PacketInfo
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_MapTcpState"), mapTcpState
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_FcntlCanGetSetPipeSz"), fcntlCanGetSetPipeSz
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetOSArchitecture"), getOSArchitecture
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetPlatformSIGSTOP"), getPlatformSigStop
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_SysConf"), sysConf
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_SysLog"), sysLog
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetErrNo"), getErrNo
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_ConvertErrorPlatformToPal"),
            convertErrorPlatformToPal
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_ConvertErrorPalToPlatform"),
            convertErrorPalToPlatform
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_StrErrorR"), strErrorR
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetCpuUtilization"), getCpuUtilization
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetLowResolutionTimestamp"),
            getLowResolutionTimestamp
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_SchedGetCpu"), schedGetCpu
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_TryGetUInt32OSThreadId"), tryGetUInt32OSThreadId
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetUInt64OSThreadId"), getUInt64OSThreadId
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetTimestamp"), getTimestamp
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetSystemTimeAsTicks"), getSystemTimeAsTicks
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetBootTimeTicks"), getBootTimeTicks
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetUnixRelease"), getUnixRelease
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetProcessPath"), getProcessPath
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetCwd"), getCwd
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetHostName"), getHostName
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetPid"), getPid
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_Kill"), kill
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetEUid"), getEUid
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_SetEUid"), setEUid
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetEGid"), getEGid
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetGroups"), getGroups
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_Stat"), stat
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_LStat"), lStat
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_Open"), openNative
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_OpenAt"), openAt
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_MkDirAt"), mkDirAt
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_UnlinkAt"), unlinkAt
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_MkDir"), mkDir
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_MkFifo"), mkFifo
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_MkNod"), mkNod
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetDeviceIdentifiers"), getDeviceIdentifiers
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_MkdTemp"), mkdTemp
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_MksTemps"), mksTemps
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_Unlink"), unlink
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_ChDir"), chDir
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_RmDir"), rmDir
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_ChMod"), chMod
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_Access"), access
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_ForkAndExecProcess"), forkAndExecProcess
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_Rename"), rename
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_Link"), link
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_SymLink"), symLink
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_OpenDir"), openDir
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_ReadDir"), readDir
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_CloseDir"), closeDir
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetFileSystemType"), getFileSystemType
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_FileSystemSupportsLocking"),
            fileSystemSupportsLocking
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_CopyFile"), copyFileNative
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_FTruncate"), fTruncate
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_FSync"), fSync
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_Sync"), sync
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_FAllocate"), fAllocate
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_LockFileRegion"), lockFileRegion
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_FcntlGetPipeSz"), fcntlGetPipeSz
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_FcntlSetPipeSz"), fcntlSetPipeSz
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_FChMod"), fChMod
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_UTimensat"), uTimensat
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_FUTimens"), fUTimens
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_PosixFAdvise"), posixFAdvise
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_FStat"), fStat
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_FLock"), fLock
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_PRead"), pRead
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_PWrite"), pWrite
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_PReadV"), pReadV
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_PWriteV"), pWriteV
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_INotifyInit"), iNotifyInit
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_INotifyAddWatch"), iNotifyAddWatch
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_INotifyRemoveWatch"), iNotifyRemoveWatch
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_Read"), read
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_LSeek"), lSeek
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_ReadLink"), readLink
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_RealPath"), realPath
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_SetErrNo"), setErrNo
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_Malloc"), malloc
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_Calloc"), calloc
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_AlignedAlloc"), alignedAlloc
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_Realloc"), realloc
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_AlignedRealloc"), alignedRealloc
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_Dup"), dup
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_Close"), close
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_IsAtomicNonInheritablePipeCreationSupported"),
            isAtomicNonInheritablePipeCreationSupported
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_Pipe"), pipe
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_FcntlSetFD"), fcntlSetFD
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_FcntlGetFD"), fcntlGetFD
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_FcntlSetIsNonBlocking"), fcntlSetIsNonBlocking
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_FcntlGetIsNonBlocking"), fcntlGetIsNonBlocking
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_Socket"), socket
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_Bind"), bind
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_Listen"), listen
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_Accept"), accept
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_Connect"), connect
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_Connectx"), connectx
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetSockName"),
            getSockName "SystemNative_GetSockName"
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetPeerName"),
            getSockName "SystemNative_GetPeerName"
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetSocketErrorOption"), getSocketErrorOption
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_Shutdown"), shutdown
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_Disconnect"), disconnect
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_Receive"), receive
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_Send"), send
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_SendFile"), sendFile
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_ReceiveMessage"), receiveMessage
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_TryGetIPPacketInformation"),
            tryGetIPPacketInformation
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_SendMessage"), sendMessage
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetBytesAvailable"), getBytesAvailable
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetAtOutOfBandMark"), getAtOutOfBandMark
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_ReceiveSocketError"), receiveSocketError
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_SetSockOpt"), setSockOpt
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetSockOpt"), getSockOpt
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetSocketType"), getSocketType
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_SetRawSockOpt"), setRawSockOpt
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetRawSockOpt"), getRawSockOpt
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_SetLingerOption"), setLingerOption
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetLingerOption"), getLingerOption
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_SetReceiveTimeout"),
            setTimeout "SystemNative_SetReceiveTimeout" KernelSocketOption.ReceiveTimeout
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_SetSendTimeout"),
            setTimeout "SystemNative_SetSendTimeout" KernelSocketOption.SendTimeout
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_CreateSocketEventPort"), createSocketEventPort
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_CloseSocketEventPort"), closeSocketEventPort
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_CreateSocketEventBuffer"), createSocketEventBuffer
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_FreeSocketEventBuffer"), freeSocketEventBuffer
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_TryChangeSocketEventRegistration"),
            tryChangeSocketEventRegistration
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_WaitForSocketEvents"), waitForSocketEvents
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_Poll"), poll
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_Select"), select
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_IsATty"), isATty
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetWindowSize"), getWindowSize
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetControlCharacters"), getControlCharacters
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetSignalForBreak"), getSignalForBreak
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_SetSignalForBreak"), setSignalForBreak
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_UninitializeTerminal"), uninitializeTerminal
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_StdinReady"), stdinReady
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_ReadStdin"), readStdin
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_InitializeConsoleBeforeRead"),
            initializeConsoleBeforeRead
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_UninitializeConsoleAfterRead"),
            uninitializeConsoleAfterRead
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_ConfigureTerminalForChildProcess"),
            configureTerminalForChildProcess
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_SetKeypadXmit"),
            onlyForATerminal
                "SystemNative_SetKeypadXmit"
                "writes a terminal's application-mode string, and writes it again after a SIGCONT and when a child process that used the terminal exits"
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_SetTerminalInvalidationHandler"),
            onlyForATerminal
                "SystemNative_SetTerminalInvalidationHandler"
                "records a callback for the signal dispatcher to run at each SIGCHLD, SIGCONT and SIGWINCH, and catches those signals"
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_Write"), write
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_Log"), log "SystemNative_Log" 1
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_LogError"), log "SystemNative_LogError" 2
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_SNPrintF_1I"), snPrintFInteger
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_SNPrintF_1S"), snPrintFString
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_ReadFromNonblocking"), readFromNonblocking
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_WriteToNonblocking"), writeToNonblocking
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_ReadV"), readV
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_WriteV"), writeV
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetNonCryptographicallySecureRandomBytes"),
            getNonCryptographicallySecureRandomBytes
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetCryptographicallySecureRandomBytes"),
            getCryptographicallySecureRandomBytes
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_Free"), free "SystemNative_Free"
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_AlignedFree"), free "SystemNative_AlignedFree"
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_InitializeTerminalAndSignalHandling"),
            initializeTerminalAndSignalHandling
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_GetPlatformSignalNumber"), getPlatformSignalNumber
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_EnablePosixSignalHandling"),
            enablePosixSignalHandling
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_SetPosixSignalHandler"), setPosixSignalHandler
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_RegisterForSigChld"), registerForSigChld
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_SetDelayedSigChildConsoleConfigurationHandler"),
            setDelayedSigChildConsoleConfigurationHandler
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_HandleNonCanceledPosixSignal"),
            handleNonCanceledPosixSignalNative
            NativeIdentity.PInvoke ("libSystem.Native", "SystemNative_DisablePosixSignalHandling"),
            disablePosixSignalHandling
        ]
