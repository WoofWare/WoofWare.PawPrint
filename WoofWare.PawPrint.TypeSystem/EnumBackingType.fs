namespace WoofWare.PawPrint

open System.Collections.Immutable
open Microsoft.Extensions.Logging

/// Checked normalization of an enum's backing field, preserving its declared signature until
/// CoreCLR's field-type rules have been applied. This does not calculate struct layout facts.
[<RequireQualifiedAccess>]
module internal EnumBackingType =

    [<Literal>]
    let private MaxNesting = 64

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
        | None -> state, Error (EnumDefinition.unmodelled $"the enum handle %O{handle} has no nominal type definition")
        | Some (concrete, typeInfo) ->

        if stripping.Contains handle then
            state,
            Error (
                EnumDefinition.unmodelled
                    $"the enum %O{concrete} has a cycle in its backing fields, which CoreCLR refuses to load"
            )
        elif stripping.Count >= MaxNesting then
            state,
            Error (
                EnumDefinition.unmodelled
                    $"the enum %O{concrete} is nested %d{MaxNesting} backing fields deep; PawPrint does not follow enum backing fields beyond this limit"
            )
        else

        match EnumDefinition.backingField state._LoadedAssemblies (string concrete) typeInfo with
        | Error failure -> state, Error failure
        | Ok field ->
            let refused (state : TypeSystemState) : TypeSystemState * Result<PrimitiveType, TypeBindingFailure> =
                state, Error (EnumDefinition.illegalBackingField (string concrete) field.Signature)

            let rec fieldType (signature : TypeDefn) : TypeSystemState * Result<PrimitiveType, TypeBindingFailure> =
                match signature with
                | TypeDefn.Modified modifier -> fieldType modifier.Unmodified
                | TypeDefn.PrimitiveType primitive when EnumDefinition.isBackingPrimitive primitive ->
                    state, Ok primitive
                | signature when EnumDefinition.isNominalValueType signature ->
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

    /// The primitive behind a closed enum that PawPrint supports (`EnumDefinition.trySupportedPrimitive`), or
    /// `None` for a type that is not an enum.
    let trySupported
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

        match TypeSystemState.tryGetConcreteTypeInfo state handle with
        | None -> failwith $"BUG: the enum %O{handle} has no type definition"
        | Some (_, typeInfo) ->
            state, EnumDefinition.trySupportedPrimitive baseClassTypes state._LoadedAssemblies typeInfo

    /// The handle of the primitive that `trySupported` finds behind `handle`, which must be an enum.
    let underlyingHandle
        (loggerFactory : ILoggerFactory)
        (dotnetRuntimeDirs : AssemblySource)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (state : TypeSystemState)
        (handle : ConcreteTypeHandle)
        : TypeSystemState * Result<ConcreteTypeHandle, TypeBindingFailure>
        =
        match trySupported loggerFactory dotnetRuntimeDirs baseClassTypes state handle with
        | state, Error failure -> state, Error failure
        | _, Ok None -> failwith $"BUG: asked for the underlying type of %O{handle}, which is not an enum"
        | state, Ok (Some primitive) ->
            TypeSystemState.concretizeType
                loggerFactory
                dotnetRuntimeDirs
                baseClassTypes
                state
                baseClassTypes.Corelib.DefinitionFullName
                ImmutableArray.Empty
                ImmutableArray.Empty
                (TypeDefn.PrimitiveType primitive)
