namespace WoofWare.PawPrint

open System.Collections.Immutable
open System.Reflection.Metadata
open System.Reflection.Metadata.Ecma335

[<RequireQualifiedAccess>]
module StackShapeOfMethod =

    let private shapeOfConcreteType (state : IlMachineState) (handle : ConcreteTypeHandle) : SlotShape =
        match handle with
        | ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Single -> SlotShape.Float FloatWidth.Single
        | ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Double -> SlotShape.Float FloatWidth.Double
        | _ -> SlotShape.Other

    /// The instantiation the body is running under, as the shapes of its generic parameters.
    let private bindingOf
        (state : IlMachineState)
        (method : MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>)
        : GenericBinding
        =
        let bind (generics : ImmutableArray<ConcreteTypeHandle>) (index : int) : SlotShape =
            if index >= 0 && index < generics.Length then
                shapeOfConcreteType state generics.[index]
            else
                SlotShape.Other

        {
            TypeParameter = bind method.DeclaringTypeGenerics
            MethodParameter = bind method.Generics
        }

    let private inputsOf
        (assembly : DumpedAssembly)
        (binding : GenericBinding)
        (isStatic : bool)
        (parameterTypes : TypeDefn list)
        (returnsValue : bool)
        (body : MethodInstructions)
        (tokens : Map<int, TokenShape>)
        : StackShapeInputs
        =
        let declared =
            parameterTypes |> List.map (StackShapeTokens.shapeOfTypeDefn assembly binding)

        {
            Arguments = ImmutableArray.CreateRange (if isStatic then declared else SlotShape.Other :: declared)
            Locals =
                match body.LocalVars with
                | None -> ImmutableArray.Empty
                | Some vars ->
                    vars
                    |> Seq.map (StackShapeTokens.shapeOfTypeDefn assembly binding)
                    |> ImmutableArray.CreateRange
            ReturnsValue = returnsValue
            Tokens = tokens
        }

    /// Whether a body with this signature returns a value.
    let private returnsValueOf
        (assembly : DumpedAssembly)
        (binding : GenericBinding)
        (signature : TypeMethodSignature<TypeDefn>)
        : bool
        =
        (StackShapeTokens.returnShape assembly binding GenericSubstitution.None signature.ReturnType).IsSome

    /// A body from a PE image: everything comes from the owning assembly's metadata.
    let private analyseMetadata
        (state : IlMachineState)
        (method : MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>)
        (facts : MetadataMethodFacts)
        (variant : MethodVariant)
        : StackShape
        =
        let assembly =
            state.LoadedAssembly method.DeclaringAssemblyFullName
            |> Option.defaultWith (fun () ->
                failwith
                    $"stack shape: assembly %s{method.DeclaringAssemblyFullName} of executing method %s{method.Name} is not loaded"
            )

        let definition = assembly.Methods.[facts.Handle]

        // The body `callMethod` runs, which for a VM-substituted placeholder is the VM's. A frame
        // runs a runtime-async body only as a method with the async calling convention, as
        // `callMethod` decides.
        let body =
            match IntrinsicBody.substitutedBody assembly facts.Handle with
            | Some substituted -> Some substituted
            | None ->
                match definition.Body with
                | MethodBody.Il body
                | MethodBody.AsyncIl body -> Some body
                | MethodBody.InternalCall
                | MethodBody.PInvoke
                | MethodBody.RuntimeProvided _
                | MethodBody.Abstract
                | MethodBody.MissingIl -> None

        let body =
            match body with
            | Some body -> body
            | None ->
                failwith
                    $"stack shape: executing method %s{method.Name} has an IL body, but its definition in %s{assembly.DefinitionFullName} has none"

        let binding = bindingOf state method

        // Only what control can reach is read, as CoreCLR's importer reads only what it
        // imports: a token on dead code may name what cannot be resolved.
        let tokens =
            StackShapeTokens.ofBody assembly binding (StackFlow.reachable body) body

        // The runtime-async IL of an `Async` method is written for its async variant's signature,
        // which unwraps the promise the definition's returns; the frame's concretised signature is
        // that one. An async version runs the ordinary variant's IL, which returns the promise.
        let returnsValue =
            match variant, definition.Body with
            | MethodVariant.AsyncVariant, MethodBody.AsyncIl _ ->
                match method.Signature.ReturnType with
                | MethodReturnType.Void -> false
                | MethodReturnType.Returns _ -> true
            | MethodVariant.Ordinary, _
            | MethodVariant.AsyncVariant, MethodBody.Il _
            | MethodVariant.AsyncVariant, MethodBody.InternalCall
            | MethodVariant.AsyncVariant, MethodBody.PInvoke
            | MethodVariant.AsyncVariant, MethodBody.RuntimeProvided _
            | MethodVariant.AsyncVariant, MethodBody.Abstract
            | MethodVariant.AsyncVariant, MethodBody.MissingIl -> returnsValueOf assembly binding definition.Signature

        StackShape.analyse
            (inputsOf assembly binding definition.IsStatic definition.Signature.ParameterTypes returnsValue body tokens)
            body

    /// A stub the runtime emits in place of the body of `method`, a method a PE image declares: its
    /// arguments are the method's, and the stub's operands say what its token-bearing instructions
    /// do, except the call of the method's async variant, which takes the stub's arguments and
    /// returns the result of the promise the method returns.
    let private analyseStub
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (state : IlMachineState)
        (method : MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>)
        (facts : MetadataMethodFacts)
        (stub : VmStub)
        : StackShape
        =
        let assembly =
            state.LoadedAssembly method.DeclaringAssemblyFullName
            |> Option.defaultWith (fun () ->
                failwith
                    $"stack shape: assembly %s{method.DeclaringAssemblyFullName} of executing method %s{method.Name} is not loaded"
            )

        let definition = assembly.Methods.[facts.Handle]
        let binding = bindingOf state method

        let asyncVariant =
            let returns =
                match fst (TaskReturningThunk.promiseOf definition.Signature.ReturnType) with
                | ThunkPromise.TaskOf result
                | ThunkPromise.ValueTaskOf result -> Some (StackShapeTokens.shapeOfTypeDefn assembly binding result)
                | ThunkPromise.Task
                | ThunkPromise.ValueTask -> None

            TokenShape.Callee (
                definition.Signature.ParameterTypes.Length
                + (if definition.IsStatic then 0 else 1),
                returns
            )

        let tokens = VmStub.tokenShapes baseClassTypes.Corelib asyncVariant stub

        StackShape.analyse
            (inputsOf assembly binding definition.IsStatic definition.Signature.ParameterTypes true stub.Body tokens)
            stub.Body

    /// The signature of a `DynamicMethod` that has not yet been minted, read from the guest
    /// object itself: its `_parameterTypes` array and `_returnType`.
    let private unmintedCalleeShape
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (operation : string)
        (state : IlMachineState)
        (dynamicMethodObject : ManagedHeapAddress)
        : Result<TokenShape, string>
        =
        let dm = ManagedHeap.get dynamicMethodObject state.ManagedHeap

        let arguments =
            match
                AllocatedNonArrayObject.DereferenceField "_parameterTypes" dm
                |> CliType.unwrapPrimitiveLikeDeep
            with
            | CliType.ObjectRef None -> Ok 0
            | CliType.ObjectRef (Some parameterTypes) ->
                Ok (ManagedHeap.getArrayShape parameterTypes state.ManagedHeap).Length
            | other -> Error $"%s{operation}: DynamicMethod._parameterTypes is %O{other}, not an array reference"

        let returns =
            match
                AllocatedNonArrayObject.DereferenceField "_returnType" dm
                |> CliType.unwrapPrimitiveLikeDeep
            with
            | CliType.ObjectRef None -> Ok None
            | CliType.ObjectRef (Some returnType) ->
                match
                    NativeCall.runtimeTypeHandleTargetOfRuntimeTypeRef
                        operation
                        state
                        (EvalStackValue.ObjectRef returnType)
                with
                | RuntimeTypeHandleTarget.Closed handle ->
                    let isVoid =
                        match IlMachineState.tryGetConcreteTypeInfo state handle with
                        | Some (concreteType, _) -> concreteType.Identity = baseClassTypes.Void.Identity
                        | None -> false

                    if isVoid then
                        Ok None
                    else
                        Ok (Some (shapeOfConcreteType state handle))
                | _ -> Ok (Some SlotShape.Other)
            | other -> Error $"%s{operation}: DynamicMethod._returnType is %O{other}, not a reference"

        match arguments, returns with
        | Ok arguments, Ok returns -> Ok (TokenShape.Callee (arguments, returns))
        | Error e, _
        | _, Error e -> Error e

    /// The shape of a call to a reflected method: its own signature, with each generic parameter
    /// taking the shape of the argument the identity binds it to. Read from the concrete handles
    /// rather than through a `TypeDefn`, since only CoreLib's own metadata names a float there.
    let private reflectedCalleeShape
        (state : IlMachineState)
        (operation : string)
        (identity : MetadataMethodIdentity)
        : TokenShape
        =
        let definition =
            MethodHandleResolution.methodInfoOfMetadataIdentity operation state identity

        let assembly =
            state.LoadedAssembly (identity.GetAssemblyFullName ())
            |> Option.defaultWith (fun () ->
                failwith $"%s{operation}: assembly %s{identity.GetAssemblyFullName ()} of a scope method is not loaded"
            )

        let typeArguments =
            let declaring = MethodHandleResolution.requireClosedDeclaringType operation identity

            match IlMachineState.tryGetConcreteTypeInfo state declaring with
            | Some (concreteType, _) -> concreteType.Generics
            | None ->
                failwith
                    $"%s{operation}: the declaring type %O{declaring} of a scope method is not a registered nominal type"

        let bind (arguments : ImmutableArray<ConcreteTypeHandle>) (index : int) : SlotShape =
            if index >= 0 && index < arguments.Length then
                shapeOfConcreteType state arguments.[index]
            else
                SlotShape.Other

        let binding =
            {
                TypeParameter = bind typeArguments
                MethodParameter = bind (identity.GetMethodGenerics () |> ImmutableArray.CreateRange)
            }

        StackShapeTokens.calleeShape assembly binding GenericSubstitution.None definition.Signature

    /// The effect of one `DynamicScope` operand, read the way the instruction itself will read it.
    let private dynamicTokenShape
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (state : IlMachineState)
        (handle : DynamicMethodHandle)
        (op : UnaryMetadataTokenIlOp)
        (index : int)
        : Result<TokenShape option, string>
        =
        let operation = $"stack shape of %O{op}"

        match op with
        | UnaryMetadataTokenIlOp.Call
        | UnaryMetadataTokenIlOp.Callvirt ->
            // An entry the instruction would refuse, or one PawPrint does not implement, is the
            // instruction's own problem when it executes. So is a callee the instruction refuses
            // whatever the stack holds: a `callvirt` of a static method is MissingMethodException,
            // and a `call` of an abstract one BadImageFormatException, each measured with none of
            // the callee's arguments pushed. A shape here would have the analysis refuse the
            // underflow first.
            let refusedCallee (callee : string) (exceptionName : string) : Result<TokenShape option, string> =
                Error $"%s{operation} names %s{callee}, so the instruction raises %s{exceptionName} when it runs"

            let staticCallvirt (callee : string) : Result<TokenShape option, string> =
                refusedCallee $"%s{callee}, which is static" "MissingMethodException"

            match DynamicScopeOperand.tryMethod baseClassTypes operation index state handle with
            | Error (ScopeEntryRefusal.GuestException (_, why))
            | Error (ScopeEntryRefusal.Unsupported why) -> Error why
            | Ok (ScopeMethodResolution.Resolved (MethodHandle.FromDynamic _))
            | Ok (ScopeMethodResolution.NeedsMinting _) when op = UnaryMetadataTokenIlOp.Callvirt ->
                staticCallvirt "a DynamicMethod"
            | Ok (ScopeMethodResolution.Resolved (MethodHandle.FromMetadata identity)) ->
                let definition =
                    MethodHandleResolution.methodInfoOfMetadataIdentity operation state identity

                match op, definition.Body with
                | UnaryMetadataTokenIlOp.Callvirt, _ when definition.IsStatic -> staticCallvirt "a reflected method"
                | UnaryMetadataTokenIlOp.Call, MethodBody.Abstract ->
                    refusedCallee "an abstract reflected method" "BadImageFormatException"
                | _ -> Ok (Some (reflectedCalleeShape state operation identity))
            | Ok (ScopeMethodResolution.Resolved (MethodHandle.FromDynamic callee)) ->
                let definition =
                    MethodHandleRegistry.resolveDynamicMethod callee state.MethodHandles
                    |> Option.defaultWith (fun () ->
                        failwith $"%s{operation}: %O{callee} is not registered in the method-handle registry"
                    )

                let scopeAssembly =
                    state.LoadedAssembly (definition.GetScopeAssemblyFullName ())
                    |> Option.defaultWith (fun () ->
                        failwith
                            $"%s{operation}: scope assembly %s{definition.GetScopeAssemblyFullName ()} is not loaded"
                    )

                let signature = definition.GetSignature ()

                Ok (
                    Some (
                        StackShapeTokens.calleeShape
                            scopeAssembly
                            GenericBinding.AtDefinition
                            GenericSubstitution.None
                            signature
                    )
                )
            | Ok (ScopeMethodResolution.NeedsMinting callee) ->
                unmintedCalleeShape baseClassTypes operation state callee |> Result.map Some
            | Ok (ScopeMethodResolution.Resolved (MethodHandle.FromArray arrayMethod)) ->
                failwith
                    $"BUG: %s{operation}: DynamicScopeOperand.tryMethod resolved a scope entry to %O{arrayMethod}, but it refuses every array method"
        | UnaryMetadataTokenIlOp.Newobj ->
            // As for `call`: an entry the instruction refuses gets no shape, and neither does a
            // method `NewobjTarget` refuses whatever the stack holds. Real .NET raises that refusal
            // with none of the arguments pushed (measured for a static method of one parameter),
            // so a shape here would have the analysis refuse the underflow first.
            let refused (callee : string) (outcome : string) : Result<TokenShape option, string> =
                Error $"%s{operation} names %s{callee}, so the instruction raises or stops (%s{outcome}) when it runs"

            match DynamicScopeOperand.tryMethod baseClassTypes operation index state handle with
            | Error (ScopeEntryRefusal.GuestException (_, why))
            | Error (ScopeEntryRefusal.Unsupported why) -> Error why
            | Ok (ScopeMethodResolution.Resolved (MethodHandle.FromDynamic _))
            | Ok (ScopeMethodResolution.NeedsMinting _) ->
                // Always static, so the instruction mints it and then refuses it.
                refused "a DynamicMethod" "InvalidProgramException"
            | Ok (ScopeMethodResolution.Resolved (MethodHandle.FromMetadata identity)) ->
                let definition =
                    MethodHandleResolution.methodInfoOfMetadataIdentity operation state identity

                let target = UnaryMetadataObjectOps.newobjTargetOf baseClassTypes state definition

                match target with
                | NewobjTarget.Constructs ->
                    // The constructor's `this` is the object being made, not an argument on the
                    // stack.
                    Ok (Some (TokenShape.Callee (definition.Signature.ParameterTypes.Length, None)))
                | NewobjTarget.AbstractMethod
                | NewobjTarget.StaticMethod
                | NewobjTarget.NotInstanceConstructor
                | NewobjTarget.AbstractClass -> refused "a reflected method" $"%O{target}"
            | Ok (ScopeMethodResolution.Resolved (MethodHandle.FromArray arrayMethod)) ->
                failwith
                    $"BUG: %s{operation}: DynamicScopeOperand.tryMethod resolved a scope entry to %O{arrayMethod}, but it refuses every array method"
        | UnaryMetadataTokenIlOp.Calli
        | UnaryMetadataTokenIlOp.Jmp ->
            // The decoder refuses a minted body carrying a scope operand on these, so none
            // executes; see `IlDecoding.scopeOperandKind`.
            failwith
                $"BUG: %O{op} with a DynamicScope operand reached the stack-shape analysis, but IlDecoding refuses such a body at mint"
        | UnaryMetadataTokenIlOp.Ldfld
        | UnaryMetadataTokenIlOp.Ldsfld ->
            // Reading ahead decides nothing: an entry the guest's instruction would raise on, or
            // one PawPrint does not implement, is the instruction's own problem when it executes.
            match DynamicScopeOperand.tryField baseClassTypes operation index state handle with
            | Error (ScopeEntryRefusal.GuestException (_, why))
            | Error (ScopeEntryRefusal.Unsupported why) -> Error why
            | Ok field ->
                let assembly =
                    state.LoadedAssembly (field.GetAssemblyFullName ())
                    |> Option.defaultWith (fun () ->
                        failwith
                            $"%s{operation}: assembly %s{field.GetAssemblyFullName ()} of a scope field is not loaded"
                    )

                match assembly.Fields.TryGetValue (field.GetFieldDefinitionHandle().Get) with
                | false, _ ->
                    Error $"%s{operation}: the scope field's definition row is not in %s{assembly.DefinitionFullName}"
                | true, fieldInfo ->

                // The handle names the field on a closed type, so a field whose declared type is
                // the declaring type's parameter takes the shape of that argument.
                let typeParameter (index : int) : SlotShape =
                    match field.GetDeclaringTypeHandle () with
                    | RuntimeTypeHandleTarget.Closed declaring ->
                        match IlMachineState.tryGetConcreteTypeInfo state declaring with
                        | Some (concreteType, _) when index >= 0 && index < concreteType.Generics.Length ->
                            shapeOfConcreteType state concreteType.Generics.[index]
                        | _ -> SlotShape.Other
                    | _ -> SlotShape.Other

                Ok (
                    Some (
                        TokenShape.Field (
                            StackShapeTokens.shapeOfTypeDefnBinding
                                assembly
                                typeParameter
                                (fun _ -> SlotShape.Other)
                                fieldInfo.Signature
                        )
                    )
                )
        | UnaryMetadataTokenIlOp.Ldobj
        | UnaryMetadataTokenIlOp.Unbox_Any
        | UnaryMetadataTokenIlOp.Ldelem ->
            match DynamicScopeOperand.closedType baseClassTypes operation index state handle with
            | Error (_, why) -> Error why
            | Ok closed ->
                // A type the instruction refuses when it runs is an entry it raises on.
                match TypeOperand.refusal baseClassTypes state.TypeSystem.ConcreteTypes closed with
                | Some refusal -> Error $"%s{operation}: DynamicScope entry %d{index} names %O{refusal}"
                | None -> Ok (Some (TokenShape.Type (shapeOfConcreteType state closed)))
        | UnaryMetadataTokenIlOp.Castclass
        | UnaryMetadataTokenIlOp.Isinst
        | UnaryMetadataTokenIlOp.Newarr
        | UnaryMetadataTokenIlOp.Box
        | UnaryMetadataTokenIlOp.Unbox
        | UnaryMetadataTokenIlOp.Ldelema
        | UnaryMetadataTokenIlOp.Stfld
        | UnaryMetadataTokenIlOp.Stsfld
        | UnaryMetadataTokenIlOp.Ldflda
        | UnaryMetadataTokenIlOp.Ldsflda
        | UnaryMetadataTokenIlOp.Stelem
        | UnaryMetadataTokenIlOp.Initobj
        | UnaryMetadataTokenIlOp.Ldftn
        | UnaryMetadataTokenIlOp.Stobj
        | UnaryMetadataTokenIlOp.Constrained
        | UnaryMetadataTokenIlOp.Ldtoken
        | UnaryMetadataTokenIlOp.Cpobj
        | UnaryMetadataTokenIlOp.Sizeof
        | UnaryMetadataTokenIlOp.Ldvirtftn
        | UnaryMetadataTokenIlOp.Mkrefany
        | UnaryMetadataTokenIlOp.Refanyval -> Ok None

    /// A body minted by `Reflection.Emit`: the signature and locals come from the definition the
    /// mint registered, and each token's effect from the `DynamicScope` entry it names.
    let internal analyseDynamic
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (state : IlMachineState)
        (handle : DynamicMethodHandle)
        : StackShape
        =
        let definition =
            MethodHandleRegistry.resolveDynamicMethod handle state.MethodHandles
            |> Option.defaultWith (fun () ->
                failwith
                    $"stack shape: executing dynamic method %O{handle} is not registered in the method-handle registry"
            )

        let scopeAssembly =
            state.LoadedAssembly (definition.GetScopeAssemblyFullName ())
            |> Option.defaultWith (fun () ->
                failwith $"stack shape: scope assembly %s{definition.GetScopeAssemblyFullName ()} is not loaded"
            )

        let signature = definition.GetSignature ()

        // `localsInit` does not affect the stack; the analysis reads only instructions, locals
        // and regions.
        let body = definition.GetBody () |> MintedDynamicMethodBody.withLocalsInit false

        // Only what control can reach is read, as CoreCLR's importer reads only what it
        // imports: a token on dead code may name an entry the interpreter cannot resolve, and
        // the body ran fine before because that instruction never executed.
        let reachable = StackFlow.reachable body

        let sourceAssembly (sourced : SourcedMetadataToken) : DumpedAssembly =
            state.LoadedAssembly sourced.SourceAssembly.FullName
            |> Option.defaultWith (fun () ->
                failwith
                    $"stack shape: token source assembly %O{sourced.SourceAssembly} of a minted body is not loaded"
            )

        // An entry the instruction will refuse when it runs gets no shape here: the instruction
        // is recorded as untyped, and what happens when it executes is its own business.
        let tokens =
            body.Instructions
            |> List.choose (fun (instruction, offset) ->
                match instruction with
                | IlOp.UnaryMetadataToken _ when not (reachable.Contains offset) -> None
                | IlOp.UnaryMetadataToken (op, MetadataOperand.FromDynamicScope index) ->
                    match dynamicTokenShape baseClassTypes state handle op index with
                    | Error _ -> None
                    | Ok None -> None
                    | Ok (Some shape) -> Some (offset, shape)
                | IlOp.UnaryMetadataToken (op, MetadataOperand.FromMetadata sourced) ->
                    StackShapeTokens.ofMetadataToken
                        (sourceAssembly sourced)
                        GenericBinding.AtDefinition
                        op
                        sourced.Token
                    |> Option.map (fun shape -> offset, shape)
                | IlOp.UnaryMetadataToken (op, MetadataOperand.FromStubScope index) ->
                    failwith
                        $"BUG: %O{op} at offset %d{offset} of a dynamic method names operand %d{index} of a runtime-emitted stub, which the decoder of a dynamic method's body never produces"
                | IlOp.Nullary _
                | IlOp.UnaryConst _
                | IlOp.UnaryStringToken _
                | IlOp.Switch _ -> None
            )
            |> Map.ofList

        // A dynamic method is always static.
        StackShape.analyse
            (inputsOf
                scopeAssembly
                GenericBinding.AtDefinition
                true
                signature.ParameterTypes
                (returnsValueOf scopeAssembly GenericBinding.AtDefinition signature)
                body
                tokens)
            body

    let private isDebugBuild : bool =
