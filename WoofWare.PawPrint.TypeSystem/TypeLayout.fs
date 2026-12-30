namespace WoofWare.PawPrint

open System.Collections.Immutable
open System.Reflection
open System.Reflection.Metadata

/// Why CoreCLR's `MethodTableBuilder` refuses a type's use of `[InlineArray(N)]`: each is a
/// `TypeLoadException`.
[<RequireQualifiedAccess>]
type InlineArrayRefusal =
    /// `N` is not positive (`IDS_CLASSLOAD_INLINE_ARRAY_LENGTH`).
    | LengthNotPositive
    /// The type declares explicit layout (`IDS_CLASSLOAD_INLINE_ARRAY_EXPLICIT`).
    | ExplicitLayout
    /// The type declares a `ClassLayout.Size` (`IDS_CLASSLOAD_INLINE_ARRAY_EXPLICIT_SIZE`).
    | DeclaresSize of size : int
    /// The type declares `count` instance fields, where it must declare one
    /// (`IDS_CLASSLOAD_INLINE_ARRAY_FIELD_COUNT`).
    | FieldCount of count : int
    /// `N` elements of `elementSize` bytes pass the largest offset a field may have
    /// (`IDS_CLASSLOAD_FIELDTOOLARGE`).
    | TooLarge of elementSize : int

/// The rules CoreCLR applies to `[InlineArray(N)]` when it loads a value type.
[<RequireQualifiedAccess>]
module InlineArrayRule =

    /// The refusal of `[InlineArray(repeat)]` on the type `typeName`, for a message.
    let describe (typeName : string) (repeat : int) (refusal : InlineArrayRefusal) : string =
        let reason =
            match refusal with
            | InlineArrayRefusal.LengthNotPositive ->
                "the repeat count must be positive (CoreCLR's IDS_CLASSLOAD_INLINE_ARRAY_LENGTH)"
            | InlineArrayRefusal.ExplicitLayout ->
                "the type declares explicit layout, but an inline array may not (CoreCLR's IDS_CLASSLOAD_INLINE_ARRAY_EXPLICIT)"
            | InlineArrayRefusal.DeclaresSize size ->
                $"the type declares an explicit size of %d{size} bytes, but an inline array may not declare one (CoreCLR's IDS_CLASSLOAD_INLINE_ARRAY_EXPLICIT_SIZE)"
            | InlineArrayRefusal.FieldCount count ->
                $"declares %d{count} instance fields, but an inline array must declare exactly one (CoreCLR's IDS_CLASSLOAD_INLINE_ARRAY_FIELD_COUNT)"
            | InlineArrayRefusal.TooLarge elementSize ->
                $"%d{repeat} slots of %d{elementSize} bytes is %d{int64<int> repeat * int64<int> elementSize} bytes, which exceeds the %d{FIELD_OFFSET_LAST_REAL_OFFSET}-byte limit on a field offset (CoreCLR's IDS_CLASSLOAD_FIELDTOOLARGE)"

        $"[InlineArray(%d{repeat})] on %s{typeName}: %s{reason}"

    /// Whether a value type which declares `[InlineArray(repeat)]` may do so, given the size of each
    /// of its instance fields.
    ///
    /// Only hand-written IL can break any of these rules except the last.
    let check
        (layoutKind : TypeLayoutKind)
        (layout : Layout)
        (repeat : int)
        (fieldSizes : int list)
        : InlineArrayRefusal option
        =
        // In CoreCLR's order, but for the field count, which it checks first of all; the refusals
        // differ only in their message.
        if repeat <= 0 then
            Some InlineArrayRefusal.LengthNotPositive
        else

        // CoreCLR asks whether the type declares explicit layout (`HasExplicitFieldOffsetLayout`),
        // not whether its field has a FieldLayout row, which a sequential type may carry and ignore.
        match layoutKind with
        | TypeLayoutKind.Explicit -> Some InlineArrayRefusal.ExplicitLayout
        | TypeLayoutKind.Auto
        | TypeLayoutKind.Sequential ->

        match layout with
        // `[StructLayout(Sequential, Size = X)]` sets `ClassSize` without making the layout explicit,
        // so this is a condition of its own.
        | Layout.Custom (size = size) when size > 0 -> Some (InlineArrayRefusal.DeclaresSize size)
        | Layout.Custom _
        | Layout.Default ->

        match fieldSizes with
        | [ elementSize ] ->
            // CoreCLR multiplies the size it rounded the element up to
            // (`extendedSize > FIELD_OFFSET_LAST_REAL_OFFSET`, methodtablebuilder.cpp:8616 and :8669).
            // This multiplies the element's own, so it can only be the more permissive of the two.
            //
            // It must come before anything materialises the elements: `[InlineArray(1_000_000_000)]`
            // would otherwise ask for a billion cells and take the interpreter down with an OOM.
            if int64<int> repeat * int64<int> elementSize > FIELD_OFFSET_LAST_REAL_OFFSET then
                Some (InlineArrayRefusal.TooLarge elementSize)
            else
                None
        | fieldSizes -> Some (InlineArrayRefusal.FieldCount fieldSizes.Length)

