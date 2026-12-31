namespace WoofWare.PawPrint

open System.Reflection.Metadata

/// An argument CoreCLR does not admit in any instantiation (`Generics::CheckInstantiation`,
/// generics.cpp).
[<RequireQualifiedAccess>]
type MalformedArgument =
    | Byref
    | TypedReference
    | Void
    | Pointer
    | FunctionPointer

/// Why CoreCLR refuses to create a generic method's instantiation
/// (`MethodDesc::FindOrCreateAssociatedMethodDesc`, genmeth.cpp). It checks both in one condition,
/// once every argument and the method's declaring type have loaded.
[<RequireQualifiedAccess>]
type MethodInstantiationFault =
    /// The argument at index `argument` is one no instantiation may have.
    | Argument of argument : int * MalformedArgument
    /// The method declares `declared` generic parameters, and the instantiation supplies `supplied`
    /// arguments.
    | Arity of declared : int * supplied : int

/// Why CoreCLR's class loader refuses to build an array type over its element, in the order
/// `ClassLoader::CreateTypeHandleForTypeKey` (clsload.cpp:2688-2713) checks. Each case says which
/// exception CoreCLR raises.
[<RequireQualifiedAccess>]
type ArrayTypeKeyRefusal =
    /// A multi-dimensional array of rank below 1. `BadImageFormatException` (`BFA_MDARRAY_BADRANK`).
    | RankBelowOne
    /// An array over a byref. `TypeLoadException` (`IDS_CLASSLOAD_BYREFARRAY`).
    | ByRef
    /// An array over a byref-like type. `TypeLoadException` (`IDS_CLASSLOAD_BYREFLIKEARRAY`).
    | ByRefLike
    /// An array over `System.Void` itself. `TypeLoadException` (`IDS_CLASSLOAD_VOIDARRAY`).
    | Void
    /// An array of more than `ArrayRank.Max` dimensions. `TypeLoadException`
    /// (`IDS_CLASSLOAD_RANK_TOOLARGE`).
    | RankTooLarge

/// Which array type to build over an element: CoreCLR's two array type keys,
/// `ELEMENT_TYPE_SZARRAY` (`T[]`) and `ELEMENT_TYPE_ARRAY` with a rank (`T[*]`, `T[,]`, ...).
/// A rank-1 `MultiDim` is a different type from `SzArray`.
[<RequireQualifiedAccess>]
type ArrayTypeKind =
    | SzArray
    | MultiDim of rank : int

    override this.ToString () : string =
        match this with
        | ArrayTypeKind.SzArray -> "szarray"
        | ArrayTypeKind.MultiDim rank -> $"array of rank %d{rank}"

[<RequireQualifiedAccess>]
module ArrayTypeKind =
    /// The number of dimensions; an szarray has one.
    let rank (kind : ArrayTypeKind) : int =
        match kind with
        | ArrayTypeKind.SzArray -> 1
        | ArrayTypeKind.MultiDim rank -> rank

/// What CoreCLR's class loader asks of an array type's element before it builds the array.
type ArrayElementFacts =
    {
        /// The element is a byref.
        IsByRef : bool
        /// The element is a byref-like value type. A byref is not one.
        IsByRefLike : bool
        /// The element is `System.Void` itself, not a shape over it.
        IsVoid : bool
    }

/// Functions on <see cref="ArrayTypeKeyRefusal" />.
[<RequireQualifiedAccess>]
module ArrayTypeKeyRefusal =
    /// Why CoreCLR refuses to build an array of `kind` over an element of which `element` holds, if
    /// it does, decided in its order. Whoever builds an array type asks this, so that every route to
    /// one refuses alike.
    let ofArray (element : ArrayElementFacts) (kind : ArrayTypeKind) : ArrayTypeKeyRefusal option =
        let rank = ArrayTypeKind.rank kind

        if rank < 1 then
            Some ArrayTypeKeyRefusal.RankBelowOne
        elif element.IsByRef then
            Some ArrayTypeKeyRefusal.ByRef
        elif element.IsByRefLike then
            Some ArrayTypeKeyRefusal.ByRefLike
        elif element.IsVoid then
            Some ArrayTypeKeyRefusal.Void
        elif rank > ArrayRank.Max then
            Some ArrayTypeKeyRefusal.RankTooLarge
        else
            None

