namespace WoofWare.PawPrint

/// The natives declared on `System.Runtime.CompilerServices.AsyncHelpers`.
[<RequireQualifiedAccess>]
module NativeAsyncHelpers =
    /// `AsyncHelpers_AddContinuationToExInternal(diagnosticIP, ex)`, which CoreLib's dispatcher calls
    /// for each continuation with a `DiagnosticIP` that an exception unwinds through
    /// (`UnwindToPossibleHandler`): the runtime appends the frame `diagnosticIP` names to the
    /// exception's stack trace (debugdebugger.cpp). A continuation PawPrint made names its frame's
    /// method and await (`FunctionPointerTarget.SuspensionPoint`).
    let private appendContinuationFrame (ctx : NativeCallContext) : NativeHandlerResult =
        let operation = "AsyncHelpers_AddContinuationToExInternal"
        let arguments = ctx.Instruction.Arguments

        if arguments.Length <> 2 then
            failwith $"%s{operation}: expected two native arguments, got %d{arguments.Length}"

        let method, ilOffset =
            match arguments.[0] with
            | CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.FunctionPointer (FunctionPointerTarget.SuspensionPoint (method,
                                                                                                                                 ilOffset)))) ->
                method, ilOffset
            | other ->
                failwith
                    $"TODO: %s{operation}: the DiagnosticIP %O{other} names no suspension point of a continuation PawPrint made; CoreLib's own continuations have none"

        let exceptionPointer =
            NativeCall.objectHandleOnStackTarget operation ctx.State "ex" arguments.[1]

        let exceptionAddr =
            match
                IlMachineState.readManagedByref
                    ctx.BaseClassTypes
                    ctx.State
                    (ManagedPointerSource.requireAddressed exceptionPointer)
            with
            | CliType.ObjectRef (Some addr) -> addr
            | other -> failwith $"BUG: %s{operation}: the ObjectHandleOnStack for the exception held %O{other}"

        ctx.State
        |> ExceptionDispatching.appendContinuationFrame
            ctx.LoggerFactory
            ctx.BaseClassTypes
            ctx.Thread
            method
            ilOffset
            exceptionAddr
        |> NativeHandlerResult.completed

    let private addContinuationToExInternal (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let signature = ctx.Instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer (ConcreteVoid state.TypeSystem.ConcreteTypes)
            CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices",
                                                        "ObjectHandleOnStack",
                                                        exceptionHandleGenerics) ],
          MethodReturnType.Void when exceptionHandleGenerics.IsEmpty -> appendContinuationFrame ctx
        | _ -> NativeCall.refuseDeclaration ctx "void (void*, ObjectHandleOnStack)"

    /// The QCalls NativeAsyncHelpers implements, keyed by entry point.
    let handlers : (NativeIdentity * KeyedNativeHandler) list =
        [
            NativeIdentity.CoreLib (TabulatedNative.QCall "AsyncHelpers_AddContinuationToExInternal"),
            addContinuationToExInternal
        ]
