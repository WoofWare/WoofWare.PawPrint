namespace WoofWare.PawPrint

open System.Collections.Immutable
open System.Reflection
open Microsoft.Extensions.Logging

/// What CoreCLR's type loader records about a value type of sequential or explicit layout: the
/// flags `MethodTableBuilder::PlaceInstanceFields` (methodtablebuilder.cpp) stores in its
/// `EEClassLayoutInfo`, and whether its instances hold GC pointers.
type LaidOutValueTypeFacts =
    {
        /// `EEClassLayoutInfo::IsBlittable`: every instance field passes `IsFieldBlittable`
        /// (fieldmarshaler.cpp), judged by the leading byte of its `[MarshalAs]` and the type's own
        /// charset, an `Auto` charset meaning ANSI as it does off Windows. A field of an enum or of
        /// a CoreLib primitive is judged as the primitive; a `bool` field never passes; a field of
        /// another value type passes if that type is blittable and is not `System.Decimal`.
        IsBlittable : bool
        /// `EEClassLayoutInfo::HasAutoLayoutField`: some instance field is of a value type that has
        /// no layout, or that has such a field itself. An enum field does not count: CoreCLR judges
        /// it as its underlying primitive.
        HasAutoLayoutField : bool
        /// `EEClassLayoutInfo::IsInt128OrHasInt128Fields`: the type is CoreLib's `Int128` or
        /// `UInt128`, or some instance field is of a value type for which this holds.
        IsInt128OrHasInt128Fields : bool
        /// `EEClassLayoutInfo::IsDecimalFloatingPointOrHasDecimalFloatingPointFields`: the type is
        /// one of CoreLib's `System.Numerics.Decimal32`, `Decimal64` or `Decimal128`, or some
        /// instance field is of a value type for which this holds. Only .NET 11's CoreLib declares
        /// those types, and only .NET 11's CoreCLR records the flag, so this is false wherever
        /// .NET 10 would not have it.
        IsDecimalFloatingPointOrHasDecimalFloatingPointFields : bool
        /// `MethodTable::ContainsGCPointers`: see `ValueTypeLayoutFacts.ContainsGcPointers`.
        ContainsGcPointers : bool
    }

/// What CoreCLR's type loader records about one value type that marshalling and the JIT read:
/// whether it has layout, and if so the flags `MethodTableBuilder::PlaceInstanceFields`
/// (methodtablebuilder.cpp) stores. The members answer as the `MethodTable` accessors of the same
/// names do (methodtable.inl, class.h), which gate each flag on `HasLayout`.
///
/// The facts are about one concrete type: an open generic definition has no layout in CoreCLR,
/// and each instantiation's facts are its own (`Wrap<int>` is blittable, `Wrap<bool>` is not).
[<RequireQualifiedAccess>]
type ValueTypeLayoutFacts =
    /// An enum, which `IsEnum` (`MethodTable::IsEnum`) answers. CoreCLR gives an enum no layout: its
    /// parent, `System.Enum`, has none.
    | Enum
    /// A value type of auto layout, which has no layout and no layout flags.
    | WithoutLayout of containsGcPointers : bool
    /// A value type of sequential or explicit layout. A sequential type that CoreCLR places as auto
    /// layout because it holds GC pointers still has layout.
    | WithLayout of LaidOutValueTypeFacts

    /// `MethodTable::HasLayout`.
    member this.HasLayout : bool =
        match this with
        | ValueTypeLayoutFacts.Enum
        | ValueTypeLayoutFacts.WithoutLayout _ -> false
        | ValueTypeLayoutFacts.WithLayout _ -> true

    /// `MethodTable::IsBlittable`: false without layout.
    member this.IsBlittable : bool =
        match this with
        | ValueTypeLayoutFacts.Enum
        | ValueTypeLayoutFacts.WithoutLayout _ -> false
        | ValueTypeLayoutFacts.WithLayout facts -> facts.IsBlittable

    /// `MethodTable::IsAutoLayoutOrHasAutoLayoutField`: true without layout, so true for an enum.
    member this.IsAutoLayoutOrHasAutoLayoutField : bool =
        match this with
        | ValueTypeLayoutFacts.Enum
        | ValueTypeLayoutFacts.WithoutLayout _ -> true
        | ValueTypeLayoutFacts.WithLayout facts -> facts.HasAutoLayoutField

    /// `MethodTable::IsInt128OrHasInt128Fields`: false without layout, even for an auto-layout
    /// type holding an `Int128`.
    member this.IsInt128OrHasInt128Fields : bool =
        match this with
        | ValueTypeLayoutFacts.Enum
        | ValueTypeLayoutFacts.WithoutLayout _ -> false
        | ValueTypeLayoutFacts.WithLayout facts -> facts.IsInt128OrHasInt128Fields

    /// `MethodTable::IsDecimalFloatingPointOrHasDecimalFloatingPointFields` (.NET 11): false
    /// without layout.
    member this.IsDecimalFloatingPointOrHasDecimalFloatingPointFields : bool =
        match this with
        | ValueTypeLayoutFacts.Enum
        | ValueTypeLayoutFacts.WithoutLayout _ -> false
        | ValueTypeLayoutFacts.WithLayout facts -> facts.IsDecimalFloatingPointOrHasDecimalFloatingPointFields

    /// `MethodTable::ContainsGCPointers`: whether an instance holds an object reference, directly
    /// or in a field of value type, so that the GC has a series to scan in it.
    ///
    /// This is not `GcReferences.containsReferences`, which answers
    /// `RuntimeHelpers.IsReferenceOrContainsReferences` and so counts a byref field too. A byref
    /// field, which only a byref-like type may have, is in no GC series: such a value is never on
    /// the heap, and the stack walk reports its byrefs by other means. Nor does a `TypedReference`
    /// field count, as its own fields are a byref and a pointer.
    member this.ContainsGcPointers : bool =
        match this with
        | ValueTypeLayoutFacts.Enum -> false
        | ValueTypeLayoutFacts.WithoutLayout containsGcPointers -> containsGcPointers
        | ValueTypeLayoutFacts.WithLayout facts -> facts.ContainsGcPointers

