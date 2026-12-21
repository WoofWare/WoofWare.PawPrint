namespace WoofWare.PawPrint

open System.Collections.Immutable
open System.Reflection.Metadata

/// The generic arguments a token supplies for the generic parameters of what it names: a
/// `MemberRef` whose parent is an instantiated type supplies the type's, a `MethodSpec` supplies
/// the method's. Each argument is a type in the *caller's* context, so an argument that is itself
/// a generic parameter is the caller's own and is read through the caller's instantiation.
type GenericSubstitution =
    {
        TypeArguments : ImmutableArray<TypeDefn> option
        MethodArguments : ImmutableArray<TypeDefn> option
    }

    /// No arguments: a generic parameter is the caller's own.
    static member None : GenericSubstitution =
        {
            TypeArguments = None
            MethodArguments = None
        }

/// The shapes of the generic parameters of the method being analysed, from its instantiation:
/// what `!n` and `!!n` mean where no token binds them. CoreCLR compiles each value-type
/// instantiation of a generic method separately, so an argument of type `T` is a float32 in
/// `M<float>` and the analysis sees it as one. Each function answers every index, one the
/// instantiation does not have included: IL may name a parameter its method does not have, and
/// only executing the instruction refuses it.
type GenericBinding =
    {
        TypeParameter : int -> SlotShape
        MethodParameter : int -> SlotShape
    }

    /// Every parameter is `Other`: the analysis of a body with no instantiation to consult.
    static member AtDefinition : GenericBinding =
        {
            TypeParameter = fun _ -> SlotShape.Other
            MethodParameter = fun _ -> SlotShape.Other
        }

/// What the return type of a `calli` signature is, as far as its leading type code says without
/// decoding a type.
[<RequireQualifiedAccess>]
type CalliReturn =
    /// `void`, under any custom modifiers.
    | Void
    /// `!n`, the generic parameter of the caller's type.
    | GenericTypeParameter of index : int
    /// `!!n`, the generic parameter of the caller's method.
    | GenericMethodParameter of index : int
    /// A type named by a type token, `class` and `valuetype` alike, or `None` for a token that
    /// names no type.
    | Token of TypeDefn option
    /// Any other type, by its leading code.
    | Code of SignatureTypeCode

/// The types a token-bearing instruction's token names, in the context of the module that owns the
/// body, as far as the instruction's stack effect depends on them.
[<RequireQualifiedAccess>]
type TokenTypes =
    /// A call through a token that names a method, with the generic arguments the token supplies.
    | Method of signature : TypeMethodSignature<TypeDefn> * substitution : GenericSubstitution
    /// `newobj` of a constructor a token names, with the generic arguments the token supplies, and
    /// the type that declares it, which is the type of the object or value `newobj` makes, or
    /// `None` where the token does not lead to one. The constructor's `this` is the object being
    /// made, not an argument on the stack.
    | Constructor of
        signature : TypeMethodSignature<TypeDefn> *
        substitution : GenericSubstitution *
        declaring : TypeDefn option
    /// A call through a token that names a standalone signature: how many values it takes from the
    /// stack, `this`
    /// included and the function pointer excluded, and its return type. Its parameter types are
    /// not decoded: they may use an encoding the type provider refuses, and a call that never
    /// executes must not be refused for that.
    | Calli of arguments : int * returns : CalliReturn
    /// The type of the field `ldfld` or `ldsfld` loads, with the generic arguments the token
    /// supplies.
    | Field of TypeDefn * GenericSubstitution
    /// The type `ldobj`, `unbox.any` or `ldelem` loads.
    | Type of TypeDefn

