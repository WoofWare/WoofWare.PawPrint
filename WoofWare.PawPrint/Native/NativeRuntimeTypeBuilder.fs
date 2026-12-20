namespace WoofWare.PawPrint

open System.Collections.Immutable
open System.Reflection

open NativeRuntimeTypeHelpers

/// QCalls declared on `System.Reflection.Emit.RuntimeTypeBuilder`, each of which adds to a dynamic
/// module's metadata what CoreCLR's emitter adds (vm/comdynamic.cpp), and hands back the token.
[<RequireQualifiedAccess>]
module NativeRuntimeTypeBuilder =
    /// `mdtTypeDef`, the table byte of a `TypeDef` token.
    let private typeDefTable : int = 0x02

    /// `mdtMethodDef`, the table byte of a `MethodDef` token.
    let private methodDefTable : int = 0x06

    /// `mdtEvent`, the table byte of an `Event` token.
    let private eventTable : int = 0x14

    /// `mdtParamDef`, the table byte of a `Param` token.
    let private paramTable : int = 0x08

    /// `mdtProperty`, the table byte of a `Property` token.
    let private propertyTable : int = 0x17

    /// The dynamic module's scope, which only a `RuntimeModuleBuilder`'s module has.
    let private dynamicScope (operation : string) (moduleName : string) (state : IlMachineState) : EmitScope =
        match state.TypeSystem._LoadedAssemblies.TryDynamicScope moduleName with
        | Some scope -> scope
        | None ->
            failwith
                $"%s{operation}: %s{moduleName} is not a dynamic assembly, and only a RuntimeModuleBuilder's module reaches this QCall"

    /// The type a method's parent token names, as `RegMeta::DefineMethod` reads it: a nil token
    /// (`mdTokenNil` or `mdTypeDefNil`, which `ModuleBuilder`'s global type passes) is the module's
    /// `<Module>` (`IsGlobalMethodParent`), and any other is a `TypeDef` of the module.
    let private methodParent (operation : string) (token : int) (scope : EmitScope) : TypeDefRid =
        let rid =
            if token = 0 || token = (typeDefTable <<< 24) then
                1
            elif token >>> 24 &&& 0xFF = typeDefTable then
                token &&& 0x00FFFFFF
            else
                failwith
                    $"%s{operation}: the parent 0x%08x{token} is not a TypeDef token, and the managed caller passes only its TypeBuilder's"

        match EmitScope.tryTypeDefRid rid scope with
        | Some typeDef -> typeDef
        | None -> failwith $"%s{operation}: the parent 0x%08x{token} names no TypeDef row of the module's scope"

    /// The type a `TypeDefOrRef` token names in `scope`. `None` for a nil token (RID 0), as
    /// `IsNilToken` reads one.
    let private typeDefOrRef
        (operation : string)
        (what : string)
        (token : int)
        (scope : EmitScope)
        : TypeDefOrRef option
        =
        let rid = token &&& 0x00FFFFFF

        if rid = 0 then
            None
        else

        let target =
            match token >>> 24 &&& 0xFF with
            | 0x01 -> EmitScope.tryTypeRefRid rid scope |> Option.map TypeDefOrRef.TypeRef
            | 0x02 -> EmitScope.tryTypeDefRid rid scope |> Option.map TypeDefOrRef.TypeDef
            | 0x1B -> EmitScope.tryTypeSpecRid rid scope |> Option.map TypeDefOrRef.TypeSpec
            | _ ->
                failwith
                    $"%s{operation}: %s{what} 0x%08x{token} is not a TypeDef, TypeRef or TypeSpec token, which the managed caller's GetTypeTokenInternal alone hands out"

        match target with
        | Some target -> Some target
        | None -> failwith $"%s{operation}: %s{what} 0x%08x{token} names no row of the module's scope"

    /// The types a managed array of `TypeDefOrRef` tokens names, up to the first token whose RID is 0, as
    /// `RegMeta::_SetImplements` and `_SetGenericParamProps` read one; each token is read as
    /// `typeDefOrRef` reads it.
    let private typeTokensUntilNil
        (operation : string)
        (what : string)
        (ctx : NativeCallContext)
        (tokens : ManagedPointerSource)
        (scope : EmitScope)
        : TypeDefOrRef list
        =
        let state = ctx.State

        let int32Type =
            AllConcreteTypes.findExistingNonGenericConcreteType
                state.TypeSystem.ConcreteTypes
                ctx.BaseClassTypes.Int32.Identity
            |> Option.defaultWith (fun () -> failwith $"%s{operation}: System.Int32 is not concretized")

        let rec read (index : int) (acc : TypeDefOrRef list) : TypeDefOrRef list =
            // The managed array holds one token for each of a type's interfaces, or of a parameter's
            // constraints, and a type or parameter with this many has been refused long before.
            if index > 0xFFFF then
                failwith $"%s{operation}: no nil token among the first %d{index} %s{what} tokens"

            let token =
                int32AtPointer
                    operation
                    ctx.BaseClassTypes
                    state
                    (ManagedPointerByteView.addByteOffset state int32Type (index * 4) tokens)

            match typeDefOrRef operation $"%s{what} %d{index}" token scope with
            | None -> List.rev acc
            | Some target -> read (index + 1) (target :: acc)

        read 0 []

    /// The method a `MethodDef` or `MemberRef` token names in `scope`, which is what the managed
    /// callers hand out for a method (`GetMethodMetadataToken`, `GetMemberRefToken`).
    let private methodDefOrRef (operation : string) (what : string) (token : int) (scope : EmitScope) : MethodDefOrRef =
        let rid = token &&& 0x00FFFFFF

        let target =
            match token >>> 24 &&& 0xFF with
            | 0x06 -> EmitScope.tryMethodDefRid rid scope |> Option.map MethodDefOrRef.MethodDef
            | 0x0A -> EmitScope.tryMemberRefRid rid scope |> Option.map MethodDefOrRef.MemberRef
            | _ ->
                failwith
                    $"%s{operation}: %s{what} 0x%08x{token} is not a MethodDef or MemberRef token, which is all the managed callers hand out for a method"

        match target with
        | Some target -> target
        | None -> failwith $"%s{operation}: %s{what} 0x%08x{token} names no row of the module's scope"

    let private defineType (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices", "QCallModule", moduleGenerics)
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt16)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            CorelibType state.TypeSystem.ConcreteTypes ("System.Reflection", "TypeAttributes", attributesGenerics)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) when
            moduleGenerics.IsEmpty && attributesGenerics.IsEmpty
            ->
            let operation = "TypeBuilder_DefineType"

            if instruction.Arguments.Length <> 6 then
                failwith $"%s{operation}: expected six native arguments, got %d{instruction.Arguments.Length}"

            let moduleName =
                NativeCall.qCallModuleToAssemblyFullName
                    operation
                    state
                    (instruction.Arguments.[0] |> EvalStackValue.ofCliType)

            let held = dynamicScope operation moduleName state

            let fullName =
                match NativeCall.managedPointerOfPointerArgument operation "fullname" instruction.Arguments.[1] with
                | ManagedPointerSource.Null ->
                    failwith
                        $"%s{operation}: a null type name; the managed caller has already read the name's first character"
                | namePtr -> NativeCall.readNullTerminatedUtf16 operation ctx.BaseClassTypes state namePtr

            let parent =
                typeDefOrRef operation "the parent" (NativeCall.int32Argument operation instruction.Arguments.[2]) held

            let attributes =
                enum<TypeAttributes> (NativeCall.int32Argument operation instruction.Arguments.[3])

            let enclosing = NativeCall.int32Argument operation instruction.Arguments.[4]

            if enclosing &&& 0x00FFFFFF <> 0 then
                failwith
                    $"TODO: %s{operation}: %s{fullName} is nested in 0x%08x{enclosing}, which CoreCLR's DefineNestedType records in a NestedClass row, and an emit scope has no NestedClass table yet"

            // The managed caller passes its interface tokens with one nil token after them, or no
            // array at all for a type with no interfaces; `_SetImplements` reads up to the first nil.
            let interfaces =
                match
                    NativeCall.managedPointerOfPointerArgument operation "interfaceTokens" instruction.Arguments.[5]
                with
                | ManagedPointerSource.Null -> []
                | tokens -> typeTokensUntilNil operation "interface" ctx tokens held

            match EmitScopeDefinitions.defineTopLevelTypeDef fullName attributes parent interfaces held with
            | TypeDefDefinition.Duplicate _ ->
                // `COMDynamicWrite::DefineType` raises `Argument_DuplicateTypeName` for the
                // emitter's `META_S_DUPLICATE`.
                NativeHandlerResult.raiseExceptionWithMessage
                    ctx.BaseClassTypes.ArgumentException
                    (Some "Duplicate type name within an assembly.")
                    state
            | TypeDefDefinition.Defined (typeDef, extended) ->
                // `AddAvailableClassDontHaveLock` makes the type findable by name; the image read
                // back from the scope holds it, and the type system refuses to load it until it is
                // created.
                let state, _ = state.WithEmitScope ctx.LoggerFactory moduleName extended

                state
                |> IlMachineState.pushToEvalStack
                    (CliType.Numeric (CliNumericType.Int32 ((typeDefTable <<< 24) ||| typeDef.Rid)))
                    ctx.Thread
                |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (QCallModule, ushort*, int, TypeAttributes, int, int*)"

    let private defineMethod (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices", "QCallModule", moduleGenerics)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt16)
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Byte)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            CorelibType state.TypeSystem.ConcreteTypes ("System.Reflection", "MethodAttributes", attributesGenerics) ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) when
            moduleGenerics.IsEmpty && attributesGenerics.IsEmpty
            ->
            let operation = "TypeBuilder_DefineMethod"

            if instruction.Arguments.Length <> 6 then
                failwith $"%s{operation}: expected six native arguments, got %d{instruction.Arguments.Length}"

            let moduleName =
                NativeCall.qCallModuleToAssemblyFullName
                    operation
                    state
                    (instruction.Arguments.[0] |> EvalStackValue.ofCliType)

            let held = dynamicScope operation moduleName state

            let owner =
                methodParent operation (NativeCall.int32Argument operation instruction.Arguments.[1]) held

            let name =
                match NativeCall.managedPointerOfPointerArgument operation "wszName" instruction.Arguments.[2] with
                | ManagedPointerSource.Null ->
                    failwith $"%s{operation}: a null method name; the managed caller refuses a null name"
                | namePtr -> NativeCall.readNullTerminatedUtf16 operation ctx.BaseClassTypes state namePtr

            // The managed caller passes its signature buffer, which may be longer than the signature.
            let signature =
                NativeCall.readCountedBytes
                    operation
                    ctx.BaseClassTypes
                    state
                    (NativeCall.managedPointerOfPointerArgument operation "pSignature" instruction.Arguments.[3])
                    (NativeCall.int32Argument operation instruction.Arguments.[4])
                |> ImmutableArray.CreateRange

            let attributes =
                enum<MethodAttributes> (NativeCall.int32Argument operation instruction.Arguments.[5])

            // `DefinePInvokeMethod` defines the row first and gives it its import afterwards, through
            // `TypeBuilder_SetPInvokeData`; an image holding a P/Invoke row without an import is not
            // one `MethodInfo.read` can read.
            if attributes.HasFlag MethodAttributes.PinvokeImpl then
                failwith
                    $"TODO: %s{operation}: %s{name} is a P/Invoke, whose import TypeBuilder_SetPInvokeData writes in an ImplMap row after this; an emit scope has no ImplMap table yet, and MethodInfo.read refuses a P/Invoke row without one"

            let method, extended =
                EmitScopeDefinitions.defineMethod owner name signature attributes held

            let state, _ = state.WithEmitScope ctx.LoggerFactory moduleName extended

            state
            |> IlMachineState.pushToEvalStack
                (CliType.Numeric (CliNumericType.Int32 ((methodDefTable <<< 24) ||| method.Rid)))
                ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (QCallModule, int, ushort*, byte*, int, MethodAttributes)"

    let private defineField (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices", "QCallModule", moduleGenerics)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt16)
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Byte)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            CorelibType state.TypeSystem.ConcreteTypes ("System.Reflection", "FieldAttributes", attributesGenerics) ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) when
            moduleGenerics.IsEmpty && attributesGenerics.IsEmpty
            ->
            let operation = "TypeBuilder_DefineField"

            if instruction.Arguments.Length <> 6 then
                failwith $"%s{operation}: expected six native arguments, got %d{instruction.Arguments.Length}"

            let moduleName =
                NativeCall.qCallModuleToAssemblyFullName
                    operation
                    state
                    (instruction.Arguments.[0] |> EvalStackValue.ofCliType)

            let held = dynamicScope operation moduleName state

            // `RegMeta::DefineField` reads a nil parent as the global type, as `DefineMethod` does.
            let owner =
                methodParent operation (NativeCall.int32Argument operation instruction.Arguments.[1]) held

            let name =
                match NativeCall.managedPointerOfPointerArgument operation "wszName" instruction.Arguments.[2] with
                | ManagedPointerSource.Null ->
                    failwith $"%s{operation}: a null field name; the managed caller refuses a null name"
                | namePtr -> NativeCall.readNullTerminatedUtf16 operation ctx.BaseClassTypes state namePtr

            // The managed caller passes its signature buffer, which may be longer than the signature.
            let signature =
                NativeCall.readCountedBytes
                    operation
                    ctx.BaseClassTypes
                    state
                    (NativeCall.managedPointerOfPointerArgument operation "pSignature" instruction.Arguments.[3])
                    (NativeCall.int32Argument operation instruction.Arguments.[4])
                |> ImmutableArray.CreateRange

            let attributes =
                enum<FieldAttributes> (NativeCall.int32Argument operation instruction.Arguments.[5])

            // `RuntimeFieldBuilder` clears `FieldAttributes.ReservedMask`, `HasFieldRVA` included, before
            // calling this; a field's RVA arrives later, through `ModuleBuilder_SetFieldRVAContent`.
            if attributes &&& FieldAttributes.ReservedMask <> enum<FieldAttributes> 0 then
                failwith
                    $"%s{operation}: %s{name} has the reserved flags 0x%x{int (attributes &&& FieldAttributes.ReservedMask)}, which the managed caller clears"

            let field, extended =
                EmitScopeDefinitions.defineField owner name signature attributes held

            let state, _ = state.WithEmitScope ctx.LoggerFactory moduleName extended

            state
            |> IlMachineState.pushToEvalStack
                (CliType.Numeric (CliNumericType.Int32 (0x04000000 ||| field.Rid)))
                ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (QCallModule, int, ushort*, byte*, int, FieldAttributes)"

    let private defineProperty (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices", "QCallModule", moduleGenerics)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt16)
            CorelibType state.TypeSystem.ConcreteTypes ("System.Reflection", "PropertyAttributes", attributesGenerics)
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Byte)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) when
            moduleGenerics.IsEmpty && attributesGenerics.IsEmpty
            ->
            let operation = "TypeBuilder_DefineProperty"

            if instruction.Arguments.Length <> 6 then
                failwith $"%s{operation}: expected six native arguments, got %d{instruction.Arguments.Length}"

            let moduleName =
                NativeCall.qCallModuleToAssemblyFullName
                    operation
                    state
                    (instruction.Arguments.[0] |> EvalStackValue.ofCliType)

            let held = dynamicScope operation moduleName state

            // `RegMeta::DefineProperty` takes a TypeDef and nothing else; the managed caller passes its
            // TypeBuilder's, never the global type's nil token.
            let owner =
                let token = NativeCall.int32Argument operation instruction.Arguments.[1]

                if token >>> 24 &&& 0xFF <> typeDefTable then
                    failwith
                        $"%s{operation}: the parent 0x%08x{token} is not a TypeDef token, and the managed caller passes only its TypeBuilder's"

                match EmitScope.tryTypeDefRid (token &&& 0x00FFFFFF) held with
                | Some typeDef -> typeDef
                | None -> failwith $"%s{operation}: the parent 0x%08x{token} names no TypeDef row of the module's scope"

            // The QCall reads the name to its first NUL, and the managed caller refuses an empty or
            // NUL-led name only after this has returned, so an empty name is stored.
            let name =
                match NativeCall.managedPointerOfPointerArgument operation "wszName" instruction.Arguments.[2] with
                | ManagedPointerSource.Null ->
                    failwith $"%s{operation}: a null property name; the managed caller has already read the name"
                | namePtr -> NativeCall.readNullTerminatedUtf16 operation ctx.BaseClassTypes state namePtr

            let attributes = NativeCall.int32Argument operation instruction.Arguments.[3]

            // The managed caller passes its signature buffer, which may be longer than the signature.
            let signature =
                NativeCall.readCountedBytes
                    operation
                    ctx.BaseClassTypes
                    state
                    (NativeCall.managedPointerOfPointerArgument operation "pSignature" instruction.Arguments.[4])
                    (NativeCall.int32Argument operation instruction.Arguments.[5])
                |> ImmutableArray.CreateRange

            let property, extended =
                EmitScopeDefinitions.defineProperty owner name signature attributes held

            let state, _ = state.WithEmitScope ctx.LoggerFactory moduleName extended

            state
            |> IlMachineState.pushToEvalStack
                (CliType.Numeric (CliNumericType.Int32 ((propertyTable <<< 24) ||| property.Rid)))
                ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (QCallModule, int, ushort*, PropertyAttributes, byte*, int)"

    let private defineEvent (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices", "QCallModule", moduleGenerics)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt16)
            CorelibType state.TypeSystem.ConcreteTypes ("System.Reflection", "EventAttributes", attributesGenerics)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) when
            moduleGenerics.IsEmpty && attributesGenerics.IsEmpty
            ->
            let operation = "TypeBuilder_DefineEvent"

            if instruction.Arguments.Length <> 5 then
                failwith $"%s{operation}: expected five native arguments, got %d{instruction.Arguments.Length}"

            let moduleName =
                NativeCall.qCallModuleToAssemblyFullName
                    operation
                    state
                    (instruction.Arguments.[0] |> EvalStackValue.ofCliType)

            let held = dynamicScope operation moduleName state

            // `RegMeta::_DefineEvent` takes a TypeDef and nothing else; the managed caller passes its
            // TypeBuilder's.
            let owner =
                let token = NativeCall.int32Argument operation instruction.Arguments.[1]

                if token >>> 24 &&& 0xFF <> typeDefTable then
                    failwith
                        $"%s{operation}: the parent 0x%08x{token} is not a TypeDef token, and the managed caller passes only its TypeBuilder's"

                match EmitScope.tryTypeDefRid (token &&& 0x00FFFFFF) held with
                | Some typeDef -> typeDef
                | None -> failwith $"%s{operation}: the parent 0x%08x{token} names no TypeDef row of the module's scope"

            // The QCall reads the name to its first NUL. `TypeBuilder.DefineEvent` refuses a null or empty
            // name, and `DefineEventCore` one whose first character is NUL, before the QCall, so neither a
            // null pointer nor an empty name can arrive from the managed caller.
            let name =
                match NativeCall.managedPointerOfPointerArgument operation "wszName" instruction.Arguments.[2] with
                | ManagedPointerSource.Null ->
                    failwith $"%s{operation}: a null event name; the managed caller has already read the name"
                | namePtr -> NativeCall.readNullTerminatedUtf16 operation ctx.BaseClassTypes state namePtr

            if name.Length = 0 then
                failwith
                    $"%s{operation}: an empty event name, which the managed caller refuses before the QCall; PawPrint misread the name"

            let attributes = NativeCall.int32Argument operation instruction.Arguments.[3]

            // The managed caller passes `GetTypeTokenInternal`'s token, a TypeSpec, a TypeDef of the module or
            // a TypeRef, and never a nil one.
            let eventType =
                let token = NativeCall.int32Argument operation instruction.Arguments.[4]

                match typeDefOrRef operation "the event type" token held with
                | Some target -> target
                | None ->
                    failwith
                        $"%s{operation}: the event type is the nil token 0x%08x{token}, but GetTypeTokenInternal hands out no nil token"

            let ev, extended =
                EmitScopeDefinitions.defineEvent owner name eventType attributes held

            let state, _ = state.WithEmitScope ctx.LoggerFactory moduleName extended

            state
            |> IlMachineState.pushToEvalStack
                (CliType.Numeric (CliNumericType.Int32 ((eventTable <<< 24) ||| ev.Rid)))
                ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (QCallModule, int, ushort*, EventAttributes, int)"

    let private defineMethodSemantics (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices", "QCallModule", moduleGenerics)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            CorelibType state.TypeSystem.ConcreteTypes ("System.Reflection",
                                                        "MethodSemanticsAttributes",
                                                        semanticsGenerics)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Void when moduleGenerics.IsEmpty && semanticsGenerics.IsEmpty ->
            let operation = "TypeBuilder_DefineMethodSemantics"

            if instruction.Arguments.Length <> 4 then
                failwith $"%s{operation}: expected four native arguments, got %d{instruction.Arguments.Length}"

            let moduleName =
                NativeCall.qCallModuleToAssemblyFullName
                    operation
                    state
                    (instruction.Arguments.[0] |> EvalStackValue.ofCliType)

            let held = dynamicScope operation moduleName state

            // The managed callers pass their PropertyBuilder's token or their EventBuilder's, each the token
            // its own module handed out.
            let associationToken = NativeCall.int32Argument operation instruction.Arguments.[1]

            let association =
                match associationToken >>> 24 &&& 0xFF with
                | table when table = propertyTable ->
                    match EmitScope.tryPropertyRid (associationToken &&& 0x00FFFFFF) held with
                    | Some property -> HasSemantics.Property property
                    | None ->
                        failwith
                            $"%s{operation}: the association 0x%08x{associationToken} names no Property row of the module's scope"
                | table when table = eventTable ->
                    match EmitScope.tryEventRid (associationToken &&& 0x00FFFFFF) held with
                    | Some ev -> HasSemantics.Event ev
                    | None ->
                        failwith
                            $"%s{operation}: the association 0x%08x{associationToken} names no Event row of the module's scope"
                | _ ->
                    failwith
                        $"%s{operation}: the association 0x%08x{associationToken} is neither a Property nor an Event token, and the managed callers pass only a PropertyBuilder's or an EventBuilder's"

            // `_DefineMethodSemantics` takes the semantics as two bytes.
            let semantics =
                enum<MethodSemanticsAttributes> (
                    NativeCall.int32Argument operation instruction.Arguments.[2] &&& 0xFFFF
                )

            // The managed caller passes `MethodBuilder.MetadataToken`, whatever module the builder is of;
            // CoreCLR stores its RID unread. A token of this module's method is CoreCLR's row, whichever
            // module's builder it came from.
            let method =
                let token = NativeCall.int32Argument operation instruction.Arguments.[3]
                let rid = token &&& 0x00FFFFFF

                if token >>> 24 &&& 0xFF <> methodDefTable then
                    failwith
                        $"TODO: %s{operation}: the accessor 0x%08x{token} of 0x%08x{associationToken} is not a MethodDef token; CoreCLR stores its RID as a MethodDef's, which only a user-derived MethodBuilder can pass"

                if rid = 0 then
                    failwith
                        $"TODO: %s{operation}: the accessor of 0x%08x{associationToken} is the nil token 0x%08x{token}, for which CoreCLR writes no row; only a user-derived MethodBuilder passes one"

                match EmitScope.tryMethodDefRid rid held with
                | Some method -> method
                | None ->
                    failwith
                        $"TODO: %s{operation}: the accessor 0x%08x{token} of 0x%08x{associationToken} names no MethodDef row of %s{moduleName}, which has %d{(EmitScope.methodDefs held).Count}; CoreCLR stores the RID unchecked, and reflection over the association throws ArgumentOutOfRangeException unless a method defined later brings it into range. A MethodBuilder of another module, or a user-derived one, passes such a token"

            let extended =
                EmitScopeDefinitions.defineMethodSemantics association semantics method held

            let state, _ = state.WithEmitScope ctx.LoggerFactory moduleName extended

            NativeHandlerResult.completed state
        | _ -> NativeCall.refuseDeclaration ctx "void (QCallModule, int, MethodSemanticsAttributes, int)"

    let private setMethodImpl (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices", "QCallModule", moduleGenerics)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            CorelibType state.TypeSystem.ConcreteTypes ("System.Reflection", "MethodImplAttributes", attributesGenerics) ],
          MethodReturnType.Void when moduleGenerics.IsEmpty && attributesGenerics.IsEmpty ->
            let operation = "TypeBuilder_SetMethodImpl"

            if instruction.Arguments.Length <> 3 then
                failwith $"%s{operation}: expected three native arguments, got %d{instruction.Arguments.Length}"

            let moduleName =
                NativeCall.qCallModuleToAssemblyFullName
                    operation
                    state
                    (instruction.Arguments.[0] |> EvalStackValue.ofCliType)

            let held = dynamicScope operation moduleName state
            let token = NativeCall.int32Argument operation instruction.Arguments.[1]

            let method =
                if token >>> 24 &&& 0xFF <> methodDefTable then
                    failwith
                        $"%s{operation}: 0x%08x{token} is not a MethodDef token, and the managed caller passes only its MethodBuilder's"

                match EmitScope.tryMethodDefRid (token &&& 0x00FFFFFF) held with
                | Some method -> method
                | None -> failwith $"%s{operation}: 0x%08x{token} names no MethodDef row of the module's scope"

            let attributes =
                enum<MethodImplAttributes> (NativeCall.int32Argument operation instruction.Arguments.[2])

            // A row with no body is one `MethodInfo.read` reads only as abstract, an InternalCall,
            // runtime-provided, or managed IL; real .NET holds any of these until `CreateType`.
            let row = (EmitScope.methodDefs held).[method.Rid - 1]
            let codeType = attributes &&& MethodImplAttributes.CodeTypeMask

            if
                row.Body.IsNone
                && not (row.Flags.HasFlag MethodAttributes.Abstract)
                && not (attributes.HasFlag MethodImplAttributes.InternalCall)
                && codeType <> MethodImplAttributes.Runtime
                && (codeType <> MethodImplAttributes.IL
                    || attributes &&& MethodImplAttributes.ManagedMask <> MethodImplAttributes.Managed)
            then
                failwith
                    $"TODO: %s{operation}: the implementation flags %O{attributes} for MethodDef 0x%08x{token}, which has no body; real .NET holds such a row until CreateType, but MethodInfo.read refuses a bodiless method that is not managed IL"

            let extended = EmitScopeDefinitions.setMethodImplFlags method attributes held
            let state, _ = state.WithEmitScope ctx.LoggerFactory moduleName extended

            NativeHandlerResult.completed state
        | _ -> NativeCall.refuseDeclaration ctx "void (QCallModule, int, MethodImplAttributes)"

    let private setParamInfo (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices", "QCallModule", moduleGenerics)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            CorelibType state.TypeSystem.ConcreteTypes ("System.Reflection", "ParameterAttributes", attributesGenerics)
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt16) ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) when
            moduleGenerics.IsEmpty && attributesGenerics.IsEmpty
            ->
            let operation = "TypeBuilder_SetParamInfo"

            if instruction.Arguments.Length <> 5 then
                failwith $"%s{operation}: expected five native arguments, got %d{instruction.Arguments.Length}"

            let moduleName =
                NativeCall.qCallModuleToAssemblyFullName
                    operation
                    state
                    (instruction.Arguments.[0] |> EvalStackValue.ofCliType)

            let held = dynamicScope operation moduleName state
            let token = NativeCall.int32Argument operation instruction.Arguments.[1]

            // `RuntimeParameterBuilder` passes its `MethodBuilder`'s token, which names a row of the scope.
            let method =
                if token >>> 24 &&& 0xFF <> methodDefTable then
                    failwith
                        $"%s{operation}: 0x%08x{token} is not a MethodDef token, and the managed caller passes only its MethodBuilder's"

                match EmitScope.tryMethodDefRid (token &&& 0x00FFFFFF) held with
                | Some method -> method
                | None -> failwith $"%s{operation}: 0x%08x{token} names no MethodDef row of the module's scope"

            let sequence = NativeCall.int32Argument operation instruction.Arguments.[2]
            let attributes = NativeCall.int32Argument operation instruction.Arguments.[3]

            // The QCall reads the name to its first NUL; a null name leaves the Name column 0, as an empty
            // one does.
            let name =
                match NativeCall.managedPointerOfPointerArgument operation "wszParamName" instruction.Arguments.[4] with
                | ManagedPointerSource.Null -> ""
                | namePtr -> NativeCall.readNullTerminatedUtf16 operation ctx.BaseClassTypes state namePtr

            match EmitScopeDefinitions.defineParam method sequence name attributes held with
            | ParamDefinition.StrandsLaterMethods (slid, last) ->
                failwith
                    $"TODO: %s{operation}: the parameter at sequence %d{sequence} of MethodDef 0x%08x{token} would slide ahead of an earlier one while no ParamPtr exists and MethodDef 0x%08x{(methodDefTable <<< 24) ||| (slid.Rid + 1)} to 0x%08x{(methodDefTable <<< 24) ||| last.Rid} have no parameters. CoreCLR's FixParamSequence starts ParamPtr here and leaves those methods' ParamList as END_OF_TABLE; real .NET returns a token and then misreports or refuses those methods' parameters, which PawPrint does not model (see #2253)"
            | ParamDefinition.Defined (param, extended) ->
                let state, _ = state.WithEmitScope ctx.LoggerFactory moduleName extended

                state
                |> IlMachineState.pushToEvalStack
                    (CliType.Numeric (CliNumericType.Int32 ((paramTable <<< 24) ||| param.Rid)))
                    ctx.Thread
                |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (QCallModule, int, int, ParameterAttributes, ushort*)"

    let private defineMethodImpl (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices", "QCallModule", moduleGenerics)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Void when moduleGenerics.IsEmpty ->
            let operation = "TypeBuilder_DefineMethodImpl"

            if instruction.Arguments.Length <> 4 then
                failwith $"%s{operation}: expected four native arguments, got %d{instruction.Arguments.Length}"

            let moduleName =
                NativeCall.qCallModuleToAssemblyFullName
                    operation
                    state
                    (instruction.Arguments.[0] |> EvalStackValue.ofCliType)

            let held = dynamicScope operation moduleName state
            let typeToken = NativeCall.int32Argument operation instruction.Arguments.[1]

            // The managed caller passes its TypeBuilder's own token; only `ModuleBuilder`'s global
            // type has a nil one, and nothing reaches `DefineMethodOverride` on it.
            let owner =
                if typeToken >>> 24 &&& 0xFF <> typeDefTable || typeToken &&& 0x00FFFFFF = 0 then
                    failwith
                        $"%s{operation}: 0x%08x{typeToken} is not a non-nil TypeDef token, and the managed caller passes only its TypeBuilder's"

                match EmitScope.tryTypeDefRid (typeToken &&& 0x00FFFFFF) held with
                | Some owner -> owner
                | None -> failwith $"%s{operation}: 0x%08x{typeToken} names no TypeDef row of the module's scope"

            let body =
                methodDefOrRef operation "the body" (NativeCall.int32Argument operation instruction.Arguments.[2]) held

            let declaration =
                methodDefOrRef
                    operation
                    "the declaration"
                    (NativeCall.int32Argument operation instruction.Arguments.[3])
                    held

            // `RegMeta::DefineMethodImpl` looks for a duplicate only under `MDDupMethodDef`, which a
            // dynamic module's emitter does not set, so each call is a new row.
            let extended =
                EmitScope.addMethodImpl
                    {
                        Class = owner
                        Body = body
                        Declaration = declaration
                    }
                    held

            let state, _ = state.WithEmitScope ctx.LoggerFactory moduleName extended

            NativeHandlerResult.completed state
        | _ -> NativeCall.refuseDeclaration ctx "void (QCallModule, int, int, int)"

    let private defineMethodSpec (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices", "QCallModule", moduleGenerics)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Byte)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) when
            moduleGenerics.IsEmpty
            ->
            let operation = "TypeBuilder_DefineMethodSpec"

            if instruction.Arguments.Length <> 4 then
                failwith $"%s{operation}: expected four native arguments, got %d{instruction.Arguments.Length}"

            let moduleName =
                NativeCall.qCallModuleToAssemblyFullName
                    operation
                    state
                    (instruction.Arguments.[0] |> EvalStackValue.ofCliType)

            let held = dynamicScope operation moduleName state

            // `RegMeta::DefineMethodSpec` takes a MethodDef or a MemberRef. `GetMethodTokenInternal`
            // passes a MemberRef for a generic method of another module or of a generic type, and the
            // MethodDef of a generic method of this module otherwise.
            let parent =
                methodDefOrRef
                    operation
                    "the parent"
                    (NativeCall.int32Argument operation instruction.Arguments.[1])
                    held

            let instantiation =
                NativeCall.readCountedBytes
                    operation
                    ctx.BaseClassTypes
                    state
                    (NativeCall.managedPointerOfPointerArgument operation "pSignature" instruction.Arguments.[2])
                    (NativeCall.int32Argument operation instruction.Arguments.[3])
                |> ImmutableArray.CreateRange

            if instantiation.IsEmpty then
                failwith
                    $"%s{operation}: an empty instantiation, which the managed caller never passes: it writes at least the calling convention and a count"

            let methodSpec, extended =
                EmitScopeReferences.defineMethodSpec parent instantiation held

            let state =
                // Found rather than added, so there is nothing to re-read.
                if obj.ReferenceEquals (extended, held) then
                    state
                else
                    state.WithEmitScope ctx.LoggerFactory moduleName extended |> fst

            state
            |> IlMachineState.pushToEvalStack
                (CliType.Numeric (CliNumericType.Int32 (0x2B000000 ||| methodSpec.Rid)))
                ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (QCallModule, int, byte*, int)"

    let private defineCustomAttribute (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices", "QCallModule", moduleGenerics)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Byte)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Void when moduleGenerics.IsEmpty ->
            let operation = "TypeBuilder_DefineCustomAttribute"

            if instruction.Arguments.Length <> 5 then
                failwith $"%s{operation}: expected five native arguments, got %d{instruction.Arguments.Length}"

            let moduleName =
                NativeCall.qCallModuleToAssemblyFullName
                    operation
                    state
                    (instruction.Arguments.[0] |> EvalStackValue.ofCliType)

            let held = dynamicScope operation moduleName state
            let ownerToken = NativeCall.int32Argument operation instruction.Arguments.[1]

            // Each builder's `SetCustomAttributeCore` passes its own token: a row of one of the nine tables a builder
            // hands out, or the assembly's or the module's.
            let owner =
                match HasCustomAttribute.tryOfToken ownerToken held with
                | Some owner -> owner
                | None ->
                    failwith
                        $"%s{operation}: the owner 0x%08x{ownerToken} names no row of the module's scope that an attribute can own, and the managed callers pass only a builder's own token"

            let constructor =
                methodDefOrRef
                    operation
                    "the constructor"
                    (NativeCall.int32Argument operation instruction.Arguments.[2])
                    held

            let length = NativeCall.int32Argument operation instruction.Arguments.[4]

            if length < 0 then
                failwith $"%s{operation}: a blob of length %d{length}, and the managed caller passes a span's length"

            // The managed caller passes a span's reference and length; with length 0 the reference is not read,
            // whatever it is.
            let value =
                if length = 0 then
                    ImmutableArray.Empty
                else
                    match NativeCall.managedPointerOfPointerArgument operation "pBlob" instruction.Arguments.[3] with
                    | ManagedPointerSource.Null ->
                        failwith
                            $"%s{operation}: a null blob of length %d{length}, and the managed caller passes a span's reference"
                    | pointer ->
                        NativeCall.readCountedBytes operation ctx.BaseClassTypes state pointer length
                        |> ImmutableArray.CreateRange

            match EmitScope.typeOfCustomAttributeOwner owner held with
            | Some typeDef when state.TypeSystem._LoadedAssemblies.IsCreatedType moduleName typeDef ->
                failwith
                    $"TODO: %s{operation}: the owner 0x%08x{ownerToken} belongs to TypeDef 0x%08x{(typeDefTable <<< 24) ||| typeDef.Rid}, which is created; real .NET writes the row and shows it through reflection at once, and PawPrint does not admit a row of a created type"
            | Some _
            | None -> ()

            match EmitScopeDefinitions.defineCustomAttribute owner constructor value held with
            | CustomAttributeDefinition.NotStoredAsGiven kind ->
                let (ns, name), instead =
                    match kind with
                    | CustomAttributeEmitKind.Known known ->
                        KnownCustomAttribute.name known,
                        "is a pseudo-attribute (KnownCaList) whose effect PawPrint does not model, which CoreCLR's _HandleKnownCustomAttribute checks against its targets, parses by its own grammar and turns into flags or rows of other tables, keeping a row only for the six it validates and keeps"
                    | CustomAttributeEmitKind.SuppressUnmanagedCodeSecurity ->
                        ("System.Security", "SuppressUnmanagedCodeSecurityAttribute"),
                        "sets the owner's HasSecurity flag, as well as storing the row"
                    | CustomAttributeEmitKind.DynamicSecurityMethod ->
                        ("System.Security", "DynamicSecurityMethodAttribute"),
                        "sets the method's RequireSecObject flag, and stores no row"
                    | CustomAttributeEmitKind.Ordinary ->
                        failwith
                            $"BUG: %s{operation}: defineCustomAttribute did not store an attribute it classifies as ordinary"

                failwith
                    $"TODO: %s{operation}: %s{ns}.%s{name} on 0x%08x{ownerToken} %s{instead}; PawPrint does not model that"
            | CustomAttributeDefinition.Refused _ ->
                // `TypeBuilder_DefineCustomAttribute` throws `IDS_EE_INVALID_CA` for every failed HRESULT, with no
                // parameter name.
                state
                |> NativeHandlerResult.raiseExceptionWithMessage
                    ctx.BaseClassTypes.ArgumentException
                    (Some "Invalid custom attribute provided.")
            | CustomAttributeDefinition.FlagSet extended ->
                let state, _ = state.WithEmitScope ctx.LoggerFactory moduleName extended
                NativeHandlerResult.completed state
            | CustomAttributeDefinition.Defined (rid, extended) ->
                let state, assembly = state.WithEmitScope ctx.LoggerFactory moduleName extended

                match owner with
                | HasCustomAttribute.Assembly ->
                    // `UpdateRuntimeStateForAssemblyCustomAttribute` acts on an attribute of the assembly as it is
                    // written; each check reads the row as the reader that would later decide from it does.
                    let isNewRow (attribute : WoofWare.PawPrint.CustomAttribute) : bool =
                        System.Reflection.Metadata.Ecma335.MetadataTokens.GetRowNumber (
                            System.Reflection.Metadata.CustomAttributeHandle.op_Implicit attribute.Handle
                            : System.Reflection.Metadata.EntityHandle
                        ) = rid.Rid

                    if
                        NamedAttribute.ofAssembly "System.Diagnostics.DebuggableAttribute" assembly
                        |> List.exists isNewRow
                    then
                        failwith
                            $"TODO: %s{operation}: DebuggableAttribute on the assembly %s{moduleName}: CoreCLR folds each one into the assembly's debugger bits as it is written, the last deciding, whatever its blob, where PawPrint decides from the first and refuses a malformed blob; PawPrint does not model that"

                    match assembly.Friends with
                    | Error error ->
                        failwith
                            $"TODO: %s{operation}: the assembly %s{moduleName} now holds a friend attribute that PawPrint's friend scan rejects (%s{error}); real .NET writes the row and then throws out of the QCall, and throws again at every later friend attribute of the assembly, which PawPrint does not model"
                    | Ok _ -> ()
                | _ -> ()

                NativeHandlerResult.completed state
        | _ -> NativeCall.refuseDeclaration ctx "void (QCallModule, int, int, byte*, int)"

    let private setConstantValue (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices", "QCallModule", moduleGenerics)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer (ConcreteVoid state.TypeSystem.ConcreteTypes) ],
          MethodReturnType.Void when moduleGenerics.IsEmpty ->
            let operation = "TypeBuilder_SetConstantValue"

            if instruction.Arguments.Length <> 4 then
                failwith $"%s{operation}: expected four native arguments, got %d{instruction.Arguments.Length}"

            let moduleName =
                NativeCall.qCallModuleToAssemblyFullName
                    operation
                    state
                    (instruction.Arguments.[0] |> EvalStackValue.ofCliType)

            let held = dynamicScope operation moduleName state
            let token = NativeCall.int32Argument operation instruction.Arguments.[1]

            // `ParameterBuilder`, `FieldBuilder` and `PropertyBuilder` each pass their own token.
            let owner =
                match HasConstant.tryOfToken token held with
                | Some owner -> owner
                | None ->
                    failwith
                        $"%s{operation}: the owner 0x%08x{token} names no Field, Param or Property row of the module's scope, and the managed callers pass only a builder's own token"

            let elementType = NativeCall.int32Argument operation instruction.Arguments.[2]

            let pointer =
                NativeCall.managedPointerOfPointerArgument operation "pValue" instruction.Arguments.[3]

            // `RuntimeTypeBuilder.SetConstantValue` passes one of fourteen element types: `CLASS` with a null pointer for
            // null; `STRING` with a fixed string's characters, which the QCall reads to their first NUL (its length
            // argument is -1); and each of the twelve primitives with the boxed value's bytes. Nothing else reaches here.
            let value =
                match elementType, pointer with
                | 0x12, ManagedPointerSource.Null -> ConstantValue.NullReference
                | 0x12, _ ->
                    failwith
                        $"%s{operation}: ELEMENT_TYPE_CLASS for 0x%08x{token} with a pointer that is not null, which the managed caller passes only for a null value"
                | 0x0E, ManagedPointerSource.Null ->
                    failwith
                        $"%s{operation}: ELEMENT_TYPE_STRING for 0x%08x{token} with a null pointer, but the managed caller passes a fixed string's characters"
                | 0x0E, characters ->
                    ConstantValue.String (
                        NativeCall.readNullTerminatedUtf16 operation ctx.BaseClassTypes state characters
                    )
                | code, valuePointer ->
                    let width =
                        if code < 0 || code > 0xFF then
                            None
                        else
                            ConstantValue.fixedWidthSize (
                                LanguagePrimitives.EnumOfValue<byte, System.Reflection.Metadata.ConstantTypeCode> (
                                    byte code
                                )
                            )

                    match width, valuePointer with
                    | None, _ ->
                        failwith
                            $"%s{operation}: the element type 0x%x{code} for 0x%08x{token} is none of the fourteen the managed caller passes"
                    | Some _, ManagedPointerSource.Null ->
                        failwith
                            $"%s{operation}: the element type 0x%x{code} for 0x%08x{token} with a null pointer, but the managed caller passes the boxed value's bytes"
                    | Some size, bytes ->
                        ConstantValue.ofFixedWidth
                            (LanguagePrimitives.EnumOfValue<byte, System.Reflection.Metadata.ConstantTypeCode> (
                                byte code
                            ))
                            (NativeCall.readCountedBytes operation ctx.BaseClassTypes state bytes size
                             |> ImmutableArray.CreateRange)

            let typeDef = EmitScope.typeOfConstantOwner owner held

            if state.TypeSystem._LoadedAssemblies.IsCreatedType moduleName typeDef then
                failwith
                    $"TODO: %s{operation}: the owner 0x%08x{token} belongs to TypeDef 0x%08x{(typeDefTable <<< 24) ||| typeDef.Rid}, which is created; real .NET writes the row and the flag, and what reflection then shows depends on what it has already read and cached, which PawPrint does not model"

            match EmitScopeDefinitions.defineConstant owner value held with
            | ConstantDefinition.DetachesAccessors ->
                failwith
                    $"TODO: %s{operation}: the property 0x%08x{token} has a Getter or Setter accessor, which CoreCLR's _SetPropertyProps detaches from it, leaving each such MethodSemantics row with a nil association, before it writes the constant; PawPrint does not model the detached rows"
            | ConstantDefinition.Defined extended ->
                let state, _ = state.WithEmitScope ctx.LoggerFactory moduleName extended
                NativeHandlerResult.completed state
        | _ -> NativeCall.refuseDeclaration ctx "void (QCallModule, int, int, void*)"

    let private setParentType (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices", "QCallModule", moduleGenerics)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Void when moduleGenerics.IsEmpty ->
            let operation = "TypeBuilder_SetParentType"

            if instruction.Arguments.Length <> 3 then
                failwith $"%s{operation}: expected three native arguments, got %d{instruction.Arguments.Length}"

            let moduleName =
                NativeCall.qCallModuleToAssemblyFullName
                    operation
                    state
                    (instruction.Arguments.[0] |> EvalStackValue.ofCliType)

            let held = dynamicScope operation moduleName state
            let typeToken = NativeCall.int32Argument operation instruction.Arguments.[1]

            // `CreateTypeNoLock` calls this only when both tokens are non-nil, so never for the global
            // type or an interface.
            let owner =
                if typeToken >>> 24 &&& 0xFF <> typeDefTable || typeToken &&& 0x00FFFFFF = 0 then
                    failwith
                        $"%s{operation}: 0x%08x{typeToken} is not a non-nil TypeDef token, and the managed caller passes only its TypeBuilder's"

                match EmitScope.tryTypeDefRid (typeToken &&& 0x00FFFFFF) held with
                | Some owner -> owner
                | None -> failwith $"%s{operation}: 0x%08x{typeToken} names no TypeDef row of the module's scope"

            let parentToken = NativeCall.int32Argument operation instruction.Arguments.[2]

            let parent =
                match typeDefOrRef operation "the parent" parentToken held with
                | Some parent -> parent
                | None ->
                    failwith
                        $"%s{operation}: the parent 0x%08x{parentToken} is nil, and the managed caller passes only a non-nil one"

            // `RegMeta::SetTypeParent` overwrites the column and checks nothing else; the extension
            // check refuses it for a created type, which the managed caller's `ThrowIfCreated` and
            // `IsCreated` keep from reaching here.
            let extended = EmitScope.setTypeDefExtends owner parent held
            let state, _ = state.WithEmitScope ctx.LoggerFactory moduleName extended

            NativeHandlerResult.completed state
        | _ -> NativeCall.refuseDeclaration ctx "void (QCallModule, int, int)"

    let private setMethodIL (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices", "QCallModule", moduleGenerics)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Byte)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Byte)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer (CorelibType state.TypeSystem.ConcreteTypes ("System.Reflection.Emit",
                                                                         "ExceptionHandler",
                                                                         handlerGenerics))
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Void when moduleGenerics.IsEmpty && handlerGenerics.IsEmpty ->
            let operation = "TypeBuilder_SetMethodIL"

            if instruction.Arguments.Length <> 12 then
                failwith $"%s{operation}: expected twelve native arguments, got %d{instruction.Arguments.Length}"

            let moduleName =
                NativeCall.qCallModuleToAssemblyFullName
                    operation
                    state
                    (instruction.Arguments.[0] |> EvalStackValue.ofCliType)

            let held = dynamicScope operation moduleName state
            let methodToken = NativeCall.int32Argument operation instruction.Arguments.[1]

            let method =
                if methodToken >>> 24 &&& 0xFF <> methodDefTable then
                    failwith
                        $"%s{operation}: 0x%08x{methodToken} is not a MethodDef token, and the managed caller passes only its MethodBuilder's"

                match EmitScope.tryMethodDefRid (methodToken &&& 0x00FFFFFF) held with
                | Some method -> method
                | None -> failwith $"%s{operation}: 0x%08x{methodToken} names no MethodDef row of the module's scope"

            // `Interop.BOOL`: any nonzero value is true.
            let initLocals = NativeCall.int32Argument operation instruction.Arguments.[2] <> 0

            let readBytes (what : string) (pointerIndex : int) (lengthIndex : int) : byte array =
                let length = NativeCall.int32Argument operation instruction.Arguments.[lengthIndex]

                let pointer =
                    NativeCall.managedPointerOfPointerArgument operation what instruction.Arguments.[pointerIndex]

                NativeCall.readCountedBytes $"%s{operation}: %s{what}" ctx.BaseClassTypes state pointer length

            let code = readBytes "body" 3 4
            let localSignature = readBytes "localSig" 5 6

            // The native parameter is a `UINT16`, so only the low 16 bits of the managed `int` arrive.
            let maxStack =
                uint16 (NativeCall.int32Argument operation instruction.Arguments.[7] &&& 0xFFFF)

            // `ExceptionHandler`, which mirrors the native `ExceptionInstance`: seven `int`s, the class
            // token, try start and end, filter offset, handler start and end, and kind.
            let clauses =
                let count = NativeCall.int32Argument operation instruction.Arguments.[9]

                if count < 0 then
                    failwith $"%s{operation}: a negative count %d{count} of exception handlers"

                let pointer =
                    NativeCall.managedPointerOfPointerArgument operation "exceptions" instruction.Arguments.[8]

                let raw =
                    NativeCall.readCountedBytes
                        $"%s{operation}: exceptions"
                        ctx.BaseClassTypes
                        state
                        pointer
                        (28 * count)

                [
                    for i in 0 .. count - 1 do
                        let field (index : int) =
                            System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian (
                                System.ReadOnlySpan<byte> (raw, 28 * i + 4 * index, 4)
                            )

                        let classToken = field 0
                        let tryStart = field 1
                        let tryEnd = field 2
                        let filterOffset = field 3
                        let handlerStart = field 4
                        let handlerEnd = field 5

                        let handler =
                            match field 6 with
                            | 0 -> ExceptionClauseHandler.Catch classToken
                            | 1 -> ExceptionClauseHandler.Filter filterOffset
                            | 2 -> ExceptionClauseHandler.Finally
                            | 4 -> ExceptionClauseHandler.Fault classToken
                            | kind ->
                                failwith
                                    $"%s{operation}: exception handler %d{i} of 0x%08x{methodToken} has kind %d{kind}, which is not one of the ExceptionHandlingClauseOptions the managed caller passes"

                        yield
                            {
                                Handler = handler
                                TryOffset = tryStart
                                TryLength = tryEnd - tryStart
                                HandlerOffset = handlerStart
                                HandlerLength = handlerEnd - handlerStart
                            }
                ]

            // The token fixups are relocations for an image saved to disk: they move no byte of a
            // dynamic module's body in memory, so nothing here reads them.

            // An empty local signature is the two bytes 0 0, which `CreateType` never passes: it passes
            // `IMAGE_CEE_CS_CALLCONV_LOCAL_SIG` and a count even for no locals, and the emitter gives
            // that a `StandAloneSig` row like any other.
            let localSignatureRow, held =
                if localSignature = [| 0uy ; 0uy |] then
                    None, held
                else
                    let rid, held =
                        EmitScopeReferences.defineStandAloneSig (ImmutableArray.Create<byte> localSignature) held

                    Some rid, held

            let body =
                EmitScopeDefinitions.methodBody
                    initLocals
                    maxStack
                    (ImmutableArray.Create<byte> code)
                    localSignatureRow
                    clauses

            // CoreCLR sets the method's RVA only for code that is not empty, so an abstract method,
            // whose code is, keeps no body; its local signature's row is added all the same.
            let extended =
                if code.Length = 0 then
                    held
                else
                    EmitScope.setMethodBody method body held

            let state, _ = state.WithEmitScope ctx.LoggerFactory moduleName extended

            NativeHandlerResult.completed state
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "void (QCallModule, int, int, byte*, int, byte*, int, int, ExceptionHandler*, int, int*, int)"

    let private addInterfaceImpl (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices", "QCallModule", moduleGenerics)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Void when moduleGenerics.IsEmpty ->
            let operation = "TypeBuilder_AddInterfaceImpl"

            if instruction.Arguments.Length <> 3 then
                failwith $"%s{operation}: expected three native arguments, got %d{instruction.Arguments.Length}"

            let moduleName =
                NativeCall.qCallModuleToAssemblyFullName
                    operation
                    state
                    (instruction.Arguments.[0] |> EvalStackValue.ofCliType)

            let held = dynamicScope operation moduleName state
            let typeToken = NativeCall.int32Argument operation instruction.Arguments.[1]

            let cls =
                if typeToken >>> 24 &&& 0xFF <> typeDefTable || typeToken &&& 0x00FFFFFF = 0 then
                    failwith
                        $"%s{operation}: 0x%08x{typeToken} is not a non-nil TypeDef token, and the managed caller passes only its TypeBuilder's"

                match EmitScope.tryTypeDefRid (typeToken &&& 0x00FFFFFF) held with
                | Some cls -> cls
                | None -> failwith $"%s{operation}: 0x%08x{typeToken} names no TypeDef row of the module's scope"

            let interfaceToken = NativeCall.int32Argument operation instruction.Arguments.[2]

            let target =
                match typeDefOrRef operation "the interface" interfaceToken held with
                | Some target -> target
                | None ->
                    failwith
                        $"%s{operation}: the interface 0x%08x{interfaceToken} is nil, and the managed caller passes a type's token"

            let extended = EmitScopeDefinitions.addInterfaceImpl cls target held
            let state, _ = state.WithEmitScope ctx.LoggerFactory moduleName extended

            NativeHandlerResult.completed state
        | _ -> NativeCall.refuseDeclaration ctx "void (QCallModule, int, int)"

    let private defineGenericParam (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices", "QCallModule", moduleGenerics)
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt16)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            CorelibType state.TypeSystem.ConcreteTypes ("System.Reflection",
                                                        "GenericParameterAttributes",
                                                        attributesGenerics)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) when
            moduleGenerics.IsEmpty && attributesGenerics.IsEmpty
            ->
            let operation = "TypeBuilder_DefineGenericParam"

            if instruction.Arguments.Length <> 6 then
                failwith $"%s{operation}: expected six native arguments, got %d{instruction.Arguments.Length}"

            let moduleName =
                NativeCall.qCallModuleToAssemblyFullName
                    operation
                    state
                    (instruction.Arguments.[0] |> EvalStackValue.ofCliType)

            let held = dynamicScope operation moduleName state

            let name =
                match NativeCall.managedPointerOfPointerArgument operation "name" instruction.Arguments.[1] with
                | ManagedPointerSource.Null ->
                    failwith
                        $"%s{operation}: a null parameter name; the managed caller's DefineGenericParameters refuses one"
                | namePtr -> NativeCall.readNullTerminatedUtf16 operation ctx.BaseClassTypes state namePtr

            let ownerToken = NativeCall.int32Argument operation instruction.Arguments.[2]

            // `RuntimeTypeBuilder.CreateTypeNoLock` passes the declaring type's TypeDef token for a type's
            // parameter, and the declaring method's MethodDef token for a method's, which
            // `RuntimeMethodBuilder.GetTokenNoLock` has just defined.
            let owner =
                match ownerToken >>> 24 &&& 0xFF with
                | 0x02 ->
                    match EmitScope.tryTypeDefRid (ownerToken &&& 0x00FFFFFF) held with
                    | Some typeDef -> TypeOrMethodDef.TypeDef typeDef
                    | None ->
                        failwith
                            $"%s{operation}: the owner 0x%08x{ownerToken} names no TypeDef row of the module's scope"
                | 0x06 ->
                    match EmitScope.tryMethodDefRid (ownerToken &&& 0x00FFFFFF) held with
                    | Some method -> TypeOrMethodDef.MethodDef method
                    | None ->
                        failwith
                            $"%s{operation}: the owner 0x%08x{ownerToken} names no MethodDef row of the module's scope"
                | _ ->
                    failwith
                        $"%s{operation}: the owner 0x%08x{ownerToken} is neither a TypeDef nor a MethodDef token, and the managed caller passes only its builder's"

            let attributes = NativeCall.int32Argument operation instruction.Arguments.[3]
            let position = NativeCall.int32Argument operation instruction.Arguments.[4]

            if position < 0 || position > 0xFFFF then
                failwith
                    $"%s{operation}: position %d{position} of %s{name} does not fit the GenericParam table's two-byte Number column, and the managed caller passes an index into its parameters"

            // The managed caller passes the constraints' tokens, the interfaces' then the base type's,
            // ended by a nil token, and the nil token alone for a parameter without constraints.
            let constraints =
                match
                    NativeCall.managedPointerOfPointerArgument operation "pConstraintTokens" instruction.Arguments.[5]
                with
                | ManagedPointerSource.Null ->
                    failwith
                        $"TODO: %s{operation}: %s{name} has a null constraint array, which RegMeta::_SetGenericParamProps reads as leaving the constraints as they are; the managed caller passes a nil-terminated array, and PawPrint does not model a null one"
                | tokens -> typeTokensUntilNil operation "constraint" ctx tokens held

            let rid, extended =
                EmitScopeDefinitions.defineGenericParam owner (uint16 position) attributes name constraints held

            let state, _ = state.WithEmitScope ctx.LoggerFactory moduleName extended

            state
            |> IlMachineState.pushToEvalStack
                (CliType.Numeric (CliNumericType.Int32 (0x2A000000 ||| rid.Rid)))
                ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "int (QCallModule, ushort*, int, GenericParameterAttributes, int, int*)"

    let private termCreateClass (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices", "QCallModule", moduleGenerics)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices",
                                                        "ObjectHandleOnStack",
                                                        handleGenerics) ],
          MethodReturnType.Void when moduleGenerics.IsEmpty && handleGenerics.IsEmpty ->
            let operation = "TypeBuilder_TermCreateClass"

            if instruction.Arguments.Length <> 3 then
                failwith $"%s{operation}: expected three native arguments, got %d{instruction.Arguments.Length}"

            let moduleName =
                NativeCall.qCallModuleToAssemblyFullName
                    operation
                    state
                    (instruction.Arguments.[0] |> EvalStackValue.ofCliType)

            let held = dynamicScope operation moduleName state
            let typeToken = NativeCall.int32Argument operation instruction.Arguments.[1]

            let retType =
                NativeCall.objectHandleOnStackTarget operation state "retType" instruction.Arguments.[2]

            if typeToken &&& 0x00FFFFFF = 0 then
                failwith
                    $"TODO: %s{operation}: the nil token 0x%08x{typeToken} is the global type of %s{moduleName}, which ModuleBuilder.CreateGlobalFunctions creates; creating <Module> is not implemented"

            let created =
                if typeToken >>> 24 &&& 0xFF <> typeDefTable then
                    failwith
                        $"%s{operation}: 0x%08x{typeToken} is not a TypeDef token, and the managed caller passes only its TypeBuilder's"

                match EmitScope.tryTypeDefRid (typeToken &&& 0x00FFFFFF) held with
                | Some created -> created
                | None -> failwith $"%s{operation}: 0x%08x{typeToken} names no TypeDef row of the module's scope"

            // `ReflectionModule::AddClass` marks the type created before the class loader loads it,
            // and PawPrint's loader refuses a type of a dynamic module that is not created. The
            // managed caller returns early for a created type, so a second creation is a fault here.
            let state = state.WithCreatedType moduleName created

            let assembly =
                state.LoadedAssembly moduleName
                |> Option.defaultWith (fun () -> failwith $"%s{operation}: %s{moduleName} is not loaded")

            let typeInfo =
                assembly.TypeDefs.[System.Reflection.Metadata.Ecma335.MetadataTokens.TypeDefinitionHandle created.Rid]

            // CoreCLR's class loader checks the variance of each parameter of the type and of its methods
            // when it loads the type, which PawPrint's loader does not.
            match EmitScopeDefinitions.unmodelledVariance created held with
            | Some (UnmodelledVariance.BothVarianceBits parameter) ->
                failwith
                    $"TODO: %s{operation}: GenericParam 0x%08x{0x2A000000 ||| parameter.Rid} of %s{typeInfo.Namespace}.%s{typeInfo.Name} of %s{moduleName} has both variance bits set; PawPrint does not model what CoreCLR's class loader does with it"
            | Some (UnmodelledVariance.VariantOfNonInterface parameter) ->
                failwith
                    $"TODO: %s{operation}: GenericParam 0x%08x{0x2A000000 ||| parameter.Rid} of %s{typeInfo.Namespace}.%s{typeInfo.Name} of %s{moduleName} is covariant or contravariant, and the type is not an interface; CoreCLR throws TypeLoadException from CreateType for a class and loads a delegate, and PawPrint models neither"
            | Some (UnmodelledVariance.VariantOfMethod (parameter, method)) ->
                failwith
                    $"TODO: %s{operation}: GenericParam 0x%08x{0x2A000000 ||| parameter.Rid} is a covariant or contravariant parameter of the method 0x%08x{0x06000000 ||| method.Rid} of %s{typeInfo.Namespace}.%s{typeInfo.Name} of %s{moduleName}; CoreCLR throws TypeLoadException from CreateType for it, and PawPrint does not model that"
            | None -> ()

            let isGeneric =
                EmitScope.genericParams held
                |> Seq.exists (fun row -> row.Owner = TypeOrMethodDef.TypeDef created)

            // CoreCLR's `LoadTypeHandleForTypeKey` loads the type fully here, raising
            // `TypeLoadException` for a type it rejects. PawPrint, as for any type, builds the type's
            // layout when it is first needed, and refuses there what CoreCLR would reject; a guest
            // that catches `TypeLoadException` from `CreateType` is not modelled.
            let state, target =
                if isGeneric then
                    // CoreCLR hands back the typical type: the generic type definition.
                    state, RuntimeTypeHandleTarget.OpenGenericTypeDefinition typeInfo.Identity
                else
                    let stk =
                        LoadedTypeInfo.signatureTypeKind ctx.BaseClassTypes state.TypeSystem._LoadedAssemblies typeInfo

                    let state, handle =
                        IlMachineState.concretizeType
                            ctx.LoggerFactory
                            ctx.BaseClassTypes
                            state
                            moduleName
                            ImmutableArray.Empty
                            ImmutableArray.Empty
                            (TypeDefn.FromDefinition (typeInfo.Identity, stk))

                    state, RuntimeTypeHandleTarget.Closed handle

            let runtimeType, state =
                IlMachineState.getOrAllocateType ctx.LoggerFactory ctx.BaseClassTypes target state

            let state =
                IlMachineState.writeManagedByrefWithBase
                    ctx.BaseClassTypes
                    state
                    (ManagedPointerSource.requireAddressed retType)
                    (CliType.ObjectRef (Some runtimeType))

            NativeHandlerResult.completed state
        | _ -> NativeCall.refuseDeclaration ctx "void (QCallModule, int, ObjectHandleOnStack)"

    /// The QCalls NativeRuntimeTypeBuilder implements, keyed by entry point.
    let handlers : (NativeIdentity * KeyedNativeHandler) list =
        [
            NativeIdentity.CoreLib (TabulatedNative.QCall "TypeBuilder_DefineType"), defineType
            NativeIdentity.CoreLib (TabulatedNative.QCall "TypeBuilder_DefineMethod"), defineMethod
            NativeIdentity.CoreLib (TabulatedNative.QCall "TypeBuilder_DefineField"), defineField
            NativeIdentity.CoreLib (TabulatedNative.QCall "TypeBuilder_DefineProperty"), defineProperty
            NativeIdentity.CoreLib (TabulatedNative.QCall "TypeBuilder_DefineEvent"), defineEvent
            NativeIdentity.CoreLib (TabulatedNative.QCall "TypeBuilder_DefineMethodSemantics"), defineMethodSemantics
            NativeIdentity.CoreLib (TabulatedNative.QCall "TypeBuilder_SetMethodImpl"), setMethodImpl
            NativeIdentity.CoreLib (TabulatedNative.QCall "TypeBuilder_SetParamInfo"), setParamInfo
            NativeIdentity.CoreLib (TabulatedNative.QCall "TypeBuilder_DefineMethodImpl"), defineMethodImpl
            NativeIdentity.CoreLib (TabulatedNative.QCall "TypeBuilder_DefineMethodSpec"), defineMethodSpec
            NativeIdentity.CoreLib (TabulatedNative.QCall "TypeBuilder_DefineCustomAttribute"), defineCustomAttribute
            NativeIdentity.CoreLib (TabulatedNative.QCall "TypeBuilder_SetConstantValue"), setConstantValue
            NativeIdentity.CoreLib (TabulatedNative.QCall "TypeBuilder_SetParentType"), setParentType
            NativeIdentity.CoreLib (TabulatedNative.QCall "TypeBuilder_SetMethodIL"), setMethodIL
            NativeIdentity.CoreLib (TabulatedNative.QCall "TypeBuilder_AddInterfaceImpl"), addInterfaceImpl
            NativeIdentity.CoreLib (TabulatedNative.QCall "TypeBuilder_DefineGenericParam"), defineGenericParam
            NativeIdentity.CoreLib (TabulatedNative.QCall "TypeBuilder_TermCreateClass"), termCreateClass
        ]
