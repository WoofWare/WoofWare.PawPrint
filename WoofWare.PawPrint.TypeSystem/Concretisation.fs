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

        // The interpreter goes on to need the layout of each of these types: a parameter's to coerce the
        // argument to it, the return type's likewise, and those of the method's and the declaring type's
        // generic arguments because some intrinsics (`Unsafe.SizeOf<T>`, `Span<T>.Clear`) ask about one
        // that is nowhere in the signature. Some of what asks can only read, so whatever the layouts need
        // is loaded and registered now.
        let returnHandles =
            match signature.ReturnType with
            | MethodReturnType.Void -> []
            | MethodReturnType.Returns h -> [ h ]

        match
            signature.ParameterTypes
            @ returnHandles
            @ List.ofSeq genericHandles
            @ List.ofSeq concretizedDeclaringType.Generics
            |> TypeLayout.prepare loadAssembly baseTypes concCtx.ConcreteTypes concCtx.LoadedAssemblies
        with
        | Ok (), concreteTypes, assemblies -> Ok concretizedMethod, concreteTypes, assemblies
        | Error failure, concreteTypes, assemblies -> Error failure, concreteTypes, assemblies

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
    /// instantiation, in slot order; and load and register what laying each out needs, as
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

        match
            TypeLayout.prepare
                loadAssembly
                baseTypes
                concCtx.ConcreteTypes
                concCtx.LoadedAssemblies
                (List.ofSeq handles)
        with
        | Ok (), concreteTypes, assemblies -> Ok handles, concreteTypes, assemblies
        | Error failure, concreteTypes, assemblies -> Error failure, concreteTypes, assemblies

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