/// The stack effects of a body's token-bearing instructions, read from the metadata of the module
/// that owns the body. Every signature a token leads to is a blob in that same module, so nothing
/// here loads or resolves anything: a `MemberRef` into another assembly still carries its own
/// signature blob, and a `TypeRef` named as a primitive is judged by its name and the assembly
/// its resolution scope names.
[<RequireQualifiedAccess>]
module StackShapeTokens =

    let private isSingleOrDouble (ns : string) (name : string) : SlotShape option =
        if ns = "System" && name = "Single" then
            Some (SlotShape.Float FloatWidth.Single)
        elif ns = "System" && name = "Double" then
            Some (SlotShape.Float FloatWidth.Double)
        else
            None

    /// The assemblies a reference to `System.Single` or `System.Double` resolves into CoreLib's
    /// type from: CoreLib itself, and the facades that forward the primitives. A guest is free to
    /// declare its own `System.Single`, and to the JIT that is a struct; its references to it
    /// name the guest's assembly.
    let private frameworkAssemblies : Set<string> =
        Set.ofList [ "System.Private.CoreLib" ; "System.Runtime" ; "mscorlib" ; "netstandard" ]

    /// The shape a type reference names: a float only when named as the primitive and scoped to
    /// a framework assembly.
    let private shapeOfTypeRef (assembly : DumpedAssembly) (typeRef : TypeRef) : SlotShape =
        match isSingleOrDouble typeRef.Namespace typeRef.Name with
        | None -> SlotShape.Other
        | Some shape ->
            match typeRef.ResolutionScope with
            | TypeRefResolutionScope.Assembly handle ->
                match assembly.AssemblyReferences.TryGetValue handle with
                | true, reference when frameworkAssemblies.Contains reference.Name.Name -> shape
                | _ -> SlotShape.Other
            | TypeRefResolutionScope.ModuleDef _
            | TypeRefResolutionScope.ModuleRef _
            | TypeRefResolutionScope.TypeRef _ -> SlotShape.Other

    /// The shape of a value of this type, with a generic parameter's shape supplied by the
    /// caller: `typeParameter` for `!n` and `methodParameter` for `!!n`. A `TypeRef` named
    /// `System.Single` or `System.Double` is a float only when scoped to a framework assembly,
    /// and a `TypeDef` of that name only in CoreLib: a guest is free to declare its own
    /// `System.Single`, and to the JIT that is a struct.
    let rec shapeOfTypeDefnBinding
        (assembly : DumpedAssembly)
        (typeParameter : int -> SlotShape)
        (methodParameter : int -> SlotShape)
        (ty : TypeDefn)
        : SlotShape
        =
        match ty with
        | TypeDefn.PrimitiveType PrimitiveType.Single -> SlotShape.Float FloatWidth.Single
        | TypeDefn.PrimitiveType PrimitiveType.Double -> SlotShape.Float FloatWidth.Double
        | TypeDefn.PrimitiveType _ -> SlotShape.Other
        | TypeDefn.Modified modified ->
            shapeOfTypeDefnBinding assembly typeParameter methodParameter modified.Unmodified
        | TypeDefn.Pinned inner -> shapeOfTypeDefnBinding assembly typeParameter methodParameter inner
        | TypeDefn.GenericTypeParameter index -> typeParameter index
        | TypeDefn.GenericMethodParameter index -> methodParameter index
        | TypeDefn.FromReference (typeRef, _) -> shapeOfTypeRef assembly typeRef
        | TypeDefn.FromDefinition (identity, _) ->
            if
                identity.AssemblyFullName = assembly.DefinitionFullName
                && AssemblyDefinitionName.isNamed "System.Private.CoreLib" assembly.DefinitionFullName
            then
                match assembly.TypeDefs.TryGetValue identity.TypeDefinition.Get with
                | true, typeInfo ->
                    isSingleOrDouble typeInfo.Namespace typeInfo.Name
                    |> Option.defaultValue SlotShape.Other
                | false, _ -> SlotShape.Other
            else
                SlotShape.Other
        | TypeDefn.Array _
        | TypeDefn.Pointer _
        | TypeDefn.Byref _
        | TypeDefn.OneDimensionalArrayLowerBoundZero _
        | TypeDefn.GenericInstantiation _
        | TypeDefn.FunctionPointer _
        | TypeDefn.Void -> SlotShape.Other

    /// `shapeOfTypeDefnBinding` under the generic arguments a token supplies, and then the
    /// caller's own instantiation: a parameter the substitution does not bind is the caller's,
    /// and an argument is a type in the caller's context, so both are read through `binding`.
    let shapeOfTypeDefnWith
        (assembly : DumpedAssembly)
        (binding : GenericBinding)
        (substitution : GenericSubstitution)
        (ty : TypeDefn)
        : SlotShape
        =
        let inCaller (argument : TypeDefn) : SlotShape =
            shapeOfTypeDefnBinding assembly binding.TypeParameter binding.MethodParameter argument

        let bind (arguments : ImmutableArray<TypeDefn> option) (fallback : int -> SlotShape) (index : int) : SlotShape =
            match arguments with
            | Some arguments when index >= 0 && index < arguments.Length -> inCaller arguments.[index]
            | _ -> fallback index

        shapeOfTypeDefnBinding
            assembly
            (bind substitution.TypeArguments binding.TypeParameter)
            (bind substitution.MethodArguments binding.MethodParameter)
            ty

    /// `shapeOfTypeDefnWith` for a type no token supplies arguments for: an argument, local or
    /// return of the method itself.
    let shapeOfTypeDefn (assembly : DumpedAssembly) (binding : GenericBinding) (ty : TypeDefn) : SlotShape =
        shapeOfTypeDefnWith assembly binding GenericSubstitution.None ty

    /// Whether the type is `void` under any custom modifiers: an init-only setter returns
    /// `void modreq(IsExternalInit)`, which the signature decoder reports as a modified type
    /// rather than as `MethodReturnType.Void`, and a `ret` from it pops nothing.
    let rec private isVoid (ty : TypeDefn) : bool =
        match ty with
        | TypeDefn.Void -> true
        | TypeDefn.Modified modified -> isVoid modified.Unmodified
        | TypeDefn.Pinned inner -> isVoid inner
        | _ -> false

    /// What a call through this signature leaves on the stack: nothing for a void return, under
    /// any custom modifiers, and otherwise the shape of the returned value.
    let returnShape
        (assembly : DumpedAssembly)
        (binding : GenericBinding)
        (substitution : GenericSubstitution)
        (returnType : MethodReturnType<TypeDefn>)
        : SlotShape option
        =
        match returnType with
        | MethodReturnType.Void -> None
        | MethodReturnType.Returns ty ->
            if isVoid ty then
                None
            else
                Some (shapeOfTypeDefnWith assembly binding substitution ty)

    /// What a call through this signature takes from the stack and leaves on it, under the
    /// generic arguments the call site supplies.
    let calleeShape
        (assembly : DumpedAssembly)
        (binding : GenericBinding)
        (substitution : GenericSubstitution)
        (signature : TypeMethodSignature<TypeDefn>)
        : TokenShape
        =
        // An explicit `this` (ECMA-335 II.15.3) is already the first parameter type, so only an
        // implicit one adds a slot.
        let header = signature.Header.Get

        let arguments =
            signature.ParameterTypes.Length
            + (if header.IsInstance && not header.HasExplicitThis then
                   1
               else
                   0)

        TokenShape.Callee (arguments, returnShape assembly binding substitution signature.ReturnType)

    /// The type arguments a member reference's parent supplies: those of an instantiated type,
    /// and none for a type definition or reference.
    let private parentTypeArguments
        (assembly : DumpedAssembly)
        (parent : MetadataToken)
        : ImmutableArray<TypeDefn> option
        =
        match parent with
        | MetadataToken.TypeSpecification handle ->
            match assembly.TypeSpecs.TryGetValue handle with
            | true, spec ->
                match spec.Signature with
                | TypeDefn.GenericInstantiation (_, arguments) -> Some arguments
                | _ -> None
            | false, _ -> None
        | _ -> None

    /// The method signature a call token leads to and the generic arguments it supplies, or
    /// `None` for a token that does not name one: a field, a type, or a row the table does not
    /// have. Each is invalid IL, which the instruction refuses if it executes, and no claim is
    /// made about it ahead of that. The signatures here were decoded when the assembly was read,
    /// so nothing is decoded now.
    let rec private methodSignature
        (assembly : DumpedAssembly)
        (token : MetadataToken)
        : (TypeMethodSignature<TypeDefn> * GenericSubstitution) option
        =
        match token with
        | MetadataToken.MethodDef handle ->
            match assembly.Methods.TryGetValue handle with
            | true, definition -> Some (definition.Signature, GenericSubstitution.None)
            | false, _ -> None
        | MetadataToken.MemberReference handle ->
            match assembly.Members.TryGetValue handle with
            | true, reference ->
                match reference.Signature with
                | MemberSignature.Method signature ->
                    Some (
                        signature,
                        { GenericSubstitution.None with
                            TypeArguments = parentTypeArguments assembly reference.Parent
                        }
                    )
                | MemberSignature.Field _ -> None
            | false, _ -> None
        | MetadataToken.MethodSpecification handle ->
            match assembly.MethodSpecs.TryGetValue handle with
            | true, spec ->
                methodSignature assembly spec.Method
                |> Option.map (fun (signature, substitution) ->
                    signature,
                    { substitution with
                        MethodArguments = Some spec.Signature
                    }
                )
            | false, _ -> None
        | _ -> None

    /// The type a type-position token names, or `None` for a token that names no type.
    let private typeOfToken (assembly : DumpedAssembly) (token : MetadataToken) : TypeDefn option =
        match token with
        | MetadataToken.TypeDefinition handle ->
            match assembly.TypeDefs.TryGetValue handle with
            | true, typeInfo -> Some (TypeDefn.FromDefinition (typeInfo.Identity, SignatureTypeKind.Unknown))
            | false, _ -> None
        | MetadataToken.TypeReference handle ->
            match assembly.TypeRefs.TryGetValue handle with
            | true, typeRef -> Some (TypeDefn.FromReference (typeRef, SignatureTypeKind.Unknown))
            | false, _ -> None
        | MetadataToken.TypeSpecification handle ->
            match assembly.TypeSpecs.TryGetValue handle with
            | true, spec -> Some spec.Signature
            | false, _ -> None
        | _ -> None

    /// The type a type handle read from a signature blob names, or `None` for one that names no row
    /// of a type table of `assembly`: a blob that ends early reads as a nil handle. The reader folds
    /// a coded index whose row does not fit in 24 bits into the table and row it builds, so such a
    /// blob may name another table, no row, or an unrelated row of a type table.
    let private typeOfHandle (assembly : DumpedAssembly) (handle : EntityHandle) : TypeDefn option =
        match handle.Kind with
        | HandleKind.TypeDefinition
        | HandleKind.TypeReference
        | HandleKind.TypeSpecification when not handle.IsNil ->
            typeOfToken assembly (MetadataToken.ofInt (Ecma335.MetadataTokens.GetToken handle))
        | _ -> None

    /// The type that declares the method a call token names, or `None` for a token that leads to
    /// none: a member reference's parent that names no type, such as a module's global method.
    let rec private declaringType (assembly : DumpedAssembly) (token : MetadataToken) : TypeDefn option =
        match token with
        | MetadataToken.MethodDef handle ->
            match assembly.Methods.TryGetValue handle with
            | true, definition ->
                definition.TryDeclaringType
                |> Option.map (fun declaring -> TypeDefn.FromDefinition (declaring.Identity, SignatureTypeKind.Unknown))
            | false, _ -> None
        | MetadataToken.MemberReference handle ->
            match assembly.Members.TryGetValue handle with
            | true, reference ->
                match reference.Parent with
                // A call with a vararg tail names the method definition it calls through a member
                // reference whose parent is that definition.
                | MetadataToken.MethodDef _ as definition -> declaringType assembly definition
                | parent -> typeOfToken assembly parent
            | false, _ -> None
        | MetadataToken.MethodSpecification handle ->
            match assembly.MethodSpecs.TryGetValue handle with
            | true, spec -> declaringType assembly spec.Method
            | false, _ -> None
        | _ -> None

    /// The shape of a value a `calli` returns: a float's width, a generic parameter's binding, a
    /// type token's name and scope, and `Other` for anything else.
    let private calliReturnShape
        (assembly : DumpedAssembly)
        (binding : GenericBinding)
        (returns : CalliReturn)
        : SlotShape option
        =
        match returns with
        | CalliReturn.Void -> None
        | CalliReturn.GenericTypeParameter index -> Some (binding.TypeParameter index)
        | CalliReturn.GenericMethodParameter index -> Some (binding.MethodParameter index)
        // `valuetype System.Single` names the primitive by token rather than by code; the name
        // and scope decide, as they do for any other type.
        | CalliReturn.Token ty ->
            ty
            |> Option.map (shapeOfTypeDefn assembly binding)
            |> Option.defaultValue SlotShape.Other
            |> Some
        | CalliReturn.Code SignatureTypeCode.Single -> Some (SlotShape.Float FloatWidth.Single)
        | CalliReturn.Code SignatureTypeCode.Double -> Some (SlotShape.Float FloatWidth.Double)
        | CalliReturn.Code _ -> Some SlotShape.Other

    /// What the instruction whose token names these types takes from the stack and leaves on it,
    /// under the instantiation `binding`.
    let shapeOfTokenTypes (assembly : DumpedAssembly) (binding : GenericBinding) (types : TokenTypes) : TokenShape =
        match types with
        | TokenTypes.Method (signature, substitution) -> calleeShape assembly binding substitution signature
        | TokenTypes.Constructor (signature, _, _) -> TokenShape.Callee (signature.ParameterTypes.Length, None)
        | TokenTypes.Calli (arguments, returns) ->
            TokenShape.Callee (arguments, calliReturnShape assembly binding returns)
        | TokenTypes.Field (ty, substitution) -> TokenShape.Field (shapeOfTypeDefnWith assembly binding substitution ty)
        | TokenTypes.Type ty -> TokenShape.Type (shapeOfTypeDefn assembly binding ty)

    /// What a `calli` through this method-signature blob takes from the stack and the type it
    /// returns, read from the blob's header, its parameter count and its return type's leading
    /// code alone. `None` for a blob that is not a method signature or that ends early.
    let calliTypesOfBlob (assembly : DumpedAssembly) (blob : BlobReader) : TokenTypes option =
        let mutable blob = blob

        // The metadata reader answers a blob that ends early with an exception; that is a token
        // no call can execute through.
        try
            let header = blob.ReadSignatureHeader ()

            if header.Kind <> SignatureKind.Method then
                None
            else
                if header.IsGeneric then
                    blob.ReadCompressedInteger () |> ignore

                let parameters = blob.ReadCompressedInteger ()

                // The reader reports a type code it cannot read, a blob that ends early included,
                // as `Invalid` rather than by throwing.
                let rec returns () : CalliReturn option =
                    match blob.ReadSignatureTypeCode () with
                    | SignatureTypeCode.Invalid -> None
                    | SignatureTypeCode.OptionalModifier
                    | SignatureTypeCode.RequiredModifier ->
                        blob.ReadTypeHandle () |> ignore
                        returns ()
                    | SignatureTypeCode.Void -> Some CalliReturn.Void
                    | SignatureTypeCode.GenericTypeParameter ->
                        Some (CalliReturn.GenericTypeParameter (blob.ReadCompressedInteger ()))
                    | SignatureTypeCode.GenericMethodParameter ->
                        Some (CalliReturn.GenericMethodParameter (blob.ReadCompressedInteger ()))
                    | SignatureTypeCode.TypeHandle ->
                        Some (CalliReturn.Token (typeOfHandle assembly (blob.ReadTypeHandle ())))
                    // An instantiation is left at its leading code: its generic type and arguments
                    // are not decoded.
                    | code -> Some (CalliReturn.Code code)

                match returns () with
                | None -> None
                | Some returns ->

                // An explicit `this` (ECMA-335 II.15.3) is already the first parameter type, so
                // only an implicit one adds a slot.
                let arguments =
                    parameters
                    + (if header.IsInstance && not header.HasExplicitThis then
                           1
                       else
                           0)

                Some (TokenTypes.Calli (arguments, returns))
        with
        | :? System.BadImageFormatException
        | :? System.ArgumentOutOfRangeException -> None

    /// What a `calli` through this method-signature blob takes from the stack and leaves on it
    /// (`calliTypesOfBlob`), under the instantiation `binding`.
    let calliShapeOfBlob
        (assembly : DumpedAssembly)
        (binding : GenericBinding)
        (blob : BlobReader)
        : TokenShape option
        =
        calliTypesOfBlob assembly blob
        |> Option.map (shapeOfTokenTypes assembly binding)

    /// `calliTypesOfBlob` for the standalone signature a `calli` token names; `None` also for a
    /// row the table lacks.
    let private calliTypes (assembly : DumpedAssembly) (handle : StandaloneSignatureHandle) : TokenTypes option =
        let reader = assembly.PeReader.GetMetadataReader ()

        try
            calliTypesOfBlob assembly (reader.GetBlobReader (reader.GetStandaloneSignature(handle).Signature))
        with
        | :? System.BadImageFormatException
        | :? System.ArgumentOutOfRangeException -> None

    /// The type of the field a token names and the generic arguments the token supplies, or
    /// `None` for a token that names no field.
    let private fieldType
        (assembly : DumpedAssembly)
        (token : MetadataToken)
        : (TypeDefn * GenericSubstitution) option
        =
        match token with
        | MetadataToken.FieldDefinition handle ->
            match assembly.Fields.TryGetValue handle with
            | true, field -> Some (field.Signature, GenericSubstitution.None)
            | false, _ -> None
        | MetadataToken.MemberReference handle ->
            match assembly.Members.TryGetValue handle with
            | true, reference ->
                match reference.Signature with
                | MemberSignature.Field (_, ty) ->
                    Some (
                        ty,
                        { GenericSubstitution.None with
                            TypeArguments = parentTypeArguments assembly reference.Parent
                        }
                    )
                | MemberSignature.Method _ -> None
            | false, _ -> None
        | _ -> None

    /// The types one token-bearing instruction's token names, or `None` for an opcode whose effect
    /// does not depend on its token or a token that does not name what the opcode needs. Nothing
    /// here depends on the instantiation the body runs under: a generic parameter stays one.
    let typesOfMetadataToken
        (assembly : DumpedAssembly)
        (op : UnaryMetadataTokenIlOp)
        (token : MetadataToken)
        : TokenTypes option
        =
        match op with
        | UnaryMetadataTokenIlOp.Call
        | UnaryMetadataTokenIlOp.Callvirt
        | UnaryMetadataTokenIlOp.Calli ->
            match token with
            | MetadataToken.StandaloneSignature handle -> calliTypes assembly handle
            | _ -> methodSignature assembly token |> Option.map TokenTypes.Method
        | UnaryMetadataTokenIlOp.Newobj ->
            methodSignature assembly token
            |> Option.map (fun (signature, substitution) ->
                TokenTypes.Constructor (signature, substitution, declaringType assembly token)
            )
        | UnaryMetadataTokenIlOp.Ldfld
        | UnaryMetadataTokenIlOp.Ldsfld -> fieldType assembly token |> Option.map TokenTypes.Field
        | UnaryMetadataTokenIlOp.Ldobj
        | UnaryMetadataTokenIlOp.Unbox_Any
        | UnaryMetadataTokenIlOp.Ldelem -> typeOfToken assembly token |> Option.map TokenTypes.Type
        | UnaryMetadataTokenIlOp.Jmp
        | UnaryMetadataTokenIlOp.Castclass
        | UnaryMetadataTokenIlOp.Isinst
        | UnaryMetadataTokenIlOp.Newarr
        | UnaryMetadataTokenIlOp.Box
        | UnaryMetadataTokenIlOp.Unbox
        | UnaryMetadataTokenIlOp.Ldelema
        | UnaryMetadataTokenIlOp.Stfld
        | UnaryMetadataTokenIlOp.Stsfld
        | UnaryMetadataTokenIlOp.Ldflda
        | UnaryMetadataTokenIlOp.Ldsflda
        | UnaryMetadataTokenIlOp.Stelem
        | UnaryMetadataTokenIlOp.Initobj
        | UnaryMetadataTokenIlOp.Ldftn
        | UnaryMetadataTokenIlOp.Stobj
        | UnaryMetadataTokenIlOp.Constrained
        | UnaryMetadataTokenIlOp.Ldtoken
        | UnaryMetadataTokenIlOp.Cpobj
        | UnaryMetadataTokenIlOp.Sizeof
        | UnaryMetadataTokenIlOp.Ldvirtftn
        | UnaryMetadataTokenIlOp.Mkrefany
        | UnaryMetadataTokenIlOp.Refanyval -> None

    /// The effect of one token-bearing instruction under the instantiation `binding`
    /// (`typesOfMetadataToken`).
    let ofMetadataToken
        (assembly : DumpedAssembly)
        (binding : GenericBinding)
        (op : UnaryMetadataTokenIlOp)
        (token : MetadataToken)
        : TokenShape option
        =
        typesOfMetadataToken assembly op token
        |> Option.map (shapeOfTokenTypes assembly binding)

    /// The types the tokens of the instructions at `offsets` name, in a body whose operands are all
    /// metadata tokens of `assembly` (`typesOfMetadataToken`). Only what control can
    /// reach need be read (`StackFlow.reachable`): CoreCLR's importer reads only what it
    /// imports, and a token on dead code may name what cannot be resolved. A body minted by
    /// `Reflection.Emit` has `DynamicScope` operands instead, which only something holding the
    /// scope can read.
    let typesOfBody
        (assembly : DumpedAssembly)
        (offsets : Set<int>)
        (body : MethodInstructions)
        : Map<int, TokenTypes>
        =
        body.Instructions
        |> List.choose (fun (instruction, offset) ->
            match instruction with
            | _ when not (offsets.Contains offset) -> None
            | IlOp.UnaryMetadataToken (op, MetadataOperand.FromMetadata sourced) ->
                typesOfMetadataToken assembly op sourced.Token
                |> Option.map (fun types -> offset, types)
            | IlOp.UnaryMetadataToken (op, MetadataOperand.FromDynamicScope index) ->
                failwith
                    $"stack shape: %O{op} at offset %d{offset} names DynamicScope entry %d{index}, which metadata alone cannot read"
            | IlOp.UnaryMetadataToken (op, MetadataOperand.FromStubScope index) ->
                failwith
                    $"stack shape: %O{op} at offset %d{offset} names operand %d{index} of a stub the runtime emits, which metadata alone cannot read; `VmStub.tokenShapes` reads it"
            | IlOp.Nullary _
            | IlOp.UnaryConst _
            | IlOp.UnaryStringToken _
            | IlOp.Switch _ -> None
        )
        |> Map.ofList

    /// The token effects of the instructions at `offsets` (`typesOfBody`), under the instantiation
    /// `binding`.
    let ofBody
        (assembly : DumpedAssembly)
        (binding : GenericBinding)
        (offsets : Set<int>)
        (body : MethodInstructions)
        : Map<int, TokenShape>
        =
        typesOfBody assembly offsets body
        |> Map.map (fun _ types -> shapeOfTokenTypes assembly binding types)
