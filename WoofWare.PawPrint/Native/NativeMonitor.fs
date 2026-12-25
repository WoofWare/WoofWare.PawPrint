namespace WoofWare.PawPrint

open WoofWare.PawPrint.ExternImplementations

[<RequireQualifiedAccess>]
module NativeMonitor =
    /// Match Monitor's nested int32 enums (`EnterHelperResult`, `LeaveHelperAction`).
    /// They live in CoreLib with empty namespace (nested types) and matching simple name.
    let private (|MonitorNestedEnum|_|) (concreteTypes : AllConcreteTypes) (enumName : string) handle =
        match handle with
        | CorelibType concreteTypes ("", name, generics) when name = enumName && generics.IsEmpty -> Some ()
        | _ -> None

    let private tryEnterFastPath (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Object ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Boolean) ->
            System_Threading_Monitor.TryEnter_FastPath ctx.BaseClassTypes ctx.Thread state
            |> NativeHandlerResult.ofExecutionResult
        | _ -> NativeCall.refuseDeclaration ctx "bool (object)"

    let private tryEnterFastPathWithTimeout (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Object
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (MonitorNestedEnum state.TypeSystem.ConcreteTypes "EnterHelperResult") ->
            System_Threading_Monitor.TryEnter_FastPath_WithTimeout ctx.BaseClassTypes ctx.Thread state
            |> NativeHandlerResult.ofExecutionResult
        | _ -> NativeCall.refuseDeclaration ctx "EnterHelperResult (object, int)"

    let private exitFastPath (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Object ],
          MethodReturnType.Returns (MonitorNestedEnum state.TypeSystem.ConcreteTypes "LeaveHelperAction") ->
            System_Threading_Monitor.Exit_FastPath ctx.BaseClassTypes ctx.Thread state
            |> NativeHandlerResult.ofExecutionResult
        | _ -> NativeCall.refuseDeclaration ctx "LeaveHelperAction (object)"

    let private isEnteredNative (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Object ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Boolean) ->
            System_Threading_Monitor.IsEnteredNative ctx.BaseClassTypes ctx.Thread state
            |> NativeHandlerResult.ofExecutionResult
        | _ -> NativeCall.refuseDeclaration ctx "bool (object)"

    /// Decode the ManagedHeapAddress carried by an `ObjectHandleOnStack` QCall
    /// argument. Fails loud if the handle points at a null reference or anything
    /// other than an object ref.
    let private addressFromObjectHandle
        (operation : string)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (state : IlMachineState)
        (arg : CliType)
        : ManagedHeapAddress
        =
        let ptr = NativeCall.objectHandleOnStackTarget operation state "obj" arg

        let value =
            IlMachineState.readManagedByref baseClassTypes state (ManagedPointerSource.requireAddressed ptr)

        match value with
        | CliType.ObjectRef (Some addr) -> addr
        | CliType.ObjectRef None -> failwith $"%s{operation}: ObjectHandleOnStack pointed to a null object reference"
        | other -> failwith $"%s{operation}: expected ObjectRef in ObjectHandleOnStack, got %O{other}"

    /// The `int millisecondsTimeout` argument of a call which waits: `None` for `Timeout.Infinite`.
    let private timeoutArgument (operation : string) (arg : CliType) : int option =
        match arg |> CliType.unwrapPrimitiveLike with
        | CliType.Numeric (CliNumericType.Int32 timeout) -> SyncBlockMonitor.timeoutOfMilliseconds operation timeout
        | other -> failwith $"%s{operation}: expected int32 timeout, got %O{other}"

    /// Whether the calling thread's `SynchronizationContext` has asked to do the thread's waits
    /// (`SetWaitNotificationRequired`).
    let private contextDoesTheWaiting (ctx : NativeCallContext) : bool =
        let state = ctx.State

        match state.ManagedThreadObjects |> Map.tryFind ctx.Thread with
        // Only through its `Thread` can a thread be given a context.
        | None -> false
        | Some thread ->

        let thread = ManagedHeap.get thread state.ManagedHeap

        let contextField =
            IlMachineState.requiredOwnInstanceFieldId state thread.ConcreteType "_synchronizationContext"

        match AllocatedNonArrayObject.DereferenceFieldById contextField thread with
        | CliType.ObjectRef None -> false
        | CliType.ObjectRef (Some context) ->
            // The context is usually of a class derived from the one which declares the field.
            let definition =
                ctx.BaseClassTypes.Corelib.TryGetTopLevelTypeDef "System.Threading" "SynchronizationContext"
                |> Option.defaultWith (fun () ->
                    failwith "NativeMonitor: CoreLib defines no System.Threading.SynchronizationContext"
                )

            let handle =
                AllConcreteTypes.findExistingNonGenericConcreteType state.TypeSystem.ConcreteTypes definition.Identity
                |> Option.defaultWith (fun () ->
                    failwith
                        $"NativeMonitor: %O{ctx.Thread} has a SynchronizationContext, but that class has no concrete type handle (this is an interpreter bug)"
                )

            let field =
                FieldIdentity.requiredOwnInstanceField definition "_requireWaitNotification"
                |> FieldIdentity.fieldId handle

            match AllocatedNonArrayObject.DereferenceFieldById field (ManagedHeap.get context state.ManagedHeap) with
            | CliType.Bool required -> required <> 0uy
            | other ->
                failwith $"NativeMonitor: SynchronizationContext._requireWaitNotification holds %O{other}, not a bool"
        | other -> failwith $"NativeMonitor: Thread._synchronizationContext holds %O{other}, not an object reference"

    /// One entry of a call which may put its thread to sleep on the monitor of the object at `addr`.
    /// The first entry begins the call: `start` gives `None` if the call needs the thread to hold the
    /// monitor and it does not, and the call then raises `SynchronizationLockException`. If the thread
    /// sleeps, the frame stays, and the entry after each wake carries on from where the thread slept.
    /// `answer` pushes what the call returns.
    let private waitingCall
        (ctx : NativeCallContext)
        (operation : string)
        (addr : ManagedHeapAddress)
        (start : IlMachineState -> SyncBlockMonitor.Progress option)
        (answer : bool -> IlMachineState -> IlMachineState)
        : NativeHandlerResult
        =
        let progress =
            match ctx.Instruction.NativeLocals with
            | None -> start ctx.State
            | Some (NativeLocals.MonitorSleep sleep) -> SyncBlockMonitor.resume ctx.Thread addr sleep ctx.State |> Some
            | Some (NativeLocals.AcceptAddressLength _)
            | Some (NativeLocals.PollEntries _)
            | Some (NativeLocals.SendMessageHeader _)
            | Some (NativeLocals.SendFileLoop _)
            | Some (NativeLocals.VectoredTransferLoop _)
            | Some NativeLocals.SocketEventWaitLoop
            | Some NativeLocals.AwaitingReturnToUser
            | Some (NativeLocals.ReturnedToUser _) ->
                failwith
                    $"%s{operation}: thread %O{ctx.Thread}'s frame keeps another call's locals (this is an interpreter bug)."

        match progress with
        | None -> NativeHandlerResult.raiseException ctx.BaseClassTypes.SynchronizationLockException ctx.State
        | Some (SyncBlockMonitor.Progress.Returns (result, state)) ->
            answer result state |> NativeHandlerResult.completed
        // CoreCLR calls the context's `Wait` with a handle to the event that the thread would sleep on.
        | Some (SyncBlockMonitor.Progress.Sleeps _) when contextDoesTheWaiting ctx ->
            failwith
                $"%s{operation}: thread %O{ctx.Thread} has to wait on the monitor of %O{addr}, and its SynchronizationContext has asked to do the thread's waits (SetWaitNotificationRequired). PawPrint cannot call SynchronizationContext.Wait for a Monitor call."
        | Some (SyncBlockMonitor.Progress.Sleeps (sleep, state)) ->
            state
            |> IlMachineState.mapFrame
                ctx.Thread
                state.ThreadState.[ctx.Thread].ActiveMethodState
                (MethodState.withNativeLocals (Some (NativeLocals.MonitorSleep sleep)))
            |> NativeHandlerResult.blockedRetainingFrame

    /// Return `result` as a native `BOOL`.
    let private answerBool (ctx : NativeCallContext) (result : bool) (state : IlMachineState) : IlMachineState =
        IlMachineState.pushToEvalStack'
            (EvalStackValue.Int32 (Int32Source.Verbatim (if result then 1 else 0)))
            ctx.Thread
            state

    let private wait (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices",
                                                        "ObjectHandleOnStack",
                                                        objectHandleGenerics)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) when
            objectHandleGenerics.IsEmpty
            ->
            // .NET 10 QCall: Monitor.Wait(ObjectHandleOnStack obj, int millisecondsTimeout) -> bool.
            // Caller has already null-checked `obj` and clamped `timeout >= -1` in the managed
            // wrapper. LibraryImport's `[return: MarshalAs(UnmanagedType.Bool)]` produces a
            // 4-byte BOOL in the PInvoke signature, so the QCall returns int32 (not the
            // managed bool ABI): non-zero means signalled, zero means timed out.
            let operation = "Monitor_Wait"

            if instruction.Arguments.Length <> 2 then
                failwith $"%s{operation}: expected two native arguments, got %d{instruction.Arguments.Length}"

            let addr =
                addressFromObjectHandle operation ctx.BaseClassTypes state instruction.Arguments.[0]

            let timeout = timeoutArgument operation instruction.Arguments.[1]

            waitingCall ctx operation addr (SyncBlockMonitor.wait ctx.Thread addr timeout) (answerBool ctx)
        | _ -> NativeCall.refuseDeclaration ctx "int (ObjectHandleOnStack, int)"

    let private pulse (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices",
                                                        "ObjectHandleOnStack",
                                                        objectHandleGenerics) ],
          MethodReturnType.Void when objectHandleGenerics.IsEmpty ->
            // .NET 10 QCall: Monitor.Pulse(ObjectHandleOnStack obj) -> void.
            let operation = "Monitor_Pulse"

            if instruction.Arguments.Length <> 1 then
                failwith $"%s{operation}: expected one native argument, got %d{instruction.Arguments.Length}"

            let addr =
                addressFromObjectHandle operation ctx.BaseClassTypes state instruction.Arguments.[0]

            match SyncBlockMonitor.pulse ctx.Thread addr state with
            | Some state -> NativeHandlerResult.completed state
            | None -> NativeHandlerResult.raiseException ctx.BaseClassTypes.SynchronizationLockException state
        | _ -> NativeCall.refuseDeclaration ctx "void (ObjectHandleOnStack)"

    let private pulseAll (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices",
                                                        "ObjectHandleOnStack",
                                                        objectHandleGenerics) ],
          MethodReturnType.Void when objectHandleGenerics.IsEmpty ->
            // .NET 10 QCall: Monitor.PulseAll(ObjectHandleOnStack obj) -> void.
            let operation = "Monitor_PulseAll"

            if instruction.Arguments.Length <> 1 then
                failwith $"%s{operation}: expected one native argument, got %d{instruction.Arguments.Length}"

            let addr =
                addressFromObjectHandle operation ctx.BaseClassTypes state instruction.Arguments.[0]

            match SyncBlockMonitor.pulseAll ctx.Thread addr state with
            | Some state -> NativeHandlerResult.completed state
            | None -> NativeHandlerResult.raiseException ctx.BaseClassTypes.SynchronizationLockException state
        | _ -> NativeCall.refuseDeclaration ctx "void (ObjectHandleOnStack)"

    let private exitSlowpath (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices",
                                                        "ObjectHandleOnStack",
                                                        objectHandleGenerics)
            MonitorNestedEnum state.TypeSystem.ConcreteTypes "LeaveHelperAction" ],
          MethodReturnType.Void when objectHandleGenerics.IsEmpty ->
            // .NET 10 QCall: Monitor.Exit_Slowpath(ObjectHandleOnStack obj, LeaveHelperAction exitBehavior) -> void.
            let operation = "Monitor_Exit_Slowpath"

            if instruction.Arguments.Length <> 2 then
                failwith $"%s{operation}: expected two native arguments, got %d{instruction.Arguments.Length}"

            let addr =
                addressFromObjectHandle operation ctx.BaseClassTypes state instruction.Arguments.[0]

            let exitBehavior =
                match instruction.Arguments.[1] |> CliType.unwrapPrimitiveLike with
                | CliType.Numeric (CliNumericType.Int32 i) -> i
                | other -> failwith $"%s{operation}: expected int32 LeaveHelperAction, got %O{other}"

            match System_Threading_Monitor.Exit_Slowpath ctx.Thread addr exitBehavior state with
            | Some state -> NativeHandlerResult.completed state
            | None -> NativeHandlerResult.raiseException ctx.BaseClassTypes.SynchronizationLockException state
        | _ -> NativeCall.refuseDeclaration ctx "void (ObjectHandleOnStack, LeaveHelperAction)"

    let private enterSlowpath (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices",
                                                        "ObjectHandleOnStack",
                                                        objectHandleGenerics) ],
          MethodReturnType.Void when objectHandleGenerics.IsEmpty ->
            // .NET 10 QCall: Monitor.Enter_Slowpath(ObjectHandleOnStack obj) -> void.
            let operation = "Monitor_Enter_Slowpath"

            if instruction.Arguments.Length <> 1 then
                failwith $"%s{operation}: expected one native argument, got %d{instruction.Arguments.Length}"

            let addr =
                addressFromObjectHandle operation ctx.BaseClassTypes state instruction.Arguments.[0]

            waitingCall
                ctx
                operation
                addr
                (SyncBlockMonitor.enter ctx.Thread addr None >> Some)
                (fun entered state ->
                    if not entered then
                        failwith
                            $"%s{operation}: thread %O{ctx.Thread} gave up on the monitor of %O{addr}, which it waits for without a timeout (this is an interpreter bug)."

                    state
                )
        | _ -> NativeCall.refuseDeclaration ctx "void (ObjectHandleOnStack)"

    let private tryEnterSlowpath (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices",
                                                        "ObjectHandleOnStack",
                                                        objectHandleGenerics)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) when
            objectHandleGenerics.IsEmpty
            ->
            // .NET 10 QCall: Monitor.TryEnter_Slowpath(ObjectHandleOnStack obj, int millisecondsTimeout) -> int.
            // BCL wrapper treats the int return as bool (`0 = false`, anything else = true).
            let operation = "Monitor_TryEnter_Slowpath"

            if instruction.Arguments.Length <> 2 then
                failwith $"%s{operation}: expected two native arguments, got %d{instruction.Arguments.Length}"

            let addr =
                addressFromObjectHandle operation ctx.BaseClassTypes state instruction.Arguments.[0]

            let timeout = timeoutArgument operation instruction.Arguments.[1]

            waitingCall ctx operation addr (SyncBlockMonitor.enter ctx.Thread addr timeout >> Some) (answerBool ctx)
        | _ -> NativeCall.refuseDeclaration ctx "int (ObjectHandleOnStack, int)"

    /// `System.Threading.Monitor`'s natives, keyed by the native each implements. Only .NET 10's
    /// CoreLib declares them: .NET 11 replaced them with the managed thin lock in `ObjectHeader`.
    let handlers : (NativeIdentity * KeyedNativeHandler) list =
        [
            NativeIdentity.CoreLib (TabulatedNative.FCall ("System.Threading.Monitor", "TryEnter_FastPath")),
            tryEnterFastPath
            NativeIdentity.CoreLib (TabulatedNative.FCall ("System.Threading.Monitor", "TryEnter_FastPath_WithTimeout")),
            tryEnterFastPathWithTimeout
            NativeIdentity.CoreLib (TabulatedNative.FCall ("System.Threading.Monitor", "Exit_FastPath")), exitFastPath
            NativeIdentity.CoreLib (TabulatedNative.FCall ("System.Threading.Monitor", "IsEnteredNative")),
            isEnteredNative
            NativeIdentity.CoreLib (TabulatedNative.QCall "Monitor_Wait"), wait
            NativeIdentity.CoreLib (TabulatedNative.QCall "Monitor_Pulse"), pulse
            NativeIdentity.CoreLib (TabulatedNative.QCall "Monitor_PulseAll"), pulseAll
            NativeIdentity.CoreLib (TabulatedNative.QCall "Monitor_Exit_Slowpath"), exitSlowpath
            NativeIdentity.CoreLib (TabulatedNative.QCall "Monitor_Enter_Slowpath"), enterSlowpath
            NativeIdentity.CoreLib (TabulatedNative.QCall "Monitor_TryEnter_Slowpath"), tryEnterSlowpath
        ]
