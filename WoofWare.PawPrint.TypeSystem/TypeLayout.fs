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

        $"[InlineArray(%d{repeat})] on %s{typeName}: %s{reason}"

    /// What can be said against a value type which declares `[InlineArray(repeat)]` and `fieldCount` instance
    /// fields, before it is placed. Only hand-written IL can break any of these rules.
    ///
    /// `None` does not mean that the type is small enough: `InstanceFieldPlacement.placeLevel` decides that.
    let checkBeforePlacing
        (layoutKind : TypeLayoutKind)
        (layout : Layout)
        (repeat : int)
        (fieldCount : int)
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

        if fieldCount = 1 then
            None
        else
            Some (InlineArrayRefusal.FieldCount fieldCount)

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
    /// An enum that PawPrint does not support (`EnumDefinition.trySupportedPrimitive`). CoreCLR loads some of
    /// these.
    | UnsupportedEnum of declared : ConcreteTypeHandle * reason : string
    /// A type may not be the inline array it declares itself to be.
    | InlineArray of declared : ConcreteTypeHandle * repeat : int * refusal : InlineArrayRefusal
    /// A field is a literal but not static (`FieldInfo.IsInstanceLiteral`). CoreCLR gives it no storage.
    | InstanceLiteral of declared : ConcreteTypeHandle * reason : string
    /// ECMA-335 does not allow the signature of a field, for `reason`. CoreCLR refuses to load the type, or
    /// lays the field out as something other than a value of the type that the signature names. It is one of these:
    ///
    /// * the signature is `PINNED`, which is for locals, or names `void`. CoreCLR refuses the type.
    /// * it spells a primitive as the value type it is, `VALUETYPE System.Byte`, where II.23.2.16 requires the
    ///   primitive's own element type. CoreCLR places the field as it would a struct.
    /// * in an image whose metadata table stream is version 1.0 (`TypeResolution.overlooksNominalSpelling`), it
    ///   spells a value type as a class, or the reverse. CoreCLR makes a field spelled `CLASS System.Guid` a
    ///   reference.
    | MalformedField of declared : ConcreteTypeHandle * field : string * reason : string
    /// A field is a `System.TypedReference`, which a byref-like type may have, although C# does not allow it.
    /// CoreCLR then ignores the sequential layout that the type declares (`TypeHasGCPointers`,
    /// classlayoutinfo.cpp), but not that of a type which holds this one.
    | TypedReferenceField of declared : ConcreteTypeHandle * field : string

[<RequireQualifiedAccess>]
type TypeLayoutFailure =
    /// A type the layout depends on does not bind, or holds a value of itself.
    | Unbound of TypeBindingFailure
    /// Every type bound, and the type or one it holds by value has no layout.
    | Refused of TypeLayoutRefusal

/// What laying a type out reads about it: everything there is to know before any arithmetic.
[<RequireQualifiedAccess>]
type private LayoutInput =
    | Cell of StorageCell
    /// A value type, with each instance field it declares, but for literals, and the field's type. `depth` is
    /// the most value types that hold one another by value, starting from this one.
    | ValueType of
        TypeInfo<GenericParamFromMetadata, TypeDefn> *
        fields : (FieldInfo<GenericParamFromMetadata, TypeDefn> * ConcreteTypeHandle) list *
        depth : int