/// Storage which layout treats as a single unit: a location of a type that is not laid out as a
/// value type with fields.
[<RequireQualifiedAccess>]
type StorageCell =
    | Boolean
    | Char
    | SByte
    | Byte
    | Int16
    | UInt16
    | Int32
    | UInt32
    | Int64
    | UInt64
    | Single
    | Double
    /// The integer inside `System.IntPtr` or `System.UIntPtr`, or a function pointer.
    | NativeInteger
    /// A byref or an unmanaged pointer.
    | Pointer
    /// A location of any reference type.
    | ObjectReference

[<RequireQualifiedAccess>]
module StorageCell =

    /// What placing a field of the cell's type needs to know.
    let shape (cell : StorageCell) : FieldShape =
        let size =
            match cell with
            | StorageCell.Boolean
            | StorageCell.SByte
            | StorageCell.Byte -> 1
            | StorageCell.Char
            | StorageCell.Int16
            | StorageCell.UInt16 -> 2
            | StorageCell.Int32
            | StorageCell.UInt32
            | StorageCell.Single -> 4
            | StorageCell.Int64
            | StorageCell.UInt64
            | StorageCell.Double
            | StorageCell.NativeInteger
            | StorageCell.Pointer
            | StorageCell.ObjectReference -> NATIVE_INT_SIZE

        {
            Size =
                {
                    Size = size
                    Alignment = size
                }
            StorageClass = FieldStorageClass.Primitive (cell = StorageCell.ObjectReference)
        }

/// How a storage location of some type is laid out: a local, a field, or an array element. A location
/// of a reference type holds a reference, whatever fields the type has.
[<RequireQualifiedAccess>]
type TypeLayout =
    | Cell of StorageCell
    | ValueType of ValueTypeLayout

    /// What placing a field of this type needs to know.
    member this.Shape : FieldShape =
        match this with
        | TypeLayout.Cell cell -> StorageCell.shape cell
        | TypeLayout.ValueType layout -> layout.Shape

/// The layout of a value type's instance.
and ValueTypeLayout =
    {
        Declared : ConcreteTypeHandle
        Facts : DeclaredTypeFacts
        /// One per declared instance field, in declaration order.
        Fields : ValueTypeField list
        /// `N` for an `[InlineArray(N)]` type, whose one declared field is then its first element;
        /// otherwise 1. Element `i` is `i` times the field's own size from the start: see
        /// `LevelToPlace.InlineArrayLength`.
        Repeat : int
        Shape : FieldShape
    }

/// A declared instance field of a value type.
and ValueTypeField =
    {
        Definition : FieldInfo<GenericParamFromMetadata, TypeDefn>
        /// The field's type, in the instantiation being laid out.
        Type : ConcreteTypeHandle
        Layout : TypeLayout
        Offset : int
    }

/// Why a value type has no layout. CoreCLR refuses to load a type with any of these, except where the
/// case says otherwise.
[<RequireQualifiedAccess>]
type TypeLayoutRefusal =
    /// The type's fields cannot be placed. The refusal names the field, where it is about one.
    | Placement of declared : ConcreteTypeHandle * refusal : InstancePlacementRefusal<string>
    /// The type's `TypeAttributes.LayoutMask` bits are `0x18`. .NET 10 refuses to load such a type
    /// (`MethodTableBuilder::CreateClass`, methodtablebuilder.cpp:144). .NET 11 gives it the layout its
    /// `ExtendedLayoutAttribute` names, which PawPrint does not implement.
    | ExtendedLayout of declared : ConcreteTypeHandle
    /// An enum is not the size of the integer it is over, because its metadata declares a size or an
    /// `[InlineArray]`. PawPrint does not know what CoreCLR makes of one.
    | EnumOfAnotherSize of declared : ConcreteTypeHandle
    /// A type may not be the inline array it declares itself to be.
    | InlineArray of declared : ConcreteTypeHandle * repeat : int * refusal : InlineArrayRefusal
    /// An enum does not have the one instance field, `value__`, that ECMA-335 II.14.3 requires of it.
    | MalformedEnum of declared : ConcreteTypeHandle
    /// A value type holds an instance of itself, directly or through the value types of its fields.
    | ContainsItself of declared : ConcreteTypeHandle

