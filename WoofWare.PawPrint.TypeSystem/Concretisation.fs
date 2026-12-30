namespace WoofWare.PawPrint

open System.Collections.Immutable
open System.Reflection
open System.Reflection.Metadata

/// High-level API for concretizing types
[<RequireQualifiedAccess>]
module Concretization =

    /// Helper to concretize an array of types, stopping at the first that fails
    let private concretizeTypeArray
        (ctx : TypeConcretization.ConcretizationContext<DumpedAssembly>)
        (loadAssembly : IAssemblyLoad)
        (assemblyFullName : string)
        (typeArgs : ImmutableArray<ConcreteTypeHandle>)
        (methodArgs : ImmutableArray<ConcreteTypeHandle>)
        (types : ImmutableArray<TypeDefn>)
        : Result<ImmutableArray<ConcreteTypeHandle>, TypeBindingFailure> *
          TypeConcretization.ConcretizationContext<DumpedAssembly>
        =
        let handles = ImmutableArray.CreateBuilder types.Length

        let rec go (ctx : TypeConcretization.ConcretizationContext<DumpedAssembly>) (i : int) =
            if i >= types.Length then
                Ok (handles.ToImmutable ()), ctx
            else
                match
                    TypeConcretization.concretizeType ctx loadAssembly assemblyFullName typeArgs methodArgs types.[i]
                with
                | Ok handle, ctx ->
                    handles.Add handle
                    go ctx (i + 1)
                | Error failure, ctx -> Error failure, ctx

        go ctx 0

    /// `ensureBaseAssembliesLoadedForConcreteHandle`, below, for a type the walk has reached at `position`,
    /// through fields of the value types `inProgress`.
    let rec private ensureLoadedAt
        (loadAssembly : IAssemblyLoad)
        (baseTypes : BaseClassTypes<DumpedAssembly>)
        (visited : System.Collections.Generic.HashSet<ConcreteTypeHandle>)
        (inProgress : Set<ConcreteTypeHandle>)
        (position : ByValuePosition)
        (assemblies : LoadedAssemblies)
        (concreteTypes : AllConcreteTypes)
        (handle : ConcreteTypeHandle)
        : LoadedAssemblies * AllConcreteTypes * TypeBindingFailure option
        =
        if inProgress.Contains handle then
            let ty = AllConcreteTypes.lookup handle concreteTypes |> Option.get
            assemblies, concreteTypes, Some (ByValueNesting.refusal ty)
        elif not (visited.Add handle) then
            assemblies, concreteTypes, None
        else
            match handle with
            // CoreLib defines each of these but `TypedReference` as a struct that holds itself.
            | ConcretePrimitive concreteTypes primitive when primitive <> PrimitiveType.TypedReference ->
                assemblies, concreteTypes, None
            | ConcreteTypeHandle.Byref _
            | ConcreteTypeHandle.Pointer _
            | ConcreteTypeHandle.OneDimArrayZero _
            | ConcreteTypeHandle.Array _
            | ConcreteTypeHandle.FunctionPointer _
            | ConcreteTypeHandle.Continuation _ ->
                // Terminal in zeroOf: see `ensureBaseAssembliesLoadedForConcreteHandle`.
                assemblies, concreteTypes, None
            | ConcreteTypeHandle.Concrete _ ->
                match AllConcreteTypes.lookup handle concreteTypes with
                | None -> assemblies, concreteTypes, None
                | Some concreteType ->
                    match
                        BaseChainLoading.tryEnsureTypeDefinitionBaseAssembliesLoaded
                            loadAssembly
                            assemblies
                            (assemblies.ByDefinitionName concreteType.AssemblyFullName)
                            concreteType.Definition.Get
                    with
                    | assemblies, Some failure ->
                        assemblies, concreteTypes, Some (TypeBindingFailure.ofBaseChain failure)
                    | assemblies, None ->

                    let outerAssembly = assemblies.ByDefinitionName concreteType.AssemblyFullName
                    let outerTypeDef = outerAssembly.TypeDefs.[concreteType.Definition.Get]

                    // Reference types terminate in zeroOf as null; fields (and,
                    // by extension, generic arguments only reachable via fields)
                    // are never inspected. Do NOT descend — descent into a
                    // reference type's generics or fields can loop forever on
                    // legal shapes such as `class Box<T> {}` used inside
                    // `struct S<T> { Box<S<S<T>>> F; }`.
                    if not (LoadedTypeInfo.isValueType baseTypes assemblies outerTypeDef) then
                        assemblies, concreteTypes, None
                    elif ByValueNesting.isEndless concreteType position then
                        assemblies, concreteTypes, Some (ByValueNesting.refusal concreteType)
                    else
                        // Value type: zeroOf recurses into every non-static
                        // instance field, so each field type's own base-chain
                        // assemblies must also be loaded. Concretize each
                        // field's TypeDefn under the outer type's generic
                        // context (this covers any generic-parameter uses
                        // inside the field type), then recurse.
                        let rec primeFields
                            (assemblies : LoadedAssemblies)
                            (concreteTypes : AllConcreteTypes)
                            (fields : FieldInfo<GenericParamFromMetadata, TypeDefn> list)
                            =
                            match fields with
                            | [] -> assemblies, concreteTypes, None
                            | field :: rest ->
                                let ctx : TypeConcretization.ConcretizationContext<DumpedAssembly> =
                                    {
                                        TypeConcretization.ConcretizationContext.ConcreteTypes = concreteTypes
                                        TypeConcretization.ConcretizationContext.LoadedAssemblies = assemblies
                                        TypeConcretization.ConcretizationContext.BaseTypes = baseTypes
                                    }

                                // Fields never carry method-level generics; the
                                // outer type's already-concretized generic
                                // arguments cover the field's substitution.
                                match
                                    TypeConcretization.concretizeType
                                        ctx
                                        loadAssembly
                                        concreteType.AssemblyFullName
                                        concreteType.Generics
                                        ImmutableArray.Empty
                                        field.Signature
                                with
                                | Error failure, ctx -> ctx.LoadedAssemblies, ctx.ConcreteTypes, Some failure
                                | Ok fieldHandle, ctx ->
                                    match
                                        ensureLoadedAt
                                            loadAssembly
                                            baseTypes
                                            visited
                                            (inProgress.Add handle)
                                            (ByValueNesting.field concreteType position field.Signature)
                                            ctx.LoadedAssemblies
                                            ctx.ConcreteTypes
                                            fieldHandle
                                    with
                                    | assemblies, concreteTypes, None -> primeFields assemblies concreteTypes rest
                                    | stopped -> stopped

                        // CoreCLR never looks at the type of a literal. If one is not static, zeroOf
                        // refuses the type that declares it.
                        outerTypeDef.Fields
                        |> List.filter (fun field -> not field.IsStatic && not field.IsInstanceLiteral)
                        |> primeFields assemblies concreteTypes

    /// Force-load every assembly needed for CliType.zeroOf to zero-initialise the
    /// given concrete handle. zeroOf calls LoadedTypeInfo.isValueType on the top
    /// type to decide between a zeroed value-type layout and a null reference; if
    /// the type turns out to be a value type, zeroOf recursively zeros each
    /// non-static field, which repeats the same isValueType decision on the field
    /// type. Every one of those isValueType walks fails hard if a TypeRef along
    /// its base chain points at an assembly which has not yet been loaded.
    ///
    /// This helper mirrors zeroOf's traversal exactly:
    ///   * Byref/Pointer/Array/OneDimArrayZero/FunctionPointer wrapper handles
    ///     terminate in zeroOf without inspecting their component types, so we
    ///     don't recurse into them here either. Recursing would follow paths
    ///     zeroOf never takes, and — for recursively constructed but legal types
    ///     such as `struct S<T> { S<S<T>>[] Items; }` — that expansion would
    ///     stack-overflow because every synthesised instantiation is a distinct
    ///     handle the visited-set can't collapse.
    ///   * A nominal reference type also terminates in zeroOf (as `ObjectRef
    ///     None`), so once we've loaded its own base chain we stop; we do NOT
    ///     recurse into its generic arguments or fields.
    ///   * A nominal value type is the only case where zeroOf recurses into
    ///     fields. Each non-static field's TypeDefn is concretized under the
    ///     outer type's generic context (that's how generic-parameter
    ///     substitution happens) and then walked. Generic arguments only need
    ///     priming to the extent they surface as field types, so we don't visit
    ///     them separately.
    ///
    /// concretizeMethod calls this on every ConcreteTypeHandle a subsequent
    /// zeroOf could encounter for a given method — locals, parameter and return
    /// types, plus the method's own and declaring type's generic arguments,
    /// which some intrinsics feed directly into cliTypeZeroOfHandle. A single
    /// `visited` set is shared across the sweep so no handle is walked twice.
    ///
    /// Stops at the first type that does not bind, or that holds a value of itself, and returns why, with
    /// what was loaded and registered before it.
    let ensureBaseAssembliesLoadedForConcreteHandle
        (loadAssembly : IAssemblyLoad)
        (baseTypes : BaseClassTypes<DumpedAssembly>)
        (visited : System.Collections.Generic.HashSet<ConcreteTypeHandle>)
        (assemblies : LoadedAssemblies)
        (concreteTypes : AllConcreteTypes)
        (handle : ConcreteTypeHandle)
        : LoadedAssemblies * AllConcreteTypes * TypeBindingFailure option
        =
        ensureLoadedAt loadAssembly baseTypes visited Set.empty ByValueNesting.start assemblies concreteTypes handle

    /// Concretize a method's declaring type at `typeArgs`, and check the method's instantiation
    /// `methodArgs` as CoreCLR does before it creates the instantiated method: the first half of
    /// `concretizeMethod`, returning the declaring type's handle.
    ///
    /// `typeArgs` instantiates the declaring type and must have exactly one handle per generic
    /// parameter it declares (counting those a nested type inherits from its declaring types);
    /// any other length fails. A non-generic declaring type reads nothing from `typeArgs`.
    /// `methodArgs` is the method's instantiation, and each of its handles must be interned in `ctx`.
    ///
    /// A type the declaring type names that does not bind is the result's failure, with what was
    /// loaded and registered before it. So is an instantiation CoreCLR refuses to create: one with a
    /// handle other than one per generic parameter of the method, or with a byref,
    /// `TypedReference`, `void`, pointer or function-pointer argument. A generic method named with
    /// no instantiation at all is not such an instantiation, and a caller must not pass it here as
    /// an empty `methodArgs`.
    let concretizeMethodDeclaringType
        (ctx : AllConcreteTypes)
        (loadAssembly : IAssemblyLoad)
        (assemblies : LoadedAssemblies)
        (baseTypes : BaseClassTypes<DumpedAssembly>)
        (method : WoofWare.PawPrint.MethodInfo<'ty, GenericParamFromMetadata, TypeDefn>)
        (typeArgs : ImmutableArray<ConcreteTypeHandle>)
        (methodArgs : ImmutableArray<ConcreteTypeHandle>)
        : Result<ConcreteTypeHandle, TypeBindingFailure> * AllConcreteTypes * LoadedAssemblies
        =

        // Concretization walks the declaring type's metadata throughout -- its base-type closure, its
        // TypeDef row, its instantiation -- so it cannot proceed without one. A method minted by
        // `Reflection.Emit` never arrives here: nothing concretizes it, because its signature and
        // body are concretized directly from the registry at the point it is invoked.
        let declaringType =
            MethodOwner.requireDeclaringType "concretizing a method" method.Owner

        // Ensure base type assemblies are loaded for the declaring type
        match
            BaseChainLoading.tryEnsureTypeDefinitionBaseAssembliesLoaded
                loadAssembly
                assemblies
                (assemblies.ByDefinitionName declaringType.AssemblyFullName)
                declaringType.Definition.Get
        with
        | assemblies, Some failure -> Error (TypeBindingFailure.ofBaseChain failure), ctx, assemblies
        | assemblies, None ->

        let concCtx =
            {
                TypeConcretization.ConcretizationContext.ConcreteTypes = ctx
                TypeConcretization.ConcretizationContext.LoadedAssemblies = assemblies
                TypeConcretization.ConcretizationContext.BaseTypes = baseTypes
            }

        // First, we need to create a TypeDefn for the declaring type with its generics instantiated
        let declaringTypeDefn =
            if declaringType.Generics.IsEmpty then
                // Non-generic type - determine the SignatureTypeKind
                let assy = concCtx.LoadedAssemblies.ByDefinitionName declaringType.AssemblyFullName
                let arg = assy.TypeDefs.[declaringType.Definition.Get]

                let signatureTypeKind =
                    LoadedTypeInfo.signatureTypeKind baseTypes concCtx.LoadedAssemblies arg

                TypeDefn.FromDefinition (declaringType.Identity, signatureTypeKind)
            else
                // Generic type - create a GenericInstantiation
                let assy = concCtx.LoadedAssemblies.ByDefinitionName declaringType.AssemblyFullName
                let arg = assy.TypeDefs.[declaringType.Definition.Get]

                let signatureTypeKind =
                    LoadedTypeInfo.signatureTypeKind baseTypes concCtx.LoadedAssemblies arg

                let baseType = TypeDefn.FromDefinition (declaringType.Identity, signatureTypeKind)

                let genericArgsLength = declaringType.Generics.Length

                // Exactly one argument per parameter. A longer list is refused rather than
                // truncated: its prefix would be the wrong instantiation whenever the caller had a
                // derived type's arguments in hand, and nothing downstream could tell.
                if genericArgsLength <> typeArgs.Length then
                    failwith
                        $"Method %s{method.Name} is declared on %s{declaringType.Namespace}.%s{declaringType.Name} in %s{declaringType.AssemblyFullName}, which declares %d{genericArgsLength} generic parameter(s), but %d{typeArgs.Length} type argument(s) were supplied"

                let genericArgs =
                    Array.init genericArgsLength TypeDefn.GenericTypeParameter
                    |> ImmutableArray.CreateRange

                TypeDefn.GenericInstantiation (baseType, genericArgs)

        let stopped (failure : TypeBindingFailure) (ctx : TypeConcretization.ConcretizationContext<DumpedAssembly>) =
            Error failure, ctx.ConcreteTypes, ctx.LoadedAssemblies

        // Concretize the declaring type
        match
            TypeConcretization.concretizeType
                concCtx
                loadAssembly
                declaringType.AssemblyFullName
                typeArgs
                methodArgs
                declaringTypeDefn
        with
        | Error failure, concCtx -> stopped failure concCtx
        | Ok declaringHandle, concCtx ->

        // CoreCLR checks the method's instantiation once its arguments and declaring type are loaded,
        // and before it reads the method's signature
        // (`MethodDesc::FindOrCreateAssociatedMethodDesc`, genmeth.cpp). Both faults raise the
        // same exception; the arity is tested first, as there.
        let fault =
            if method.Generics.Length <> methodArgs.Length then
                Some (MethodInstantiationFault.Arity (method.Generics.Length, methodArgs.Length))
            else
                AllConcreteTypes.malformedArgument baseTypes concCtx.ConcreteTypes methodArgs
                |> Option.map MethodInstantiationFault.Argument

        match fault with
        | Some fault ->
            stopped
                (TypeBindingFailure.Refused (
                    TypeLoadRefusal.InvalidMethodInstantiation (declaringType.Identity, method.Name, fault)
                ))
                concCtx
        | None -> Ok declaringHandle, concCtx.ConcreteTypes, concCtx.LoadedAssemblies

    /// Concretize the signature and generics of `method`, whose declaring type
    /// `concretizeMethodDeclaringType` concretised at `typeArgs` as `declaringHandle` and whose
    /// instantiation `methodArgs` it checked: the second half of `concretizeMethod`. Its locals are
    /// left as its local signature spells them, for `concretizeLocals`.
    ///
    /// A type the signature names that does not bind is the result's failure, with what was loaded
    /// and registered before it.
    let concretizeMethodSignatureOn
        (ctx : AllConcreteTypes)
        (loadAssembly : IAssemblyLoad)
        (assemblies : LoadedAssemblies)
        (baseTypes : BaseClassTypes<DumpedAssembly>)
        (method : WoofWare.PawPrint.MethodInfo<'ty, GenericParamFromMetadata, TypeDefn>)
        (typeArgs : ImmutableArray<ConcreteTypeHandle>)
        (methodArgs : ImmutableArray<ConcreteTypeHandle>)
        (declaringHandle : ConcreteTypeHandle)
        : Result<
              WoofWare.PawPrint.MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>,
              TypeBindingFailure
           > *
          AllConcreteTypes *
          LoadedAssemblies
        =
        let declaringType =
            MethodOwner.requireDeclaringType "concretizing a method's signature" method.Owner

        let concCtx =
            {
                TypeConcretization.ConcretizationContext.ConcreteTypes = ctx
                TypeConcretization.ConcretizationContext.LoadedAssemblies = assemblies
                TypeConcretization.ConcretizationContext.BaseTypes = baseTypes
            }

        let concretizedDeclaringType =
            match AllConcreteTypes.lookup declaringHandle ctx with
            | Some concrete -> concrete
            | None ->
                failwith
                    $"BUG: concretizeMethodSignatureOn was given declaring type handle %O{declaringHandle} for %s{method.Name}, which is not registered"

        let stopped (failure : TypeBindingFailure) (ctx : TypeConcretization.ConcretizationContext<DumpedAssembly>) =
            Error failure, ctx.ConcreteTypes, ctx.LoadedAssemblies

        // Concretize signature
        match
            TypeConcretization.concretizeMethodSignature
                concCtx
                loadAssembly
                declaringType.AssemblyFullName
                typeArgs
                methodArgs
                method.Signature
        with
        | Error failure, concCtx -> stopped failure concCtx
        | Ok signature, concCtx ->

        // Map generics to handles
        let genericHandles =
            method.Generics
            |> ImmutableArray.map (fun (gp, md) -> methodArgs.[gp.SequenceNumber])

        // Concretization rewrites only the universal facts — declaring type, generics,
        // signature — so whichever tail the method carries passes through untouched.
        let concretizedMethod : MethodInfo<_, _, _> =
            method
            |> MethodInfo.mapCore (fun core ->
                {
                    Owner = MethodOwner.DeclaredOn concretizedDeclaringType
                    Name = core.Name
                    Body = core.Body
                    Generics = genericHandles
                    Signature = signature
                    IsStatic = core.IsStatic
                }
            )

        // Every ConcreteTypeHandle this method emits is subsequently fed to
        // CliType.zeroOf: each parameter handle when the caller coerces arguments before invoke
        // (IlMachineStateExecution.callMethod), and the return handle when a
        // non-void method returns (IlMachineThreadState.ret). Some intrinsics
        // — Unsafe.SizeOf<T>, Span<T>.Clear, and their siblings — also feed
        // handles from MethodInfo.Generics and DeclaringType.Generics directly
        // into zeroOf without those handles ever appearing in the signature.
        // zeroOf's base-type walk crashes if a TypeRef along the chain points
        // at an unloaded assembly, so we make sure every such assembly is
        // loaded now — while we still hold the IAssemblyLoad capability —
        // rather than deferring to the effectful edge that only sees a strict
        // assembly-dictionary.
        let visited = System.Collections.Generic.HashSet<ConcreteTypeHandle> ()

        let rec prime
            (assemblies : LoadedAssemblies)
            (concreteTypes : AllConcreteTypes)
            (handles : ConcreteTypeHandle list)
            =
            match handles with
            | [] -> Ok concretizedMethod, concreteTypes, assemblies
            | h :: rest ->
                match
                    ensureBaseAssembliesLoadedForConcreteHandle
                        loadAssembly
                        baseTypes
                        visited
                        assemblies
                        concreteTypes
                        h
                with
                | assemblies, concreteTypes, None -> prime assemblies concreteTypes rest
                | assemblies, concreteTypes, Some failure -> Error failure, concreteTypes, assemblies

        let returnHandles =
            match signature.ReturnType with
            | MethodReturnType.Void -> []
            | MethodReturnType.Returns h -> [ h ]

        // Parameters, the return; then the method-level generic arguments (Unsafe.SizeOf<T> etc read
        // T here) and the declaring type's (Span<T>.Clear etc read T here). The locals are primed
        // by `concretizeLocals`.
        signature.ParameterTypes
        @ returnHandles
        @ List.ofSeq genericHandles
        @ List.ofSeq concretizedDeclaringType.Generics
        |> prime concCtx.LoadedAssemblies concCtx.ConcreteTypes


    /// Concretize a method's declaring type, signature and generics. Its locals are left as its
    /// local signature spells them, for `concretizeLocals`: CoreCLR loads them when it compiles the
    /// method, not when it binds a call to it.
    ///
    /// `typeArgs` instantiates the declaring type and must have exactly one handle per generic
    /// parameter it declares (counting those a nested type inherits from its declaring types);
    /// any other length fails. A non-generic declaring type reads nothing from `typeArgs`.
    /// `methodArgs` is the method's instantiation, and each of its handles must be interned in `ctx`.
    ///
    /// A type the method names that does not bind is the result's failure, with what was loaded
    /// and registered before it. So is an instantiation CoreCLR refuses to create: one with a
    /// handle other than one per generic parameter of the method, or with a byref,
    /// `TypedReference`, `void`, pointer or function-pointer argument. A generic method named with
    /// no instantiation at all is not such an instantiation, and a caller must not pass it here as
    /// an empty `methodArgs`.
    let concretizeMethod
        (ctx : AllConcreteTypes)
        (loadAssembly : IAssemblyLoad)
        (assemblies : LoadedAssemblies)
        (baseTypes : BaseClassTypes<DumpedAssembly>)
        (method : WoofWare.PawPrint.MethodInfo<'ty, GenericParamFromMetadata, TypeDefn>)
        (typeArgs : ImmutableArray<ConcreteTypeHandle>)
        (methodArgs : ImmutableArray<ConcreteTypeHandle>)
        : Result<
              WoofWare.PawPrint.MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>,
              TypeBindingFailure
           > *
          AllConcreteTypes *
          LoadedAssemblies
        =
        match concretizeMethodDeclaringType ctx loadAssembly assemblies baseTypes method typeArgs methodArgs with
        | Error failure, ctx, assemblies -> Error failure, ctx, assemblies
        | Ok declaringHandle, ctx, assemblies ->
            concretizeMethodSignatureOn ctx loadAssembly assemblies baseTypes method typeArgs methodArgs declaringHandle

    /// Concretize the locals of `method`, a method `concretizeMethod` instantiated, against that
    /// instantiation, in slot order; and load every assembly the base chain of each names, as
    /// `concretizeMethod` does for its signature, since a frame zeroes each local. This is what
    /// CoreCLR loads when it compiles the method. A method with no IL body, or no locals, has none.
    /// `method` must not carry runtime-async IL (`MethodBody.AsyncIl`), which a frame is given only as
    /// an IL body (`IlMachineStateExecution.frameBody`).
    ///
    /// A type a local names that does not bind is the result's failure, with what was loaded and
    /// registered before it.
    let concretizeLocals
        (ctx : AllConcreteTypes)
        (loadAssembly : IAssemblyLoad)
        (assemblies : LoadedAssemblies)
        (baseTypes : BaseClassTypes<DumpedAssembly>)
        (method : WoofWare.PawPrint.MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>)
        : Result<ImmutableArray<ConcreteTypeHandle>, TypeBindingFailure> * AllConcreteTypes * LoadedAssemblies
        =
        let locals =
            match method.Body with
            | MethodBody.Il body -> body.LocalVars
            | MethodBody.AsyncIl _ ->
                failwith
                    $"BUG: asked for the locals of %O{method}, whose body is runtime-async IL; a frame runs that IL only once IlMachineStateExecution.frameBody has given it to the frame as an IL body, and the locals to ask for are those of the method frameBody returns"
            | MethodBody.InternalCall
            | MethodBody.PInvoke
            | MethodBody.RuntimeProvided _
            | MethodBody.Abstract
            | MethodBody.MissingIl -> None

        match locals with
        | None -> Ok ImmutableArray.Empty, ctx, assemblies
        | Some vars ->

        let concCtx =
            {
                TypeConcretization.ConcretizationContext.ConcreteTypes = ctx
                TypeConcretization.ConcretizationContext.LoadedAssemblies = assemblies
                TypeConcretization.ConcretizationContext.BaseTypes = baseTypes
            }

        match
            concretizeTypeArray
                concCtx
                loadAssembly
                method.DeclaringAssemblyFullName
                method.DeclaringTypeGenerics
                method.Generics
                vars
        with
        | Error failure, concCtx -> Error failure, concCtx.ConcreteTypes, concCtx.LoadedAssemblies
        | Ok handles, concCtx ->

        let visited = System.Collections.Generic.HashSet<ConcreteTypeHandle> ()

        let rec prime
            (assemblies : LoadedAssemblies)
            (concreteTypes : AllConcreteTypes)
            (rest : ConcreteTypeHandle list)
            =
            match rest with
            | [] -> Ok handles, concreteTypes, assemblies
            | handle :: rest ->
                match
                    ensureBaseAssembliesLoadedForConcreteHandle
                        loadAssembly
                        baseTypes
                        visited
                        assemblies
                        concreteTypes
                        handle
                with
                | assemblies, concreteTypes, None -> prime assemblies concreteTypes rest
                | assemblies, concreteTypes, Some failure -> Error failure, concreteTypes, assemblies

        prime concCtx.LoadedAssemblies concCtx.ConcreteTypes (List.ofSeq handles)

    let rec concreteHandleToTypeDefn
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (handle : ConcreteTypeHandle)
        (concreteTypes : AllConcreteTypes)
        (assemblies : LoadedAssemblies)
        : TypeDefn
        =
        match handle with
        | ConcreteTypeHandle.Byref elementHandle ->
            let elementType =
                concreteHandleToTypeDefn baseClassTypes elementHandle concreteTypes assemblies

            TypeDefn.Byref elementType
        | ConcreteTypeHandle.Pointer elementHandle ->
            let elementType =
                concreteHandleToTypeDefn baseClassTypes elementHandle concreteTypes assemblies

            TypeDefn.Pointer elementType
        | ConcreteTypeHandle.OneDimArrayZero elementHandle ->
            let elementType =
                concreteHandleToTypeDefn baseClassTypes elementHandle concreteTypes assemblies

            TypeDefn.OneDimensionalArrayLowerBoundZero elementType
        | ConcreteTypeHandle.Array (elementHandle, rank) ->
            let elementType =
                concreteHandleToTypeDefn baseClassTypes elementHandle concreteTypes assemblies

            TypeDefn.Array (elementType, rank)
        | ConcreteTypeHandle.FunctionPointer signature ->
            let _, mapped =
                TypeMethodSignature.map
                    ()
                    (fun () h -> (), concreteHandleToTypeDefn baseClassTypes h concreteTypes assemblies)
                    signature

            TypeDefn.FunctionPointer mapped
        | ConcreteTypeHandle.Continuation layout ->
            // A continuation type has no metadata, so no signature can name it.
            failwith
                $"BUG: asked for the TypeDefn of %O{layout}, a continuation type the runtime makes with no metadata"
        | ConcreteTypeHandle.Concrete _ ->
            match AllConcreteTypes.tryTypeInfo assemblies concreteTypes handle with
            | None -> failwith "Logic error: handle not found"
            | Some (concreteType, typeDef) ->

            // Determine SignatureTypeKind
            let signatureTypeKind =
                LoadedTypeInfo.signatureTypeKind baseClassTypes assemblies typeDef

            if concreteType.Generics.IsEmpty then
                TypeDefn.FromDefinition (concreteType.Identity, signatureTypeKind)
            else
                // Recursively convert generic arguments
                let genericArgs =
                    concreteType.Generics
                    |> ImmutableArray.map (fun h -> concreteHandleToTypeDefn baseClassTypes h concreteTypes assemblies)

                let baseDef = TypeDefn.FromDefinition (concreteType.Identity, signatureTypeKind)

                TypeDefn.GenericInstantiation (baseDef, genericArgs)
