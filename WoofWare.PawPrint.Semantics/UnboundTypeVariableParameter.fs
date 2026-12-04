namespace WoofWare.PawPrint

open System.Reflection.Metadata

/// Whether a call's token binds one kind of a callee's type variables.
[<RequireQualifiedAccess>]
type TypeVariableBinding =
    /// The token supplies them: a TypeSpec parent for the declaring type's, a MethodSpec for the
    /// method's. A token naming a member of a non-generic type, or a non-generic method, binds the
    /// kind trivially.
    | Bound
    /// The token names the generic definition itself: a MethodDef (or a MemberRef with a TypeDef
    /// parent) of a generic type's method leaves the type's variables unbound, and a token naming a
    /// generic method with no MethodSpec leaves the method's.
    | Unbound

/// Which arguments CoreCLR's JIT accepts for a parameter whose type is a type variable that the
/// call's token leaves unbound.
///
/// The JIT checks each argument it imports against its parameter's type
/// (`impCheckImplicitArgumentCoercion`, importer.cpp), which `getArgType` reports. For an unbound
/// variable that is the variable's own `TypeVarTypeDesc`, whose element type `asCorInfoType`
/// (vm/jitinterface.cpp) maps as the runtime says. A failed check is `BADCODE`: the method holding
/// the call does not compile, and its caller gets `InvalidProgramException`.
[<RequireQualifiedAccess>]
type UnboundTypeVariableArgument =
    /// .NET 10 maps the variable to `CORINFO_TYPE_VAR`, which the JIT imports as `TYP_REF`: an
    /// object reference, `null` included, passes, and any other value fails.
    | ObjectReferenceOnly
    /// .NET 11 maps the variable to `CORINFO_TYPE_UNDEF`, to which no value converts: every call
    /// with such a parameter fails, whatever it passes.
    | NoArgument

/// What CoreCLR's JIT's check of a call's arguments against the parameters whose type is a type
/// variable the call's token leaves unbound means for a `call` or `callvirt` of a MethodDef, or of a
/// MethodSpec over one: whether it decides the call, or something the JIT reads first may.
[<RequireQualifiedAccess>]
[<NoEquality ; NoComparison>]
type UnboundParameterCheck =
    /// The callee has no such parameter, or something else the JIT checks first decides the call:
    /// `callvirt` of a static method raises `MissingMethodException`, a call of an abstract one
    /// that does not dispatch `BadImageFormatException`, and a `constrained.` call has not been
    /// measured.
    | DoesNotApply
    /// Nothing the JIT reads before the arguments can fail, so the arguments of these parameters,
    /// by index from 0 after `this`, decide the call: `callee`, the token's method, with
    /// `parameterCount` parameters.
    | Decides of
        callee : MethodInfo<GenericParamFromMetadata, GenericParamFromMetadata, TypeDefn> *
        parameterCount : int *
        unbound : int list
    /// The callee has such parameters, as for `Decides`, but something the JIT reads before the
    /// arguments may fail first, for the reason given, which completes the sentence "callvirt of
    /// <callee> ...".
    | Undecided of
        callee : MethodInfo<GenericParamFromMetadata, GenericParamFromMetadata, TypeDefn> *
        parameterCount : int *
        unbound : int list *
        reason : string
    /// The token is a MethodSpec whose primitive `arguments` the JIT checks against `callee`'s
    /// constraints first (`VerificationException`), which mention no type variable; if they pass,
    /// `thenCheck`, never `AfterMethodConstraints`, says what follows.
    | AfterMethodConstraints of
        callee : MethodInfo<GenericParamFromMetadata, GenericParamFromMetadata, TypeDefn> *
        arguments : System.Collections.Immutable.ImmutableArray<TypeDefn> *
        thenCheck : UnboundParameterCheck

