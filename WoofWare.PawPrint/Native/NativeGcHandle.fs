namespace WoofWare.PawPrint

[<RequireQualifiedAccess>]
module NativeGcHandle =
    let private getGcHandleForTypeHandle (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices",
                                                        "QCallTypeHandle",
                                                        qCallGenerics)
            CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.InteropServices",
                                                        "GCHandleType",
                                                        gcHandleTypeGenerics) ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.IntPtr) when
            qCallGenerics.IsEmpty && gcHandleTypeGenerics.IsEmpty
            ->
            let operation = "RuntimeTypeHandle.GetGCHandle (QCall_GetGCHandleForTypeHandle)"
            let qCallHandle = instruction.Arguments.[0] |> EvalStackValue.ofCliType
            let gcHandleType = instruction.Arguments.[1] |> EvalStackValue.ofCliType

            let typeHandle =
                NativeCall.qCallTypeHandleToRuntimeTypeHandleTarget operation state qCallHandle

            let kind = NativeCall.gcHandleKindOfEvalStackValue operation gcHandleType

            let handle, gcHandles =
                state.GcHandles
                |> GcHandleRegistry.allocate kind (GcHandleOwner.TypeAssociated typeHandle) None

            let state =
                { state with
                    Handles =
                        { state.Handles with
                            GcHandles = gcHandles
                        }
                }

            let state = NativeCall.pushGcHandleAddress handle ctx.Thread state

            NativeHandlerResult.completed state
        | _ -> NativeCall.refuseDeclaration ctx "nint (QCallTypeHandle, GCHandleType)"

    let private freeGcHandleForTypeHandle (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices",
                                                        "QCallTypeHandle",
                                                        qCallGenerics)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.IntPtr ],
          (MethodReturnType.Void | MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.IntPtr) as returnType) when
            qCallGenerics.IsEmpty
            ->
            let operation = "RuntimeTypeHandle.FreeGCHandle (QCall_FreeGCHandleForTypeHandle)"
            let qCallHandle = instruction.Arguments.[0] |> EvalStackValue.ofCliType
            let objHandle = instruction.Arguments.[1] |> EvalStackValue.ofCliType

            // Extract this for validation. CoreCLR uses the type's loader allocator to
            // unregister the handle before destroying it; PawPrint has one process-wide
            // handle registry, but keeping the type association visible makes a future
            // collector/loader model easier to add.
            NativeCall.qCallTypeHandleToRuntimeTypeHandleTarget operation state qCallHandle
            |> ignore

            let handle = NativeCall.gcHandleAddressOfEvalStackValue operation objHandle

            let state =
                { state with
                    Handles =
                        { state.Handles with
                            GcHandles = state.GcHandles |> GcHandleRegistry.free handle
                        }
                }

            match returnType with
            | MethodReturnType.Void -> NativeHandlerResult.completed state
            | MethodReturnType.Returns _ ->
                state
                |> IlMachineState.pushToEvalStack' (EvalStackValue.NativeInt (NativeIntSource.Verbatim 0L)) ctx.Thread
                |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "nint (QCallTypeHandle, nint) or void (QCallTypeHandle, nint)"

    let private internalAlloc (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Object
            CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.InteropServices",
                                                        "GCHandleType",
                                                        gcHandleTypeGenerics) ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.IntPtr) when
            gcHandleTypeGenerics.IsEmpty
            ->
            let target =
                instruction.Arguments.[0]
                |> EvalStackValue.ofCliType
                |> NativeCall.objectTargetOfEvalStackValue "GCHandle._InternalAlloc"

            let kind =
                instruction.Arguments.[1]
                |> EvalStackValue.ofCliType
                |> NativeCall.gcHandleKindOfEvalStackValue "GCHandle._InternalAlloc"

            let handle, gcHandles =
                state.GcHandles
                |> GcHandleRegistry.allocate kind GcHandleOwner.GuestAllocated target

            let state =
                { state with
                    Handles =
                        { state.Handles with
                            GcHandles = gcHandles
                        }
                }

            let state = NativeCall.pushGcHandleAddress handle ctx.Thread state

            NativeHandlerResult.completed state
        | _ -> NativeCall.refuseDeclaration ctx "nint (object, GCHandleType)"

    let private internalFree (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.IntPtr ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Boolean) ->
            let handle =
                instruction.Arguments.[0]
                |> EvalStackValue.ofCliType
                |> NativeCall.gcHandleAddressOfEvalStackValue "GCHandle._InternalFree"

            let state =
                { state with
                    Handles =
                        { state.Handles with
                            GcHandles = state.GcHandles |> GcHandleRegistry.free handle
                        }
                }

            let state = IlMachineState.pushToEvalStack (CliType.ofBool true) ctx.Thread state

            NativeHandlerResult.completed state
        | _ -> NativeCall.refuseDeclaration ctx "bool (nint)"

    let private internalFreeWithGcTransition (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.IntPtr ], MethodReturnType.Void ->
            let handle =
                instruction.Arguments.[0]
                |> EvalStackValue.ofCliType
                |> NativeCall.gcHandleAddressOfEvalStackValue "GCHandle._InternalFreeWithGCTransition"

            let state =
                { state with
                    Handles =
                        { state.Handles with
                            GcHandles = state.GcHandles |> GcHandleRegistry.free handle
                        }
                }

            NativeHandlerResult.completed state
        | _ -> NativeCall.refuseDeclaration ctx "void (nint)"

    let private internalSet (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.IntPtr
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Object ],
          MethodReturnType.Void ->
            let handle =
                instruction.Arguments.[0]
                |> EvalStackValue.ofCliType
                |> NativeCall.gcHandleAddressOfEvalStackValue "GCHandle.InternalSet"

            let target =
                instruction.Arguments.[1]
                |> EvalStackValue.ofCliType
                |> NativeCall.objectTargetOfEvalStackValue "GCHandle.InternalSet"

            let state =
                { state with
                    Handles =
                        { state.Handles with
                            GcHandles = state.GcHandles |> GcHandleRegistry.setTarget handle target
                        }
                }

            NativeHandlerResult.completed state
        | _ -> NativeCall.refuseDeclaration ctx "void (nint, object)"

    let private internalCompareExchange (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.IntPtr
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Object
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Object ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Object) ->
            let handle =
                instruction.Arguments.[0]
                |> EvalStackValue.ofCliType
                |> NativeCall.gcHandleAddressOfEvalStackValue "GCHandle.InternalCompareExchange"

            let value =
                instruction.Arguments.[1]
                |> EvalStackValue.ofCliType
                |> NativeCall.objectTargetOfEvalStackValue "GCHandle.InternalCompareExchange"

            let comparand =
                instruction.Arguments.[2]
                |> EvalStackValue.ofCliType
                |> NativeCall.objectTargetOfEvalStackValue "GCHandle.InternalCompareExchange"

            let oldTarget, gcHandles =
                state.GcHandles |> GcHandleRegistry.compareExchangeTarget handle value comparand

            let state =
                { state with
                    Handles =
                        { state.Handles with
                            GcHandles = gcHandles
                        }
                }

            let state = NativeCall.pushObjectTarget oldTarget ctx.Thread state

            NativeHandlerResult.completed state
        | _ -> NativeCall.refuseDeclaration ctx "object (nint, object, object)"

    /// `System.Runtime.InteropServices.GCHandle`'s natives, and `RuntimeTypeHandle`'s type-associated GC handles, keyed by the native each implements.
    let handlers : (NativeIdentity * KeyedNativeHandler) list =
        [
            NativeIdentity.CoreLib (TabulatedNative.QCall "QCall_GetGCHandleForTypeHandle"), getGcHandleForTypeHandle
            NativeIdentity.CoreLib (TabulatedNative.QCall "QCall_FreeGCHandleForTypeHandle"), freeGcHandleForTypeHandle
            NativeIdentity.CoreLib (TabulatedNative.FCall ("System.Runtime.InteropServices.GCHandle", "_InternalAlloc")),
            internalAlloc
            NativeIdentity.CoreLib (TabulatedNative.FCall ("System.Runtime.InteropServices.GCHandle", "_InternalFree")),
            internalFree
            NativeIdentity.CoreLib (TabulatedNative.QCall "GCHandle_InternalFreeWithGCTransition"),
            internalFreeWithGcTransition
            NativeIdentity.CoreLib (TabulatedNative.FCall ("System.Runtime.InteropServices.GCHandle", "InternalSet")),
            internalSet
            NativeIdentity.CoreLib (
                TabulatedNative.FCall ("System.Runtime.InteropServices.GCHandle", "InternalCompareExchange")
            ),
            internalCompareExchange
        ]