[<RequireQualifiedAccess>]
type TypeLayoutFailure =
    /// A type the layout depends on does not bind.
    | Unbound of TypeBindingFailure
    /// Every type bound, and the type or one it holds by value has no layout.
    | Refused of TypeLayoutRefusal

/// What laying a type out reads about it: everything there is to know before any arithmetic.
[<RequireQualifiedAccess>]
type private LayoutInput =
    | Cell of StorageCell
    /// A value type, with each of its declared instance fields and the field's type.
    | ValueType of
        TypeInfo<GenericParamFromMetadata, TypeDefn> *
        (FieldInfo<GenericParamFromMetadata, TypeDefn> * ConcreteTypeHandle) list

/// What laying types out has loaded, registered and worked out so far. The handles in a layout are
/// meaningful only with the `ConcreteTypes` returned beside it, so a caller that keeps the one must
/// keep the other.
type TypeLayoutContext =
    private
        {
            _ConcreteTypes : AllConcreteTypes
            _LoadedAssemblies : LoadedAssemblies
            /// The input for each nominal type reached so far. If a value type is here, so is the type of
            /// each of its fields.
            _Inputs : Map<ConcreteTypeHandle, LayoutInput>
            /// The answer for each nominal type laid out so far. Every occurrence of a type shares its one
            /// layout, so laying out `P<P<P<int>>>`, where `P<T>` holds two `T`s, visits each type once.
            _Known : Map<ConcreteTypeHandle, Result<TypeLayout, TypeLayoutRefusal>>
        }

    member this.ConcreteTypes : AllConcreteTypes = this._ConcreteTypes
    member this.LoadedAssemblies : LoadedAssemblies = this._LoadedAssemblies

[<RequireQualifiedAccess>]
module TypeLayoutContext =
    let make (concreteTypes : AllConcreteTypes) (loadedAssemblies : LoadedAssemblies) : TypeLayoutContext =
        {
            _ConcreteTypes = concreteTypes
            _LoadedAssemblies = loadedAssemblies
            _Inputs = Map.empty
            _Known = Map.empty
        }

    /// `context`, after its types have been registered in `concreteTypes` and its assemblies loaded in
    /// `loadedAssemblies`, each of which must have grown from the context's own.
    let withTypes
        (concreteTypes : AllConcreteTypes)
        (loadedAssemblies : LoadedAssemblies)
        (context : TypeLayoutContext)
        : TypeLayoutContext
        =
        { context with
            _ConcreteTypes = concreteTypes
            _LoadedAssemblies = loadedAssemblies
        }

    /// The definition's name and the handle, for a message. The generic arguments are left to the handle:
    /// they can share so much that spelling them out would be exponentially longer than the type.
    let nameOf (context : TypeLayoutContext) (handle : ConcreteTypeHandle) : string =
        match AllConcreteTypes.lookup handle context.ConcreteTypes with
        | None -> $"type %O{handle}"
        | Some concreteType when concreteType.Namespace = "" -> $"%s{concreteType.Name} (type %O{handle})"
        | Some concreteType -> $"%s{concreteType.Namespace}.%s{concreteType.Name} (type %O{handle})"