#if DEBUG
        true
#else
        false
#endif

    /// The slot, counted from the top, of the first float32 on `stack` at `offset`, if `offset`
    /// starts a block the analysis could not type. Such a float32 arrives in a spill temp
    /// whose width CoreCLR decides over paths the analysis could not type, so the importer may
    /// have widened it to double, and executing on with either width could diverge from it.
    let internal untypedSpilledSingle (shape : StackShape) (offset : int) (stack : EvalStackValue list) : int option =
        if shape.Entry.ContainsKey offset || not (shape.BlockStarts.Contains offset) then
            None
        else
            stack
            |> List.tryFindIndex (fun value ->
                match value with
                | EvalStackValue.Float (EvalStackFloat.Single _) -> true
                | _ -> false
            )

    let private computeShape
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (state : IlMachineState)
        (frame : MethodState)
        : StackShape
        =
        match frame.VmStub, frame.ExecutingMethod with
        // A stub stands in for one `MethodDesc` alone, so the key, which names it, is
        // the stub's whichever frame of it asks.
        | Some stub, MethodInfo.Metadata (_, facts, _) ->
            analyseStub baseClassTypes state frame.ExecutingMethod facts stub
        | None, MethodInfo.Metadata (_, facts, variant) -> analyseMetadata state frame.ExecutingMethod facts variant
        | Some _, MethodInfo.Synthesised _ ->
            failwith
                $"BUG: %O{frame.ExecutingMethod} is synthesised, but its frame runs a stub the runtime emits in place of a declared method's body"
        | None, MethodInfo.Synthesised (_, SynthesisedMethod.DynamicMethod handle) ->
            analyseDynamic baseClassTypes state handle
        | None, MethodInfo.Synthesised (_, SynthesisedMethod.StructMarshalStub)
        | None, MethodInfo.Synthesised (_, SynthesisedMethod.MulticastDelegateInvokeStub) ->
            failwith "BUG: StackShapeKey.ofMethod gave a synthesised non-dynamic body a stack-shape key"

    let private applyShape
        (thread : ThreadId)
        (frame : MethodState)
        (shape : StackShape)
        (state : IlMachineState)
        : IlMachineState
        =
        // Computed on demand so the hot path allocates nothing for diagnostic formatting.
        let describeKey () : string =
            match StackShapeKey.ofMethod frame.ExecutingMethod with
            | Some key -> $"%O{key}"
            | None -> $"%O{frame.ExecutingMethod}"

        // An untyped offset that execution carries on through, unless a float32 enters a block
        // there.
        let untyped () : IlMachineState =
            match untypedSpilledSingle shape frame.IlOpIndex frame.EvaluationStack.Values with
            | Some slot ->
                failwith
                    $"stack shape: %s{frame.ExecutingMethod.Name} (%s{describeKey ()}) is entering the block at offset %d{frame.IlOpIndex} with a float32 in slot %d{slot} from the top, but the analysis could not type that block, so whether CoreCLR widens the float32 there is undecided"
            | None -> state

        match Map.tryFind frame.IlOpIndex shape.Entry with
        | None ->
            match Map.tryFind frame.IlOpIndex shape.Invalid with
            | Some error when error.IsConflict ->
                // Two paths disagree here. Either the IL is invalid, in which case CoreCLR's
                // importer refuses it and PawPrint runs it as it always has, or one path is an
                // arm the importer never imports (a branch on an intrinsic, say), in which case
                // CoreCLR runs it. Neither is worth stopping over by itself: the join and what
                // follows it are simply untyped, and only a float32 entering a block is refused.
                untyped ()
            | Some (StackShapeError.MissingTokenShape _) ->
                // The token could not be read ahead of time; the instruction raises for the
                // guest, or fails, on its own terms.
                untyped ()
            | Some (StackShapeError.WidthDependsOnFoldedBranch (_, branch)) ->
                // CoreCLR may or may not widen a float32 here, depending on whether it folded
                // the branch; carrying on with either width could diverge from it.
                failwith
                    $"stack shape: %s{frame.ExecutingMethod.Name} (%s{describeKey ()}) is executing offset %d{frame.IlOpIndex}, a join where a float32 meets a double whose width depends on whether the JIT folds the branch at offset %d{branch}, which PawPrint does not model"
            | Some error ->
                // An instruction that cannot run on any path: CoreCLR's importer refuses it when
                // it imports it, which is at the latest when control reaches it.
                failwith
                    $"stack shape: %s{frame.ExecutingMethod.Name} (%s{describeKey ()}) is executing offset %d{frame.IlOpIndex}, which is invalid IL: %O{error}"
            | None ->
                if shape.Reachable.Contains frame.IlOpIndex then
                    // Reachable only through an offset the analysis could not type.
                    untyped ()
                else
                    failwith
                        $"stack shape: %s{frame.ExecutingMethod.Name} (%s{describeKey ()}) is executing offset %d{frame.IlOpIndex}, which the analysis found unreachable"
        | Some expected ->

        // The cast CoreCLR's importer inserts on a float32 predecessor of a slot it has typed as
        // double: a `Single` arriving in a promoted slot becomes the same value as a `Double`.
        let state =
            match Map.tryFind frame.IlOpIndex shape.Promotions with
            | None -> state
            | Some slots ->
                IlMachineState.mapFrame
                    thread
                    state.ThreadState.[thread].ActiveMethodState
                    (fun frame ->
                        let values =
                            frame.EvaluationStack.Values
                            |> List.mapi (fun slot value ->
                                match value with
                                | EvalStackValue.Float (EvalStackFloat.Single f) when List.contains slot slots ->
                                    EvalStackValue.Float (EvalStackFloat.Double (float<float32> f))
                                | other -> other
                            )

                        { frame with
                            EvaluationStack =
                                { frame.EvaluationStack with
                                    Values = values
                                }
                        }
                    )
                    state

        if isDebugBuild then
            let actual = state.ThreadState.[thread].MethodState.EvaluationStack.Values

            if List.length actual <> expected.Length then
                failwith
                    $"stack shape: %s{frame.ExecutingMethod.Name} (%s{describeKey ()}) at offset %d{frame.IlOpIndex} has %d{List.length actual} value(s) on its evaluation stack, but the analysis expects %d{expected.Length} (%O{expected}); the stack is %O{actual}"

            // A float of the analysis's width where it says a float, and no float anywhere else.
            List.zip actual expected
            |> List.iteri (fun slot (value, shape) ->
                let agrees =
                    match value, shape with
                    | EvalStackValue.Float (EvalStackFloat.Single _), SlotShape.Float FloatWidth.Single
                    | EvalStackValue.Float (EvalStackFloat.Double _), SlotShape.Float FloatWidth.Double -> true
                    | EvalStackValue.Float _, _
                    | _, SlotShape.Float _ -> false
                    | _, SlotShape.Other -> true

                if not agrees then
                    failwith
                        $"stack shape: %s{frame.ExecutingMethod.Name} (%s{describeKey ()}) at offset %d{frame.IlOpIndex} has %O{value} in slot %d{slot} from the top, but the analysis says %O{shape}; the stack is %O{actual}, expected %O{expected}"
            )

        state

    /// Apply the body's stack shape to the frame about to execute an instruction, computing the
    /// shape on the body's first execution, which is the moment CoreCLR would JIT it. A float32
    /// arriving in a slot the analysis promotes is widened to double, as CoreCLR's importer casts
    /// it on arrival at a join it has typed as double. In a Debug build the runtime stack must
    /// then have the analysis's depth for the instruction, with a float of the analysis's width
    /// in every slot it says is a float and in no other. An instruction the analysis found
    /// invalid on every path stops the run rather than executing, as does a join whose width
    /// depends on a branch the JIT may fold, and a float32 entering a block the analysis could
    /// not type.
    let beforeInstruction
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (thread : ThreadId)
        (state : IlMachineState)
        : IlMachineState
        =
        let frame = state.ThreadState.[thread].MethodState

