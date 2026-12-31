namespace WoofWare.PawPrint

open System.Reflection
open System.Reflection.Metadata

/// The rules CoreCLR holds the definition of an enum to: auto layout, no type parameters of its own, no
/// methods, and one field that is neither static nor a literal, whose signature is one an enum may be over. The field
/// may have any name, though every compiler calls it `value__`.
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

        let declaresMethod =
            typeInfo.Methods
            |> List.exists (fun method ->
                match method.TryMetadata with
                | Some facts when VtableGap.isMarker facts.MethodAttributes method.Name ->
                    not (VtableGap.isWellFormed method.Name)
                | Some _
                | None -> true
            )

        // What `EnumerateClassFields` refuses of a field, literal or not.
        let hasContradictoryField =
            typeInfo.Fields
            |> List.exists (fun field ->
                field.Attributes.HasFlag (FieldAttributes.Literal ||| FieldAttributes.InitOnly)
                || field.Attributes &&& FieldAttributes.FieldAccessMask = FieldAttributes.FieldAccessMask
            )

        // CoreCLR refuses a static field that is a byref or of a byref-like type. A value type's signature does
        // not say which it is, so none is accepted.
        let hasDoubtfulStatic =
            typeInfo.Fields
            |> List.exists (fun field ->
                field.IsStatic
                && not (field.Attributes.HasFlag FieldAttributes.Literal)
                && (
                    match TypeDefn.stripCustomModifiers field.Signature with
                    | TypeDefn.Byref _
                    | TypeDefn.PrimitiveType PrimitiveType.TypedReference -> true
                    | signature -> isNominalValueType signature
                )
            )

        if declaresMethod then
            Error (unmodelled $"the enum %s{describe} declares methods, which CoreCLR refuses to load")
        elif hasContradictoryField then
            Error (
                unmodelled
                    $"the enum %s{describe} has a field that is both literal and init-only, or whose accessibility is not one there is, which CoreCLR refuses to load"
            )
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
        elif hasDoubtfulStatic then
            Error (
                unmodelled
                    $"the enum %s{describe} has a static field, not a literal, whose type is a byref or a value type; CoreCLR refuses to load the enum if that type is byref-like, which PawPrint does not work out here"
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

    /// Why PawPrint refuses to make values of the enum `typeInfo`, though CoreCLR may load it, if it does:
    /// something about it is not as a compiler writes it. `backing` is the field `backingField` gives.
    ///
    /// Compilers write one field called `value__`, whose signature is a primitive without custom
    /// modifiers, and otherwise only static literals. Whatever reads an enum's fields may rely on that.
    let unsupported
        (describe : string)
        (typeInfo : TypeInfo<GenericParamFromMetadata, TypeDefn>)
        (backing : FieldInfo<GenericParamFromMetadata, TypeDefn>)
        : TypeBindingFailure option
        =
        let refuse (what : string) : TypeBindingFailure option =
            Some (
                unmodelled
                    $"the enum %s{describe} %s{what}, which no compiler writes; CoreCLR may load it, but PawPrint does not support it"
            )

        if backing.Name <> "value__" then
            refuse $"has a field called %s{backing.Name} where it should be value__"
        else

        match backing.Signature with
        | TypeDefn.PrimitiveType _ ->
            typeInfo.Fields
            |> List.tryFind (fun field ->
                field.Handle <> backing.Handle
                && not (field.IsStatic && field.Attributes.HasFlag FieldAttributes.Literal)
            )
            |> Option.bind (fun field -> refuse $"has a second field, %s{field.Name}, that is not a static literal")
        | signature -> refuse $"is over %O{signature}, not a plain primitive"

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

    /// `tryUnderlyingPrimitive`, for whoever is to make or read a value of the enum: it is also an error if
    /// PawPrint does not make values of it (`unsupported`).
    let tryUnderlyingPrimitiveOfValue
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

        match unsupported describe typeInfo field with
        | Some failure -> Error failure
        | None -> tryUnderlyingPrimitive baseClassTypes assemblies typeInfo