/// The parameters CoreCLR's JIT reads as an unbound type variable, and what it accepts for them.
[<RequireQualifiedAccess>]
module UnboundTypeVariableParameter =

    /// What `runtime`'s JIT accepts for a parameter whose type is an unbound type variable.
    let acceptedArgument (runtime : EmulatedRuntime) : UnboundTypeVariableArgument =
        match runtime with
        | EmulatedRuntime.Net10 -> UnboundTypeVariableArgument.ObjectReferenceOnly
        | EmulatedRuntime.Net11 -> UnboundTypeVariableArgument.NoArgument

    /// The method `token` of `assembly` names, with whether the token binds the declaring type's
    /// type variables and the method's: for a MethodDef, which binds neither of a generic type's
    /// method or of a generic method, or a MethodSpec over one, which binds the method's. `None`
    /// for any other token.
    let namedBy
        (assembly : DumpedAssembly)
        (token : MetadataToken)
        : (TypeVariableBinding *
          TypeVariableBinding *
          MethodInfo<GenericParamFromMetadata, GenericParamFromMetadata, TypeDefn>) option
        =
        let bindingOf (generics : int) : TypeVariableBinding =
            if generics = 0 then
                TypeVariableBinding.Bound
            else
                TypeVariableBinding.Unbound

        let ofMethodDef
            (handle : MethodDefinitionHandle)
            (methodBinding : TypeVariableBinding option)
            : (TypeVariableBinding *
              TypeVariableBinding *
              MethodInfo<GenericParamFromMetadata, GenericParamFromMetadata, TypeDefn>) option
            =
            match assembly.Methods.TryGetValue handle with
            | false, _ -> None
            | true, method ->
                Some (
                    bindingOf method.DeclaringTypeGenerics.Length,
                    methodBinding |> Option.defaultWith (fun () -> bindingOf method.Generics.Length),
                    method
                )

        match token with
        | MetadataToken.MethodDef handle -> ofMethodDef handle None
        | MetadataToken.MethodSpecification handle ->
            match assembly.MethodSpecs.TryGetValue handle with
            | true, spec ->
                match spec.Method with
                | MetadataToken.MethodDef handle -> ofMethodDef handle (Some TypeVariableBinding.Bound)
                | _ -> None
            | false, _ -> None
        | _ -> None

    /// The indices, from 0 for the first parameter after `this`, of the parameters of `signature`
    /// (as the call's token names the callee) whose type is exactly a type variable the token leaves
    /// unbound: one of the declaring type's when `declaringType` is `Unbound`, and one of the method's
    /// when `method` is. A custom modifier or a pin does not hide the variable (`PeekElemType` skips
    /// the one, and `getArgType` the other), but anything built from it does: an array of it, a byref
    /// to it or an instantiation over it is a class or a byref whatever the variable is.
    let parameters
        (declaringType : TypeVariableBinding)
        (method : TypeVariableBinding)
        (signature : TypeMethodSignature<TypeDefn>)
        : int list
        =
        let rec isUnbound (parameter : TypeDefn) : bool =
            match parameter with
            | TypeDefn.Modified modified -> isUnbound modified.Unmodified
            | TypeDefn.Pinned pinned -> isUnbound pinned
            | TypeDefn.GenericTypeParameter _ -> declaringType = TypeVariableBinding.Unbound
            | TypeDefn.GenericMethodParameter _ -> method = TypeVariableBinding.Unbound
            | TypeDefn.PrimitiveType _
            | TypeDefn.Array _
            | TypeDefn.Pointer _
            | TypeDefn.Byref _
            | TypeDefn.OneDimensionalArrayLowerBoundZero _
            | TypeDefn.FromReference _
            | TypeDefn.FromDefinition _
            | TypeDefn.GenericInstantiation _
            | TypeDefn.FunctionPointer _
            | TypeDefn.Void -> false

        signature.ParameterTypes
        |> List.indexed
        |> List.choose (fun (index, parameter) -> if isUnbound parameter then Some index else None)

    /// Whether every type `signature` names, in its result and its parameters, is a primitive, one of
    /// the declaring type's `declaringTypeArity` type variables or the method's `methodArity`, or an
    /// array (of rank 1 to 32, `MAX_RANK`) or pointer built from those, behind at most one byref, or
    /// a pin on a parameter, at the top. An array's element is neither a byref, `void` nor `TypedReference`, and a pointer's
    /// pointee is no byref. Reading such a signature loads no type that can fail to load, nor any
    /// variable out of scope, so nothing in it can fail before the JIT checks the call's arguments.
    /// Anything else may (`FileNotFoundException`, `TypeLoadException`, `BadImageFormatException`),
    /// depending on how deep the JIT reads that position, which this does not model.
    let loadsNothing (declaringTypeArity : int) (methodArity : int) (signature : TypeMethodSignature<TypeDefn>) : bool =
        // A type an array may hold, a pointer may point to, or a byref may refer to.
        let rec inner (t : TypeDefn) : bool =
            match t with
            | TypeDefn.PrimitiveType PrimitiveType.TypedReference -> false
            | TypeDefn.PrimitiveType _ -> true
            | TypeDefn.GenericTypeParameter index -> index < declaringTypeArity
            | TypeDefn.GenericMethodParameter index -> index < methodArity
            | TypeDefn.Array (element, rank) -> rank >= 1 && rank <= 32 && inner element
            | TypeDefn.OneDimensionalArrayLowerBoundZero element -> inner element
            | TypeDefn.Pointer TypeDefn.Void -> true
            | TypeDefn.Pointer pointee -> inner pointee
            | TypeDefn.Void
            | TypeDefn.Byref _
            | TypeDefn.Pinned _
            | TypeDefn.Modified _
            | TypeDefn.FromReference _
            | TypeDefn.FromDefinition _
            | TypeDefn.GenericInstantiation _
            | TypeDefn.FunctionPointer _ -> false

        // A parameter's type, or a result's.
        let top (t : TypeDefn) : bool =
            match t with
            | TypeDefn.PrimitiveType PrimitiveType.TypedReference -> true
            | TypeDefn.Byref referent
            | TypeDefn.Pinned (TypeDefn.Byref referent) -> inner referent
            | TypeDefn.Pinned pinned -> inner pinned
            | other -> inner other

        List.forall top signature.ParameterTypes
        && (
            match signature.ReturnType with
            // `getArgType` skips a parameter's pin, but a pinned result is refused
            // (`BadImageFormatException`, measured).
            | MethodReturnType.Returns (TypeDefn.Pinned _) -> false
            | MethodReturnType.Returns returned -> top returned
            | MethodReturnType.Void -> true
        )

    /// Whether a MethodSpec argument instantiates a method whatever the method's constraints allow,
    /// as far as reading metadata can show: a primitive other than `TypedReference` (byref-like),
    /// `string` and `object` included. Anything else may fail to load, be byref-like, or (a pointer
    /// or byref) not be a valid instantiation at all.
    let private instantiatesWithoutCheck (argument : TypeDefn) : bool =
        match argument with
        | TypeDefn.PrimitiveType PrimitiveType.TypedReference -> false
        | TypeDefn.PrimitiveType _ -> true
        | TypeDefn.Array _
        | TypeDefn.OneDimensionalArrayLowerBoundZero _
        | TypeDefn.FromReference _
        | TypeDefn.FromDefinition _
        | TypeDefn.GenericInstantiation _
        | TypeDefn.Modified _
        | TypeDefn.Pinned _
        | TypeDefn.Pointer _
        | TypeDefn.Byref _
        | TypeDefn.FunctionPointer _
        | TypeDefn.GenericTypeParameter _
        | TypeDefn.GenericMethodParameter _
        | TypeDefn.Void -> false

    let rec private mentionsVariable (t : TypeDefn) : bool =
        match t with
        | TypeDefn.GenericTypeParameter _
        | TypeDefn.GenericMethodParameter _ -> true
        | TypeDefn.Array (element, _)
        | TypeDefn.Pinned element
        | TypeDefn.Pointer element
        | TypeDefn.Byref element
        | TypeDefn.OneDimensionalArrayLowerBoundZero element -> mentionsVariable element
        | TypeDefn.Modified modified -> mentionsVariable modified.Unmodified || mentionsVariable modified.Modifier
        | TypeDefn.GenericInstantiation (generic, args) -> mentionsVariable generic || Seq.exists mentionsVariable args
        | TypeDefn.FunctionPointer pointee ->
            List.exists mentionsVariable pointee.ParameterTypes
            || (
                match pointee.ReturnType with
                | MethodReturnType.Returns returned -> mentionsVariable returned
                | MethodReturnType.Void -> false
            )
        | TypeDefn.PrimitiveType _
        | TypeDefn.FromReference _
        | TypeDefn.FromDefinition _
        | TypeDefn.Void -> false

    /// What the JIT's argument check against parameters typed as a type variable `token` of
    /// `assembly` leaves unbound means for a `call` (or a `callvirt`, when `isCallvirt`) of it,
    /// `constrainedPrefix` saying whether a `constrained.` prefix precedes it, made by a method
    /// declared on `callerType` (`None` for a dynamic method). In the order the JIT reads them:
    /// the declaring type, which must load; the MethodSpec's instantiation and constraints; the
    /// target's kind; then the signature's types.
    let check
        (assembly : DumpedAssembly)
        (token : MetadataToken)
        (isCallvirt : bool)
        (constrainedPrefix : bool)
        (callerType : ResolvedTypeIdentity option)
        : UnboundParameterCheck
        =
        match namedBy assembly token with
        | None
        | Some (TypeVariableBinding.Bound, TypeVariableBinding.Bound, _) -> UnboundParameterCheck.DoesNotApply
        | Some (declaringType, methodBinding, method) ->

        match parameters declaringType methodBinding method.Signature with
        | [] -> UnboundParameterCheck.DoesNotApply
        | unbound ->

        if constrainedPrefix then
            UnboundParameterCheck.DoesNotApply
        else

        let parameterCount = method.Signature.ParameterTypes.Length

        let undecided (reason : string) : UnboundParameterCheck =
            UnboundParameterCheck.Undecided (method, parameterCount, unbound, reason)

        // The JIT loads the declaring type before anything else of the call, and with nothing having
        // loaded it that can fail (`TypeLoadException`, measured); the calling method's own type is
        // loaded.
        if callerType <> Some method.RequiredDeclaringType.Identity then
            undecided "is declared on a type other than the calling method's, which the JIT may fail to load first"
        else

        let isAbstract =
            match method.Body with
            | MethodBody.Abstract -> true
            | MethodBody.Il _
            | MethodBody.AsyncIl _
            | MethodBody.InternalCall
            | MethodBody.PInvoke
            | MethodBody.RuntimeProvided _
            | MethodBody.MissingIl -> false

        // Whether the call dispatches: a `callvirt` of a virtual method that is not final, on a type
        // that is not sealed.
        let dispatches =
            isCallvirt
            && method.DispatchesVirtually
            && not (
                assembly.TypeDefs.[method.RequiredDeclaringType.Definition.Get].TypeAttributes.HasFlag
                    System.Reflection.TypeAttributes.Sealed
            )

        // What follows the MethodSpec's checks, if any.
        let afterInstantiation : UnboundParameterCheck =
            if (isCallvirt && method.IsStatic) || (isAbstract && not dispatches) then
                UnboundParameterCheck.DoesNotApply
            elif not (loadsNothing method.DeclaringTypeGenerics.Length method.Generics.Length method.Signature) then
                undecided
                    "names, in its signature, a type other than a primitive or one of its declaration's own type variables (or a legal shape built from those), which the JIT may fail to load first"
            else
                UnboundParameterCheck.Decides (method, parameterCount, unbound)

        match token with
        | MetadataToken.MethodSpecification handle ->
            let arguments = assembly.MethodSpecs.[handle].Signature

            let constrained =
                method.Generics
                |> Seq.exists (fun (_, metadata) ->
                    metadata.RequiresReferenceType
                    || metadata.RequiresNonNullableValueType
                    || metadata.RequiresParameterlessConstructor
                    || not metadata.Constraints.IsEmpty
                )

            let constraintsMentionVariables =
                method.Generics
                |> Seq.exists (fun (_, metadata) -> metadata.Constraints |> Seq.exists mentionsVariable)

            if
                arguments.Length <> method.Generics.Length
                || not (arguments |> Seq.forall instantiatesWithoutCheck)
                || constraintsMentionVariables
            then
                undecided
                    "through a MethodSpec whose method's generic parameters carry constraints that mention a type variable, or whose arguments may not instantiate it, which the JIT checks first"
            elif constrained then
                UnboundParameterCheck.AfterMethodConstraints (method, arguments, afterInstantiation)
            else
                afterInstantiation
        | _ -> afterInstantiation
