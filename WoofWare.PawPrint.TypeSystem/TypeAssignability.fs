namespace WoofWare.PawPrint

open System.Collections.Immutable
open Microsoft.Extensions.Logging

/// Whether a value of one concrete type can be stored where another is expected: CoreCLR's
/// `CanCastTo` over closed types, with interfaces, variance and the array rules.
[<RequireQualifiedAccess>]
module TypeAssignability =

    /// Whether arrays of these two primitives, or of enums over them, are arrays of each other: whether they
    /// are the same but for the sign of an integer (`GetNormalizedIntegralArrayElementType`, array.cpp).
    let storedAlike (first : PrimitiveType) (second : PrimitiveType) : bool =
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

        ignoringSign first = ignoringSign second

    /// `isConcreteTypeAssignableTo`, as asked from inside a variance comparison that is already
    /// comparing the pairs in `visited` further up the same path: CoreCLR's `TypeHandlePairList`.
    /// A variance comparison that comes back to one of those pairs answers false, exactly as
    /// `CanCastByVarianceToInterfaceOrDelegate` does, which is what makes an expansive hierarchy
    /// such as `class C : IIn<IIn<C>>` terminate.
    let rec isConcreteTypeAssignableToVisiting
        (visited : Set<ConcreteTypeHandle * ConcreteTypeHandle>)
        (loggerFactory : ILoggerFactory)
        (dotnetRuntimeDirs : AssemblySource)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (state : TypeSystemState)
        (objType : ConcreteTypeHandle)
        (targetType : ConcreteTypeHandle)
        : TypeSystemState * Result<bool, TypeBindingFailure>
        =
        if objType = targetType then
            state, Ok true
        else

        let isReferenceTypeHandle =
            TypeSystemState.isReferenceTypeHandle baseClassTypes "isConcreteTypeAssignableTo"

        let arrayShape (handle : ConcreteTypeHandle) : (ConcreteTypeHandle * int option) option =
            match handle with
            | ConcreteTypeHandle.OneDimArrayZero element -> Some (element, None)
            | ConcreteTypeHandle.Array (element, rank) -> Some (element, Some rank)
            | ConcreteTypeHandle.Concrete _
            | ConcreteTypeHandle.Byref _
            | ConcreteTypeHandle.Pointer _
            | ConcreteTypeHandle.FunctionPointer _
            | ConcreteTypeHandle.Continuation _ -> None

        let rec checkInterfaces
            (state : TypeSystemState)
            (current : ConcreteTypeHandle)
            : TypeSystemState * Result<bool, TypeBindingFailure>
            =
            match TypeSystemState.tryGetConcreteTypeInfo state current with
            | None ->
                // This node has no metadata-declared interfaces. The caller decides whether to walk its base.
                state, Ok false
            | Some (ct, typeInfo) ->
                let assy = state._LoadedAssemblies.ByDefinitionName ct.Identity.AssemblyFullName

                (state, false, typeInfo.ImplementedInterfaces)
                |||> StateResult.fold (fun state found impl ->
                    if found then
                        state, Ok true
                    else
                        let implAssy =
                            match state.LoadedAssembly impl.RelativeToAssembly.FullName with
                            | Some a -> a
                            | None ->
                                // Assembly not yet loaded; use the assembly we already have since
                                // RelativeToAssembly is set to the assembly containing the type definition.
                                assy

                        let state, implTypeDefnResult =
                            TypeSystemState.resolveTypeMetadataToken
                                loggerFactory
                                dotnetRuntimeDirs
                                baseClassTypes
                                state
                                implAssy
                                impl.InterfaceHandle

                        match implTypeDefnResult with
                        | Error failure -> state, Error failure
                        | Ok (implTypeDefn, implResolvedAssy) ->

                        match
                            TypeSystemState.concretizeType
                                loggerFactory
                                dotnetRuntimeDirs
                                baseClassTypes
                                state
                                implResolvedAssy.DefinitionFullName
                                ct.Generics
                                ImmutableArray.Empty
                                implTypeDefn
                        with
                        | state, Error failure -> state, Error failure
                        | state, Ok implHandle ->
                            // Check exact match, then recurse into the interface's own parent interfaces.
                            walk state implHandle
                )

        and walkBase
            (state : TypeSystemState)
            (current : ConcreteTypeHandle)
            : TypeSystemState * Result<bool, TypeBindingFailure>
            =
            match current with
            | ConcreteTypeHandle.Byref _
            | ConcreteTypeHandle.Pointer _
            | ConcreteTypeHandle.FunctionPointer _ -> state, Ok false
            | ConcreteTypeHandle.Concrete _
            | ConcreteTypeHandle.OneDimArrayZero _
            | ConcreteTypeHandle.Array _
            | ConcreteTypeHandle.Continuation _ ->
                let state, baseType =
                    TypeSystemState.resolveBaseConcreteType loggerFactory dotnetRuntimeDirs baseClassTypes state current

                match baseType with
                | Error failure -> state, Error failure
                | Ok baseType ->

                match baseType with
                | None ->
                    // Every reference type (including interfaces) is assignable to System.Object.
                    match targetType with
                    | ConcreteActivePatterns.ConcreteObj state.ConcreteTypes -> state, Ok true
                    | _ -> state, Ok false
                | Some parent -> walk state parent

        and walk
            (state : TypeSystemState)
            (current : ConcreteTypeHandle)
            : TypeSystemState * Result<bool, TypeBindingFailure>
            =
            if current = targetType then
                state, Ok true
            else

            match TypeSystemState.tryGetConcreteTypeInfo state current with
            | None -> walkBase state current
            | Some (currentCt, _) ->
                // Same TypeDef but different instantiations is the variance hook
                // (ECMA-335 §I.8.7.2 / CoreCLR
                // `CanCastByVarianceToInterfaceOrDelegate`). Classes are invariant
                // by spec, so when none of the parameters declare variance the
                // answer is definitively false. Interfaces and delegates can
                // declare `+`/`-` on each parameter; per-parameter assignability
                // resolves the cast.
                let sameDefnDifferentGenerics =
                    match AllConcreteTypes.lookup targetType state.ConcreteTypes with
                    | Some targetCt when
                        currentCt.Identity = targetCt.Identity
                        && currentCt.Generics <> targetCt.Generics
                        ->
                        Some targetCt
                    | _ -> None

                match sameDefnDifferentGenerics with
                | Some targetCt ->
                    let targetAssy =
                        state._LoadedAssemblies.ByDefinitionName targetCt.Identity.AssemblyFullName

                    let targetTypeInfo = targetAssy.TypeDefs.[targetCt.Identity.TypeDefinition.Get]

                    let hasVariantGenericParams =
                        targetTypeInfo.Generics
                        |> Seq.exists (fun (_, metadata) -> metadata.Variance.IsSome)

                    if not hasVariantGenericParams then
                        // All generic parameters are invariant; same definition + different generics = not assignable.
                        state, Ok false
                    elif Set.contains (current, targetType) visited then
                        state, Ok false
                    else
                        checkVariantGenericArgs
                            (Set.add (current, targetType) visited)
                            state
                            currentCt
                            targetCt
                            targetTypeInfo
                | None ->
                    match checkInterfaces state current with
                    | state, Ok true -> state, Ok true
                    | state, Ok false -> walkBase state current
                    | state, Error failure -> state, Error failure

        // ECMA-335 §I.8.7 / CoreCLR `MethodTable::CanCastByVarianceToInterfaceOrDelegate`:
        // when two generic instantiations share the same TypeDef and the
        // definition declares variance on at least one parameter, the cast
        // reduces to a per-parameter check.
        //   - Identical arguments are always accepted.
        //   - Covariant (`out`) parameter: `fromArg` must be a reference type
        //     and reference-assignable to `toArg`. (CoreCLR's `IsBoxedAndCanCastTo`
        //     rejects value-typed `fromArg` regardless of the declared variance —
        //     boxing changes identity, and the variance walk assumes the
        //     argument is in its boxed form.)
        //   - Contravariant (`in`) parameter: `toArg` must be a reference type
        //     and reference-assignable to `fromArg`.
        //   - Invariant parameter: arguments must be identical, so a difference
        //     here short-circuits to `false`.
        // Recursion into `isConcreteTypeAssignableTo` for the per-argument check
        // is necessary because variance composes (e.g. `Func<Func<Derived>>` ⊑
        // `Func<Func<Base>>` for the nested covariant `out` parameter).
        and checkVariantGenericArgs
            (visited : Set<ConcreteTypeHandle * ConcreteTypeHandle>)
            (state : TypeSystemState)
            (currentCt : ConcreteType<ConcreteTypeHandle>)
            (targetCt : ConcreteType<ConcreteTypeHandle>)
            (targetTypeInfo : TypeInfo<GenericParamFromMetadata, TypeDefn>)
            : TypeSystemState * Result<bool, TypeBindingFailure>
            =
            let rec loop (state : TypeSystemState) (i : int) : TypeSystemState * Result<bool, TypeBindingFailure> =
                if i >= currentCt.Generics.Length then
                    state, Ok true
                else
                    let fromArg = currentCt.Generics.[i]
                    let toArg = targetCt.Generics.[i]

                    if fromArg = toArg then
                        loop state (i + 1)
                    else
                        let _, paramMetadata = targetTypeInfo.Generics.[i]

                        let state, argOk =
                            match paramMetadata.Variance with
                            | None ->
                                // Invariant parameter with non-identical arguments.
                                state, Ok false
                            | Some GenericVariance.Covariant ->
                                if not (isReferenceTypeHandle state fromArg) then
                                    state, Ok false
                                else
                                    isConcreteTypeAssignableToVisiting
                                        visited
                                        loggerFactory
                                        dotnetRuntimeDirs
                                        baseClassTypes
                                        state
                                        fromArg
                                        toArg
                            | Some GenericVariance.Contravariant ->
                                if not (isReferenceTypeHandle state toArg) then
                                    state, Ok false
                                else
                                    isConcreteTypeAssignableToVisiting
                                        visited
                                        loggerFactory
                                        dotnetRuntimeDirs
                                        baseClassTypes
                                        state
                                        toArg
                                        fromArg

                        match argOk with
                        | Ok true -> loop state (i + 1)
                        | Ok false -> state, Ok false
                        | Error failure -> state, Error failure

            loop state 0

        // The primitive a value-typed array element is stored as, looking through an enum; `None` for any
        // other type.
        let storedPrimitive
            (state : TypeSystemState)
            (handle : ConcreteTypeHandle)
            : TypeSystemState * Result<PrimitiveType option, TypeBindingFailure>
            =
            // `ConcretePrimitive` goes by the assembly's simple name, which another assembly may share.
            let isInCorelib =
                match TypeSystemState.tryGetConcreteTypeInfo state handle with
                | Some (concrete, _) -> concrete.AssemblyFullName = baseClassTypes.Corelib.DefinitionFullName
                | None -> false

            match handle with
            | ConcretePrimitive state.ConcreteTypes primitive when isInCorelib -> state, Ok (Some primitive)
            | _ -> EnumBackingType.trySupported loggerFactory dotnetRuntimeDirs baseClassTypes state handle

        // ECMA-335 III.4.3 / CoreCLR `TypeDesc::CanCastParam`: element-compatibility
        // for parameterised array slots (whether array-to-array or SZ-array-to-
        // implicit-generic-interface) reduces to one of three cases.
        //   1. Identical elements — always compatible.
        //   2. Both reference-typed — recursive assignability (covariance).
        //   3. Both value-typed — stored as the same primitive but for its sign, looking
        //      through enums (`storedAlike`, `storedPrimitive`).
        // Anything else (ref/value mismatch, other value types, generic
        // type variables) answers definitively false.
        let elementCovariantlyCompatible
            (state : TypeSystemState)
            (objElement : ConcreteTypeHandle)
            (targetElement : ConcreteTypeHandle)
            : TypeSystemState * Result<bool, TypeBindingFailure>
            =
            if objElement = targetElement then
                state, Ok true
            else
                let objIsRef = isReferenceTypeHandle state objElement
                let targetIsRef = isReferenceTypeHandle state targetElement

                if objIsRef && targetIsRef then
                    isConcreteTypeAssignableToVisiting
                        visited
                        loggerFactory
                        dotnetRuntimeDirs
                        baseClassTypes
                        state
                        objElement
                        targetElement
                elif objIsRef <> targetIsRef then
                    state, Ok false
                else
                    match storedPrimitive state objElement with
                    | state, Error failure -> state, Error failure
                    | state, Ok objStored ->

                    match storedPrimitive state targetElement with
                    | state, Error failure -> state, Error failure
                    | state, Ok targetStored ->

                    match objStored, targetStored with
                    // The elements differ, so one of them is an enum, or both are.
                    | Some (PrimitiveType.Boolean | PrimitiveType.Char | PrimitiveType.Single | PrimitiveType.Double as a),
                      Some b when a = b ->
                        state,
                        Error (
                            TypeBindingFailure.Unmodelled
                                {
                                    Diagnostic =
                                        $"TODO: a cast between arrays of %O{a} and of an enum over it, or of two such enums. CoreCLR allows it, but PawPrint cannot yet read an element through an array cast this way"
                                }
                        )
                    | Some a, Some b when storedAlike a b -> state, Ok true
                    | _, _ -> state, Ok false

        let checkArraySpecificRules
            (state : TypeSystemState)
            (objType : ConcreteTypeHandle)
            (targetType : ConcreteTypeHandle)
            : TypeSystemState * Result<bool, TypeBindingFailure> option
            =
            match arrayShape objType, arrayShape targetType with
            | Some (objElement, objShape), Some (targetElement, targetShape) ->
                // CoreCLR `MethodTable::ArrayIsInstanceOf` (`methodtable.cpp`): an SZ-array
                // target admits only an SZ-array source, and any other array target compares
                // ranks, where an SZ array's rank is 1. So `int[]` is an `int[*]` (the rank-1
                // ELEMENT_TYPE_ARRAY), but `int[*]` is not an `int[]`.
                let ranksAgree =
                    match objShape, targetShape with
                    | None, None -> true
                    | None, Some targetRank -> targetRank = 1
                    | Some _, None -> false
                    | Some objRank, Some targetRank -> objRank = targetRank

                if not ranksAgree then
                    state, Some (Ok false)
                else
                    let state, compatible = elementCovariantlyCompatible state objElement targetElement
                    state, Some compatible
            | Some _, None -> state, None
            | None, _ -> failwith $"checkArraySpecificRules called with non-array source %O{objType}"

        // CoreCLR `MethodTable::ArraySupportsBizarreInterface` /
        // `IsImplicitInterfaceOfSZArray` (`src/coreclr/vm/array.cpp`): an
        // SZ-array `T[]` implicitly implements the five generic interfaces
        // `IList<U>`, `ICollection<U>`, `IEnumerable<U>`, `IReadOnlyList<U>`,
        // and `IReadOnlyCollection<U>` whenever `T` is element-compatible
        // with `U` under the CoreCLR `CanCastParam` rule (recursive
        // reference covariance for ref elements; normalised-integer
        // equivalence for value elements). The carve-out applies even for
        // the invariant interfaces (`IList<U>`, `ICollection<U>`).
        //
        // Multi-dim arrays do NOT participate in this carve-out, and other
        // generic interfaces (anything that isn't one of the five) are
        // never implicitly implemented by arrays. Returns `None` when the
        // pair does not fit the carve-out, leaving the caller to default
        // to `false`.
        let tryCheckSzArrayImplicitInterface
            (state : TypeSystemState)
            (objType : ConcreteTypeHandle)
            (targetType : ConcreteTypeHandle)
            : (TypeSystemState * Result<bool, TypeBindingFailure>) option
            =
            match objType with
            | ConcreteTypeHandle.OneDimArrayZero objElement ->
                match TypeSystemState.tryGetConcreteTypeInfo state targetType with
                | Some (targetCt, _) when targetCt.Generics.Length = 1 ->
                    if baseClassTypes.IsImplicitInterfaceOfSzArray targetCt.Identity then
                        let targetElement = targetCt.Generics.[0]
                        let state, compatible = elementCovariantlyCompatible state objElement targetElement
                        Some (state, compatible)
                    else
                        None
                | _ -> None
            | ConcreteTypeHandle.Array _
            | ConcreteTypeHandle.Concrete _
            | ConcreteTypeHandle.Byref _
            | ConcreteTypeHandle.Pointer _
            | ConcreteTypeHandle.FunctionPointer _
            | ConcreteTypeHandle.Continuation _ -> None

        match objType with
        | ConcreteTypeHandle.OneDimArrayZero _
        | ConcreteTypeHandle.Array _ ->
            match walk state objType with
            | state, Ok true -> state, Ok true
            | state, Error failure -> state, Error failure
            | state, Ok false ->
                match checkArraySpecificRules state objType targetType with
                | state, Some assignable -> state, assignable
                | state, None ->
                    match tryCheckSzArrayImplicitInterface state objType targetType with
                    | Some result -> result
                    | None ->
                        // The remaining structural shapes — multi-dim arrays
                        // against any generic interface, or SZ-arrays against
                        // a generic interface that isn't one of the five
                        // implicit ones — are definitively not assignable.
                        // CoreCLR's `ArraySupportsBizarreInterface` agrees.
                        state, Ok false
        | ConcreteTypeHandle.Concrete _
        | ConcreteTypeHandle.Byref _
        | ConcreteTypeHandle.Pointer _
        | ConcreteTypeHandle.FunctionPointer _
        | ConcreteTypeHandle.Continuation _ -> walk state objType

    /// Check whether the concrete type `objType` is assignable to `targetType`.
    /// Walks the base type chain and checks implemented interfaces at each level.
    /// Returns true if objType = targetType, or targetType is a base class of objType,
    /// or targetType is an interface implemented by objType or any of its base classes.
    /// An interface on the way that does not bind is the failure, returned with what loaded
    /// before it.
    let isConcreteTypeAssignableTo
        (loggerFactory : ILoggerFactory)
        (dotnetRuntimeDirs : AssemblySource)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (state : TypeSystemState)
        (objType : ConcreteTypeHandle)
        (targetType : ConcreteTypeHandle)
        : TypeSystemState * Result<bool, TypeBindingFailure>
        =
        isConcreteTypeAssignableToVisiting
            Set.empty
            loggerFactory
            dotnetRuntimeDirs
            baseClassTypes
            state
            objType
            targetType