[<RequireQualifiedAccess>]
module TypeLayoutRefusal =

    /// The refusal, described for a run that stops on it.
    let describe (context : TypeLayoutContext) (refusal : TypeLayoutRefusal) : string =
        let name = TypeLayoutContext.nameOf context

        match refusal with
        | TypeLayoutRefusal.Placement (declared, refusal) ->
            let name = name declared

            $"refusing to lay out %s{name}: %s{InstancePlacementRefusal.describe name refusal}, which PawPrint does not model"
        | TypeLayoutRefusal.ExtendedLayout declared ->
            $"refusing to lay out %s{name declared}: the layout bits of its TypeAttributes are 0x18, which .NET 10 refuses to load with TypeLoadException (COR_E_TYPELOAD), and .NET 11 reads as extended layout; PawPrint models neither"
        | TypeLayoutRefusal.EnumOfAnotherSize declared ->
            $"refusing to lay out %s{name declared}: it is an enum whose metadata makes it a different size from its underlying integer, which PawPrint does not model"
        | TypeLayoutRefusal.MalformedEnum declared ->
            $"refusing to lay out %s{name declared}: it is an enum, but its instance fields are not the single `value__` that ECMA-335 II.14.3 requires; CoreCLR refuses to load the type with TypeLoadException, which PawPrint does not model"
        | TypeLayoutRefusal.InlineArray (declared, repeat, refusal) ->
            InlineArrayRule.describe (name declared) repeat refusal
        | TypeLayoutRefusal.ContainsItself declared ->
            $"refusing to lay out %s{name declared}: it holds an instance of itself by value; CoreCLR refuses to load the type with TypeLoadException (IDS_CLASSLOAD_GENERAL), which PawPrint does not model"

