namespace WoofWare.PawPrint

open System.Collections.Immutable
open System.Reflection.Metadata

/// Loading the assemblies a type definition's base-type chain runs through.
[<RequireQualifiedAccess>]
module BaseChainLoading =

    /// What is absent when resolving `typeRef`, a reference in `assembly`, reported `miss`: always the
    /// type it names, even where the miss is of a type enclosing that one. CoreCLR's exception names
    /// the reference it was loading.
    let private absent
        (assembly : DumpedAssembly)
        (typeRef : TypeRef)
        (miss : TypeResolutionMiss)
        : TypeResolutionMiss
        =
        // Ends, because a reference nested in itself resolves to no miss.
        let rec enclosing (names : string list) (typeRef : TypeRef) : string list =
            match typeRef.ResolutionScope with
            | TypeRefResolutionScope.TypeRef parent ->
                let parent = assembly.TypeRefs.[parent]

                let name =
                    if parent.Namespace = "" then
                        parent.Name
                    else
                        $"%s{parent.Namespace}.%s{parent.Name}"

                enclosing (name :: names) parent
            | TypeRefResolutionScope.Assembly _
            | TypeRefResolutionScope.ModuleDef _
            | TypeRefResolutionScope.ModuleRef _ -> names

        match enclosing [] typeRef, miss with
        | [], _ -> miss
        | names,
          (TypeResolutionMiss.TopLevelTypeAbsent (searchedIn, _, _) | TypeResolutionMiss.NestedTypeAbsent (searchedIn,
                                                                                                           _,
                                                                                                           _,
                                                                                                           _)) ->
            TypeResolutionMiss.NestedTypeAbsent (searchedIn, String.concat "+" names, typeRef.Namespace, typeRef.Name)

    let rec private ensureTypeRefResolved
        (loadAssembly : IAssemblyLoad)
        (assemblies : LoadedAssemblies)
        (sourceAssembly : DumpedAssembly)
        (typeRef : TypeRef)
        : LoadedAssemblies * Result<DumpedAssembly * TypeDefinitionHandle, BaseChainFailure>
        =
        match LoadedTypeResolution.resolveTypeRef assemblies sourceAssembly ImmutableArray.Empty typeRef with
        | TypeResolutionResult.Resolved (resolvedAssembly, _, resolvedType) ->
            assemblies, Ok (resolvedAssembly, resolvedType.TypeDefHandle)
        | TypeResolutionResult.NotFound miss ->
            assemblies, Error (BaseChainFailure.BaseTypeAbsent (absent sourceAssembly typeRef miss))
        | TypeResolutionResult.Unmodelled unmodelled -> assemblies, Error (BaseChainFailure.Unmodelled unmodelled)
        | TypeResolutionResult.FirstLoadAssy assemblyRef ->
            let handle, referencedIn = assemblyRef.Handle

            match loadAssembly.TryLoadAssembly assemblies referencedIn handle with
            | Error failure -> assemblies, Error (BaseChainFailure.LoadFailed failure)
            | Ok (newAssemblies, _) ->

            let newAssemblies =
                LoadedAssemblies.assertReferenceBound $"base type reference %s{typeRef.Name}" assemblyRef newAssemblies

            let refreshedSourceAssembly = newAssemblies.[sourceAssembly.Name]
            ensureTypeRefResolved loadAssembly newAssemblies refreshedSourceAssembly typeRef

    /// The definition a base type's TypeSpec names, if it is one that a base type may have: a
    /// `GENERICINST CLASS`. CoreCLR refuses any other before it loads the type the TypeSpec names
    /// (`ClassLoader::LoadApproxTypeThrowing`, clsload.cpp), so what lies beyond one is not walked.
    let private ensureTypeSpecResolved
        (loadAssembly : IAssemblyLoad)
        (assemblies : LoadedAssemblies)
        (sourceAssembly : DumpedAssembly)
        (typeSpec : TypeDefn)
        : LoadedAssemblies * Result<DumpedAssembly * TypeDefinitionHandle, BaseChainFailure>
        =
        // A custom modifier annotates the signature; the type definition being named is the
        // unmodified one, and CoreCLR reads each element type past any modifiers before it.
        let rec unmodified (ty : TypeDefn) : TypeDefn =
            match ty with
            | TypeDefn.Modified m -> unmodified m.Unmodified
            | ty -> ty

        let malformed () : LoadedAssemblies * Result<DumpedAssembly * TypeDefinitionHandle, BaseChainFailure> =
            assemblies,
            Error (
                BaseChainFailure.Unmodelled
                    {
                        Diagnostic =
                            $"a class in %s{sourceAssembly.DefinitionFullName} names its base type by a TypeSpec that is not an instantiation of a generic class, which CoreCLR refuses: %O{typeSpec}"
                    }
            )

        match unmodified typeSpec with
        | TypeDefn.GenericInstantiation (generic, _) ->
            match unmodified generic with
            | TypeDefn.FromDefinition (identity, SignatureTypeKind.Class) ->
                let resolvedAssembly = assemblies.ByDefinitionName identity.AssemblyFullName
                assemblies, Ok (resolvedAssembly, identity.TypeDefinition.Get)
            | TypeDefn.FromReference (typeRef, SignatureTypeKind.Class) ->
                ensureTypeRefResolved loadAssembly assemblies sourceAssembly typeRef
            | _ -> malformed ()
        | _ -> malformed ()

    /// <summary>
    /// Load the assemblies the base-type chain of <paramref name="handle"/>, a definition of
    /// <paramref name="assy"/>, runs through. <paramref name="visited"/> holds the definitions the
    /// walk has passed through on its way here, and <paramref name="bare"/> the generic one of them that
    /// a base type most recently named by its own token, without an instantiation.
    /// </summary>
    /// <remarks>
    /// This threads the <c>DumpedAssembly</c> itself rather than its <c>AssemblyName</c>, and
    /// deliberately so: <c>LoadedAssemblies</c> is keyed by definition <em>full name</em>, and
    /// <c>AssemblyName.FullName</c> re-formats that string from its components on every single
    /// access. This walk runs on the type-resolution hot path, so a lookup per link is not free.
    /// Each step already holds the assembly it needs — for a TypeDef link it is the same one, and
    /// for a TypeRef/TypeSpec link the resolver hands back the canonical instance.
    /// </remarks>
    let rec private ensureBaseTypeAssembliesLoaded
        (loadAssembly : IAssemblyLoad)
        (assemblies : LoadedAssemblies)
        (visited : ResolvedTypeIdentity list)
        (bare : ResolvedTypeIdentity option)
        (assy : DumpedAssembly)
        (handle : TypeDefinitionHandle)
        : LoadedAssemblies * BaseChainFailure option
        =
        let typeDef = assy.TypeDefs.[handle]
        let identity = typeDef.Identity

        // CoreCLR loads a generic parent's definition before the instantiation, so its recursion check
        // meets a definition again whatever arguments the chain spells: identities of definitions are
        // the right thing to compare. A list, because a chain is a handful of types long.
        if List.contains identity visited then
            assemblies, Some (BaseChainFailure.Circular identity)
        else

        let visited = identity :: visited

        // CoreCLR loads a base named by its own token before it refuses it for being generic
        // (`ClassLoader::LoadTypeDefThrowing`, clsload.cpp), so whatever fails further along the chain
        // is reported in preference, and so is a later base of this kind.
        let bareAfter (baseType : DumpedAssembly) (handle : TypeDefinitionHandle) : ResolvedTypeIdentity option =
            let baseType = baseType.TypeDefs.[handle]

            if baseType.Generics.IsEmpty then
                bare
            else
                Some baseType.Identity

        match typeDef.BaseType with
        | None ->
            match bare with
            | None -> assemblies, None
            | Some bare ->
                assemblies,
                Some (
                    BaseChainFailure.Unmodelled
                        {
                            Diagnostic =
                                $"a base type is named without its type arguments: %s{TypeLoadRefusal.describe (TypeLoadRefusal.UninstantiatedDefinition bare)}"
                        }
                )
        | Some (BaseTypeInfo.TypeDef baseHandle) ->
            ensureBaseTypeAssembliesLoaded loadAssembly assemblies visited (bareAfter assy baseHandle) assy baseHandle
        | Some (BaseTypeInfo.TypeRef baseHandle) ->
            let typeRef = assy.TypeRefs.[baseHandle]

            match ensureTypeRefResolved loadAssembly assemblies assy typeRef with
            | newAssemblies, Error failure -> newAssemblies, Some failure
            | newAssemblies, Ok (resolvedAssembly, resolvedHandle) ->
                ensureBaseTypeAssembliesLoaded
                    loadAssembly
                    newAssemblies
                    visited
                    (bareAfter resolvedAssembly resolvedHandle)
                    resolvedAssembly
                    resolvedHandle
        | Some (BaseTypeInfo.TypeSpec baseHandle) ->
            let typeSpec = assy.TypeSpecs.[baseHandle].Signature

            match ensureTypeSpecResolved loadAssembly assemblies assy typeSpec with
            | newAssemblies, Error failure -> newAssemblies, Some failure
            | newAssemblies, Ok (resolvedAssembly, resolvedHandle) ->
                ensureBaseTypeAssembliesLoaded loadAssembly newAssemblies visited bare resolvedAssembly resolvedHandle

    /// <summary>
    /// Load every assembly reachable from the base-type chain of the given type definition, or
    /// report the first reference that would not bind, or why CoreCLR refuses the chain.
    /// </summary>
    /// <remarks>
    /// <para><paramref name="assy"/> must be the canonical instance for the assembly which defines
    /// it.</para>
    /// <para>The returned load context carries every load the walk managed before it stopped, so a
    /// caller that adopts it on the failure path does not lose an assembly that really was read —
    /// which a guest can observe, since loaded assemblies are enumerable.</para>
    /// </remarks>
    let tryEnsureTypeDefinitionBaseAssembliesLoaded
        (loadAssembly : IAssemblyLoad)
        (assemblies : LoadedAssemblies)
        (assy : DumpedAssembly)
        (typeDefinitionHandle : TypeDefinitionHandle)
        : LoadedAssemblies * BaseChainFailure option
        =
        ensureBaseTypeAssembliesLoaded loadAssembly assemblies [] None assy typeDefinitionHandle
