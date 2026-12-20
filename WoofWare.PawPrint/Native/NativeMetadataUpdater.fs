namespace WoofWare.PawPrint

[<RequireQualifiedAccess>]
module NativeMetadataUpdater =
    let private isApplyUpdateSupported (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // CoreCLR (assemblynative.cpp) returns CORDebuggerAttached() ||
            // ForceEnc || DebugAssembliesModifiable. PawPrint never enables hot
            // reload, so the answer is always false (BOOL is marshalled as int32
            // by the LibraryImport-generated stub).
            let state =
                IlMachineState.pushToEvalStack (CliType.Numeric (CliNumericType.Int32 0)) ctx.Thread state

            NativeHandlerResult.completed state
        | _ -> NativeCall.refuseDeclaration ctx "int ()"

    /// The QCalls NativeMetadataUpdater implements, keyed by entry point.
    let handlers : (NativeIdentity * KeyedNativeHandler) list =
        [
            NativeIdentity.CoreLib (TabulatedNative.QCall "AssemblyNative_IsApplyUpdateSupported"),
            isApplyUpdateSupported
        ]
