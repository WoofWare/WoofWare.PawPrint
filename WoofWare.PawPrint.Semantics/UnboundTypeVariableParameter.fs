namespace WoofWare.PawPrint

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

/// The parameters of a call's callee, as its token names it, whose type is a type variable the token
/// leaves unbound.
[<RequireQualifiedAccess>]
type UnboundParameters =
    /// The indices, from 0 for the first parameter after `this`, of those parameters; none if
    /// there are none.
    | At of int list
    /// The signature names a type variable past the end of its declaration's list, anywhere in it.
    /// CoreCLR refuses that (`BadImageFormatException`) as it reads the signature, before it checks
    /// any argument.
    | OutOfScopeVariable

/// The parameters CoreCLR's JIT reads as an unbound type variable, and what it accepts for them.
[<RequireQualifiedAccess>]
module UnboundTypeVariableParameter =

    /// What `runtime`'s JIT accepts for a parameter whose type is an unbound type variable.
    let acceptedArgument (runtime : EmulatedRuntime) : UnboundTypeVariableArgument =
        match runtime with
        | EmulatedRuntime.Net10 -> UnboundTypeVariableArgument.ObjectReferenceOnly
        | EmulatedRuntime.Net11 -> UnboundTypeVariableArgument.NoArgument

    /// The parameters of `signature` (as the call's token names the callee) whose type is exactly a
    /// type variable the token leaves unbound: one of the declaring type's, of which it declares
    /// `declaringTypeArity`, when `declaringType` is `Unbound`, and one of the method's, of which it
    /// declares `methodArity`, when `method` is. A custom modifier or a pin does not hide the variable
    /// (`PeekElemType` skips the one, and `getArgType` the other), but anything built from it does:
    /// an array of it, a byref to it or an instantiation over it is a class or a byref whatever the
    /// variable is.
    let parameters
        (declaringType : TypeVariableBinding)
        (declaringTypeArity : int)
        (method : TypeVariableBinding)
        (methodArity : int)
        (signature : TypeMethodSignature<TypeDefn>)
        : UnboundParameters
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

        let rec outOfScope (t : TypeDefn) : bool =
            match t with
            | TypeDefn.GenericTypeParameter index -> index >= declaringTypeArity
            | TypeDefn.GenericMethodParameter index -> index >= methodArity
            | TypeDefn.Array (element, _)
            | TypeDefn.Pinned element
            | TypeDefn.Pointer element
            | TypeDefn.Byref element
            | TypeDefn.OneDimensionalArrayLowerBoundZero element -> outOfScope element
            | TypeDefn.Modified modified -> outOfScope modified.Unmodified || outOfScope modified.Modifier
            | TypeDefn.GenericInstantiation (generic, arguments) ->
                outOfScope generic || Seq.exists outOfScope arguments
            | TypeDefn.FunctionPointer pointee -> signatureOutOfScope pointee
            | TypeDefn.PrimitiveType _
            | TypeDefn.FromReference _
            | TypeDefn.FromDefinition _
            | TypeDefn.Void -> false

        and signatureOutOfScope (s : TypeMethodSignature<TypeDefn>) : bool =
            List.exists outOfScope s.ParameterTypes
            || (
                match s.ReturnType with
                | MethodReturnType.Returns returned -> outOfScope returned
                | MethodReturnType.Void -> false
            )

        if signatureOutOfScope signature then
            UnboundParameters.OutOfScopeVariable
        else

        signature.ParameterTypes
        |> List.indexed
        |> List.choose (fun (index, parameter) -> if isUnbound parameter then Some index else None)
        |> UnboundParameters.At
