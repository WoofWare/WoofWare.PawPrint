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
    // Where a row leads depends on nothing but the row, so a resolution that returns to one would go
    // round for ever: assemblies that forward a name to one another, or a row nested in itself.
    // CoreCLR gives up on a forwarder chain after 1024 hops, and finds nothing.
    let private neverArrives (row : EntityHandle) (assembly : DumpedAssembly) : UnmodelledBinding =
        {
            Diagnostic =
                $"%O{row.Kind} 0x%08x{MetadataTokens.GetToken row} of %s{assembly.DefinitionFullName} never arrives at a definition: following it leads back to it"
        }

    /// `row` and the rows enclosing it, outermost first, or a row that encloses itself. A loop, not a
    /// recursion, because a table may chain more rows than the stack has room for.
    let private enclosingChain<'handle, 'row when 'handle : equality>
        (enclosing : 'row -> 'handle voption)
        (get : 'handle -> 'row)
        (row : 'row)
        : Result<'row * 'row list, 'handle>
        =
        match enclosing row with
        | ValueNone -> Ok (row, [])
        | ValueSome parent ->

        let seen = HashSet<'handle> ()

        let rec go (nested : 'row list) (parent : 'handle) : Result<'row * 'row list, 'handle> =
            if not (seen.Add parent) then
                Error parent
            else

            let row = get parent

            match enclosing row with
            | ValueNone -> Ok (row, nested)
            | ValueSome parent -> go (row :: nested) parent

        go [ row ] parent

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

    /// The type that `assy` declares by this name or, if it has only a forwarder of that name, the one
    /// the forwarder arrives at. `forwardedBy` holds the full names of the assemblies whose forwarders
    /// led here: the name does not change on the way, so to return to one is to go round.
    let rec private resolveTopLevelTypeInAssembly
        (assemblies : LoadedAssemblies)
        (forwardedBy : Set<string>)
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
            | Some export -> followTopLevelExport assemblies forwardedBy genericArgs assy export
            | None ->
                TypeResolutionMiss.TopLevelTypeAbsent (assy.DefinitionFullName, ns, name)
                |> TypeResolutionResult.NotFound

    and private followTopLevelExport
        (assemblies : LoadedAssemblies)
        (forwardedBy : Set<string>)
        (genericArgs : ImmutableArray<TypeDefn>)
        (fromAssembly : DumpedAssembly)
        (export : WoofWare.PawPrint.ExportedType)
        : TypeResolutionResult
        =
        match export.Data with
        | ExportedTypeData.ForwardsTo _ when Set.contains fromAssembly.DefinitionFullName forwardedBy ->
            neverArrives (ExportedTypeHandle.op_Implicit export.Handle) fromAssembly
            |> TypeResolutionResult.Unmodelled
        | ExportedTypeData.ForwardsTo assyRef ->
            let assyRef = fromAssembly.AssemblyReferences.[assyRef]

            match assemblies.TryResolveReference assyRef with
            | None -> TypeResolutionResult.FirstLoadAssy assyRef
            | Some toAssy ->
                resolveTopLevelTypeInAssembly
                    assemblies
                    (Set.add fromAssembly.DefinitionFullName forwardedBy)
                    genericArgs
                    toAssy
                    export.Namespace
                    export.Name
        | ExportedTypeData.ParentExportedType _ ->
            failwith
                $"BUG: %O{export.Handle} of %s{fromAssembly.DefinitionFullName} is a nested exported type, followed as a top-level one"
        | ExportedTypeData.AssemblyFile _ ->
            TypeResolutionResult.Unmodelled
                {
                    Diagnostic =
                        sprintf
                            "AssemblyFile exported types are not yet supported while resolving %A from %s"
                            export.Handle
                            fromAssembly.DefinitionFullName
                }

    // No exported-type fallback is needed here (unlike resolveTopLevelTypeInAssembly).
    // This function is only reached after the outermost type has been fully resolved through
    // any forwarding chains, so `assy` is the assembly that *defines* the declaring type.
    // ECMA-335 requires nested types to reside in the same assembly as their declaring type,
    // so the child must be a local TypeDef here.
    let private resolveNestedTypeInAssembly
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

    /// Resolve a chain of nested names, outermost first, each inside the last, from the outermost type.
    /// `resolveOutermost` and each lookup are given the arguments to instantiate their type at. Only the
    /// identity of an enclosing type is wanted, so each is resolved open: the arguments belong to the
    /// innermost type, whose parameter list includes those of the types enclosing it.
    let private resolveInside
        (genericArgs : ImmutableArray<TypeDefn>)
        (nested : (string * string) list)
        (resolveOutermost : ImmutableArray<TypeDefn> -> TypeResolutionResult)
        : TypeResolutionResult
        =
        let rec go (nested : (string * string) list) (declaring : TypeResolutionResult) : TypeResolutionResult =
            match nested, declaring with
            | [], _
            | _, TypeResolutionResult.FirstLoadAssy _
            | _, TypeResolutionResult.NotFound _
            | _, TypeResolutionResult.Unmodelled _ -> declaring
            | (ns, name) :: rest, TypeResolutionResult.Resolved (assembly, declaring, _) ->
                let genericArgs = if rest.IsEmpty then genericArgs else ImmutableArray.Empty

                resolveNestedTypeInAssembly genericArgs assembly declaring ns name |> go rest

        resolveOutermost (if nested.IsEmpty then genericArgs else ImmutableArray.Empty)
        |> go nested

    let resolveTypeFromExport
        (fromAssembly : DumpedAssembly)
        (assemblies : LoadedAssemblies)
        (genericArgs : ImmutableArray<TypeDefn>)
        (ty : WoofWare.PawPrint.ExportedType)
        : TypeResolutionResult
        =
        let enclosing (export : WoofWare.PawPrint.ExportedType) : ExportedTypeHandle voption =
            match export.Data with
            | ExportedTypeData.ParentExportedType parent -> ValueSome parent
            | ExportedTypeData.ForwardsTo _
            | ExportedTypeData.AssemblyFile _ -> ValueNone

        match enclosingChain enclosing (fun handle -> fromAssembly.ExportedTypes.[handle]) ty with
        | Error row ->
            neverArrives (ExportedTypeHandle.op_Implicit row) fromAssembly
            |> TypeResolutionResult.Unmodelled
        | Ok (outermost, nested) ->

        // The row's own namespace, as CoreCLR hashes it (`ComputeHashFunctionWithExportedType`,
        // classhash.cpp).
        let nested =
            nested
            |> List.map (fun export -> Option.defaultValue "" export.Namespace, export.Name)

        resolveInside
            genericArgs
            nested
            (fun genericArgs -> followTopLevelExport assemblies Set.empty genericArgs fromAssembly outermost)

    let resolveTypeRef
        (assemblies : LoadedAssemblies)
        (referencedInAssembly : DumpedAssembly)
        (genericArgs : ImmutableArray<TypeDefn>)
        (target : TypeRef)
        : TypeResolutionResult
        =
        let enclosing (typeRef : TypeRef) : TypeReferenceHandle voption =
            match typeRef.ResolutionScope with
            | TypeRefResolutionScope.TypeRef parent -> ValueSome parent
            | TypeRefResolutionScope.Assembly _
            | TypeRefResolutionScope.ModuleDef _
            | TypeRefResolutionScope.ModuleRef _ -> ValueNone

        match enclosingChain enclosing (fun handle -> referencedInAssembly.TypeRefs.[handle]) target with
        | Error row ->
            neverArrives (TypeReferenceHandle.op_Implicit row) referencedInAssembly
            |> TypeResolutionResult.Unmodelled
        | Ok (outermost, nested) ->

        let resolveOutermost (genericArgs : ImmutableArray<TypeDefn>) : TypeResolutionResult =
            match outermost.ResolutionScope with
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
                    resolveTopLevelTypeInAssembly
                        assemblies
                        Set.empty
                        genericArgs
                        assy
                        (Some outermost.Namespace)
                        outermost.Name
            | TypeRefResolutionScope.TypeRef _ ->
                failwith
                    $"BUG: the outermost type reference around %s{target.Name} in %s{referencedInAssembly.DefinitionFullName} is nested"
            | TypeRefResolutionScope.ModuleDef _ ->
                // The type is defined in the current module.
                resolveTopLevelTypeInAssembly
                    assemblies
                    Set.empty
                    genericArgs
                    referencedInAssembly
                    (Some outermost.Namespace)
                    outermost.Name
            | TypeRefResolutionScope.ModuleRef moduleRef ->
                TypeResolutionResult.Unmodelled
                    {
                        Diagnostic =
                            sprintf
                                "ModuleRef type resolution is not yet supported for type %s.%s in assembly %s via module ref %A"
                                outermost.Namespace
                                outermost.Name
                                referencedInAssembly.DefinitionFullName
                                moduleRef
                    }

        // The TypeRef's own namespace, as CoreCLR hashes it (`ComputeHashFunctionWithTypeRef`,
        // classhash.cpp).
        let nested = nested |> List.map (fun typeRef -> typeRef.Namespace, typeRef.Name)
        resolveInside genericArgs nested resolveOutermost

    let resolveTopLevelTypeFromName
        (assy : DumpedAssembly)
        (assemblies : LoadedAssemblies)
        (ns : string option)
        (name : string)
        (genericArgs : ImmutableArray<TypeDefn>)
        : TypeResolutionResult
        =
        resolveTopLevelTypeInAssembly assemblies Set.empty genericArgs assy ns name
