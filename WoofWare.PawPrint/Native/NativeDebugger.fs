namespace WoofWare.PawPrint

[<RequireQualifiedAccess>]
module NativeDebugger =
    /// `DebugDebugger_IsManagedDebuggerAttached`, the QCall behind `Debugger.IsAttached`: nonzero
    /// when a managed debugger is attached.
    let private isManagedDebuggerAttached (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let signature = ctx.Instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let isAttached = if DebuggerState.isAttached state.Debugger then 1 else 0

            IlMachineState.pushToEvalStack (CliType.Numeric (CliNumericType.Int32 isAttached)) ctx.Thread state
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int ()"

    /// `DebugDebugger_IsLoggingHelper`, the QCall behind `Debugger.IsLogging`: nonzero when an
    /// attached debugger has logging enabled.
    let private isLoggingHelper (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let signature = ctx.Instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let isLogging = if DebuggerState.isLogging state.Debugger then 1 else 0

            IlMachineState.pushToEvalStack (CliType.Numeric (CliNumericType.Int32 isLogging)) ctx.Thread state
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int ()"

    /// `System.Diagnostics.Debugger`'s natives, keyed by the native each implements.
    let handlers : (NativeIdentity * KeyedNativeHandler) list =
        [
            NativeIdentity.CoreLib (TabulatedNative.QCall "DebugDebugger_IsManagedDebuggerAttached"),
            isManagedDebuggerAttached
            NativeIdentity.CoreLib (TabulatedNative.QCall "DebugDebugger_IsLoggingHelper"), isLoggingHelper
        ]
