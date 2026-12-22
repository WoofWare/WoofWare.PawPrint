namespace WoofWare.PawPrint

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Collections.Immutable
open System.Diagnostics
open System.IO
open System.Reflection
open System.Reflection.Metadata
open System.Reflection.Metadata.Ecma335
open System.Reflection.PortableExecutable
open Microsoft.Extensions.Logging
open Microsoft.FSharp.Core

/// <summary>
/// Resolve a type name to its definition using only the assemblies already loaded.
/// </summary>
/// <remarks>
/// Where the answer lies in an assembly that has not been loaded, the result is
/// <c>TypeResolutionResult.FirstLoadAssy</c> naming the reference to bind, and the caller loads it
/// and asks again; <c>TypeResolution</c> is that loop. Type forwarders are followed.
/// </remarks>
[<RequireQualifiedAccess>]
module LoadedTypeResolution =
    /// A metadata row that resolving a name passes through on its way to a definition, by the full name
    /// of the assembly holding it.
    [<RequireQualifiedAccess>]
    type private Row =
        | ExportedType of assembly : string * ExportedTypeHandle
        | TypeReference of assembly : string * TypeReferenceHandle

    // Where a row leads depends on nothing but the row, so a resolution that returns to one it is
    // still resolving would go round for ever: assemblies that forward a name to one another, or a
    // row nested in itself. CoreCLR gives up on a forwarder chain after 1024 hops, and finds nothing.
    let private neverArrives (row : Row) : TypeResolutionResult =
        let row =
            match row with
            | Row.ExportedType (assembly, handle) ->
                $"exported type 0x%08x{MetadataTokens.GetToken (ExportedTypeHandle.op_Implicit handle : EntityHandle)} of %s{assembly}"
            | Row.TypeReference (assembly, handle) ->
                $"type reference 0x%08x{MetadataTokens.GetToken (TypeReferenceHandle.op_Implicit handle : EntityHandle)} of %s{assembly}"

        TypeResolutionResult.Unmodelled
            {
                Diagnostic = $"%s{row} never arrives at a definition: following it leads back to it"
            }

    let private resolveDefinedType
        (genericArgs : ImmutableArray<TypeDefn>)
        (assy : DumpedAssembly)
        (ty : TypeInfo<GenericParamFromMetadata, TypeDefn>)
        : TypeResolutionResult
        =
        TypeResolutionResult.Resolved (
            assy,
            ResolvedTypeIdentity.ofDefinitionInAssembly assy.DefinitionFullName ty.TypeDefHandle,
            TypeInfo.applyGenericArgs genericArgs ty
        )

    let rec private resolveTopLevelTypeInAssembly
        (assemblies : LoadedAssemblies)
        (visited : Row list)
        (genericArgs : ImmutableArray<TypeDefn>)
        (assy : DumpedAssembly)
        (ns : string option)
        (name : string)
        : TypeResolutionResult
        =
        let nsString = ns |> Option.defaultValue ""

        match assy.TryGetTopLevelTypeDef nsString name with
        | Some typeDef -> resolveDefinedType genericArgs assy typeDef
        | None ->
            match assy.TryGetTopLevelExportedType ns name with
            | Some export -> followExport visited assy assemblies genericArgs export
            | None ->
                TypeResolutionMiss.TopLevelTypeAbsent (assy.DefinitionFullName, ns, name)
                |> TypeResolutionResult.NotFound

    // No exported-type fallback is needed here (unlike resolveTopLevelTypeInAssembly).
    // This function is only reached after the parent TypeRef has been fully resolved through
    // any forwarding chains, so `assy` is the assembly that *defines* the declaring type.
    // ECMA-335 requires nested types to reside in the same assembly as their declaring type,
    // so the child must be a local TypeDef here.
    // Nested *forwarded* types (ExportedTypeData.ParentExportedType) are handled by a
    // separate code path: followExport -> resolveExportedTypeByChain.
    and private resolveNestedTypeInAssembly
        (assemblies : LoadedAssemblies)
        (genericArgs : ImmutableArray<TypeDefn>)
        (assy : DumpedAssembly)
        (declaringType : ResolvedTypeIdentity)
        (childNamespace : string)
        (childName : string)
        : TypeResolutionResult
        =
        match assy.TryGetNestedTypeDef declaringType.TypeDefinition.Get childNamespace childName with
        | Some typeDef -> resolveDefinedType genericArgs assy typeDef
        | None ->
            TypeResolutionMiss.NestedTypeAbsent (
                assy.DefinitionFullName,
                Assembly.fullName assy declaringType,
                childNamespace,
                childName
            )
            |> TypeResolutionResult.NotFound

    and private resolveTypeRefInAssembly
        (assemblies : LoadedAssemblies)
        (visited : Row list)
        (genericArgs : ImmutableArray<TypeDefn>)
        (referencedInAssembly : DumpedAssembly)
        (typeRefHandle : TypeReferenceHandle)
        : TypeResolutionResult
        =
        let row = Row.TypeReference (referencedInAssembly.DefinitionFullName, typeRefHandle)

        if List.contains row visited then
            neverArrives row
        else

        let target = referencedInAssembly.TypeRefs.[typeRefHandle]
        followTypeRef (row :: visited) assemblies referencedInAssembly genericArgs target

    and private resolveExportedTypeByChain
        (targetAssembly : DumpedAssembly)
        (resolvedParent : ResolvedTypeIdentity option)
        (exportedType : WoofWare.PawPrint.ExportedType)
        : Result<ResolvedTypeIdentity, TypeResolutionMiss>
        =
        match resolvedParent with
        | Some parent ->
            // The row's own namespace, as CoreCLR hashes it (`ComputeHashFunctionWithExportedType`,
            // classhash.cpp).
            let ns = exportedType.Namespace |> Option.defaultValue ""

            match targetAssembly.TryGetNestedTypeDef parent.TypeDefinition.Get ns exportedType.Name with
            | Some nested ->
                ResolvedTypeIdentity.ofDefinitionInAssembly targetAssembly.DefinitionFullName nested.TypeDefHandle
                |> Ok
            | None ->
                TypeResolutionMiss.NestedTypeAbsent (
                    targetAssembly.DefinitionFullName,
                    Assembly.fullName targetAssembly parent,
                    ns,
                    exportedType.Name
                )
                |> Error
        | None ->
            let nsString = exportedType.Namespace |> Option.defaultValue ""

            match targetAssembly.TryGetTopLevelTypeDef nsString exportedType.Name with
            | Some topLevel ->
                ResolvedTypeIdentity.ofDefinitionInAssembly targetAssembly.DefinitionFullName topLevel.TypeDefHandle
                |> Ok
            | None ->
                TypeResolutionMiss.TopLevelTypeAbsent (
                    targetAssembly.DefinitionFullName,
                    exportedType.Namespace,
                    exportedType.Name
                )
                |> Error

    and private followExport
        (visited : Row list)
        (fromAssembly : DumpedAssembly)
        (assemblies : LoadedAssemblies)
        (genericArgs : ImmutableArray<TypeDefn>)
        (ty : WoofWare.PawPrint.ExportedType)
        : TypeResolutionResult
        =
        let row = Row.ExportedType (fromAssembly.DefinitionFullName, ty.Handle)

        if List.contains row visited then
            neverArrives row
        else

        let visited = row :: visited

        match ty.Data with
        | ExportedTypeData.ForwardsTo assyRef ->
            let assyRef = fromAssembly.AssemblyReferences.[assyRef]

            match assemblies.TryResolveReference assyRef with
            | None -> TypeResolutionResult.FirstLoadAssy assyRef
            | Some toAssy -> resolveTopLevelTypeInAssembly assemblies visited genericArgs toAssy ty.Namespace ty.Name
        | ExportedTypeData.ParentExportedType parentExport ->
            let parent = fromAssembly.ExportedTypes.[parentExport]

            // As with a TypeRef's declaring type, only the parent's identity is wanted.
            match followExport visited fromAssembly assemblies ImmutableArray.Empty parent with
            | TypeResolutionResult.FirstLoadAssy assyRef -> TypeResolutionResult.FirstLoadAssy assyRef
            | TypeResolutionResult.NotFound miss -> TypeResolutionResult.NotFound miss
            | TypeResolutionResult.Unmodelled unmodelled -> TypeResolutionResult.Unmodelled unmodelled
            | TypeResolutionResult.Resolved (targetAssembly, parentIdentity, _) ->

            match resolveExportedTypeByChain targetAssembly (Some parentIdentity) ty with
            | Error miss -> TypeResolutionResult.NotFound miss
            | Ok identity ->
                let typeDef = Assembly.resolveTypeIdentityDefinition targetAssembly identity
                TypeResolutionResult.Resolved (targetAssembly, identity, TypeInfo.applyGenericArgs genericArgs typeDef)
        | ExportedTypeData.AssemblyFile _ ->
            TypeResolutionResult.Unmodelled
                {
                    Diagnostic =
                        sprintf
                            "AssemblyFile exported types are not yet supported while resolving %A from %s"
                            ty.Handle
                            fromAssembly.DefinitionFullName
                }

    and private followTypeRef
        (visited : Row list)
        (assemblies : LoadedAssemblies)
        (referencedInAssembly : DumpedAssembly)
        (genericArgs : ImmutableArray<TypeDefn>)
        (target : TypeRef)
        : TypeResolutionResult
        =
        match target.ResolutionScope with
        | TypeRefResolutionScope.Assembly r ->
            match referencedInAssembly.AssemblyReferences.TryGetValue r with
            | false, _ ->
                TypeResolutionResult.Unmodelled
                    {
                        Diagnostic =
                            sprintf
                                "AssemblyReferenceHandle %A not found in assembly %s. Available references: %A"
                                r
                                referencedInAssembly.DefinitionFullName
                                (referencedInAssembly.AssemblyReferences.Keys |> Seq.toList)
                    }
            | true, assemblyRef ->

            match assemblies.TryResolveReference assemblyRef with
            | None -> TypeResolutionResult.FirstLoadAssy assemblyRef
            | Some assy ->
                resolveTopLevelTypeInAssembly assemblies visited genericArgs assy (Some target.Namespace) target.Name
        | TypeRefResolutionScope.TypeRef parent ->
            // Only the declaring type's identity is wanted, so it is resolved open: the arguments
            // belong to the nested type, whose parameter list includes the declaring type's.
            match resolveTypeRefInAssembly assemblies visited ImmutableArray.Empty referencedInAssembly parent with
            | TypeResolutionResult.FirstLoadAssy assyRef -> TypeResolutionResult.FirstLoadAssy assyRef
            | TypeResolutionResult.NotFound miss -> TypeResolutionResult.NotFound miss
            | TypeResolutionResult.Unmodelled unmodelled -> TypeResolutionResult.Unmodelled unmodelled
            | TypeResolutionResult.Resolved (targetAssembly, parentIdentity, _) ->
                // The TypeRef's own namespace, as CoreCLR hashes it (`ComputeHashFunctionWithTypeRef`,
                // classhash.cpp).
                resolveNestedTypeInAssembly
                    assemblies
                    genericArgs
                    targetAssembly
                    parentIdentity
                    target.Namespace
                    target.Name
        | TypeRefResolutionScope.ModuleDef _ ->
            // The type is defined in the current module.
            resolveTopLevelTypeInAssembly
                assemblies
                visited
                genericArgs
                referencedInAssembly
                (Some target.Namespace)
                target.Name
        | TypeRefResolutionScope.ModuleRef moduleRef ->
            TypeResolutionResult.Unmodelled
                {
                    Diagnostic =
                        sprintf
                            "ModuleRef type resolution is not yet supported for type %s.%s in assembly %s via module ref %A"
                            target.Namespace
                            target.Name
                            referencedInAssembly.DefinitionFullName
                            moduleRef
                }

    let resolveTypeFromExport
        (fromAssembly : DumpedAssembly)
        (assemblies : LoadedAssemblies)
        (genericArgs : ImmutableArray<TypeDefn>)
        (ty : WoofWare.PawPrint.ExportedType)
        : TypeResolutionResult
        =
        followExport [] fromAssembly assemblies genericArgs ty

    let resolveTypeRef
        (assemblies : LoadedAssemblies)
        (referencedInAssembly : DumpedAssembly)
        (genericArgs : ImmutableArray<TypeDefn>)
        (target : TypeRef)
        : TypeResolutionResult
        =
        followTypeRef [] assemblies referencedInAssembly genericArgs target

    let resolveTopLevelTypeFromName
        (assy : DumpedAssembly)
        (assemblies : LoadedAssemblies)
        (ns : string option)
        (name : string)
        (genericArgs : ImmutableArray<TypeDefn>)
        : TypeResolutionResult
        =
        resolveTopLevelTypeInAssembly assemblies [] genericArgs assy ns name
