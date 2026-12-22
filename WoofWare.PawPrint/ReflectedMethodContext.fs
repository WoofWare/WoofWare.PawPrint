namespace WoofWare.PawPrint

open System.Collections.Immutable

/// What ECMA-335 `!i` denotes in a reflected method's signature: CoreCLR takes it from
/// `declType.GetClassOrArrayInstantiation()` (`Signature_Init`, runtimehandles.cpp:1622, and
/// `SignatureNative::GetTypeContext`, runtimehandles.h:388), which for the typical
/// instantiation is the declaring definition's own type variables rather than an instantiation
/// of them.
///
/// Under a definition the `i`th argument is always that definition's `i`th variable, so it is
/// derivable rather than carried; an open construction carries its arguments, which may mix
/// closed types and variables.
[<RequireQualifiedAccess>]
type DeclaringTypeContext =
    /// The declaring type is an instantiation, so each `!i` denotes a runtime type.
    | Instantiation of typeGenerics : ImmutableArray<ConcreteTypeHandle>
    /// The declaring type is the generic definition itself.
    | Definition of definition : ResolvedTypeIdentity
    /// The declaring type is an open construction of `definition`, such as `Base&lt;T&gt;` over a
    /// deriving definition's `T`: each `!i` denotes the construction's `i`th argument.
    | OpenConstruction of definition : ResolvedTypeIdentity * arguments : ImmutableArray<RuntimeTypeHandleTarget>

/// What ECMA-335 `!!i` denotes in a reflected method's signature, which is the same
/// question as `DeclaringTypeContext` asks of `!i` and is answered independently of it: a
/// generic method definition can be declared by an instantiation (`Box&lt;int&gt;.Mix&lt;U&gt;`)
/// just as an ordinary method can be declared by a definition.
///
/// Derivable rather than carried, for the same reason as above: an unbound handle's `i`th
/// method argument is always that method's own `i`th variable. `MethodHandle.MethodGenerics`
/// being *empty* while the method declares parameters is precisely how a handle spells the
/// typical instantiation -- it is what `NativeRuntimeMethodHandle.isGenericMethodDefinition`
/// reads to answer `RuntimeMethodHandle.IsGenericMethodDefinition` -- so there is nothing to
/// widen and nothing extra to store.
///
/// `MakeGenericMethod` with an argument that itself mentions a variable is a third thing, and
/// is *not* this: it binds an argument that is neither closed nor the method's own formal.
/// `sourcesPure/MakeGenericMethodOpenArgument.cs` parks it.
[<RequireQualifiedAccess>]
type MethodGenericContext =
    /// The handle binds one runtime type per generic parameter the method declares.
    | Instantiation of methodGenerics : ImmutableArray<ConcreteTypeHandle>
    /// The handle is the generic method definition: the typical instantiation.
    | Definition

/// The context a reflected method's signature, and the local signature of its body, are read in:
/// what the variables they spell denote, plus the defining assembly, since token resolution against
/// either blob needs it.
///
/// The two axes are independent, and every combination of them occurs: a method declared by a
/// definition or by an instantiation, generic in itself or not.
type ReflectedMethodContext =
    {
        Assembly : DumpedAssembly
        Method : MethodInfo<GenericParamFromMetadata, GenericParamFromMetadata, TypeDefn>
        Identity : MetadataMethodIdentity
        DeclaringType : DeclaringTypeContext
        MethodGenerics : MethodGenericContext
    }