/// What laying types out has loaded, registered and worked out so far. The handles in a layout are
/// meaningful only with the `ConcreteTypes` returned beside it, so a caller that keeps the one must
/// keep the other.
type TypeLayoutContext =
    private
        {
            _ConcreteTypes : AllConcreteTypes
            _LoadedAssemblies : LoadedAssemblies
            /// The input for each nominal type reached so far. If a value type is here, so is the type of
            /// each of its fields, unless the field is one that `TypeLayoutRefusal.MalformedField` refuses.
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
        | TypeLayoutRefusal.UnsupportedEnum (declared, reason) -> $"refusing to lay out %s{name declared}: %s{reason}"
        | TypeLayoutRefusal.InstanceLiteral (declared, reason) -> $"refusing to lay out %s{name declared}: %s{reason}"
        | TypeLayoutRefusal.MalformedField (declared, field, reason) ->
            $"refusing to lay out %s{name declared}: the signature of its field %s{field} %s{reason}, which ECMA-335 does not allow; PawPrint does not model what CoreCLR makes of it"
        | TypeLayoutRefusal.TypedReferenceField (declared, field) ->
            $"refusing to lay out %s{name declared}: its field %s{field} is a System.TypedReference, for which CoreCLR has a layout rule of its own that PawPrint does not model"
        | TypeLayoutRefusal.InlineArray (declared, repeat, refusal) ->
            InlineArrayRule.describe (name declared) repeat refusal

/// The layout of a type's storage, as CoreCLR's class loader works it out when it loads the type.
/// This is a fact about the type: nothing here constructs a value of it.
///
/// That a type has a layout here does not mean that CoreCLR loads it. The refusals are the cases in which
/// there is no layout to give, not all that CoreCLR checks. Among what is not checked: that references in
/// an explicit-layout type are aligned and not overlapped (#2276), that an explicit-layout type is not
/// generic, and that only a byref-like type has a byref-like field.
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

    /// Why `TypeLayoutRefusal.MalformedField` refuses `signature`, of a field whose type is `fieldType`, if it
    /// does.
    let rec private tryMalformed
        (baseTypes : BaseClassTypes<DumpedAssembly>)
        (context : TypeLayoutContext)
        (signature : TypeDefn)
        (fieldType : ConcreteTypeHandle)
        : string option
        =
        match signature with
        | TypeDefn.Modified modified -> tryMalformed baseTypes context modified.Unmodified fieldType
        | TypeDefn.Pinned _ -> Some "is pinned"
        | TypeDefn.Void -> Some "names void"
        | TypeDefn.FromReference (_, spelled)
        | TypeDefn.FromDefinition (_, spelled) ->
            let fieldType =
                AllConcreteTypes.lookup fieldType context.ConcreteTypes |> Option.get

            let isPrimitive =
                (tryPrimitive baseTypes fieldType).IsSome || isNativeInteger baseTypes fieldType

            if fieldType.Identity = baseTypes.Void.Identity then
                Some "names void"
            elif isPrimitive && spelled = SignatureTypeKind.ValueType then
                Some "spells a primitive as a value type"
            elif TypeResolution.spellingMismatches baseTypes context.LoadedAssemblies fieldType.Identity spelled then
                Some "spells a value type as a class, or a class as a value type"
            else
                None
        | _ -> None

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

    /// The most value types that may hold one another by value. CoreCLR has no such limit (it loads a type nested
    /// 1,600 deep), but each level takes some of the host's stack, here and wherever a value is walked.
    [<Literal>]
    let private MAX_BY_VALUE_DEPTH = 500

    let private tooDeep (ty : ConcreteType<ConcreteTypeHandle>) : TypeBindingFailure =
        TypeBindingFailure.Unmodelled
            {
                Diagnostic =
                    $"%s{ty.Namespace}.%s{ty.Name} is part of a value type that nests more than %d{MAX_BY_VALUE_DEPTH} deep by value, which PawPrint does not follow"
            }

    /// `LayoutInput.ValueType`'s `depth` of a type that has been bound; 0 for one that is a cell.
    let private boundDepth (context : TypeLayoutContext) (handle : ConcreteTypeHandle) : int =
        match Map.tryFind handle context._Inputs with
        | Some (LayoutInput.ValueType (depth = depth)) -> depth
        | Some (LayoutInput.Cell _)
        | None -> 0

    /// Bind the type of every field that a value of type `handle` holds, at any depth, and add the input
    /// for each. All that can go wrong here is that something does not bind, or holds a value of itself.
    ///
    /// The walk reached `handle` at `position`, through fields of the value types `inProgress`.
    ///
    /// On a failure the context's inputs are incomplete, and the caller must discard them.
    let rec private bind
        (loadAssembly : IAssemblyLoad)
        (baseTypes : BaseClassTypes<DumpedAssembly>)
        (context : TypeLayoutContext)
        (inProgress : Set<ConcreteTypeHandle>)
        (position : ByValuePosition)
        (handle : ConcreteTypeHandle)
        : TypeBindingFailure option * TypeLayoutContext
        =
        if inProgress.Contains handle then
            let ty = AllConcreteTypes.lookup handle context.ConcreteTypes |> Option.get
            Some (ByValueNesting.refusal ty), context
        elif (tryStructural handle).IsSome then
            None, context
        elif Map.containsKey handle context._Inputs then
            // Refused here if it is too deep where it is, although it was not where it was bound.
            if inProgress.Count + boundDepth context handle > MAX_BY_VALUE_DEPTH then
                let ty = AllConcreteTypes.lookup handle context.ConcreteTypes |> Option.get
                Some (tooDeep ty), context
            else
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

        let typeDef =
            (context.LoadedAssemblies.ByDefinitionName concreteType.AssemblyFullName)
                .TypeDefs.[concreteType.Definition.Get]

        // Neither the fields nor the generic arguments of a reference type are looked at, for the
        // reason an array's element is not: `struct S<T> { Box<S<S<T>>> Field; }`.
        if not (LoadedTypeInfo.isValueType baseTypes context.LoadedAssemblies typeDef) then
            None, withInput (LayoutInput.Cell StorageCell.ObjectReference) context
        elif ByValueNesting.isEndless concreteType position then
            Some (ByValueNesting.refusal concreteType), context
        elif inProgress.Count >= MAX_BY_VALUE_DEPTH then
            Some (tooDeep concreteType), context
        else

        // `deepest` is the depth of the deepest value that `acc` holds.
        let rec bindFields
            (context : TypeLayoutContext)
            (deepest : int)
            (acc : (FieldInfo<GenericParamFromMetadata, TypeDefn> * ConcreteTypeHandle) list)
            (fields : FieldInfo<GenericParamFromMetadata, TypeDefn> list)
            : TypeBindingFailure option * TypeLayoutContext
            =
            match fields with
            | [] -> None, withInput (LayoutInput.ValueType (typeDef, List.rev acc, deepest + 1)) context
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

            // `System.IntPtr._value : native int` is the integer itself, not another `IntPtr`.
            // A malformed field does not hold a value of the type it names.
            if
                isNativeInteger baseTypes concreteType
                || (tryMalformed baseTypes context field.Signature fieldType).IsSome
            then
                bindFields context deepest ((field, fieldType) :: acc) rest
            else

            match
                bind
                    loadAssembly
                    baseTypes
                    context
                    (inProgress.Add handle)
                    (ByValueNesting.field concreteType position field.Signature)
                    fieldType
            with
            | Some failure, context -> Some failure, context
            | None, context ->
                bindFields context (max deepest (boundDepth context fieldType)) ((field, fieldType) :: acc) rest

        // CoreCLR never looks at the type of a literal. One that is not static is refused by
        // `layOutValueType`, which is not needed unless the layout is.
        typeDef.Fields
        |> List.filter (fun field -> not field.IsStatic && not field.IsInstanceLiteral)
        |> bindFields context 0 []

    /// Lay out `handle`, whose input `context` has. This ends, because `bind` refuses a type that holds a
    /// value of itself.
    let rec private layOut
        (baseTypes : BaseClassTypes<DumpedAssembly>)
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

        let result, context =
            match Map.find handle context._Inputs with
            | LayoutInput.Cell cell -> Ok (TypeLayout.Cell cell), context
            | LayoutInput.ValueType (typeDef, fields, _) -> layOutValueType baseTypes context handle typeDef fields

        result,
        { context with
            _Known = Map.add handle result context._Known
        }

    and private layOutValueType
        (baseTypes : BaseClassTypes<DumpedAssembly>)
        (context : TypeLayoutContext)
        (handle : ConcreteTypeHandle)
        (typeDef : TypeInfo<GenericParamFromMetadata, TypeDefn>)
        (fields : (FieldInfo<GenericParamFromMetadata, TypeDefn> * ConcreteTypeHandle) list)
        : Result<TypeLayout, TypeLayoutRefusal> * TypeLayoutContext
        =
        if typeDef.TypeAttributes &&& TypeAttributes.LayoutMask = TypeAttributes.LayoutMask then
            Error (TypeLayoutRefusal.ExtendedLayout handle), context
        else

        match typeDef.Fields |> List.tryFind _.IsInstanceLiteral with
        | Some field -> Error (TypeLayoutRefusal.InstanceLiteral (handle, field.InstanceLiteralRefusal)), context
        | None ->

        match
            fields
            |> List.tryPick (fun (field, fieldType) ->
                tryMalformed baseTypes context field.Signature fieldType
                |> Option.map (fun reason -> field, reason)
            )
        with
        | Some (field, reason) -> Error (TypeLayoutRefusal.MalformedField (handle, field.Name, reason)), context
        | None ->

        let isTypedReference (fieldType : ConcreteTypeHandle) : bool =
            match AllConcreteTypes.lookup fieldType context.ConcreteTypes with
            | Some fieldType -> fieldType.Identity = baseTypes.TypedReference.Identity
            | None -> false

        match fields |> List.tryFind (fun (_, fieldType) -> isTypedReference fieldType) with
        | Some (field, _) -> Error (TypeLayoutRefusal.TypedReferenceField (handle, field.Name)), context
        | None ->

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
                    layOut baseTypes context fieldType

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
        match EnumDefinition.trySupportedPrimitive baseTypes context.LoadedAssemblies typeDef with
        | Error failure -> Error (TypeLayoutRefusal.UnsupportedEnum (handle, TypeBindingFailure.describe failure))
        | Ok _ ->

        let facts = DeclaredTypeFacts.ofTypeInfo baseTypes context.LoadedAssemblies typeDef

        let inlineArrayRefusal =
            typeDef.InlineArrayLength
            |> Option.bind (fun repeat ->
                InlineArrayRule.checkBeforePlacing facts.LayoutKind facts.Layout repeat fields.Length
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

        // Auto layout places a native integer, and an enum, among the primitives. See `FieldStorageClass`.
        let placedAsPrimitive = facts.IsEnum || isNativeInteger baseTypes concreteType

        {
            Declared = handle
            Facts = facts
            Fields = fields
            Repeat = typeDef.InlineArrayLength |> Option.defaultValue 1
            Shape =
                {
                    Size = InstanceFieldPlacement.instanceSize describe facts instance
                    StorageClass =
                        if placedAsPrimitive then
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
        match bind loadAssembly baseTypes context Set.empty ByValueNesting.start handle with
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

        let layout, context = layOut baseTypes context handle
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
