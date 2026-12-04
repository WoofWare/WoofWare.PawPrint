namespace WoofWare.PawPrint

open System.Collections.Immutable
open Microsoft.Extensions.Logging

/// The implementation of a static virtual interface member that a `constrained.` type supplies.
[<RequireQualifiedAccess>]
type ConstrainedStaticImplementation =
    /// This implementation, instantiated, and the handle of the type declaring it.
    | Runs of
        WoofWare.PawPrint.MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle> *
        declaringType : ConcreteTypeHandle
    /// There is no method to run, and a call throws `DispatchFailure.exceptionType` instead.
    | Fails of DispatchFailure

/// Which method a `constrained.` call of a static virtual interface method runs, given the type the
/// prefix names, as CoreCLR's `MethodTable::ResolveVirtualStaticMethod` (methodtable.cpp) decides
/// it for such a call, variance allowed.
///
/// A static virtual has no slot, so none of virtual dispatch's tables apply, and nothing matches it
/// by name and signature: it is implemented only by a MethodImpl naming it, or by its own body. In
/// order:
///
/// 1. each type from the constrained type up its base chain, asked for a MethodImpl naming the
///    method on exactly the call's interface instantiation, and then, if that interface is
///    variant, on the first variance-compatible instantiation in the type's interface map;
/// 2. the most specific default body among the constrained type and its interfaces: the method's
///    own body on its interface, or a MethodImpl on a more specific interface. Exactly the call's
///    instantiation is looked for first, and then any variance-compatible one, whose body runs as
///    that instantiation's (`FindDefaultInterfaceImplementation`). Two equally specific bodies for
///    exactly the call's instantiation are a conflict, but of two for variance-compatible ones the
///    first runs. The search meets interfaces in order (the constrained type itself if it is an
///    interface, then each type's interface map from the constrained type up its base chain), and
///    a more specific body takes the place of the first one it displaces. An abstract MethodImpl,
///    a reabstraction, competes like any other body, and if it is the one that runs, the call
///    throws `EntryPointNotFoundException`;
/// 3. the method's own body, if it has one. Only a type that does not implement the interface gets
///    this far with a method that has a body, since the search in 2 finds that body wherever the
///    interface or a compatible instantiation of it is in the type's interface map.
///
/// Whatever loads an assembly or registers a concrete type on the way returns the state it leaves
/// behind; `dotnetRuntimeDirs` is where the loader looks for an assembly not yet loaded.
[<RequireQualifiedAccess>]
module StaticVirtualDispatch =

    let private operation = "static virtual dispatch"

    /// What the default-body search finds.
    [<RequireQualifiedAccess>]
    type private DefaultBody =
        /// The only most specific body, or, for a call, in the variant pass the first of several.
        | Unique of DefaultInterfaceImplementation.Candidate
        /// Several equally specific bodies: for exactly the call's instantiation, which the call
        /// throws `AmbiguousImplementationException` for, or, for the interface map, in either pass.
        | Conflict of DefaultInterfaceImplementation.Candidate list
        | NotFound

    let private isVariant (state : TypeSystemState) (handle : ConcreteTypeHandle) : bool =
        match TypeSystemState.tryGetConcreteTypeInfo state handle with
        | Some (_, typeInfo) -> typeInfo.Generics |> Seq.exists (fun (_, metadata) -> metadata.Variance.IsSome)
        | None -> false

    /// The most specific default body for `definition`, a static method of the interface instantiation
    /// `target`, among `constrained` and the interfaces of every type on its chain
    /// (`MethodTable::FindDefaultInterfaceImplementation`). At a conflict in the variant pass, `caller`
    /// decides (`InterfaceMethodCaller`).
    let private defaultBody
        (loggerFactory : ILoggerFactory)
        (dotnetRuntimeDirs : TrustedPlatformAssemblies)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (caller : InterfaceMethodCaller)
        (allowVariance : bool)
        (constrained : ConcreteTypeHandle)
        (target : ConcreteTypeHandle)
        (definition : WoofWare.PawPrint.MethodInfo<GenericParamFromMetadata, GenericParamFromMetadata, TypeDefn>)
        (state : TypeSystemState)
        : TypeSystemState * Result<DefaultBody, TypeBindingFailure>
        =
        let state, candidates =
            DefaultInterfaceImplementation.search
                loggerFactory
                dotnetRuntimeDirs
                baseClassTypes
                allowVariance
                constrained
                target
                definition
                state

        // The survivors are distinct interfaces, so more than one is a conflict. The search for a
        // static method finds that conflict in the variant pass too. Given a `uniqueResolution`
        // pointer, as a call is, `ResolveVirtualStaticMethod` then runs the first survivor anyway,
        // reporting a variant match as unique; without one, it throws.
        match candidates with
        | Error failure -> state, Error failure
        | Ok [] -> state, Ok DefaultBody.NotFound
        | Ok [ only ] -> state, Ok (DefaultBody.Unique only)
        | Ok (first :: _ as all) when allowVariance ->
            match caller with
            | InterfaceMethodCaller.Call -> state, Ok (DefaultBody.Unique first)
            | InterfaceMethodCaller.InterfaceMap -> state, Ok (DefaultBody.Conflict all)
        | Ok all -> state, Ok (DefaultBody.Conflict all)

    /// What `MethodTable::ResolveVirtualStaticMethod` finds for `definition`, a static method of the
    /// interface instantiation `target`, on `constrained`, for `caller`, in the order the module's
    /// docstring gives: a MethodImpl of the chain, a default body, the method's own body. `constrained`
    /// must be a type with a TypeDef row. A type the search reaches that does not bind is the failure.
    let internal search
        (loggerFactory : ILoggerFactory)
        (dotnetRuntimeDirs : TrustedPlatformAssemblies)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (caller : InterfaceMethodCaller)
        (constrained : ConcreteTypeHandle)
        (target : ConcreteTypeHandle)
        (definition : WoofWare.PawPrint.MethodInfo<GenericParamFromMetadata, GenericParamFromMetadata, TypeDefn>)
        (state : TypeSystemState)
        : TypeSystemState * Result<InterfaceMethodSearch, TypeBindingFailure>
        =
        let slot : SlotIdentity =
            definition.DeclaringAssemblyFullName, definition.IdentityKey

        // 1. A MethodImpl on a type of the chain, exactly and then, for a variant interface, on the
        // first variance-compatible entry of the type's interface map.
        let rec onChain
            (state : TypeSystemState)
            (level : ConcreteTypeHandle)
            : TypeSystemState * Result<InterfaceMethodSearch option, TypeBindingFailure>
            =
            let exactly (state : TypeSystemState) (declaredOn : ConcreteTypeHandle) = state, Ok (declaredOn = target)

            match
                DefaultInterfaceImplementation.implementationOnType
                    loggerFactory
                    dotnetRuntimeDirs
                    baseClassTypes
                    level
                    slot
                    true
                    exactly
                    state
            with
            | state, Error failure -> state, Error failure
            | state, Ok (Some body) -> state, Ok (Some (InterfaceMethodSearch.OnChain (level, body)))
            | state, Ok None ->

            let state, variant =
                if not (isVariant state target) then
                    state, Ok None
                else

                match
                    ConcreteInterfaceDispatch.interfaceMapOf
                        loggerFactory
                        dotnetRuntimeDirs
                        baseClassTypes
                        operation
                        state
                        level
                with
                | state, Error failure -> state, Error failure
                | state, Ok map ->

                let rec entries
                    (state : TypeSystemState)
                    (map : ConcreteInterfaceDispatch.InterfaceMapEntry list)
                    : TypeSystemState * Result<InterfaceMethodSearch option, TypeBindingFailure>
                    =
                    match map with
                    | [] -> state, Ok None
                    | entry :: rest when
                        entry.Interface = target
                        || not (DefaultInterfaceImplementation.sameDefinition state entry.Interface target)
                        ->
                        entries state rest
                    | entry :: rest ->
                        match
                            DefaultInterfaceImplementation.castsTo
                                loggerFactory
                                dotnetRuntimeDirs
                                baseClassTypes
                                target
                                state
                                entry.Interface
                        with
                        | state, Error failure -> state, Error failure
                        | state, Ok false -> entries state rest
                        | state, Ok true ->
                            let onEntry (state : TypeSystemState) (declaredOn : ConcreteTypeHandle) =
                                state, Ok (declaredOn = entry.Interface)

                            match
                                DefaultInterfaceImplementation.implementationOnType
                                    loggerFactory
                                    dotnetRuntimeDirs
                                    baseClassTypes
                                    level
                                    slot
                                    true
                                    onEntry
                                    state
                            with
                            | state, Error failure -> state, Error failure
                            | state, Ok (Some body) -> state, Ok (Some (InterfaceMethodSearch.OnChain (level, body)))
                            | state, Ok None -> entries state rest

                entries state map

            match variant with
            | Error failure -> state, Error failure
            | Ok (Some found) -> state, Ok (Some found)
            | Ok None ->

            match
                TypeSystemState.resolveBaseConcreteType loggerFactory dotnetRuntimeDirs baseClassTypes state level
            with
            | state, Error failure -> state, Error failure
            | state, Ok None -> state, Ok None
            | state, Ok (Some parent) -> onChain state parent

        match onChain state constrained with
        | state, Error failure -> state, Error failure
        | state, Ok (Some found) -> state, Ok found
        | state, Ok None ->

        // 2. A default body, exactly and then allowing variance.
        let fromDefault
            (state : TypeSystemState)
            (allowVariance : bool)
            : TypeSystemState * Result<InterfaceMethodSearch option, TypeBindingFailure>
            =
            match
                defaultBody
                    loggerFactory
                    dotnetRuntimeDirs
                    baseClassTypes
                    caller
                    allowVariance
                    constrained
                    target
                    definition
                    state
            with
            | state, Error failure -> state, Error failure
            | state, Ok (DefaultBody.Unique candidate) -> state, Ok (Some (InterfaceMethodSearch.DefaultBody candidate))
            | state, Ok (DefaultBody.Conflict candidates) ->
                state, Ok (Some (InterfaceMethodSearch.Conflict candidates))
            | state, Ok DefaultBody.NotFound -> state, Ok None

        match fromDefault state false with
        | state, Error failure -> state, Error failure
        | state, Ok (Some found) -> state, Ok found
        | state, Ok None ->

        match fromDefault state true with
        | state, Error failure -> state, Error failure
        | state, Ok (Some found) -> state, Ok found
        | state, Ok None ->

        // 3. The method's own body.
        match definition.Body with
        | MethodBody.Abstract -> state, Ok InterfaceMethodSearch.Nothing
        | MethodBody.Il _
        | MethodBody.AsyncIl _
        | MethodBody.MissingIl
        | MethodBody.InternalCall
        | MethodBody.PInvoke
        | MethodBody.RuntimeProvided _ -> state, Ok (InterfaceMethodSearch.OwnBody (target, definition))

    /// The method a `constrained.` call of the static virtual `method` runs when the prefix names
    /// `constrained`. `method` is the interface method as the call instantiates it, so its declaring
    /// type is the interface instantiation the call names.
    ///
    /// `Ambiguous` where no MethodImpl on the chain implements the method and two default bodies
    /// for exactly the call's instantiation are equally specific, which the call throws
    /// `AmbiguousImplementationException` for; `Reabstracted` where the default body the call would
    /// run is a reabstraction, which it throws `EntryPointNotFoundException` for (measured: on a
    /// class and on a value type alike); `NotImplemented` where nothing implements an abstract
    /// method, as where `constrained` does not implement the interface at all. Never
    /// `NotOverridden`. `constrained` must be a type with a TypeDef row.
    ///
    /// Fails with a TODO where the body the call runs is order-dependent
    /// (`DefaultInterfaceImplementation.FoundBody.OrderDependent`): a MethodImpl of the chain, or the one
    /// surviving default body, whose rows were read in an order that changed after their type was created.
    /// CoreCLR's answer there depends on whether it resolved the call before the change. An order-dependent
    /// body that a more specific one displaces, or that only takes part in a conflict, decides nothing.
    ///
    /// For the async variant of a method, the implementation is the async variant of the method's
    /// ordinary sibling's implementation, refused by name where
    /// `AsyncVariantDispatch.ofSiblingImplementation` says.
    ///
    /// A type the search reaches that does not bind is the failure, returned with what loaded before
    /// it.
    let rec resolve
        (loggerFactory : ILoggerFactory)
        (dotnetRuntimeDirs : TrustedPlatformAssemblies)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (constrained : ConcreteTypeHandle)
        (method : WoofWare.PawPrint.MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>)
        (state : TypeSystemState)
        : TypeSystemState * Result<VirtualImplementation, TypeBindingFailure>
        =
        if not method.IsStatic then
            failwith $"%s{operation}: %s{method.Name} is not static"

        match method with
        | MethodInfo.Metadata (_, facts, MethodVariant.AsyncVariant) ->
            match
                AsyncVariantDispatch.ordinarySibling loggerFactory dotnetRuntimeDirs baseClassTypes method facts state
            with
            | state, Error failure -> state, Error failure
            | state, Ok ordinary ->

            match resolve loggerFactory dotnetRuntimeDirs baseClassTypes constrained ordinary state with
            | state, Error failure -> state, Error failure
            | state, Ok found ->
                AsyncVariantDispatch.ofSiblingImplementation
                    loggerFactory
                    dotnetRuntimeDirs
                    baseClassTypes
                    operation
                    method
                    constrained
                    found
                    state
        | MethodInfo.Metadata (_, _, MethodVariant.Ordinary)
        | MethodInfo.Synthesised _ ->

        let target =
            match
                AllConcreteTypes.findExistingConcreteType
                    state.ConcreteTypes
                    method.RequiredDeclaringType.Identity
                    method.DeclaringTypeGenerics
            with
            | Some target -> target
            | None ->
                failwith
                    $"%s{operation}: the interface declaring %s{method.Name}, which has been instantiated, is not registered"

        if (TypeSystemState.tryGetConcreteTypeInfo state constrained).IsNone then
            failwith $"%s{operation}: the constrained type %O{constrained} has no TypeDef row"

        let found (state : TypeSystemState) (on : ConcreteTypeHandle) body =
            let typeGenerics =
                match TypeSystemState.tryGetConcreteTypeInfo state on with
                | Some (ty, _) -> ty.Generics
                | None -> ImmutableArray.Empty

            VirtualImplementation.Found
                {
                    Definition = body
                    TypeGenerics = typeGenerics
                    MethodGenerics = method.Generics
                }

        match
            search
                loggerFactory
                dotnetRuntimeDirs
                baseClassTypes
                InterfaceMethodCaller.Call
                constrained
                target
                (DefaultInterfaceImplementation.definitionOf state method)
                state
        with
        | state, Error failure -> state, Error failure
        // A MethodImpl of the chain decides the call, so an order-dependent body is its answer.
        | state, Ok (InterfaceMethodSearch.OnChain (level, body)) ->
            state, Ok (found state level (DefaultInterfaceImplementation.certainOrRefuse body))
        | state, Ok (InterfaceMethodSearch.DefaultBody candidate) ->
            // The surviving candidate's body is the call's answer, so an order-dependent one is refused.
            let body = DefaultInterfaceImplementation.certainOrRefuse candidate.Body

            match body.Body with
            | MethodBody.Abstract -> state, Ok (VirtualImplementation.Reabstracted body)
            | MethodBody.Il _
            | MethodBody.AsyncIl _
            | MethodBody.MissingIl
            | MethodBody.InternalCall
            | MethodBody.PInvoke
            | MethodBody.RuntimeProvided _ -> state, Ok (found state candidate.Interface body)
        | state, Ok (InterfaceMethodSearch.Conflict candidates) ->
            // Which candidates conflict depends on their interfaces, not their bodies, so the call is
            // ambiguous whatever an order-dependent candidate's rows give (measured on .NET 10 and 11, one
            // and two such candidates). The bodies only name the conflict; an order-dependent candidate is
            // named by the body a read now finds.
            let named (candidate : DefaultInterfaceImplementation.Candidate) =
                match candidate.Body with
                | DefaultInterfaceImplementation.FoundBody.Certain body -> body
                | DefaultInterfaceImplementation.FoundBody.OrderDependent body -> body.Now

            state, Ok (VirtualImplementation.Ambiguous (candidates |> List.map named))
        | state, Ok (InterfaceMethodSearch.OwnBody (declaringType, body)) -> state, Ok (found state declaringType body)
        | state, Ok InterfaceMethodSearch.Nothing -> state, Ok VirtualImplementation.NotImplemented

    /// Resolve a `constrained.`-prefixed reference to a static abstract interface member down to
    /// the implementation the constrained type supplies, or to why there is none to run.
    ///
    /// Shared by `constrained. call` and `constrained. ldftn`, which pick their target the same
    /// way: CoreCLR routes both through `getCallInfo` with the constrained token, and the switch
    /// there is `pConstrainedResolvedToken != NULL && pMD->IsInterface() && pMD->IsStatic()`
    /// (`jitinterface.cpp`, `getCallInfo`). That test is computed before anything branches on
    /// `CORINFO_CALLINFO_LDFTN`, so the *method chosen* cannot differ between the two opcodes;
    /// what differs afterwards is only what the caller does with it.
    ///
    /// `opName` names the prefixed instruction (`constrained.call` / `Ldftn`), so a failure says
    /// which one hit it rather than always blaming `call`.
    ///
    /// The instance-receiver forms of the prefix (`CORINFO_DEREF_THIS` / `CORINFO_BOX_THIS`) are
    /// not implemented: Roslyn emits `constrained.` before `ldftn` only for static
    /// abstract interface members, and before `call`/`callvirt` the instance cases are handled by
    /// `executeCallvirt`'s own transformation. Anything else fails loudly here rather than being
    /// guessed at.
    ///
    /// A type the resolution reaches that does not bind is the failure, returned with what loaded
    /// before it.
    let resolveConstrainedStaticInterfaceMethod
        (loggerFactory : ILoggerFactory)
        (dotnetRuntimeDirs : TrustedPlatformAssemblies)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (opName : string)
        (constrainedTypeHandle : ConcreteTypeHandle)
        (methodToCall : WoofWare.PawPrint.MethodInfo<TypeDefn, GenericParamFromMetadata, TypeDefn>)
        (concretizedMethod : WoofWare.PawPrint.MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>)
        (state : TypeSystemState)
        : TypeSystemState * Result<ConstrainedStaticImplementation, TypeBindingFailure>
        =
        let methodDeclAssy =
            state._LoadedAssemblies.ByDefinitionName methodToCall.DeclaringAssemblyFullName

        let methodDeclType =
            methodDeclAssy.TypeDefs.[methodToCall.RequiredDeclaringType.Definition.Get]

        if not methodToCall.IsStatic || not methodDeclType.IsInterface then
            failwith
                $"%s{opName}: expected a static interface method, got %s{MethodOwner.describe methodToCall.Owner}::%s{methodToCall.Name}"

        match constrainedTypeHandle with
        | ConcreteTypeHandle.Concrete _ ->
            // Registration is checked eagerly, and separately from rendering: an unregistered
            // handle would otherwise surface as a confusing resolution failure below rather than
            // as the bookkeeping error it is.
            if (AllConcreteTypes.lookup constrainedTypeHandle state.ConcreteTypes).IsNone then
                failwith $"%s{opName}: constrained type handle %O{constrainedTypeHandle} is not registered"
        | ConcreteTypeHandle.OneDimArrayZero _
        | ConcreteTypeHandle.Array _
        | ConcreteTypeHandle.Byref _
        | ConcreteTypeHandle.Pointer _
        | ConcreteTypeHandle.FunctionPointer _
        | ConcreteTypeHandle.Continuation _ ->
            failwith
                $"%s{opName}: static interface dispatch for non-concrete constrained type %O{constrainedTypeHandle} is not implemented"

        let state, implementation =
            resolve loggerFactory dotnetRuntimeDirs baseClassTypes constrainedTypeHandle concretizedMethod state

        match implementation with
        | Error failure -> state, Error failure
        | Ok VirtualImplementation.NotOverridden ->
            failwith $"BUG: %s{opName}: static virtual dispatch of %s{methodToCall.Name} answered NotOverridden"
        | Ok VirtualImplementation.NotImplemented ->
            state, Ok (ConstrainedStaticImplementation.Fails (DispatchFailure.StaticNotImplemented concretizedMethod))
        | Ok (VirtualImplementation.Ambiguous candidates) ->
            state, Ok (ConstrainedStaticImplementation.Fails (DispatchFailure.Ambiguous candidates))
        | Ok (VirtualImplementation.Unmodelled reason) -> failwith $"%s{opName}: %s{reason}"
        | Ok (VirtualImplementation.Reabstracted reabstraction) when not reabstraction.IsStatic ->
            failwith
                $"%s{opName}: resolved non-static reabstraction %s{MethodOwner.describe reabstraction.Owner}::%s{reabstraction.Name}"
        | Ok (VirtualImplementation.Reabstracted reabstraction) ->
            state, Ok (ConstrainedStaticImplementation.Fails (DispatchFailure.Reabstracted reabstraction))
        | Ok (VirtualImplementation.Found implementation) when not implementation.Definition.IsStatic ->
            failwith
                $"%s{opName}: resolved non-static implementation %s{MethodOwner.describe implementation.Definition.Owner}::%s{implementation.Definition.Name}"
        | Ok (VirtualImplementation.Found implementation) ->
            match
                MethodConcretisation.concretizeMethodWithAllGenerics
                    loggerFactory
                    dotnetRuntimeDirs
                    baseClassTypes
                    implementation.TypeGenerics
                    implementation.Definition
                    implementation.MethodGenerics
                    state
            with
            | state, Error failure -> state, Error failure
            | state, Ok (implementation, declaringType) ->
                state, Ok (ConstrainedStaticImplementation.Runs (implementation, declaringType))