[<RequireQualifiedAccess>]
module ReflectedMethodContext =
    /// The context of the method `identity` names, whose assembly must be loaded.
    let ofIdentity
        (operation : string)
        (state : IlMachineState)
        (identity : MetadataMethodIdentity)
        : ReflectedMethodContext
        =
        let methodInfo =
            MethodHandleResolution.methodInfoOfMetadataIdentity operation state identity

        let assemblyFullName = identity.GetAssemblyFullName ()

        let assembly =
            state.LoadedAssembly assemblyFullName
            |> Option.defaultWith (fun () -> failwith $"%s{operation}: assembly %s{assemblyFullName} is not loaded")

        // The arguments a definition-level context supplies are what the signature's `!i` will be
        // read as, so the definition they instantiate has to be the one that declares this
        // MethodDef row.
        let requireDeclaredBy (definition : ResolvedTypeIdentity) : unit =
            match methodInfo.TryDeclaringType with
            | Some declaringType when declaringType.Identity = definition -> ()
            | Some declaringType ->
                failwith
                    $"%s{operation}: method %s{methodInfo.Name} is declared on %O{declaringType.Identity}, but its handle names %O{definition} as the declaring definition"
            | None ->
                failwith
                    $"%s{operation}: method %s{methodInfo.Name} has no declaring type, so it cannot be declared by the definition %O{definition} its handle names"

        let declaringTypeContext =
            match identity.GetDeclaringType () with
            | RuntimeTypeHandleTarget.OpenGenericTypeDefinition definition ->
                requireDeclaredBy definition
                DeclaringTypeContext.Definition definition
            | RuntimeTypeHandleTarget.OpenConstructed (definition, arguments) ->
                requireDeclaredBy definition

                if List.length arguments <> methodInfo.DeclaringTypeGenerics.Length then
                    failwith
                        $"%s{operation}: method %s{methodInfo.Name}'s declaring type has %d{methodInfo.DeclaringTypeGenerics.Length} generic parameters, but its handle names the open construction %O{identity.GetDeclaringType ()} with %d{List.length arguments} arguments"

                DeclaringTypeContext.OpenConstruction (definition, ImmutableArray.CreateRange arguments)
            | RuntimeTypeHandleTarget.Closed (ConcreteTypeHandle.Concrete _ as declaringTypeHandle) ->
                match AllConcreteTypes.lookup declaringTypeHandle state.TypeSystem.ConcreteTypes with
                | Some declaringType -> DeclaringTypeContext.Instantiation declaringType.Generics
                | None ->
                    failwith
                        $"%s{operation}: declaring type handle %O{declaringTypeHandle} was not concretized, so the method signature cannot be resolved"
            | RuntimeTypeHandleTarget.Closed declaringTypeHandle ->
                // CoreCLR reaches this via `declType.GetClassOrArrayInstantiation()`, which for an
                // array type yields its element type as a one-element instantiation, so the
                // runtime-generated array methods (Get/Set/Address/.ctor) resolve their signatures
                // against it. Those are `MethodHandle.FromArray` here, which
                // `NativeSignature.fillArrayMethodSignature`
                // answers; a metadata identity is never declared by a structural type.
                failwith
                    $"TODO: %s{operation} on a method whose declaring type is the structural type %O{declaringTypeHandle}; CoreCLR resolves such a signature against GetClassOrArrayInstantiation, which PawPrint does not model"
            | other ->
                // `MethodHandleRegistry` admits only `Closed`, `OpenGenericTypeDefinition` and
                // `OpenConstructed` when minting, so any other shape here means a handle was built
                // outside that chokepoint.
                failwith
                    $"%s{operation}: declaring type %O{other} cannot declare a metadata-backed method; MethodHandleRegistry refuses to mint such a handle, so this identity did not come from it"

        let methodGenerics = identity.GetMethodGenerics () |> ImmutableArray.CreateRange

        let methodGenericContext =
            if methodGenerics.IsEmpty then
                // Empty covers both "declares none" and "declares some, binds none". The two want
                // the same context -- a method declaring none cannot spell `!!i` at all, so the
                // formals it contributes are the empty vector either way.
                MethodGenericContext.Definition
            elif methodInfo.Generics.Length = methodGenerics.Length then
                MethodGenericContext.Instantiation methodGenerics
            else
                // Neither the typical instantiation nor a well-formed one. `MethodHandleRegistry`
                // binds either none or one per declared parameter, so this is a handle built
                // outside that chokepoint rather than a shape to model.
                let plural =
                    if methodInfo.Generics.Length = 1 then
                        "generic parameter"
                    else
                        "generic parameters"

                failwith
                    $"%s{operation}: method %s{methodInfo.Name} declares %d{methodInfo.Generics.Length} %s{plural} but its handle binds %d{methodGenerics.Length} generic argument(s); a handle binds either none (the typical instantiation) or one per declared parameter"

        {
            Assembly = assembly
            Method = methodInfo
            Identity = identity
            DeclaringType = declaringTypeContext
            MethodGenerics = methodGenericContext
        }

    /// The environment `ReflectedTypeTarget.reflectedTypeTarget` reads the method's types in.
    let environment
        (operation : string)
        (context : ReflectedMethodContext)
        : ReflectedTypeTarget.ReflectionTypeEnvironment
        =
        let typeVariables =
            match context.DeclaringType with
            | DeclaringTypeContext.Instantiation typeGenerics ->
                ReflectedTypeTarget.ReflectionVariableBinding.Bound typeGenerics
            | DeclaringTypeContext.Definition definition ->
                // Each `!i` denotes the definition's own `i`th variable, which is the very target
                // `RuntimeTypeHandle.GetInstantiation` hands the guest for
                // `typeof(G<>).GetGenericArguments()`, so the two are the same `Type` object.
                Seq.init
                    context.Method.DeclaringTypeGenerics.Length
                    (fun index -> RuntimeTypeHandleTarget.GenericParameter (definition, index))
                |> ImmutableArray.CreateRange
                |> ReflectedTypeTarget.ReflectionVariableBinding.Open
            | DeclaringTypeContext.OpenConstruction (_, arguments) ->
                // Each `!i` denotes the construction's own `i`th argument, the target
                // `RuntimeTypeHandle.GetInstantiation` hands the guest for its `GetGenericArguments()`.
                ReflectedTypeTarget.ReflectionVariableBinding.Open arguments

        let methodVariables =
            match context.MethodGenerics with
            | MethodGenericContext.Instantiation methodGenerics ->
                ReflectedTypeTarget.ReflectionVariableBinding.Bound methodGenerics
            | MethodGenericContext.Definition ->
                // A method variable is owned by the method as *declared*, so it is taken from the
                // MethodDef row's own declaring type rather than from the handle's. The two agree
                // by construction here -- `ResolvedTypeIdentity` names a TypeDef row and cannot
                // express an instantiation -- and this is the source that stays right if that ever
                // changes. Measured: `typeof(Box<>).GetMethod("Mix").GetGenericArguments()[0]` and
                // the `Box<int>` equivalent are reference-equal on real .NET, both reporting
                // `DeclaringType` as `Box<T>`; `TypeHandleRegistry` keys guest `Type` identity on
                // this target, so the two routes have to produce one value.
                let declaringDefinition =
                    match context.Method.TryDeclaringType with
                    | Some declaringType -> declaringType.Identity
                    | None ->
                        failwith
                            $"%s{operation}: method %s{context.Method.Name} declares generic parameters but has no declaring type to own them"

                let declaringMethod = context.Identity.GetMethodDefinitionHandle ()

                Seq.init
                    context.Method.Generics.Length
                    (fun index ->
                        RuntimeTypeHandleTarget.MethodGenericParameter (declaringDefinition, declaringMethod, index)
                    )
                |> ImmutableArray.CreateRange
                |> ReflectedTypeTarget.ReflectionVariableBinding.Open

        {
            TypeVariables = typeVariables
            MethodVariables = methodVariables
        }