/// The layout of a type's storage, as CoreCLR's class loader works it out when it loads the type.
/// This is a fact about the type: nothing here constructs a value of it.
[<RequireQualifiedAccess>]
module TypeLayout =

    /// The CoreLib value types that are single cells. Each declares one instance field of its own type
    /// (`System.Int32.m_value : int32`), so they cannot be laid out from their fields.
    let private tryPrimitive
        (baseTypes : BaseClassTypes<DumpedAssembly>)
        (concreteType : ConcreteType<ConcreteTypeHandle>)
        : StorageCell option
        =
        let identity = concreteType.Identity

        if identity.AssemblyFullName <> baseTypes.Corelib.DefinitionFullName then
            None
        elif identity = baseTypes.Boolean.Identity then
            Some StorageCell.Boolean
        elif identity = baseTypes.Char.Identity then
            Some StorageCell.Char
        elif identity = baseTypes.SByte.Identity then
            Some StorageCell.SByte
        elif identity = baseTypes.Byte.Identity then
            Some StorageCell.Byte
        elif identity = baseTypes.Int16.Identity then
            Some StorageCell.Int16
        elif identity = baseTypes.UInt16.Identity then
            Some StorageCell.UInt16
        elif identity = baseTypes.Int32.Identity then
            Some StorageCell.Int32
        elif identity = baseTypes.UInt32.Identity then
            Some StorageCell.UInt32
        elif identity = baseTypes.Int64.Identity then
            Some StorageCell.Int64
        elif identity = baseTypes.UInt64.Identity then
            Some StorageCell.UInt64
        elif identity = baseTypes.Single.Identity then
            Some StorageCell.Single
        elif identity = baseTypes.Double.Identity then
            Some StorageCell.Double
        else
            None

    let private isNativeInteger
        (baseTypes : BaseClassTypes<DumpedAssembly>)
        (concreteType : ConcreteType<ConcreteTypeHandle>)
        : bool
        =
        concreteType.Identity = baseTypes.IntPtr.Identity
        || concreteType.Identity = baseTypes.UIntPtr.Identity

    /// Whether auto layout places a field of this value type among the primitives: a native integer, or an
    /// enum over a primitive. See `FieldStorageClass`.
    let private isPlacedAsPrimitive
        (baseTypes : BaseClassTypes<DumpedAssembly>)
        (concreteType : ConcreteType<ConcreteTypeHandle>)
        (facts : DeclaredTypeFacts)
        (fields : ValueTypeField list)
        : bool
        =
        if isNativeInteger baseTypes concreteType then
            true
        elif not facts.IsEnum then
            false
        else
            match fields with
            | [ field ] -> field.Layout.Shape.StorageClass = FieldStorageClass.Primitive false
            | _ -> false

    /// The cell a location of a structural type is, or `None` for a nominal type.
    let private tryStructural (handle : ConcreteTypeHandle) : StorageCell option =
        match handle with
        | ConcreteTypeHandle.Byref _
        | ConcreteTypeHandle.Pointer _ -> Some StorageCell.Pointer
        | ConcreteTypeHandle.FunctionPointer _ -> Some StorageCell.NativeInteger
        // What an array holds is not looked at: `struct S<T> { S<S<T>>[] Items; }` is legal, and
        // following the element type would name a new instantiation at every step, for ever.
        | ConcreteTypeHandle.OneDimArrayZero _
        | ConcreteTypeHandle.Array _
        | ConcreteTypeHandle.Continuation _ -> Some StorageCell.ObjectReference
        | ConcreteTypeHandle.Concrete _ -> None

    /// Bind the type of every field that a value of type `handle` holds, at any depth, and add the input
    /// for each. All that can go wrong here is that something does not bind.
    ///
    /// On a failure the context's inputs are incomplete, and the caller must discard them.
    let rec private bind
        (loadAssembly : IAssemblyLoad)
        (baseTypes : BaseClassTypes<DumpedAssembly>)
        (context : TypeLayoutContext)
        (handle : ConcreteTypeHandle)
        : TypeBindingFailure option * TypeLayoutContext
        =
        if (tryStructural handle).IsSome || Map.containsKey handle context._Inputs then
            None, context
        else

        let withInput (input : LayoutInput) (context : TypeLayoutContext) : TypeLayoutContext =
            { context with
                _Inputs = Map.add handle input context._Inputs
            }

        let concreteType =
            match AllConcreteTypes.lookup handle context.ConcreteTypes with
            | Some concreteType -> concreteType
            | None -> failwith $"BUG: asked to lay out %O{handle}, which is not a registered concrete type"

        match tryPrimitive baseTypes concreteType with
        | Some cell -> None, withInput (LayoutInput.Cell cell) context
        | None ->

        // Whether a type is a value type is a question about its base chain, and a field's type may be
        // the first thing in the run to name the assembly its base is in.
        let assemblies, failure =
            BaseChainLoading.tryEnsureTypeDefinitionBaseAssembliesLoaded
                loadAssembly
                context.LoadedAssemblies
                (context.LoadedAssemblies.ByDefinitionName concreteType.AssemblyFullName)
                concreteType.Definition.Get

        let context = TypeLayoutContext.withTypes context.ConcreteTypes assemblies context

        match failure with
        | Some failure -> Some (TypeBindingFailure.ofBaseChain failure), context
        | None ->

        let typeDef =
            (assemblies.ByDefinitionName concreteType.AssemblyFullName).TypeDefs.[concreteType.Definition.Get]

        // Neither the fields nor the generic arguments of a reference type are looked at, for the
        // reason an array's element is not: `struct S<T> { Box<S<S<T>>> Field; }`.
        if not (LoadedTypeInfo.isValueType baseTypes assemblies typeDef) then
            None, withInput (LayoutInput.Cell StorageCell.ObjectReference) context
        else

        // Added before the fields are followed, and without them, so that a type which contains itself is
        // followed once.
        let context = withInput (LayoutInput.ValueType (typeDef, [])) context

        let rec bindFields
            (context : TypeLayoutContext)
            (acc : (FieldInfo<GenericParamFromMetadata, TypeDefn> * ConcreteTypeHandle) list)
            (fields : FieldInfo<GenericParamFromMetadata, TypeDefn> list)
            : TypeBindingFailure option * TypeLayoutContext
            =
            match fields with
            | [] -> None, withInput (LayoutInput.ValueType (typeDef, List.rev acc)) context
            | field :: rest ->

            // A field's signature cannot mention a method's type parameters.
            let fieldType, concretization =
                TypeConcretization.concretizeType
                    {
                        ConcreteTypes = context.ConcreteTypes
                        LoadedAssemblies = context.LoadedAssemblies
                        BaseTypes = baseTypes
                    }
                    loadAssembly
                    concreteType.AssemblyFullName
                    concreteType.Generics
                    ImmutableArray.Empty
                    field.Signature

            let context =
                TypeLayoutContext.withTypes concretization.ConcreteTypes concretization.LoadedAssemblies context

            match fieldType with
            | Error failure -> Some failure, context
            | Ok fieldType ->

            match bind loadAssembly baseTypes context fieldType with
            | Some failure, context -> Some failure, context
            | None, context -> bindFields context ((field, fieldType) :: acc) rest

        typeDef.Fields
        |> List.filter (fun field -> not (field.Attributes.HasFlag FieldAttributes.Static))
        |> bindFields context []

    /// Lay out `handle`, whose input `context` has. `inProgress` holds the value types whose fields are
    /// being laid out.
    let rec private layOut
        (baseTypes : BaseClassTypes<DumpedAssembly>)
        (inProgress : Set<ConcreteTypeHandle>)
        (context : TypeLayoutContext)
        (handle : ConcreteTypeHandle)
        : Result<TypeLayout, TypeLayoutRefusal> * TypeLayoutContext
        =
        match tryStructural handle with
        | Some cell -> Ok (TypeLayout.Cell cell), context
        | None ->

        match Map.tryFind handle context._Known with
        | Some known -> known, context
        | None ->

        if Set.contains handle inProgress then
            Error (TypeLayoutRefusal.ContainsItself handle), context
        else

        let result, context =
            match Map.find handle context._Inputs with
            | LayoutInput.Cell cell -> Ok (TypeLayout.Cell cell), context
            | LayoutInput.ValueType (typeDef, fields) ->
                layOutValueType baseTypes (Set.add handle inProgress) context handle typeDef fields

        result,
        { context with
            _Known = Map.add handle result context._Known
        }

    and private layOutValueType
        (baseTypes : BaseClassTypes<DumpedAssembly>)
        (inProgress : Set<ConcreteTypeHandle>)
        (context : TypeLayoutContext)
        (handle : ConcreteTypeHandle)
        (typeDef : TypeInfo<GenericParamFromMetadata, TypeDefn>)
        (fields : (FieldInfo<GenericParamFromMetadata, TypeDefn> * ConcreteTypeHandle) list)
        : Result<TypeLayout, TypeLayoutRefusal> * TypeLayoutContext
        =
        if typeDef.TypeAttributes &&& TypeAttributes.LayoutMask = TypeAttributes.LayoutMask then
            Error (TypeLayoutRefusal.ExtendedLayout handle), context
        else

        let concreteType =
            AllConcreteTypes.lookup handle context.ConcreteTypes |> Option.get

        let rec layOutFields
            (context : TypeLayoutContext)
            (acc : (FieldInfo<GenericParamFromMetadata, TypeDefn> * ConcreteTypeHandle * TypeLayout) list)
            (fields : (FieldInfo<GenericParamFromMetadata, TypeDefn> * ConcreteTypeHandle) list)
            =
            match fields with
            | [] -> Ok (List.rev acc), context
            | (field, fieldType) :: rest ->

            let layout, context =
                if isNativeInteger baseTypes concreteType then
                    // `System.IntPtr._value : native int` is the integer itself.
                    Ok (TypeLayout.Cell StorageCell.NativeInteger), context
                else
                    layOut baseTypes inProgress context fieldType

            match layout with
            | Error refusal -> Error refusal, context
            | Ok layout -> layOutFields context ((field, fieldType, layout) :: acc) rest

        match layOutFields context [] fields with
        | Error refusal, context -> Error refusal, context
        | Ok fields, context ->

        place baseTypes context handle concreteType typeDef fields, context

    /// The layout of a value type, given that of each of its fields.
    and private place
        (baseTypes : BaseClassTypes<DumpedAssembly>)
        (context : TypeLayoutContext)
        (handle : ConcreteTypeHandle)
        (concreteType : ConcreteType<ConcreteTypeHandle>)
        (typeDef : TypeInfo<GenericParamFromMetadata, TypeDefn>)
        (fields : (FieldInfo<GenericParamFromMetadata, TypeDefn> * ConcreteTypeHandle * TypeLayout) list)
        : Result<TypeLayout, TypeLayoutRefusal>
        =
        let facts = DeclaredTypeFacts.ofTypeInfo baseTypes context.LoadedAssemblies typeDef

        let hasEnumFields =
            match fields with
            | [ definition, _, _ ] -> definition.Name = "value__"
            | _ -> false

        if facts.IsEnum && not hasEnumFields then
            Error (TypeLayoutRefusal.MalformedEnum handle)
        else

        let inlineArrayRefusal =
            typeDef.InlineArrayLength
            |> Option.bind (fun repeat ->
                fields
                |> List.map (fun (_, _, layout) -> layout.Shape.Size.Size)
                |> InlineArrayRule.check facts.LayoutKind facts.Layout repeat
                |> Option.map (fun refusal -> TypeLayoutRefusal.InlineArray (handle, repeat, refusal))
            )

        match inlineArrayRefusal with
        | Some refusal -> Error refusal
        | None ->

        let describe () : string = TypeLayoutContext.nameOf context handle

        let placed =
            InstanceFieldPlacement.placeLevel
                describe
                // A value type derives from `System.ValueType`, which places as no parent at all, or is
                // an enum, whose parent has no instance fields.
                None
                {
                    Facts = facts
                    Fields =
                        fields
                        |> List.map (fun (definition, fieldType, layout) ->
                            {
                                Field = (definition, fieldType, layout)
                                Shape = layout.Shape
                                ConfiguredOffset = definition.Offset
                            }
                        )
                    InlineArrayLength = typeDef.InlineArrayLength
                }

        match placed with
        | Error refusal ->
            let refusal =
                refusal
                |> InstancePlacementRefusal.map (fun (definition, _, _) -> definition.Name)

            Error (TypeLayoutRefusal.Placement (handle, refusal))
        | Ok (placed, instance) ->

        let fields =
            placed
            |> List.map (fun field ->
                let definition, fieldType, layout = field.Field

                {
                    Definition = definition
                    Type = fieldType
                    Layout = layout
                    Offset = field.Offset
                }
            )

        let isPrimitive = isPlacedAsPrimitive baseTypes concreteType facts fields

        if
            isPrimitive
            && fields
               |> List.exists (fun field -> field.Layout.Shape.Size.Size <> instance.InstanceSize)
        then
            Error (TypeLayoutRefusal.EnumOfAnotherSize handle)
        else

        {
            Declared = handle
            Facts = facts
            Fields = fields
            Repeat = typeDef.InlineArrayLength |> Option.defaultValue 1
            Shape =
                {
                    Size = InstanceFieldPlacement.instanceSize describe facts instance
                    StorageClass =
                        if isPrimitive then
                            FieldStorageClass.Primitive false
                        else
                            FieldStorageClass.ValueClass instance.ContainsReferences
                }
        }
        |> TypeLayout.ValueType
        |> Ok

    /// `bind`, with a failure leaving behind what it loaded and registered, and nothing else.
    let private bindAll
        (loadAssembly : IAssemblyLoad)
        (baseTypes : BaseClassTypes<DumpedAssembly>)
        (context : TypeLayoutContext)
        (handle : ConcreteTypeHandle)
        : TypeBindingFailure option * TypeLayoutContext
        =
        match bind loadAssembly baseTypes context handle with
        | None, context -> None, context
        | Some failure, after ->
            Some failure, TypeLayoutContext.withTypes after.ConcreteTypes after.LoadedAssemblies context

    /// The layout of a location of type `handle`, which must be registered in `context`.
    ///
    /// Laying a value type out needs the types of its instance fields, so this can load assemblies and
    /// register types that nothing else in the run names. The context returned has both, whether or
    /// not there is a layout.
    let ofHandle
        (loadAssembly : IAssemblyLoad)
        (baseTypes : BaseClassTypes<DumpedAssembly>)
        (context : TypeLayoutContext)
        (handle : ConcreteTypeHandle)
        : Result<TypeLayout, TypeLayoutFailure> * TypeLayoutContext
        =
        match bindAll loadAssembly baseTypes context handle with
        | Some failure, context -> Error (TypeLayoutFailure.Unbound failure), context
        | None, context ->

        let layout, context = layOut baseTypes Set.empty context handle
        Result.mapError TypeLayoutFailure.Refused layout, context

    /// Load every assembly, and register every type, that laying out any of `handles` needs. After
    /// this, `ofHandle` answers for each of them with a loader which may load nothing.
    ///
    /// Stops at the first type that does not bind, and returns why. This lays nothing out, so whether a
    /// type has a layout is left to whatever goes on to need it.
    let prepare
        (loadAssembly : IAssemblyLoad)
        (baseTypes : BaseClassTypes<DumpedAssembly>)
        (concreteTypes : AllConcreteTypes)
        (loadedAssemblies : LoadedAssemblies)
        (handles : ConcreteTypeHandle list)
        : Result<unit, TypeBindingFailure> * AllConcreteTypes * LoadedAssemblies
        =
        let rec go (context : TypeLayoutContext) (handles : ConcreteTypeHandle list) =
            match handles with
            | [] -> Ok (), context.ConcreteTypes, context.LoadedAssemblies
            | handle :: rest ->
                match bindAll loadAssembly baseTypes context handle with
                | Some failure, context -> Error failure, context.ConcreteTypes, context.LoadedAssemblies
                | None, context -> go context rest

        go (TypeLayoutContext.make concreteTypes loadedAssemblies) handles