/// The layout facts of a concrete value type, as CoreCLR's type loader computes them when it loads
/// the type.
[<RequireQualifiedAccess>]
module LayoutFacts =

    type private Status =
        | InProgress
        | Completed of StructLayoutFacts

    /// The element type `runtime`'s `CheckForSystemTypes` gives a value type of CoreLib's `System`
    /// namespace, by name: those `CorTypeInfo::FindPrimitiveType` knows, and, on .NET 10 only, the
    /// three handle types it gives `ELEMENT_TYPE_I`. .NET 11 lays those out as the structs they are.
    let private systemPrimitive
        (runtime : EmulatedRuntime)
        (name : string)
        : FieldBlittability.Element<StructLayoutFacts> option
        =
        let handlesAreNativeIntegers =
            match runtime with
            | EmulatedRuntime.Net10 -> true
            | EmulatedRuntime.Net11 -> false

        match name with
        | "Boolean" -> Some FieldBlittability.Element.Boolean
        | "Char" -> Some FieldBlittability.Element.Char
        | "SByte"
        | "Byte" -> Some FieldBlittability.Element.OneByte
        | "Int16"
        | "UInt16" -> Some FieldBlittability.Element.TwoBytes
        | "Int32"
        | "UInt32" -> Some FieldBlittability.Element.FourBytes
        | "Int64"
        | "UInt64" -> Some FieldBlittability.Element.EightBytes
        | "Single" -> Some FieldBlittability.Element.Single
        | "Double" -> Some FieldBlittability.Element.Double
        | "IntPtr"
        | "UIntPtr" -> Some FieldBlittability.Element.NativeInteger
        | "RuntimeArgumentHandle"
        | "RuntimeMethodHandleInternal"
        | "RuntimeFieldHandleInternal" when handlesAreNativeIntegers -> Some FieldBlittability.Element.NativeInteger
        | "Void" -> Some FieldBlittability.Element.Void
        | "TypedReference" -> Some FieldBlittability.Element.TypedReference
        | _ -> None

    /// The public form of a struct's facts.
    let private ofStructFacts (facts : StructLayoutFacts) : ValueTypeLayoutFacts =
        match facts with
        | StructLayoutFacts.WithoutLayout containsGcPointers -> ValueTypeLayoutFacts.WithoutLayout containsGcPointers
        | StructLayoutFacts.WithLayout facts ->
            ValueTypeLayoutFacts.WithLayout
                {
                    IsBlittable = facts.IsBlittable
                    HasAutoLayoutField = facts.HasAutoLayoutField
                    IsInt128OrHasInt128Fields = facts.IsInt128OrHasInt128Fields
                    IsDecimalFloatingPointOrHasDecimalFloatingPointFields =
                        facts.IsDecimalFloatingPointOrHasDecimalFloatingPointFields
                    ContainsGcPointers = facts.ContainsGcPointers
                }

    let private unmodelled (diagnostic : string) : TypeBindingFailure =
        TypeBindingFailure.Unmodelled
            {
                Diagnostic = diagnostic
            }

    /// What a nominal type is, for the walk.
    [<RequireQualifiedAccess>]
    type private Category =
        | Reference
        | Enum
        | Struct

    /// What `concrete`, whose row is `typeInfo`, is. Its base chain decides, so the assemblies on
    /// that chain are loaded first; one that does not bind is the failure.
    let private categoryOf
        (loggerFactory : ILoggerFactory)
        (dotnetRuntimeDirs : AssemblySource)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (state : TypeSystemState)
        (concrete : ConcreteType<ConcreteTypeHandle>)
        (typeInfo : TypeInfo<GenericParamFromMetadata, TypeDefn>)
        : TypeSystemState * Result<Category, TypeBindingFailure>
        =
        let declaring =
            state.LoadedAssembly concrete.AssemblyFullName
            |> Option.defaultWith (fun () ->
                failwith $"LayoutFacts: the assembly of the concrete type %O{concrete} is not loaded"
            )

        let assemblies, failure =
            BaseChainLoading.tryEnsureTypeDefinitionBaseAssembliesLoaded
                (TypeResolution.directoryLoader loggerFactory dotnetRuntimeDirs)
                state._LoadedAssemblies
                declaring
                concrete.Definition.Get

        let state = state.WithLoadedAssemblies assemblies

        match failure with
        | Some failure -> state, Error (TypeBindingFailure.ofBaseChain failure)
        | None ->
            if not (LoadedTypeInfo.isValueType baseClassTypes state._LoadedAssemblies typeInfo) then
                state, Ok Category.Reference
            elif LoadedTypeInfo.isEnum baseClassTypes state._LoadedAssemblies typeInfo then
                state, Ok Category.Enum
            else
                state, Ok Category.Struct

    /// The element type of a field whose signature spells it without naming a value type: a pointer,
    /// a function pointer, a byref, or an object reference. CoreCLR places such a field by its
    /// element type alone, loading nothing it names (`GetNestedFieldFlags` reads no type handle of
    /// it), so neither does the walk. `None` for any other spelling.
    let rec private spelledElement (spelling : TypeDefn) : FieldBlittability.Element<StructLayoutFacts> option =
        let isClass (kind : System.Reflection.Metadata.SignatureTypeKind) : bool =
            kind = System.Reflection.Metadata.SignatureTypeKind.Class

        match spelling with
        | TypeDefn.Modified modified -> spelledElement modified.Unmodified
        | TypeDefn.Pointer _ -> Some FieldBlittability.Element.Pointer
        | TypeDefn.FunctionPointer _ -> Some FieldBlittability.Element.FunctionPointer
        | TypeDefn.Byref _ -> Some FieldBlittability.Element.Byref
        | TypeDefn.Array _
        | TypeDefn.OneDimensionalArrayLowerBoundZero _
        | TypeDefn.PrimitiveType PrimitiveType.String
        | TypeDefn.PrimitiveType PrimitiveType.Object -> Some FieldBlittability.Element.Reference
        | TypeDefn.FromReference (_, kind)
        | TypeDefn.FromDefinition (_, kind) when isClass kind -> Some FieldBlittability.Element.Reference
        | TypeDefn.GenericInstantiation (root, _) ->
            match TypeDefn.stripCustomModifiers root with
            | TypeDefn.FromReference (_, kind)
            | TypeDefn.FromDefinition (_, kind) when isClass kind -> Some FieldBlittability.Element.Reference
            | _ -> None
        | _ -> None

    /// Why the walk loads a type, as CoreCLR's loader would at that point.
    [<RequireQualifiedAccess>]
    type private Reached =
        /// The caller asked for its facts.
        | Asked
        /// An instance field of the value type the walk is laying out holds it by value.
        | HeldByValue
        /// It is a type argument, which CoreCLR loads before the instantiation naming it.
        | TypeArgument

    /// The most value types the walk follows, each held by value in, or a type argument loaded for,
    /// the one before. CoreCLR refuses a type that it reaches again while loading it, and one whose
    /// instantiations grow without end along such a chain (`S<T>` holding `S<S<T>>`). The walk
    /// recognises the first exactly; for the second it stops at this depth, which no type CoreCLR
    /// loads has been seen to approach, and says that PawPrint does not model what lies beyond.
    [<Literal>]
    let private MaxNesting = 64

    let private tooDeep (concrete : ConcreteType<ConcreteTypeHandle>) : TypeBindingFailure =
        unmodelled
            $"%O{concrete} is %d{MaxNesting} types deep in the types CoreCLR loads for it; PawPrint does not follow a nesting that deep, as an instantiation growing at each level would make it"

    /// Whether `spelling` nests types more than `limit` deep: a type naming no other has depth 0,
    /// and one naming others is one deeper than the deepest of them. It looks no deeper than
    /// `limit + 1`, so its recursion is bounded by `limit` however deep `spelling` goes.
    let rec private nestsDeeperThan (limit : int) (spelling : TypeDefn) : bool =
        if limit < 0 then
            true
        else

        let inner = nestsDeeperThan (limit - 1)

        match spelling with
        | TypeDefn.PrimitiveType _
        | TypeDefn.FromReference _
        | TypeDefn.FromDefinition _
        | TypeDefn.GenericTypeParameter _
        | TypeDefn.GenericMethodParameter _
        | TypeDefn.Void -> false
        | TypeDefn.Array (element, _)
        | TypeDefn.Pinned element
        | TypeDefn.Pointer element
        | TypeDefn.Byref element
        | TypeDefn.OneDimensionalArrayLowerBoundZero element -> inner element
        | TypeDefn.Modified modified -> inner modified.Unmodified || inner modified.Modifier
        | TypeDefn.GenericInstantiation (generic, args) -> inner generic || Seq.exists inner args
        | TypeDefn.FunctionPointer signature ->
            List.exists inner signature.ParameterTypes
            || match signature.ReturnType with
               | MethodReturnType.Void -> false
               | MethodReturnType.Returns ret -> inner ret

    /// Whether `spelling`, a type argument in a field signature of the value type `typeInfo`, is
    /// `typeInfo`'s exact instantiation over its own parameters (itself, if it is not generic).
    /// Loading a field's type, CoreCLR puts `__Canon` in place of such an argument
    /// (`HandleRecursiveGenericsForFieldLayoutLoad`, siginfo.cpp), and of no other argument that is
    /// a value type.
    let private isExactSelf (typeInfo : TypeInfo<GenericParamFromMetadata, TypeDefn>) (spelling : TypeDefn) : bool =
        let isSelfToken (root : TypeDefn) : bool =
            match root with
            | TypeDefn.FromDefinition (identity, System.Reflection.Metadata.SignatureTypeKind.ValueType) ->
                identity = typeInfo.Identity
            | _ -> false

        match spelling with
        | TypeDefn.GenericInstantiation (root, args) ->
            isSelfToken root
            && args.Length = typeInfo.Generics.Length
            && args
               |> Seq.indexed
               |> Seq.forall (fun (i, arg) -> arg = TypeDefn.GenericTypeParameter i)
        | root -> typeInfo.Generics.IsEmpty && isSelfToken root

    /// Whether `spelling` instantiates a generic value type: the instantiations whose type arguments
    /// CoreCLR searches for `isExactSelf`. It does not search those of a class, which it loads over
    /// `__Canon`.
    let private instantiatesValueType (spelling : TypeDefn) : bool =
        match spelling with
        | TypeDefn.GenericInstantiation (TypeDefn.FromDefinition (_, kind), _)
        | TypeDefn.GenericInstantiation (TypeDefn.FromReference (_, kind), _) ->
            kind = System.Reflection.Metadata.SignatureTypeKind.ValueType
        | _ -> false

    /// Whether `spelling`, the type of a field of the value type `typeInfo`, names `typeInfo`'s exact
    /// instantiation (`isExactSelf`) among the type arguments CoreCLR searches: those of the field's
    /// type, and of each value type's instantiation among them, at any depth.
    let rec private namesExactSelf
        (typeInfo : TypeInfo<GenericParamFromMetadata, TypeDefn>)
        (spelling : TypeDefn)
        : bool
        =
        let spelling = TypeDefn.stripCustomModifiers spelling

        instantiatesValueType spelling
        && (
            match spelling with
            | TypeDefn.GenericInstantiation (_, args) ->
                args
                |> Seq.exists (fun arg -> isExactSelf typeInfo arg || namesExactSelf typeInfo arg)
            | _ -> false
        )

    /// The refusal of a field of `concrete` whose type nests past the nesting bound.
    let private fieldTooDeep (concrete : ConcreteType<ConcreteTypeHandle>) : TypeBindingFailure =
        unmodelled
            $"a field of %O{concrete} nests types more than %d{MaxNesting} types deep; PawPrint does not follow a nesting that deep"

    /// Whether some instance field of `typeInfo`, a value type `depth` types deep, has a type
    /// nesting past the nesting bound (`nestsDeeperThan`), its field types being one deeper.
    let private hasTooDeepField (depth : int) (typeInfo : TypeInfo<GenericParamFromMetadata, TypeDefn>) : bool =
        typeInfo.Fields
        |> List.exists (fun field ->
            not field.IsStatic
            && not (field.Attributes.HasFlag FieldAttributes.Literal)
            && nestsDeeperThan (MaxNesting - depth - 1) field.Signature
        )

    /// Whether some instance field of `typeInfo`, a value type, `namesExactSelf`. Its recursion is as
    /// deep as the deepest field's spelling.
    let private hasSelfSubstitutedField (typeInfo : TypeInfo<GenericParamFromMetadata, TypeDefn>) : bool =
        typeInfo.Fields
        |> List.exists (fun field ->
            not field.IsStatic
            && not (field.Attributes.HasFlag FieldAttributes.Literal)
            && namesExactSelf typeInfo field.Signature
        )

    /// The element type a field of `primitive` is judged as.
    let private ofPrimitive (primitive : PrimitiveType) : FieldBlittability.Element<StructLayoutFacts> =
        match primitive with
        | PrimitiveType.Boolean -> FieldBlittability.Element.Boolean
        | PrimitiveType.Char -> FieldBlittability.Element.Char
        | PrimitiveType.SByte
        | PrimitiveType.Byte -> FieldBlittability.Element.OneByte
        | PrimitiveType.Int16
        | PrimitiveType.UInt16 -> FieldBlittability.Element.TwoBytes
        | PrimitiveType.Int32
        | PrimitiveType.UInt32 -> FieldBlittability.Element.FourBytes
        | PrimitiveType.Int64
        | PrimitiveType.UInt64 -> FieldBlittability.Element.EightBytes
        | PrimitiveType.Single -> FieldBlittability.Element.Single
        | PrimitiveType.Double -> FieldBlittability.Element.Double
        | PrimitiveType.IntPtr
        | PrimitiveType.UIntPtr -> FieldBlittability.Element.NativeInteger
        | PrimitiveType.TypedReference -> FieldBlittability.Element.TypedReference
        | PrimitiveType.String
        | PrimitiveType.Object -> FieldBlittability.Element.Reference

    /// The internal element type of `handle`, an enum: its checked backing primitive, which a
    /// field of the enum is judged as. An enum CoreCLR refuses to load is the failure.
    let private enumElement
        (loggerFactory : ILoggerFactory)
        (dotnetRuntimeDirs : AssemblySource)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (state : TypeSystemState)
        (handle : ConcreteTypeHandle)
        : TypeSystemState * Result<FieldBlittability.Element<StructLayoutFacts>, TypeBindingFailure>
        =
        match EnumBackingType.tryResolve loggerFactory dotnetRuntimeDirs baseClassTypes state handle with
        | state, Error failure -> state, Error failure
        | state, Ok (Some primitive) -> state, Ok (ofPrimitive primitive)
        | _, Ok None ->
            failwith
                $"LayoutFacts: the base chain of %O{handle} makes it an enum, but its immediate base is not System.Enum"

    /// The facts of `handle`, a value type other than an enum, whose row is `typeInfo`, reached
    /// `depth` value types deep, as `reached` says. The handles `InProgress` in `seen` are those
    /// whose fields the walk is inside. Those in `substituted` are types whose fields the walk is
    /// inside, and which a field on the way named as its exact self-instantiation, so that CoreCLR
    /// loaded what the walk is now inside over `__Canon` in their place.
    let rec private factsIn
        (loggerFactory : ILoggerFactory)
        (dotnetRuntimeDirs : AssemblySource)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (state : TypeSystemState)
        (seen : ImmutableDictionary<ConcreteTypeHandle, Status>)
        (substituted : ImmutableHashSet<ConcreteTypeHandle>)
        (depth : int)
        (reached : Reached)
        (handle : ConcreteTypeHandle)
        (concrete : ConcreteType<ConcreteTypeHandle>)
        (typeInfo : TypeInfo<GenericParamFromMetadata, TypeDefn>)
        : TypeSystemState *
          Result<ImmutableDictionary<ConcreteTypeHandle, Status> * StructLayoutFacts, TypeBindingFailure>
        =
        match seen.TryGetValue handle with
        | true, Completed facts -> state, Ok (seen, facts)
        | true, InProgress ->
            let how =
                match reached with
                | Reached.Asked -> failwith $"LayoutFacts: %O{concrete} was asked for while the walk was inside it"
                | Reached.HeldByValue -> "held by value"
                | Reached.TypeArgument -> "loaded as a type argument"

            state,
            Error (
                unmodelled $"the value type %O{concrete} is %s{how} while CoreCLR is still loading it, which it refuses"
            )
        | false, _ ->

        if depth >= MaxNesting then
            state, Error (tooDeep concrete)
        else

        // A field whose type arguments name its own type's instantiation, CoreCLR lays out over
        // `__Canon` and does not load exactly. Building the `MethodTable` of a small value type,
        // .NET 10's CoreCLR on x64 Unix classifies it for passing in registers, and in doing so asks
        // for the exact types of fields that may then have no type, and dies of SIGSEGV (fixed in
        // .NET 11 by dotnet/runtime#130088). Whether it does depends on what loaded first and on
        // more of the types' shape than is known, so on .NET 10 the facts refuse every value type
        // with such a field, however it is reached, on every platform.
        //
        // The scan recurses as deep as a field's spelling, so a field the walk would refuse for its
        // depth is refused before the scan.
        let net10Refusal =
            match EmulatedRuntime.ofCoreLib baseClassTypes.Corelib with
            | EmulatedRuntime.Net10 ->
                if hasTooDeepField depth typeInfo then
                    Some (fieldTooDeep concrete)
                elif hasSelfSubstitutedField typeInfo then
                    unmodelled
                        $"the value type %O{concrete} has a field whose type arguments name its own instantiation; .NET 10's CoreCLR on x64 Unix can die loading such a type, or one holding it, so PawPrint does not say how .NET 10 lays out such a type on any platform"
                    |> Some
                else
                    None
            | EmulatedRuntime.Net11 -> None

        match net10Refusal with
        | Some refusal -> state, Error refusal
        | None ->

        let layoutMask = typeInfo.TypeAttributes &&& TypeAttributes.LayoutMask

        let isCoreLib =
            concrete.AssemblyFullName = baseClassTypes.Corelib.DefinitionFullName

        if layoutMask = TypeAttributes.ExplicitLayout && not typeInfo.Generics.IsEmpty then
            state,
            Error (
                unmodelled
                    $"the value type %O{concrete} is generic and declares explicit layout, which CoreCLR refuses to load"
            )
        else

        let seen = seen.Add (handle, InProgress)

        let concretize
            (state : TypeSystemState)
            (spelling : TypeDefn)
            : TypeSystemState * Result<ConcreteTypeHandle, TypeBindingFailure>
            =
            TypeSystemState.concretizeType
                loggerFactory
                dotnetRuntimeDirs
                baseClassTypes
                state
                concrete.AssemblyFullName
                concrete.Generics
                ImmutableArray.Empty
                spelling

        // Loading a field's type, CoreCLR first loads each type argument of a value type's
        // instantiation in its spelling, those within it first (`SigPointer::GetTypeHandleThrowing`,
        // siginfo.cpp), except an `isExactSelf` one, which it loads as `__Canon`, and one of a class,
        // which it never loads. A type argument it loads builds that type's `MethodTable`, and so
        // loads its fields' types in turn.
        //
        // The walk follows the exact instantiations where CoreCLR loads some over `__Canon`. Below a
        // type CoreCLR so loaded, a type parameter forwarding the `substituted` type is `__Canon`
        // there, and loads nothing; a spelling naming that type outright still loads it. The exact
        // instantiation and the one over `__Canon` lay out alike, or CoreCLR refuses the field. An
        // instantiation with such a type parameter among its type arguments, at any depth, CoreCLR
        // loads over `__Canon`; the walk does not lay out an instantiation over `__Canon`, and
        // refuses it.
        //
        // `spelling`'s type arguments are `argDepth` types deep, and those nested in them deeper
        // still, each counting toward the nesting bound.
        let rec namesCanonParameter (substituted : ImmutableHashSet<ConcreteTypeHandle>) (spelling : TypeDefn) : bool =
            match TypeDefn.stripCustomModifiers spelling with
            | TypeDefn.GenericTypeParameter index ->
                index < concrete.Generics.Length
                && substituted.Contains concrete.Generics.[index]
            | TypeDefn.GenericInstantiation (_, args) -> Seq.exists (namesCanonParameter substituted) args
            | _ -> false

        let rec loadArguments
            (state : TypeSystemState)
            (seen : ImmutableDictionary<ConcreteTypeHandle, Status>)
            (substituted : ImmutableHashSet<ConcreteTypeHandle>)
            (argDepth : int)
            (spelling : TypeDefn)
            : TypeSystemState * Result<ImmutableDictionary<ConcreteTypeHandle, Status>, TypeBindingFailure>
            =
            match TypeDefn.stripCustomModifiers spelling with
            | TypeDefn.GenericInstantiation _ when argDepth >= MaxNesting ->
                state,
                Error (
                    unmodelled
                        $"a field of %O{concrete} nests type arguments %d{MaxNesting} types deep; PawPrint does not follow a nesting that deep"
                )
            | TypeDefn.GenericInstantiation (_, args) as spelling when instantiatesValueType spelling ->
                (state, seen, args)
                |||> StateResult.fold (fun state seen arg ->
                    if isExactSelf typeInfo arg || (spelledElement arg).IsSome then
                        state, Ok seen
                    else

                    match loadArguments state seen substituted (argDepth + 1) arg with
                    | state, Error failure -> state, Error failure
                    | state, Ok seen ->

                    match concretize state arg with
                    | state, Error failure -> state, Error failure
                    | state, Ok argHandle ->

                    match TypeDefn.stripCustomModifiers arg with
                    | TypeDefn.GenericTypeParameter _ when substituted.Contains argHandle -> state, Ok seen
                    | arg when namesCanonParameter substituted arg ->
                        state,
                        Error (
                            unmodelled
                                $"loading the field types of %O{concrete}, CoreCLR loads %O{argHandle} over __Canon in place of a type it is still loading; PawPrint does not lay out an instantiation over __Canon"
                        )
                    | _ ->

                    fieldElementIn
                        loggerFactory
                        dotnetRuntimeDirs
                        baseClassTypes
                        state
                        seen
                        substituted
                        argDepth
                        Reached.TypeArgument
                        argHandle
                    |> fun (state, result) -> state, Result.map fst result
                )
            | _ -> state, Ok seen

        // Each instance field's signature is concretised against this instantiation's generic
        // arguments, in the declaring type's assembly; a field signature names no method generics.
        // A literal has no storage, static or not (`InitializeFieldDescs`).
        let state, fields =
            (state, (seen, []), typeInfo.Fields)
            |||> StateResult.fold (fun state (seen, acc) field ->
                if field.IsStatic || field.Attributes.HasFlag FieldAttributes.Literal then
                    state, Ok (seen, acc)
                else

                match spelledElement field.Signature with
                | Some element -> state, Ok (seen, (field.MarshallingDescriptor, element) :: acc)
                | None ->

                // Binding a spelling recurses through all of it, so its depth is bounded first. The
                // field's type is one type deeper than this one, and loads each type in its spelling.
                if nestsDeeperThan (MaxNesting - depth - 1) field.Signature then
                    state, Error (fieldTooDeep concrete)
                else

                // Binding the field's type binds its generic type before its arguments, as CoreCLR
                // does, so that a missing assembly is the one CoreCLR reports.
                match concretize state field.Signature with
                | state, Error failure -> state, Error failure
                | state, Ok fieldHandle ->

                let substituted =
                    if namesExactSelf typeInfo field.Signature then
                        substituted.Add handle
                    else
                        substituted

                match loadArguments state seen substituted (depth + 1) field.Signature with
                | state, Error failure -> state, Error failure
                | state, Ok seen ->

                match
                    fieldElementIn
                        loggerFactory
                        dotnetRuntimeDirs
                        baseClassTypes
                        state
                        seen
                        substituted
                        (depth + 1)
                        Reached.HeldByValue
                        fieldHandle
                with
                | state, Error failure -> state, Error failure
                | state, Ok (seen, element) -> state, Ok (seen, (field.MarshallingDescriptor, element) :: acc)
            )

        match fields with
        | Error failure -> state, Error failure
        | Ok (seen, fields) ->

        let fields = List.rev fields

        let layoutAndAnsi =
            match layoutMask with
            // `ofStruct` reads no charset for a type without layout.
            | TypeAttributes.AutoLayout -> Ok (TypeLayoutKind.Auto, true)
            | TypeAttributes.SequentialLayout
            | TypeAttributes.ExplicitLayout ->
                let layout =
                    if layoutMask = TypeAttributes.SequentialLayout then
                        TypeLayoutKind.Sequential
                    else
                        TypeLayoutKind.Explicit

                // `HasLayoutMetadata`: the charset off Windows, where `Auto` means ANSI.
                match typeInfo.TypeAttributes &&& TypeAttributes.StringFormatMask with
                | TypeAttributes.AnsiClass
                | TypeAttributes.AutoClass -> Ok (layout, true)
                | TypeAttributes.UnicodeClass -> Ok (layout, false)
                | _ ->
                    Error (
                        unmodelled
                            $"the value type %O{concrete} declares a custom string format, which CoreCLR refuses to load"
                    )
            | _ ->
                // .NET 11 reads this pattern as extended layout (`CStruct`, `CUnion`); .NET 10
                // refuses it.
                Error (
                    unmodelled $"the value type %O{concrete} declares extended layout, which PawPrint does not model"
                )

        // `CheckForSystemTypes`, which runs after the fields are placed, marks these CoreLib types
        // by name, and only a top-level one.
        let named (``namespace`` : string) (names : string list) : bool =
            isCoreLib
            && not typeInfo.IsNested
            && concrete.Namespace = ``namespace``
            && List.contains concrete.Name names

        let selfKind =
            if named "System" [ "Int128" ; "UInt128" ] then
                StructLayoutFacts.SelfKind.Int128
            elif named "System.Numerics" [ "Decimal32" ; "Decimal64" ; "Decimal128" ] then
                StructLayoutFacts.SelfKind.DecimalFloatingPoint
            else
                StructLayoutFacts.SelfKind.Ordinary

        let facts =
            layoutAndAnsi
            |> Result.map (fun (layout, ansi) -> StructLayoutFacts.ofStruct layout ansi selfKind fields)

        match facts with
        | Error failure -> state, Error failure
        | Ok facts -> state, Ok (seen.SetItem (handle, Completed facts), facts)

    /// The element type a field of `handle` is judged as, the walk having reached `handle` as
    /// `reached` says.
    and private fieldElementIn
        (loggerFactory : ILoggerFactory)
        (dotnetRuntimeDirs : AssemblySource)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (state : TypeSystemState)
        (seen : ImmutableDictionary<ConcreteTypeHandle, Status>)
        (substituted : ImmutableHashSet<ConcreteTypeHandle>)
        (depth : int)
        (reached : Reached)
        (handle : ConcreteTypeHandle)
        : TypeSystemState *
          Result<
              ImmutableDictionary<ConcreteTypeHandle, Status> * FieldBlittability.Element<StructLayoutFacts>,
              TypeBindingFailure
           >
        =
        match handle with
        | ConcreteTypeHandle.Pointer _ -> state, Ok (seen, FieldBlittability.Element.Pointer)
        | ConcreteTypeHandle.FunctionPointer _ -> state, Ok (seen, FieldBlittability.Element.FunctionPointer)
        | ConcreteTypeHandle.Byref _ -> state, Ok (seen, FieldBlittability.Element.Byref)
        | ConcreteTypeHandle.OneDimArrayZero _
        | ConcreteTypeHandle.Array _
        // A runtime-made subclass of CoreLib's `Continuation` class.
        | ConcreteTypeHandle.Continuation _ -> state, Ok (seen, FieldBlittability.Element.Reference)
        | ConcreteTypeHandle.Concrete _ ->

        match TypeSystemState.tryGetConcreteTypeInfo state handle with
        | None -> failwith $"LayoutFacts: the concrete handle %O{handle} has no TypeDef row"
        | Some (concrete, typeInfo) ->

        let primitive =
            if
                concrete.AssemblyFullName = baseClassTypes.Corelib.DefinitionFullName
                && concrete.Namespace = "System"
                && not typeInfo.IsNested
            then
                systemPrimitive (EmulatedRuntime.ofCoreLib baseClassTypes.Corelib) concrete.Name
            else
                None

        match primitive with
        | Some element -> state, Ok (seen, element)
        | None ->

        match categoryOf loggerFactory dotnetRuntimeDirs baseClassTypes state concrete typeInfo with
        | state, Error failure -> state, Error failure
        | state, Ok Category.Reference -> state, Ok (seen, FieldBlittability.Element.Reference)
        | state, Ok Category.Enum ->
            match enumElement loggerFactory dotnetRuntimeDirs baseClassTypes state handle with
            | state, Error failure -> state, Error failure
            | state, Ok element -> state, Ok (seen, element)
        | state, Ok Category.Struct ->

        match
            factsIn
                loggerFactory
                dotnetRuntimeDirs
                baseClassTypes
                state
                seen
                substituted
                depth
                reached
                handle
                concrete
                typeInfo
        with
        | state, Error failure -> state, Error failure
        | state, Ok (seen, facts) ->
            let isDecimal =
                concrete.AssemblyFullName = baseClassTypes.Corelib.DefinitionFullName
                && concrete.Namespace = "System"
                && concrete.Name = "Decimal"

            state, Ok (seen, FieldBlittability.Element.ValueType (isDecimal, facts))

    /// Load `handle`'s type arguments as CoreCLR does before loading `handle`: each value type
    /// among them, its own type arguments first.
    let private loadTypeArguments
        (loggerFactory : ILoggerFactory)
        (dotnetRuntimeDirs : AssemblySource)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (state : TypeSystemState)
        (handle : ConcreteTypeHandle)
        : TypeSystemState * Result<ImmutableDictionary<ConcreteTypeHandle, Status>, TypeBindingFailure>
        =
        // `loaded` holds the handles whose type arguments are loaded, so that an argument shared
        // across a nesting is walked once.
        let rec go
            (state : TypeSystemState)
            (seen : ImmutableDictionary<ConcreteTypeHandle, Status>, loaded : ImmutableHashSet<ConcreteTypeHandle>)
            (depth : int)
            (handle : ConcreteTypeHandle)
            : TypeSystemState *
              Result<
                  ImmutableDictionary<ConcreteTypeHandle, Status> * ImmutableHashSet<ConcreteTypeHandle>,
                  TypeBindingFailure
               >
            =
            match TypeSystemState.tryGetConcreteTypeInfo state handle with
            | None -> state, Ok (seen, loaded)
            | Some (concrete, _) ->

            if depth >= MaxNesting then
                state, Error (tooDeep concrete)
            else

            (state, (seen, loaded), concrete.Generics)
            |||> StateResult.fold (fun state (seen, loaded) arg ->
                if loaded.Contains arg then
                    state, Ok (seen, loaded)
                else

                match go state (seen, loaded) (depth + 1) arg with
                | state, Error failure -> state, Error failure
                | state, Ok (seen, loaded) ->

                match
                    fieldElementIn
                        loggerFactory
                        dotnetRuntimeDirs
                        baseClassTypes
                        state
                        seen
                        ImmutableHashSet.Empty
                        (depth + 1)
                        Reached.TypeArgument
                        arg
                with
                | state, Error failure -> state, Error failure
                | state, Ok (seen, _) -> state, Ok (seen, loaded.Add arg)
            )

        let state, result =
            go state (ImmutableDictionary.Empty, ImmutableHashSet.Empty) 0 handle

        state, Result.map fst result

    /// The layout facts of `handle`, or `None` where it is not a value type: a class, an
    /// interface, an array, a pointer or a byref. A type on the way that does not bind is the
    /// failure, as is a value type CoreCLR would refuse to load for a reason these facts read (such
    /// as one holding itself by value, or one that names as a type argument a type it is still
    /// loading), a nesting of value types deeper than the walk follows, and, under .NET 10's CoreLib,
    /// a value type that is, holds or loads one whose field names that one's own instantiation as a
    /// type argument, as .NET 10's CoreCLR on x64 Unix can die loading such types; each is returned
    /// with what loaded before it.
    let ofValueType
        (loggerFactory : ILoggerFactory)
        (dotnetRuntimeDirs : AssemblySource)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (state : TypeSystemState)
        (handle : ConcreteTypeHandle)
        : TypeSystemState * Result<ValueTypeLayoutFacts option, TypeBindingFailure>
        =
        match TypeSystemState.tryGetConcreteTypeInfo state handle with
        | None -> state, Ok None
        | Some (concrete, typeInfo) ->

        match categoryOf loggerFactory dotnetRuntimeDirs baseClassTypes state concrete typeInfo with
        | state, Error failure -> state, Error failure
        | state, Ok Category.Reference -> state, Ok None
        | state, Ok Category.Enum ->
            match loadTypeArguments loggerFactory dotnetRuntimeDirs baseClassTypes state handle with
            | state, Error failure -> state, Error failure
            | state, Ok _ ->

            match enumElement loggerFactory dotnetRuntimeDirs baseClassTypes state handle with
            | state, Error failure -> state, Error failure
            | state, Ok _ -> state, Ok (Some ValueTypeLayoutFacts.Enum)
        | state, Ok Category.Struct ->

        match loadTypeArguments loggerFactory dotnetRuntimeDirs baseClassTypes state handle with
        | state, Error failure -> state, Error failure
        | state, Ok seen ->

        let state, result =
            factsIn
                loggerFactory
                dotnetRuntimeDirs
                baseClassTypes
                state
                seen
                ImmutableHashSet.Empty
                0
                Reached.Asked
                handle
                concrete
                typeInfo

        state, result |> Result.map (snd >> ofStructFacts >> Some)
