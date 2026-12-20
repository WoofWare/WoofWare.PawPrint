namespace WoofWare.PawPrint

[<RequireQualifiedAccess>]
module NativeEventSource =
    // `XplatEventLogger` QCalls, present only in Linux-built CoreLibs
    // (FEATURE_EVENTSOURCE_XPLAT). PawPrint never connects to an
    // external tracing consumer, so the deterministic answers are
    // "no knob set" / "logging disabled" / "no-op".
    let private getClrConfig (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt16) ],
          MethodReturnType.Returns (ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Char)) ->
            let operation = "EventSource_GetClrConfig"

            let namePtr =
                NativeCall.managedPointerOfPointerArgument operation "configName" instruction.Arguments.[0]

            let configName =
                NativeCall.readNullTerminatedUtf16 operation ctx.BaseClassTypes state namePtr

            match ClrConfigEnvironment.tryGetValue operation state.Kernel.Environment configName with
            | None ->
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.ManagedPointer ManagedPointerSource.Null) ctx.Thread
                |> NativeHandlerResult.completed
            | Some value ->
                let ptr, state =
                    NativeCall.allocateNativeHeapBlob operation (NativeCall.nullTerminatedUtf16Bytes value) state

                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.ManagedPointer ptr) ctx.Thread
                |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "char* (ushort*)"

    let private isEventSourceLoggingEnabled (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // The C# wrapper carries `[return: MarshalAs(UnmanagedType.Bool)]`,
            // which causes the LibraryImport source generator to declare the
            // underlying QCall as `int32`-returning (the wrapper converts via
            // `cgt.un`).
            let enabled =
                match
                    ClrConfigEnvironment.tryGetValue
                        "IsEventSourceLoggingEnabled"
                        state.Kernel.Environment
                        "EnableEventLog"
                with
                | None -> false
                | Some raw ->
                    match ClrConfigEnvironment.tryParseDword raw with
                    | None -> false
                    | Some value -> value <> 0u

            let resultInt = if enabled then 1 else 0

            state
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim resultInt)) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int ()"

    let private logEventSource (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt16)
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt16)
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt16) ],
          MethodReturnType.Void ->
            // Only reachable when the guest enabled tracing via
            // `DOTNET_EnableEventLog`; the `XplatEventLogger` listener forwards
            // every observed `EventSource` event here, expecting CoreCLR to
            // hand it to LTTng. PawPrint has no LTTng / EventPipe consumer,
            // so silently dropping the event would lose data the guest asked
            // us to surface. Fail loud and point at the opt-out knob.
            failwith
                "LogEventSource: PawPrint has no LTTng/EventPipe consumer to forward EventSource events to. Set DOTNET_EnableEventLog=0 (or unset it) so XplatEventLogger.InitializePersistentListener never builds the listener that calls into this QCall."
        | _ -> NativeCall.refuseDeclaration ctx "void (int, ushort*, ushort*, ushort*)"

    /// QCalls declared on `System.Diagnostics.Tracing.XplatEventLogger` and
    /// reached from CoreLib only when `FEATURE_EVENTSOURCE_XPLAT` was defined
    /// at CoreLib build time (i.e. the Linux-built `System.Private.CoreLib`).
    /// They are still registered unconditionally because PawPrint always
    /// dispatches against the host runtime's CoreLib, which can be the Linux
    /// one on a Linux dev box or CI runner.
    ///
    /// All three handlers are faithful to CoreCLR with respect to the guest's
    /// emulated environment:
    ///
    ///   * `EventSource_GetClrConfig(name)` returns the value CLRConfig
    ///     reads for the knob `name` (see `ClrConfigEnvironment.tryGetValue`),
    ///     encoded as a freshly-allocated
    ///     UTF-16 buffer with a NUL terminator. Unset/empty values yield a
    ///     null pointer, matching CoreCLR's behaviour when the knob is
    ///     absent (CoreLib's `new string((char*)null)` then collapses to
    ///     `String.Empty`).
    ///
    ///   * `IsEventSourceLoggingEnabled()` returns the value of
    ///     the `EnableEventLog` knob parsed as a CLRConfig DWORD (hex by
    ///     default; see `ClrConfigEnvironment.tryParseDword`), defaulting to `0`
    ///     (FALSE) when unset or malformed. This matches
    ///     `XplatEventLogger::IsEventLoggingEnabled()` in
    ///     `eventtracebase.h:489`. When the result is FALSE the persistent
    ///     listener is never created and `LogEventSource` is unreachable.
    ///
    ///   * `LogEventSource(...)` fails loud. It is only reachable when the
    ///     guest enabled tracing via `DOTNET_EnableEventLog`, and PawPrint
    ///     has no LTTng / EventPipe consumer to forward the event to.
    ///     Silently dropping the event would hide a real signal — if you
    ///     want a no-op, set `DOTNET_EnableEventLog=0` (or unset it) so
    ///     the listener never gets constructed.
    let handlers : (NativeIdentity * KeyedNativeHandler) list =
        [
            NativeIdentity.CoreLib (TabulatedNative.QCall "EventSource_GetClrConfig"), getClrConfig
            NativeIdentity.CoreLib (TabulatedNative.QCall "IsEventSourceLoggingEnabled"), isEventSourceLoggingEnabled
            NativeIdentity.CoreLib (TabulatedNative.QCall "LogEventSource"), logEventSource
        ]