/// <summary>
/// A type that CoreCLR's class loader refuses to load, whatever kind of type it is, or a generic
/// method's instantiation it refuses to create, and why.
/// </summary>
/// <remarks>
/// This is a fact about the type or the instantiation, not about where it is named: CoreCLR raises
/// it wherever it loads the type or creates the instantiation, and does not raise it where it never
/// does (a <c>CLASS</c> local the JIT need not resolve, say). A consumer that turns a refusal into a
/// guest exception must therefore know that CoreCLR loads the type, or creates the instantiation, at
/// that point. Each case says which exception CoreCLR raises; the type
/// names are those its <c>TypeLoadException.TypeName</c> reports.
/// </remarks>
[<RequireQualifiedAccess>]
type TypeLoadRefusal =
    /// An instantiation of `definition` whose argument at index `argument` is one no instantiation may
    /// have. `TypeLoadException` (`IDS_CLASSLOAD_INVALIDINSTANTIATION`) naming the definition.
    | InvalidInstantiation of definition : ResolvedTypeIdentity * argument : int * MalformedArgument
    /// An instantiation of the generic method `method` of `declaringType`, refused for `fault`.
    /// `BadImageFormatException`, which names neither.
    | InvalidMethodInstantiation of
        declaringType : ResolvedTypeIdentity *
        method : string *
        fault : MethodInstantiationFault
    /// An instantiation of the generic method `method` of `declaringType` whose argument for the
    /// method's type parameter at index `parameter` that parameter's constraints reject, which
    /// CoreCLR checks as it creates the instantiated method
    /// (`InstantiatedMethodDesc::NewInstantiatedMethodDesc`, genmeth.cpp). `VerificationException`
    /// (`IDS_EE_METHOD_CONSTRAINTS_VIOLATION`).
    | MethodConstraintsViolated of declaringType : ResolvedTypeIdentity * method : string * parameter : int
    /// A signature spelled `named` as `spelled`, and the definition is the other kind.
    /// `TypeLoadException` (`BFA_CLASSLOAD_VALUETYPEMISMATCH`) naming `named`.
    | KindMismatch of named : ResolvedTypeIdentity * spelled : SignatureTypeKind
    /// An instantiation of `definition`, which declares `declared` generic parameters, with
    /// `supplied` arguments. `TypeLoadException` (`IDS_CLASSLOAD_TYPEWRONGNUMGENERICARGS`) naming the
    /// definition.
    | WrongArity of definition : ResolvedTypeIdentity * declared : int * supplied : int
    /// The generic `definition` named without an instantiation where a type is required.
    /// `TypeLoadException` (`IDS_CLASSLOAD_GENERAL`) naming the definition.
    | UninstantiatedDefinition of definition : ResolvedTypeIdentity
    /// `definition` derives from itself, and is the first definition that following the base chain
    /// of the type being loaded reaches twice. `TypeLoadException` (`IDS_CLASSLOAD_GENERAL`) naming
    /// the definition, from CoreCLR's detection of a recursive load
    /// (`ClassLoader::LoadTypeHandleForTypeKey_Body`, clsload.cpp).
    | CircularBaseType of definition : ResolvedTypeIdentity
    /// The value type `definition` has an instance field that holds a value of `definition`, directly or
    /// through the fields of other value types, so it would have no size. `TypeLoadException`
    /// (`IDS_CLASSLOAD_GENERAL`) naming the definition the load started from.
    | HoldsItself of definition : ResolvedTypeIdentity
    /// `!index`, where the context instantiates `inScope` type parameters.
    /// `BadImageFormatException`.
    | TypeParameterOutOfScope of index : int * inScope : int
    /// `!!index`, where the context instantiates `inScope` method parameters.
    /// `BadImageFormatException`.
    | MethodParameterOutOfScope of index : int * inScope : int
    /// An array type, refused for `refusal`, which says which exception CoreCLR raises.
    | InvalidArray of refusal : ArrayTypeKeyRefusal

