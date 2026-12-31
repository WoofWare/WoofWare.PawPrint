namespace WoofWare.PawPrint

open System.Reflection
open System.Reflection.Metadata

/// The rules CoreCLR holds the definition of an enum to: auto layout, no type parameters of its own, and
/// one field that is neither static nor a literal, whose signature is one an enum may be over. The field
/// may have any name, though every compiler calls it `value__`.
///
/// These are not all of CoreCLR's rules, so `trySupportedPrimitive` answers only for an enum that a compiler
/// could have written, which keeps to the others by construction.
[<RequireQualifiedAccess>]
module internal EnumDefinition =

    let unmodelled (diagnostic : string) : TypeBindingFailure =
        TypeBindingFailure.Unmodelled
            {
                Diagnostic = diagnostic
            }

    let isBackingPrimitive (primitive : PrimitiveType) : bool =
        match primitive with
        | PrimitiveType.Boolean
        | PrimitiveType.Char
        | PrimitiveType.SByte
        | PrimitiveType.Byte
        | PrimitiveType.Int16
        | PrimitiveType.UInt16
        | PrimitiveType.Int32
        | PrimitiveType.UInt32
        | PrimitiveType.Int64
        | PrimitiveType.UInt64
        | PrimitiveType.Single
        | PrimitiveType.Double
        | PrimitiveType.IntPtr
        | PrimitiveType.UIntPtr -> true
        | PrimitiveType.String
        | PrimitiveType.Object
        | PrimitiveType.TypedReference -> false

    let rec isNominalValueType (signature : TypeDefn) : bool =
        match signature with
        | TypeDefn.FromDefinition (_, SignatureTypeKind.ValueType)
        | TypeDefn.FromReference (_, SignatureTypeKind.ValueType) -> true
        | TypeDefn.GenericInstantiation (generic, _) -> isNominalValueType generic
        | _ -> false

    /// The one instance field of an enum's definition that is not a literal, or why CoreCLR refuses to
    /// load the enum. `describe` names the enum.
    let backingField
        (assemblies : LoadedAssemblies)
        (describe : string)
        (typeInfo : TypeInfo<GenericParamFromMetadata, TypeDefn>)
        : Result<FieldInfo<GenericParamFromMetadata, TypeDefn>, TypeBindingFailure>
        =
        if
            (typeInfo.TypeAttributes &&& TypeAttributes.LayoutMask)
            <> TypeAttributes.AutoLayout
        then
            Error (unmodelled $"the enum %s{describe} declares layout, which CoreCLR refuses to load")
        else

        let declaring = assemblies.ByDefinitionName typeInfo.AssemblyFullName
        // MethodTableBuilder checks the typical definition before any closed instantiation.
        // An enum may inherit its enclosing type's parameters, but may not introduce its own.
        let arityMatches =
            typeInfo.Generics.IsEmpty
            || (typeInfo.IsNested
                && declaring.TypeDefs.[typeInfo.DeclaringType].Generics.Length = typeInfo.Generics.Length)

        if not arityMatches then
            Error (
                unmodelled
                    $"the enum %s{describe} introduces generic parameters beyond its enclosing type, which CoreCLR refuses to load"
            )
        else

        // EnumerateFields and InitializeFieldDescs omit literals, including non-static ones.
        match
            typeInfo.Fields
            |> List.filter (fun field -> not field.IsStatic && not (field.Attributes.HasFlag FieldAttributes.Literal))
        with
        | [ field ] -> Ok field
        | fields ->
            Error (
                unmodelled
                    $"the enum %s{describe} has %d{fields.Length} non-literal instance fields, not one, which CoreCLR refuses to load"
            )

    let illegalBackingField (describe : string) (signature : TypeDefn) : TypeBindingFailure =
        unmodelled
            $"the enum %s{describe} has an illegal backing-field signature %O{signature}, which CoreCLR refuses to load"

    /// The primitive that backs every instantiation of `typeInfo`, if it is an enum, or why CoreCLR refuses
    /// to load it; `None` if it is not one. The answer cannot depend on the arguments, because CoreCLR
    /// refuses an enum whose backing field has the type of a type parameter. A backing field whose
    /// signature names a value type, as one backed by another enum does, is `Unmodelled`. The
    /// definition's base-chain assemblies must be loaded.
    let tryUnderlyingPrimitive
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (assemblies : LoadedAssemblies)
        (typeInfo : TypeInfo<GenericParamFromMetadata, TypeDefn>)
        : Result<PrimitiveType option, TypeBindingFailure>
        =
        if not (LoadedTypeInfo.isEnum baseClassTypes assemblies typeInfo) then
            Ok None
        else

        let describe = $"%s{typeInfo.Namespace}.%s{typeInfo.Name}"

        match backingField assemblies describe typeInfo with
        | Error failure -> Error failure
        | Ok field ->

        match TypeDefn.stripCustomModifiers field.Signature with
        | TypeDefn.PrimitiveType primitive when isBackingPrimitive primitive -> Ok (Some primitive)
        | signature when isNominalValueType signature ->
            Error (
                unmodelled
                    $"TODO: the enum %s{describe} has the backing-field signature %O{signature}, which names a value type; PawPrint does not resolve one to see whether it is an enum, as CoreCLR requires, where only the definition is known"
            )
        | signature -> Error (illegalBackingField describe signature)

    /// The type attributes an enum may have. Layout has a message of its own (`backingField`).
    let private usualAttributes : TypeAttributes =
        // `TypeAttributes.Serializable`, which .NET marks obsolete.
        let serializable = enum<TypeAttributes> 0x2000

        TypeAttributes.VisibilityMask
        ||| TypeAttributes.LayoutMask
        ||| TypeAttributes.StringFormatMask
        ||| TypeAttributes.Sealed
        ||| serializable
        ||| TypeAttributes.BeforeFieldInit

    /// What about the enum `typeInfo` is not as a compiler writes it, if anything is.
    ///
    /// A compiler writes one public field called `value__`, whose signature is a primitive without custom
    /// modifiers, and a public static literal of the enum's own type for each member. Of everything
    /// else that `TypeInfo` can say of a type, only its names, its custom attributes, and the type
    /// parameters of the type it is nested in are not looked at here.
    ///
    /// Nor is the constant of each member, which `TypeInfo` does not have. `NativeEnum`, which reads them,
    /// refuses one that is missing or is not of the underlying type.
    let private oddity (typeInfo : TypeInfo<GenericParamFromMetadata, TypeDefn>) : string option =
        let isMember (field : FieldInfo<GenericParamFromMetadata, TypeDefn>) : bool =
            // `[NonSerialized]`, `[SpecialName]` and `[MarshalAs]` on a member are kept as these flags. The first
            // is `FieldAttributes.NotSerialized`, which .NET marks obsolete.
            let allowed =
                enum<FieldAttributes> 0x0080
                ||| FieldAttributes.SpecialName
                ||| FieldAttributes.HasFieldMarshal

            let isOwnDefinition (signature : TypeDefn) : bool =
                match signature with
                | TypeDefn.FromDefinition (identity, SignatureTypeKind.ValueType) -> identity = typeInfo.Identity
                | _ -> false

            let isOwnType (signature : TypeDefn) : bool =
                match signature with
                | TypeDefn.GenericInstantiation (generic, arguments) ->
                    isOwnDefinition generic
                    && arguments.Length = typeInfo.Generics.Length
                    && arguments
                       |> Seq.indexed
                       |> Seq.forall (fun (i, argument) -> argument = TypeDefn.GenericTypeParameter i)
                | signature -> typeInfo.Generics.IsEmpty && isOwnDefinition signature

            isOwnType field.Signature
            && field.Attributes &&& ~~~allowed = (FieldAttributes.Public
                                                  ||| FieldAttributes.Static
                                                  ||| FieldAttributes.Literal
                                                  ||| FieldAttributes.HasDefault)

        let isValueField (field : FieldInfo<GenericParamFromMetadata, TypeDefn>) : bool =
            field.Name = "value__"
            && field.Attributes
               &&& ~~~(FieldAttributes.SpecialName ||| FieldAttributes.RTSpecialName) = FieldAttributes.Public

        let unusualAttributes = typeInfo.TypeAttributes &&& ~~~usualAttributes

        let isVariant ((_, parameter) : GenericParamFromMetadata) : bool = parameter.Variance.IsSome

        if unusualAttributes <> enum 0 then
            Some $"it has the type attributes %O{unusualAttributes}"
        elif not typeInfo.Methods.IsEmpty || not typeInfo.MethodImpls.IsEmpty then
            Some "it declares methods"
        elif not typeInfo.Events.IsEmpty then
            Some "it declares events"
        elif not typeInfo.ImplementedInterfaces.IsEmpty then
            Some "it implements an interface"
        elif typeInfo.InlineArrayLength.IsSome then
            Some "it is an [InlineArray]"
        elif typeInfo.HasIsByRefLikeAttribute then
            Some "it is byref-like"
        elif typeInfo.Layout <> Layout.Default then
            Some "it declares a size or a packing size"
        elif typeInfo.Generics |> Seq.exists isVariant then
            Some "it has a variant type parameter"
        else

        match typeInfo.Fields |> List.filter (isMember >> not) with
        | [ field ] when isValueField field ->
            match field.Signature with
            | TypeDefn.PrimitiveType _ -> None
            | signature -> Some $"the type of value__ is %O{signature}, not a plain primitive"
        | [] -> Some "it has no field value__"
        | fields ->
            let described =
                fields
                |> List.map (fun field -> $"%s{field.Name} (%O{field.Attributes})")
                |> String.concat ", "

            Some
                $"besides its public static literals it has %s{described}, where a compiler writes one public field called value__"

    /// `tryUnderlyingPrimitive`, for anything but a cast between arrays of open enums. It is also an error if
    /// a compiler could not have written the enum, though CoreCLR may load it: PawPrint makes no values of
    /// one, and does not say what it is over.
    ///
    /// That does not refuse a guest that only names the enum, as `typeof(E).IsEnum` does. CoreCLR would refuse to
    /// load one that breaks its rules, but PawPrint does not check any type for merely being named.
    let trySupportedPrimitive
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (assemblies : LoadedAssemblies)
        (typeInfo : TypeInfo<GenericParamFromMetadata, TypeDefn>)
        : Result<PrimitiveType option, TypeBindingFailure>
        =
        if not (LoadedTypeInfo.isEnum baseClassTypes assemblies typeInfo) then
            Ok None
        else

        match oddity typeInfo with
        | Some oddity ->
            Error (
                unmodelled
                    $"PawPrint does not support the enum %s{typeInfo.Namespace}.%s{typeInfo.Name}, because no compiler writes one like it: %s{oddity}"
            )
        | None -> tryUnderlyingPrimitive baseClassTypes assemblies typeInfo
