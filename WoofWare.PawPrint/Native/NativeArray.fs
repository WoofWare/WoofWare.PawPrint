namespace WoofWare.PawPrint

open System.Collections.Immutable

[<RequireQualifiedAccess>]
module NativeArray =
    let private int32OfCliType (operation : string) (argName : string) (arg : CliType) : int =
        match CliType.unwrapPrimitiveLikeDeep arg with
        | CliType.Numeric (CliNumericType.Int32 i) -> i
        | other -> failwith $"%s{operation}: expected %s{argName} as Int32, got %O{other}"

    let private requiredInt32ConcreteType
        (operation : string)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (state : IlMachineState)
        : ConcreteTypeHandle
        =
        AllConcreteTypes.findExistingNonGenericConcreteType state.TypeSystem.ConcreteTypes baseClassTypes.Int32.Identity
        |> Option.defaultWith (fun () -> failwith $"%s{operation}: System.Int32 is not concretized")

    /// Read `buffer[index]` of an `int*` argument. The native side indexes the pointer in
    /// bytes at the Int32 stride whatever the buffer's provenance, so this does the same:
    /// CoreLib hands over a `stackalloc int[]`, an `int[]` pinned by `fixed`, or the address
    /// of a single `int` local, and only the last of those is limited to index 0.
    let private readInt32Element
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (operation : string)
        (state : IlMachineState)
        (int32ConcreteType : ConcreteTypeHandle)
        (argName : string)
        (buffer : ManagedPointerSource)
        (index : int)
        : int
        =
        match buffer with
        | ManagedPointerSource.Null -> failwith $"%s{operation}: expected non-null %s{argName} pointer"
        | ManagedPointerSource.NativeIntPlaceholder bits ->
            failwith
                $"%s{operation}: cannot read %s{argName} through fake non-null byref @ 0x%x{bits}; the placeholder must never be dereferenced"
        | ManagedPointerSource.Byref _ ->
            let ptr =
                ManagedPointerByteView.addByteOffset state int32ConcreteType (index * sizeof<int32>) buffer

            IlMachineState.readManagedByref baseClassTypes state (ManagedPointerSource.requireAddressed ptr)
            |> int32OfCliType operation $"%s{argName}[%d{index}]"

    /// CoreCLR's `CheckElementType` (classlibnative/bcltype/arraynative.cpp): the element
    /// types no array can be made of, each carrying the message the `NotSupportedException`
    /// CoreCLR throws renders from its resource string. `None` means the element is allowed.
    ///
    /// Pointers and function pointers are `TypeDesc`s this screen deliberately lets through:
    /// only a byref or a generic variable is refused there, and `int*[,]` is a legal array
    /// type (measured on real .NET). `forbiddenOpenElementTypeMessage` is the same screen for an
    /// element type that is not closed.
    let private forbiddenElementTypeMessage
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (state : IlMachineState)
        (element : ConcreteTypeHandle)
        : string option
        =
        match element with
        | ConcreteTypeHandle.Byref _ -> Some "Type is not supported."
        | ConcreteTypeHandle.Pointer _
        | ConcreteTypeHandle.FunctionPointer _ -> None
        | ConcreteTypeHandle.Continuation layout -> ContinuationType.unasked "Array element type check" layout
        | ConcreteTypeHandle.Concrete _
        | ConcreteTypeHandle.OneDimArrayZero _
        | ConcreteTypeHandle.Array _ ->
            // An array-typed element (`int[][,]`) has no nominal TypeDef to ask, and is
            // neither byref-like nor `System.Void`, so `None` is the right answer for it.
            match
                AllConcreteTypes.tryTypeInfo state.TypeSystem._LoadedAssemblies state.TypeSystem.ConcreteTypes element
            with
            | None -> None
            | Some (concreteType, typeInfo) ->
                if LoadedTypeInfo.isByRefLike baseClassTypes state.TypeSystem._LoadedAssemblies typeInfo then
                    Some "Cannot create arrays of ByRef-like values."
                elif concreteType.Identity = baseClassTypes.Void.Identity then
                    Some "Arrays of System.Void are not supported."
                else
                    None

    /// `forbiddenElementTypeMessage` for an element type that contains a generic variable. One is
    /// allowed only behind a pointer or function pointer; those come back `None`.
    let private forbiddenOpenElementTypeMessage
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (operation : string)
        (state : IlMachineState)
        (element : RuntimeTypeHandleTarget)
        : string option
        =
        match element with
        | RuntimeTypeHandleTarget.Closed handle ->
            failwith $"BUG: %s{operation}: the closed element type %O{handle} was screened as an open one"
        | RuntimeTypeHandleTarget.DynamicMethodsClass scopeAssembly ->
            RuntimeTypeHandleTarget.refuseMetadataQuery operation scopeAssembly
        | RuntimeTypeHandleTarget.OpenGenericTypeDefinition identity
        | RuntimeTypeHandleTarget.OpenConstructed (identity, _) ->
            let assembly =
                state.LoadedAssembly identity.AssemblyFullName
                |> Option.defaultWith (fun () ->
                    failwith $"%s{operation}: assembly %s{identity.AssemblyFullName} is not loaded"
                )

            // CoreCLR asks about byref-likeness before openness.
            if
                LoadedTypeInfo.isByRefLike
                    baseClassTypes
                    state.TypeSystem._LoadedAssemblies
                    assembly.TypeDefs.[identity.TypeDefinition.Get]
            then
                Some "Cannot create arrays of ByRef-like values."
            else
                Some "Cannot create arrays of open type."
        | RuntimeTypeHandleTarget.Composite ((CompositeShape.OneDimArrayZero | CompositeShape.Array _), _) ->
            Some "Cannot create arrays of open type."
        | RuntimeTypeHandleTarget.GenericParameter _
        | RuntimeTypeHandleTarget.MethodGenericParameter _
        | RuntimeTypeHandleTarget.Composite (CompositeShape.Byref, _) -> Some "Type is not supported."
        | RuntimeTypeHandleTarget.Composite (CompositeShape.Pointer, _)
        | RuntimeTypeHandleTarget.FunctionPointer _ -> None

    /// The array type to allocate and its element type, or the message of the
    /// `NotSupportedException` CoreCLR raises for an element type no array can hold.
    let private arrayTypeForCreateInstance
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (state : IlMachineState)
        (operation : string)
        (fromArrayType : bool)
        (rank : int)
        (target : RuntimeTypeHandleTarget)
        : Result<ConcreteTypeHandle * ConcreteTypeHandle, string>
        =
        match target with
        | RuntimeTypeHandleTarget.DynamicMethodsClass scopeAssembly ->
            RuntimeTypeHandleTarget.refuseMetadataQuery operation scopeAssembly
        // The array type is already loaded, and its element contains a generic variable, for otherwise
        // the array type would be closed. Nothing about the element but its openness is asked.
        | RuntimeTypeHandleTarget.Composite ((CompositeShape.OneDimArrayZero | CompositeShape.Array _), _) when
            fromArrayType
            ->
            Error "Cannot create arrays of open type."
        | RuntimeTypeHandleTarget.OpenConstructed _
        | RuntimeTypeHandleTarget.OpenGenericTypeDefinition _
        | RuntimeTypeHandleTarget.GenericParameter _
        | RuntimeTypeHandleTarget.MethodGenericParameter _
        | RuntimeTypeHandleTarget.Composite _
        | RuntimeTypeHandleTarget.FunctionPointer _ when fromArrayType ->
            failwith $"%s{operation}: fromArrayType=true expected array RuntimeType, got %O{target}"
        | RuntimeTypeHandleTarget.OpenConstructed _
        | RuntimeTypeHandleTarget.OpenGenericTypeDefinition _
        | RuntimeTypeHandleTarget.GenericParameter _
        | RuntimeTypeHandleTarget.MethodGenericParameter _
        | RuntimeTypeHandleTarget.Composite _
        | RuntimeTypeHandleTarget.FunctionPointer _ ->
            match forbiddenOpenElementTypeMessage baseClassTypes operation state target with
            | Some message -> Error message
            | None ->
                // CoreCLR makes this array (`T*[]`, measured), whose type is not closed, and a heap
                // array here is of a closed type.
                failwith $"TODO: %s{operation} of the open element type %O{target}"
        | RuntimeTypeHandleTarget.Closed typeHandle ->
            if fromArrayType then
                // No element-type screen on this path, as CoreCLR has none: the array type is
                // already loaded, and an array type with a forbidden element could not have
                // been formed to be passed in.
                match typeHandle with
                | ConcreteTypeHandle.OneDimArrayZero element when rank = 1 -> Ok (typeHandle, element)
                | ConcreteTypeHandle.Array (_, 1) ->
                    // A rank-1 ELEMENT_TYPE_ARRAY (`T[*]`) is a distinct runtime type from the
                    // szarray `T[]`, and PawPrint has no allocation for it: the multi-dim
                    // constructor refuses rank 1 for the same reason.
                    failwith
                        $"TODO: %s{operation} from rank-1 multidimensional array type %O{typeHandle}; PawPrint does not model T[*]"
                | ConcreteTypeHandle.Array (element, arrayRank) when rank = arrayRank -> Ok (typeHandle, element)
                | ConcreteTypeHandle.Array _ ->
                    failwith $"%s{operation}: requested rank %d{rank} does not match array type %O{typeHandle}"
                | other -> failwith $"%s{operation}: fromArrayType=true expected array RuntimeType, got %O{other}"
            else

            match forbiddenElementTypeMessage baseClassTypes state typeHandle with
            | Some message -> Error message
            | None ->

            if rank = 1 then
                Ok (ConcreteTypeHandle.OneDimArrayZero typeHandle, typeHandle)
            elif rank > ArrayRank.Max then
                // `ClassLoader::LoadArrayTypeThrowing` refuses the type itself with
                // IDS_CLASSLOAD_RANK_TOOLARGE, so the guest sees a TypeLoadException naming
                // the array type and its assembly.
                failwith
                    $"TODO: %s{operation} for rank %d{rank}, above CoreCLR's MAX_RANK of %d{ArrayRank.Max}; should raise TypeLoadException"
            else
                Ok (ConcreteTypeHandle.Array (typeHandle, rank), typeHandle)

    let private createInstance (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices",
                                                        "QCallTypeHandle",
                                                        qCallGenerics)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32)
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices",
                                                        "ObjectHandleOnStack",
                                                        objectHandleGenerics) ],
          MethodReturnType.Void when qCallGenerics.IsEmpty && objectHandleGenerics.IsEmpty ->
            let operation = "Array.CreateInstance"

            if instruction.Arguments.Length <> 6 then
                failwith $"%s{operation}: expected six native arguments, got %d{instruction.Arguments.Length}"

            let typeHandle =
                NativeCall.qCallTypeHandleToRuntimeTypeHandleTarget
                    operation
                    state
                    (instruction.Arguments.[0] |> EvalStackValue.ofCliType)

            let rank = int32OfCliType operation "rank" instruction.Arguments.[1]

            let lengths =
                NativeCall.managedPointerOfPointerArgument operation "lengths" instruction.Arguments.[2]

            let lowerBounds =
                NativeCall.managedPointerOfPointerArgument operation "lowerBounds" instruction.Arguments.[3]

            let fromArrayType =
                match int32OfCliType operation "fromArrayType" instruction.Arguments.[4] with
                | 0 -> false
                | _ -> true

            let retArray =
                NativeCall.objectHandleOnStackTarget operation state "retArray" instruction.Arguments.[5]

            if rank < 1 then
                failwith $"%s{operation}: rank %d{rank} violates the QCall's precondition that it is positive"

            // CoreCLR screens the element type and loads the array type before it reads any
            // length, so a forbidden element type is reported even where a length would
            // independently have failed.
            match arrayTypeForCreateInstance ctx.BaseClassTypes state operation fromArrayType rank typeHandle with
            | Error message ->
                NativeHandlerResult.raiseExceptionWithMessage
                    ctx.BaseClassTypes.NotSupportedException
                    (Some message)
                    state
            | Ok (arrayType, elementType) ->

            let int32ConcreteType = requiredInt32ConcreteType operation ctx.BaseClassTypes state

            let dimensionLengths =
                Array.init
                    rank
                    (readInt32Element ctx.BaseClassTypes operation state int32ConcreteType "lengths" lengths)

            // CoreCLR validates the dimensions inside `AllocateArrayEx`, after the array type is
            // in hand, and answers a violation with an exception the guest can catch. The
            // szarray path shares the rule for its single dimension, since `AllocateArrayEx`
            // forwards a rank-1 zero-lower-bound request to `AllocateSzArray`.
            let dimensionLengths = ImmutableArray.CreateRange dimensionLengths

            let totalLength =
                match MultiDimArrayAllocation.totalElements dimensionLengths with
                | Error err -> Error (MultiDimArrayAllocation.exceptionFor ctx.BaseClassTypes err)
                | Ok totalLength -> Ok totalLength

            match totalLength with
            | Error (exnType, message) -> NativeHandlerResult.raiseExceptionWithMessage exnType message state
            | Ok totalLength ->

            match lowerBounds with
            | ManagedPointerSource.Null -> ()
            | ManagedPointerSource.NativeIntPlaceholder bits ->
                failwith
                    $"%s{operation}: cannot read lowerBounds through fake non-null byref @ 0x%x{bits}; the placeholder must never be dereferenced"
            | ManagedPointerSource.Byref _ ->
                for i in 0 .. rank - 1 do
                    let lowerBound =
                        readInt32Element
                            ctx.BaseClassTypes
                            operation
                            state
                            int32ConcreteType
                            "lowerBounds"
                            lowerBounds
                            i

                    if lowerBound <> 0 then
                        failwith
                            $"TODO: %s{operation} with non-zero lower bound %d{lowerBound} at dimension %d{i}; PawPrint only models zero lower bounds"

            let zero, state =
                IlMachineState.cliTypeZeroOfHandle state ctx.BaseClassTypes elementType

            let arrayAddr, state =
                match arrayType with
                | ConcreteTypeHandle.OneDimArrayZero _ ->
                    // A szarray's own length *is* the total, rank being 1 here.
                    IlMachineState.allocateArray arrayType (fun () -> zero) totalLength state
                | ConcreteTypeHandle.Array _ ->
                    IlMachineState.allocateMultiDimArray arrayType (fun () -> zero) dimensionLengths state
                | other -> failwith $"%s{operation}: arrayTypeForCreateInstance answered non-array type %O{other}"

            let state =
                IlMachineState.writeManagedByrefWithBase
                    ctx.BaseClassTypes
                    state
                    (ManagedPointerSource.requireAddressed retArray)
                    (CliType.ObjectRef (Some arrayAddr))

            NativeHandlerResult.completed state
        | _ -> NativeCall.refuseDeclaration ctx "void (QCallTypeHandle, int, int*, int*, int, ObjectHandleOnStack)"

    /// The QCalls NativeArray implements, keyed by entry point.
    let handlers : (NativeIdentity * KeyedNativeHandler) list =
        [
            NativeIdentity.CoreLib (TabulatedNative.QCall "Array_CreateInstance"), createInstance
        ]
