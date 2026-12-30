namespace WoofWare.PawPrint

open System.Collections.Immutable
open System.Reflection
open System.Reflection.Metadata
open Microsoft.Extensions.Logging

/// Checked normalization of an enum's backing field, preserving its declared signature until
/// CoreCLR's field-type rules have been applied. This does not calculate struct layout facts.
[<RequireQualifiedAccess>]
module internal EnumBackingType =

    [<Literal>]
    let private MaxNesting = 64

    let private unmodelled (diagnostic : string) : TypeBindingFailure =
        TypeBindingFailure.Unmodelled
            {
                Diagnostic = diagnostic
            }

    let private isBackingPrimitive (primitive : PrimitiveType) : bool =
        match primitive with
        | PrimitiveType.Boolean
        | PrimitiveType.Char
        | PrimitiveType.SByte
        | PrimitiveType.Byte
        | PrimitiveType.Int16
        | PrimitiveType.UInt16
        | PrimitiveType.Int32
        | PrimitiveType.UInt32
        | PrimitiveType.Int64
        | PrimitiveType.UInt64
        | PrimitiveType.Single
        | PrimitiveType.Double
        | PrimitiveType.IntPtr
        | PrimitiveType.UIntPtr -> true
        | PrimitiveType.String
        | PrimitiveType.Object
        | PrimitiveType.TypedReference -> false

    let rec private isNominalValueType (signature : TypeDefn) : bool =
        match signature with
        | TypeDefn.FromDefinition (_, SignatureTypeKind.ValueType)
        | TypeDefn.FromReference (_, SignatureTypeKind.ValueType) -> true
        | TypeDefn.GenericInstantiation (generic, _) -> isNominalValueType generic
        | _ -> false

    /// The one instance field of an enum's definition that is not a literal, or why CoreCLR refuses to
    /// load the enum. `describe` names the enum.
    let private backingField
        (state : TypeSystemState)
        (describe : string)
        (typeInfo : TypeInfo<GenericParamFromMetadata, TypeDefn>)
        : Result<FieldInfo<GenericParamFromMetadata, TypeDefn>, TypeBindingFailure>
        =
        if
            (typeInfo.TypeAttributes &&& TypeAttributes.LayoutMask)
            <> TypeAttributes.AutoLayout
        then
            Error (unmodelled $"the enum %s{describe} declares layout, which CoreCLR refuses to load")
        else

        let declaring = state._LoadedAssemblies.ByDefinitionName typeInfo.AssemblyFullName
        // MethodTableBuilder checks the typical definition before any closed instantiation.
        // An enum may inherit its enclosing type's parameters, but may not introduce its own.
        let arityMatches =
            typeInfo.Generics.IsEmpty
            || (typeInfo.IsNested
                && declaring.TypeDefs.[typeInfo.DeclaringType].Generics.Length = typeInfo.Generics.Length)

        if not arityMatches then
            Error (
                unmodelled
                    $"the enum %s{describe} introduces generic parameters beyond its enclosing type, which CoreCLR refuses to load"
            )
        else

        // EnumerateFields and InitializeFieldDescs omit literals, including non-static ones.
        match
            typeInfo.Fields
            |> List.filter (fun field -> not field.IsStatic && not (field.Attributes.HasFlag FieldAttributes.Literal))
        with
        | [ field ] -> Ok field
        | fields ->
            Error (
                unmodelled
                    $"the enum %s{describe} has %d{fields.Length} non-literal instance fields, not one, which CoreCLR refuses to load"
            )

    let private illegalBackingField (describe : string) (signature : TypeDefn) : TypeBindingFailure =
        unmodelled
            $"the enum %s{describe} has an illegal backing-field signature %O{signature}, which CoreCLR refuses to load"

    let rec private resolveEnum
        (loggerFactory : ILoggerFactory)
        (dotnetRuntimeDirs : AssemblySource)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (state : TypeSystemState)
        (stripping : Set<ConcreteTypeHandle>)
        (handle : ConcreteTypeHandle)
        : TypeSystemState * Result<PrimitiveType, TypeBindingFailure>
        =
        match TypeSystemState.tryGetConcreteTypeInfo state handle with
        | None -> state, Error (unmodelled $"the enum handle %O{handle} has no nominal type definition")
        | Some (concrete, typeInfo) ->

        if stripping.Contains handle then
            state,
            Error (unmodelled $"the enum %O{concrete} has a cycle in its backing fields, which CoreCLR refuses to load")
        elif stripping.Count >= MaxNesting then
            state,
            Error (
                unmodelled
                    $"the enum %O{concrete} is nested %d{MaxNesting} backing fields deep; PawPrint does not follow enum backing fields beyond this limit"
            )
        else

        match backingField state (string concrete) typeInfo with
        | Error failure -> state, Error failure
        | Ok field ->
            let refused (state : TypeSystemState) : TypeSystemState * Result<PrimitiveType, TypeBindingFailure> =
                state, Error (illegalBackingField (string concrete) field.Signature)

            let rec fieldType (signature : TypeDefn) : TypeSystemState * Result<PrimitiveType, TypeBindingFailure> =
                match signature with
                | TypeDefn.Modified modifier -> fieldType modifier.Unmodified
                | TypeDefn.PrimitiveType primitive when isBackingPrimitive primitive -> state, Ok primitive
                | signature when isNominalValueType signature ->
                    match
                        TypeSystemState.concretizeType
                            loggerFactory
                            dotnetRuntimeDirs
                            baseClassTypes
                            state
                            concrete.AssemblyFullName
                            concrete.Generics
                            ImmutableArray.Empty
                            signature
                    with
                    | state, Error failure -> state, Error failure
                    | state, Ok underlying ->
                        match
                            TypeSystemState.isEnumValueType
                                loggerFactory
                                dotnetRuntimeDirs
                                baseClassTypes
                                state
                                underlying
                        with
                        | state, Error failure -> state, Error failure
                        | state, Ok false -> refused state
                        | state, Ok true ->
                            // #FieldDescTypeMorph strips enum-typed instance fields. It does not
                            // turn a VALUETYPE reference to System.Int32 into an I4 field.
                            resolveEnum
                                loggerFactory
                                dotnetRuntimeDirs
                                baseClassTypes
                                state
                                (stripping.Add handle)
                                underlying
                // A direct VAR field makes the typical enum definition invalid, even when a
                // closed instantiation would substitute a primitive for the parameter.
                | _ -> refused state

            fieldType field.Signature

    /// The primitive that backs every instantiation of the definition `identity`, if it is an enum, by the
    /// rules `tryResolve` applies; `None` if it is not one. The answer cannot depend on the arguments,
    /// because CoreCLR refuses an enum whose backing field has the type of a type parameter. A backing
    /// field whose signature names a value type, as one backed by another enum does, is `Unmodelled`. The definition's base-chain assemblies must be loaded.
    let tryResolveDefinition
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (state : TypeSystemState)
        (identity : ResolvedTypeIdentity)
        : Result<PrimitiveType option, TypeBindingFailure>
        =
        let typeInfo =
            (state._LoadedAssemblies.ByDefinitionName identity.AssemblyFullName).TypeDefs.[identity.TypeDefinition.Get]

        if not (LoadedTypeInfo.isEnum baseClassTypes state._LoadedAssemblies typeInfo) then
            Ok None
        else

        let describe = $"%s{typeInfo.Namespace}.%s{typeInfo.Name}"

        match backingField state describe typeInfo with
        | Error failure -> Error failure
        | Ok field ->

        match TypeDefn.stripCustomModifiers field.Signature with
        | TypeDefn.PrimitiveType primitive when isBackingPrimitive primitive -> Ok (Some primitive)
        | signature when isNominalValueType signature ->
            Error (
                unmodelled
                    $"TODO: the enum %s{describe} has the backing-field signature %O{signature}, which names a value type; PawPrint does not resolve one to see whether it is an enum, as CoreCLR requires, where the enum it backs is open"
            )
        | signature -> Error (illegalBackingField describe signature)

    /// The exact primitive backing type of a concrete enum, stripping enum-typed backing fields;
    /// `None` for a handle whose immediate base is not CoreLib's System.Enum.
    /// Checks the rules CoreCLR applies to an enum as such: backing-field shape and spelling, enum
    /// layout and generic arity. The rules every type load applies (legal generic arguments,
    /// CLASS/VALUETYPE spellings, generic parameters in scope) are concretization's, which refuses
    /// a type breaking them, enum or not, with `TypeBindingFailure.Refused`.
    /// Binding failures and unsupported shapes retain the state reached before the failure.
    /// A cycle is refused; a chain beyond 64 enums reports a PawPrint limit rather than a CLR refusal.
    let tryResolve
        (loggerFactory : ILoggerFactory)
        (dotnetRuntimeDirs : AssemblySource)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (state : TypeSystemState)
        (handle : ConcreteTypeHandle)
        : TypeSystemState * Result<PrimitiveType option, TypeBindingFailure>
        =
        match TypeSystemState.isEnumValueType loggerFactory dotnetRuntimeDirs baseClassTypes state handle with
        | state, Error failure -> state, Error failure
        | state, Ok false -> state, Ok None
        | state, Ok true ->
            let state, result =
                resolveEnum loggerFactory dotnetRuntimeDirs baseClassTypes state Set.empty handle

            state, result |> Result.map Some

    /// The primitive a closed type that is a primitive or an enum is stored as, and `None` for any other
    /// type: CoreCLR's `TypeHandle::GetVerifierCorElementType`, where that is a primitive.
    let storedPrimitive
        (loggerFactory : ILoggerFactory)
        (dotnetRuntimeDirs : AssemblySource)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (state : TypeSystemState)
        (handle : ConcreteTypeHandle)
        : TypeSystemState * Result<PrimitiveType option, TypeBindingFailure>
        =
        match handle with
        | ConcretePrimitive state.ConcreteTypes primitive -> state, Ok (Some primitive)
        | ConcreteTypeHandle.Concrete _ -> tryResolve loggerFactory dotnetRuntimeDirs baseClassTypes state handle
        | _ -> state, Ok None

    /// CoreCLR's `GetNormalizedIntegralArrayElementType` (array.cpp): signedness is ignored, and nothing
    /// else, so two value types stored as primitives are interchangeable as the elements of arrays, byrefs
    /// and pointers exactly when these are equal (`TypeDesc::CanCastParam`, ECMA-335 III.8.7).
    let ignoringSign (primitive : PrimitiveType) : PrimitiveType =
        match primitive with
        | PrimitiveType.Byte -> PrimitiveType.SByte
        | PrimitiveType.UInt16 -> PrimitiveType.Int16
        | PrimitiveType.UInt32 -> PrimitiveType.Int32
        | PrimitiveType.UInt64 -> PrimitiveType.Int64
        | PrimitiveType.UIntPtr -> PrimitiveType.IntPtr
        | PrimitiveType.SByte
        | PrimitiveType.Int16
        | PrimitiveType.Int32
        | PrimitiveType.Int64
        | PrimitiveType.IntPtr
        | PrimitiveType.Boolean
        | PrimitiveType.Char
        | PrimitiveType.Single
        | PrimitiveType.Double
        | PrimitiveType.String
        | PrimitiveType.Object
        | PrimitiveType.TypedReference -> primitive