/// Functions on <see cref="TypeLoadRefusal" />.
[<RequireQualifiedAccess>]
module TypeLoadRefusal =

    /// The refusal, described for a run that stops on it.
    let describe (refusal : TypeLoadRefusal) : string =
        match refusal with
        | TypeLoadRefusal.InvalidInstantiation (definition, argument, malformed) ->
            $"CoreCLR refuses to load an instantiation of %O{definition} with TypeLoadException: its argument %d{argument} is a %O{malformed}, which no instantiation may have"
        | TypeLoadRefusal.InvalidMethodInstantiation (declaringType, method, fault) ->
            let why =
                match fault with
                | MethodInstantiationFault.Argument (argument, malformed) ->
                    $"its argument %d{argument} is a %O{malformed}, which no instantiation may have"
                | MethodInstantiationFault.Arity (declared, supplied) ->
                    $"the method declares %d{declared} generic parameter(s), and the instantiation names %d{supplied} argument(s)"

            $"CoreCLR refuses an instantiation of the generic method %s{method} of %O{declaringType} with BadImageFormatException: %s{why}"
        | TypeLoadRefusal.MethodConstraintsViolated (declaringType, method, parameter) ->
            $"CoreCLR refuses an instantiation of the generic method %s{method} of %O{declaringType} with VerificationException: its argument %d{parameter} violates that type parameter's constraints"
        | TypeLoadRefusal.KindMismatch (named, spelled) ->
            $"CoreCLR refuses to load %O{named} with TypeLoadException: a signature spells it %O{spelled}, which it is not"
        | TypeLoadRefusal.WrongArity (definition, declared, supplied) ->
            $"CoreCLR refuses to load an instantiation of %O{definition} with TypeLoadException: it declares %d{declared} generic parameter(s), and the instantiation names %d{supplied} argument(s)"
        | TypeLoadRefusal.UninstantiatedDefinition definition ->
            $"CoreCLR refuses to load %O{definition} with TypeLoadException: it is a generic definition, named without an instantiation where a type is required"
        | TypeLoadRefusal.CircularBaseType definition ->
            let token =
                System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken (
                    System.Reflection.Metadata.TypeDefinitionHandle.op_Implicit definition.TypeDefinition.Get
                    : System.Reflection.Metadata.EntityHandle
                )

            $"CoreCLR refuses to load the type definition 0x%08x{token} of %s{definition.AssemblyFullName} with TypeLoadException: its base type chain is circular, so it derives from itself"
        | TypeLoadRefusal.HoldsItself definition ->
            $"CoreCLR refuses to load %O{definition} with TypeLoadException: it is a value type, and one of its fields holds a value of it, so it would have no size"
        | TypeLoadRefusal.TypeParameterOutOfScope (index, inScope) ->
            $"CoreCLR refuses a signature with BadImageFormatException: it names the type parameter !%d{index}, and its context instantiates %d{inScope}"
        | TypeLoadRefusal.MethodParameterOutOfScope (index, inScope) ->
            $"CoreCLR refuses a signature with BadImageFormatException: it names the method parameter !!%d{index}, and its context instantiates %d{inScope}"
        | TypeLoadRefusal.InvalidArray refusal ->
            match refusal with
            | ArrayTypeKeyRefusal.RankBelowOne ->
                "CoreCLR refuses a signature with BadImageFormatException: it names a multi-dimensional array of rank below 1"
            | ArrayTypeKeyRefusal.ByRef ->
                "CoreCLR refuses to load an array type with TypeLoadException: its element is a byref"
            | ArrayTypeKeyRefusal.ByRefLike ->
                "CoreCLR refuses to load an array type with TypeLoadException: its element is byref-like"
            | ArrayTypeKeyRefusal.Void ->
                "CoreCLR refuses to load an array type with TypeLoadException: its element is System.Void"
            | ArrayTypeKeyRefusal.RankTooLarge ->
                $"CoreCLR refuses to load an array type with TypeLoadException: it has more than %d{ArrayRank.Max} dimensions"
