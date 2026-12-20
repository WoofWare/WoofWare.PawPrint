namespace WoofWare.PawPrint

open WoofWare.PawPrint.ExternImplementations
open WoofWare.PosixKernel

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
            //
            // The call always parks the thread on the SyncBlock's WaitQueue; there is no
            // fast path. Push the optimistic `Int32 1` (signalled) *before* parking, mirroring
            // `SystemNative_LowLevelMonitor_TimedWait`: when the scheduler resumes this
            // thread, the IL site is already past this call and the pushed value is consumed
            // as the return. If the deadline fires first, `SyncBlockMonitor.fireWaitTimeout`
            // rewrites the slot to `Int32 0` (timed out). Pulse/PulseAll/spurious wakes leave
            // the optimistic `1` in place — matching CoreCLR's contract that the boolean
            // return is `signalReceived`, which is `true` for any non-timeout exit.
            let operation = "Monitor_Wait"

            if instruction.Arguments.Length <> 2 then
                failwith $"%s{operation}: expected two native arguments, got %d{instruction.Arguments.Length}"

            let addr =
                addressFromObjectHandle operation ctx.BaseClassTypes state instruction.Arguments.[0]

            let timeout =
                match instruction.Arguments.[1] |> CliType.unwrapPrimitiveLike with
                | CliType.Numeric (CliNumericType.Int32 i) -> i
                | other -> failwith $"%s{operation}: expected int32 timeout, got %O{other}"

            let deadlineTicks =
                if timeout = System.Threading.Timeout.Infinite then
                    // The managed `Monitor.Wait(obj)` overload routes through the same QCall
                    // with `millisecondsTimeout = -1`; an infinite wait has no deadline and
                    // wakes only via Pulse/PulseAll/spurious-wake.
                    None
                elif timeout < 0 then
                    // `< -1` is rejected by the BCL wrapper (`Monitor.Wait(obj, int)`)
                    // before reaching the QCall, so reaching here means the wrapper was
                    // bypassed and the caller meant something we cannot infer. A silent
                    // treat-as-infinite or treat-as-zero would turn a guest bug into a
                    // different bug elsewhere.
                    failwith
                        $"%s{operation}: negative timeout %d{timeout} ms is not Infinite (-1); the BCL's Monitor.Wait(obj, int) validates this argument before the QCall, so reaching here means the wrapper was bypassed."
                else
                    // `timeout = 0` is legal: it parks then immediately fires on the next
                    // driver tick's `fireExpiredDeadlines` pass — observably an immediate
                    // timeout. `int64` keeps the addition safe for `Int32.MaxValue`
                    // timeouts against a long-running clock.
                    Some (state.Kernel.VirtualClockTicks + int64 timeout * ClockPal.ticksPerMillisecond)

            // The optimistic `Int32 1` (signalled), pushed before parking; see the contract
            // comment at the top of this arm.
            let state =
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim 1)) ctx.Thread

            let state = SyncBlockMonitor.wait ctx.Thread addr deadlineTicks state

            NativeHandlerResult.completed state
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

            let state = SyncBlockMonitor.pulse ctx.Thread addr state
            NativeHandlerResult.completed state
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

            let state = SyncBlockMonitor.pulseAll ctx.Thread addr state
            NativeHandlerResult.completed state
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
            // Reached when the fast-path returns `UseSlowPath` (positive finite timeout on a
            // contended lock). The slowpath parks with `Some deadline` and pushes the
            // optimistic `Int32 1`; deadline fire rewrites it to `Int32 0`.
            let operation = "Monitor_TryEnter_Slowpath"

            if instruction.Arguments.Length <> 2 then
                failwith $"%s{operation}: expected two native arguments, got %d{instruction.Arguments.Length}"

            let addr =
                addressFromObjectHandle operation ctx.BaseClassTypes state instruction.Arguments.[0]

            let timeout =
                match instruction.Arguments.[1] |> CliType.unwrapPrimitiveLike with
                | CliType.Numeric (CliNumericType.Int32 i) -> i
                | other -> failwith $"%s{operation}: expected int32 timeout, got %O{other}"

            let state =
                System_Threading_Monitor.TryEnter_Slowpath ctx.BaseClassTypes ctx.Thread addr timeout state

            NativeHandlerResult.completed state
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
            NativeIdentity.CoreLib (TabulatedNative.QCall "Monitor_TryEnter_Slowpath"), tryEnterSlowpath
        ]