#if DEBUG
        match frame.StackShape with
        | FrameStackShape.Analysed shape ->
            match StackShapeKey.ofMethod frame.ExecutingMethod with
            | Some key ->
                match Map.tryFind key state.StackShapes with
                | Some cached when obj.ReferenceEquals (shape, cached) -> ()
                | Some _ ->
                    failwith
                        $"BUG: frame %s{frame.ExecutingMethod.Name} (%O{key}) cached a different StackShape instance than state.StackShapes"
                | None ->
                    failwith
                        $"BUG: frame %s{frame.ExecutingMethod.Name} (%O{key}) cached a StackShape, but state.StackShapes has no entry for it"
            | None ->
                failwith
                    $"BUG: frame %O{frame.ExecutingMethod} cached a StackShape, but StackShapeKey.ofMethod returned None"
        | FrameStackShape.NotAnalysed ->
            match StackShapeKey.ofMethod frame.ExecutingMethod with
            | None -> ()
            | Some key ->
                failwith
                    $"BUG: frame %s{frame.ExecutingMethod.Name} (%O{key}) cached FrameStackShape.NotAnalysed, but StackShapeKey.ofMethod returned Some"
        | FrameStackShape.Unresolved -> ()
#endif

        match frame.StackShape with
        | FrameStackShape.Analysed shape -> applyShape thread frame shape state
        | FrameStackShape.NotAnalysed -> state
        | FrameStackShape.Unresolved ->
            match StackShapeKey.ofMethod frame.ExecutingMethod with
            | None ->
                IlMachineState.mapFrame
                    thread
                    state.ThreadState.[thread].ActiveMethodState
                    (MethodState.withStackShape FrameStackShape.NotAnalysed)
                    state
            | Some key ->
                let shape, state =
                    match Map.tryFind key state.StackShapes with
                    | Some shape -> shape, state
                    | None ->
                        let shape = computeShape baseClassTypes state frame

                        shape,
                        { state with
                            Globals =
                                { state.Globals with
                                    StackShapes = Map.add key shape state.StackShapes
                                }
                        }

                let state =
                    IlMachineState.mapFrame
                        thread
                        state.ThreadState.[thread].ActiveMethodState
                        (MethodState.withStackShape (FrameStackShape.Analysed shape))
                        state

                applyShape thread frame shape state
