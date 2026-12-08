namespace WoofWare.PawPrint

open System.Collections.Generic
open System.Collections.Immutable
open Microsoft.Extensions.Logging

/// Which method implements an interface method on a receiver whose type supplies one: CoreCLR's
/// interface dispatch map.
///
/// The question has two halves, and they belong to different types. *Which slot* implements an
/// interface method is decided by the type whose level of the chain mapped it -- at type load, by
/// `MethodTableBuilder::PlaceInterfaceMethods` and `PlaceMethodImpls` -- and that type records only
/// the entries it contributes, not what it inherits. *What that slot holds* is then read from the
/// receiver's own vtable, so that an override further down the chain is what runs. Dispatch walks
/// from the receiver upwards and takes the first level that maps the method
/// (`MethodTable::FindDispatchEntry`, methodtable.cpp).
///
/// A default interface body is not in the map: a receiver no level of which maps the method falls
/// through to `FindDefaultInterfaceImplementation`, which is the caller's business.
[<RequireQualifiedAccess>]
module ConcreteInterfaceDispatch =

    /// Resolve one entry of `ownerTy`'s `ImplementedInterfaces` list to the concrete interface
    /// it names, registering that instantiation in the ConcreteTypes registry if it is not
    /// already there. An interface that does not bind is the failure.
    let internal resolveImplementedInterface
        (loggerFactory : ILoggerFactory)
        (dotnetRuntimeDirs : AssemblySource)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (ownerTy : ConcreteType<ConcreteTypeHandle>)
        (impl : WoofWare.PawPrint.InterfaceImplementation)
        (state : TypeSystemState)
        : TypeSystemState *
          Result<
              ConcreteTypeHandle * ConcreteType<ConcreteTypeHandle> * TypeInfo<GenericParamFromMetadata, TypeDefn>,
              TypeBindingFailure
           >
        =
        let ownerAssy =
            state._LoadedAssemblies.ByDefinitionName ownerTy.Identity.AssemblyFullName

        let implAssy =
            match state.LoadedAssembly impl.RelativeToAssembly.FullName with
            | Some assy -> assy
            | None -> ownerAssy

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
                ownerTy.Generics
                ImmutableArray.Empty
                implTypeDefn
        with
        | state, Error failure -> state, Error failure
        | state, Ok implHandle ->

        match TypeSystemState.tryGetConcreteTypeInfo state implHandle with
        | Some (implTy, typeInfo) -> state, Ok (implHandle, implTy, typeInfo)
        | None -> failwith $"Interface implementation handle %O{implHandle} was not registered or has no TypeDef row"

    /// The substitution an InterfaceImpl row's own spelling denotes, read in `spellingContext`.
    let private spelledInterfaceSubstitution
        (operation : string)
        (spellingAssembly : DumpedAssembly)
        (spellingContext : TypeConcretization.SubstitutionContext)
        (implementedTypeInfo : TypeInfo<GenericParamFromMetadata, TypeDefn>)
        (token : MetadataToken)
        : TypeConcretization.SubstitutionContext
        =
        let arguments =
            match token with
            | MetadataToken.TypeDefinition _
            | MetadataToken.TypeReference _ -> ImmutableArray.Empty
            | MetadataToken.TypeSpecification handle ->
                // A TypeSpec blob may begin with custom modifiers, which CoreCLR passes over when it
                // loads the type the blob names.
                match TypeDefn.stripCustomModifiers spellingAssembly.TypeSpecs.[handle].Signature with
                | TypeDefn.GenericInstantiation (_, arguments) -> ImmutableArray.CreateRange arguments
                | _ -> ImmutableArray.Empty
            | other ->
                failwith
                    $"%s{operation}: an InterfaceImpl row in %s{spellingAssembly.Name.Name} names its interface with %O{other}, which is not a TypeDefOrRefOrSpec"

        // The row supplies one argument per variable the interface declares, or the image would not
        // load. Checked because a decomposition bug above would otherwise surface as a signature
        // comparison reading past the end of a substitution.
        if arguments.Length <> implementedTypeInfo.Generics.Length then
            failwith
                $"%s{operation}: an InterfaceImpl row in %s{spellingAssembly.Name.Name} names %s{implementedTypeInfo.Namespace}.%s{implementedTypeInfo.Name}, which declares %d{implementedTypeInfo.Generics.Length} generic parameter(s), with %d{arguments.Length} argument(s)"

        TypeConcretization.SubstitutionContext.forBase spellingAssembly.DefinitionFullName arguments spellingContext

    /// One entry of a generic definition's interface map, read in the definition's own vocabulary:
    /// nothing in it is closed. A closed type's map is its definition's, entry for entry, each entry
    /// closed under the type's arguments; this is the map CoreCLR builds once per definition
    /// (`MethodTableBuilder::LoadApproxInterfaceMap`), whose shape every instantiation keeps.
    type internal DefinitionInterfaceMapEntry =
        {
            /// The interface's definition.
            Interface : ResolvedTypeIdentity
            TypeInfo : TypeInfo<GenericParamFromMetadata, TypeDefn>
            /// The interface's arguments, read in the vocabulary of the generic definition whose map
            /// this is, which is where CoreCLR compares an interface method's signature against the
            /// type's candidates, and where two entries are told apart. Closing both sides first would
            /// let two distinct declarations coincide: `C<T> : I<int>` declaring `M(T)` and `M(int)`
            /// must bind `I<int>.M(int)` to `M(int)` alone, even in `C<int>`.
            Substitution : TypeConcretization.SubstitutionContext
            /// The type lists this interface in its own InterfaceImpl rows, rather than reaching it
            /// only through its parent or through another interface. A declared interface the parent
            /// also implements is *re-implemented*: its slots are matched afresh against the type's
            /// own methods.
            DeclaredOnType : bool
            /// The parent's interface map already holds this instantiation.
            ImplementedByParent : bool
        }

    /// One InterfaceImpl row the definition walk read: the type's own, its parent's, or one of an
    /// interface it expanded.
    type internal DefinitionInterfaceMapRow =
        {
            /// The row's interface as the row spells it, read in the definition's vocabulary.
            Spelling : TypeConcretization.SubstitutionArgument
            /// The position, in the map's entries, of the instantiation the row names.
            Entry : int
        }

    /// A generic definition's interface map, and every row read to build it.
    type internal DefinitionInterfaceMap =
        {
            Entries : DefinitionInterfaceMapEntry list
            /// Every row the walk read, the parent's first, in the order it read them. The first row
            /// naming an instantiation added its entry; a later one adds nothing. CoreCLR still loads
            /// every row's interface as written, in this order (`LoadExactInterfaceMap`), so closing
            /// the map concretises each row, and a row that does not load fails the type.
            Rows : DefinitionInterfaceMapRow list
        }

    /// A row as the definition walk read it.
    [<RequireQualifiedAccess>]
    type private WalkedRow =
        /// A row read in the definition's vocabulary, naming an entry.
        | Read of DefinitionInterfaceMapRow
        /// A row whose arguments cannot be read in the definition's vocabulary (a variable its
        /// context does not supply, or the wrong number of them), or that names no nominal type. It
        /// names no entry. CoreCLR finds such a row only when it loads the row's arguments
        /// (`LoadExactInterfaceMap`), in row order with the others, so closing loads it there;
        /// `failure` is what is reported should loading it succeed.
        | Unreadable of spelling : TypeConcretization.SubstitutionArgument * failure : TypeBindingFailure

    /// What the definition walk builds: the map's entries, and every row read, the last first.
    type private WalkedDefinition =
        {
            Entries : DefinitionInterfaceMapEntry list
            RowsLastFirst : WalkedRow list
        }

    /// One entry of a closed type's interface map (`bmtInterfaceEntry`): its definition's entry, and
    /// the interface instantiation that entry closes to under the type's arguments.
    type internal InterfaceMapEntry =
        {
            /// The entry on the type's generic definition, which carries the substitution and the two
            /// flags `PlaceInterfaceMethods` decides placement by.
            Definition : DefinitionInterfaceMapEntry
            /// The interface instantiation, as the type sees it.
            Interface : ConcreteTypeHandle
            Type : ConcreteType<ConcreteTypeHandle>
        }

    /// `SubstitutionContext.rebase` over every substitution and spelling of a parent's map at once,
    /// re-reading each context the map shares once and sharing the result. A chain of interfaces each
    /// passing its arguments to the next nests one context inside the next, so re-reading each
    /// occurrence afresh would take time exponential in the chain's length.
    let private rebaseMap
        (definition : ResolvedTypeIdentity)
        (arguments : ImmutableArray<TypeConcretization.SubstitutionArgument>)
        (map : WalkedDefinition)
        : WalkedDefinition
        =
        // Keyed on the array itself: `ImmutableArray` compares by reference.
        let rebased =
            Dictionary<
                ImmutableArray<TypeConcretization.SubstitutionArgument>,
                ImmutableArray<TypeConcretization.SubstitutionArgument>
             > ()

        let rec rebaseContext
            (context : ImmutableArray<TypeConcretization.SubstitutionArgument>)
            : ImmutableArray<TypeConcretization.SubstitutionArgument>
            =
            match rebased.TryGetValue context with
            | true, result -> result
            | false, _ ->
                let result = context |> ImmutableArray.map rebaseArgument
                rebased.[context] <- result
                result

        and rebaseArgument
            (argument : TypeConcretization.SubstitutionArgument)
            : TypeConcretization.SubstitutionArgument
            =
            match argument with
            | TypeConcretization.SubstitutionArgument.Spelled (assembly, spelling, inner) ->
                TypeConcretization.SubstitutionArgument.Spelled (assembly, spelling, rebaseContext inner)
            | TypeConcretization.SubstitutionArgument.Closed _
            | TypeConcretization.SubstitutionArgument.Formal _ ->
                // A leaf: `rebase` itself says what it becomes, and checks a variable's owner.
                (TypeConcretization.SubstitutionContext.rebase
                    definition
                    arguments
                    {
                        TypeConcretization.SubstitutionContext.Arguments = ImmutableArray.Create argument
                    })
                    .Arguments.[0]

        {
            Entries =
                map.Entries
                |> List.map (fun entry ->
                    { entry with
                        Substitution =
                            {
                                TypeConcretization.SubstitutionContext.Arguments =
                                    rebaseContext entry.Substitution.Arguments
                            }
                        DeclaredOnType = false
                        ImplementedByParent = true
                    }
                )
            RowsLastFirst =
                map.RowsLastFirst
                |> List.map (fun row ->
                    match row with
                    | WalkedRow.Read row ->
                        WalkedRow.Read
                            { row with
                                Spelling = rebaseArgument row.Spelling
                            }
                    | WalkedRow.Unreadable (spelling, failure) ->
                        WalkedRow.Unreadable (rebaseArgument spelling, failure)
                )
        }

    /// The first type variable `spelling` names that a context of `typeArity` variables and no method
    /// variables does not supply, as concretisation refuses it.
    let rec private firstOutOfScope (typeArity : int) (spelling : TypeDefn) : TypeLoadRefusal option =
        match spelling with
        | TypeDefn.GenericTypeParameter index when index < 0 || index >= typeArity ->
            Some (TypeLoadRefusal.TypeParameterOutOfScope (index, typeArity))
        | TypeDefn.GenericMethodParameter index -> Some (TypeLoadRefusal.MethodParameterOutOfScope (index, 0))
        | TypeDefn.GenericInstantiation (head, arguments) ->
            Seq.append [ head ] arguments |> Seq.tryPick (firstOutOfScope typeArity)
        | TypeDefn.Modified modified -> firstOutOfScope typeArity modified.Unmodified
        | TypeDefn.Array (element, _)
        | TypeDefn.Pinned element
        | TypeDefn.Pointer element
        | TypeDefn.Byref element
        | TypeDefn.OneDimensionalArrayLowerBoundZero element -> firstOutOfScope typeArity element
        | TypeDefn.FunctionPointer signature ->
            let returned =
                match signature.ReturnType with
                | MethodReturnType.Void -> []
                | MethodReturnType.Returns ty -> [ ty ]

            returned @ signature.ParameterTypes |> List.tryPick (firstOutOfScope typeArity)
        | _ -> None

    /// The refusal of a load that reaches a definition whose load is already in progress on the same
    /// path: CoreCLR refuses a recursive load (`IDS_CLASSLOAD_GENERAL`, clsload.cpp).
    let private recursiveLoad
        (operation : string)
        (typeInfo : TypeInfo<GenericParamFromMetadata, TypeDefn>)
        : TypeBindingFailure
        =
        TypeBindingFailure.Unmodelled
            {
                Diagnostic =
                    $"%s{operation}: loading %s{typeInfo.Namespace}.%s{typeInfo.Name} reaches its own definition while that definition is loading, through its interfaces or its base; CoreCLR refuses the recursive load (IDS_CLASSLOAD_GENERAL)"
            }

    /// `interfaceMapOfDefinition`'s walk, which reads on past a row whose arguments it cannot read.
    /// `inProgress` holds the definitions whose loads are in progress on the path that reached this
    /// one; entering the walk of one of them again is a recursive load, and refused. `walked` holds
    /// the definitions whose walk has already succeeded within the caller's one question, which this
    /// walk adds to; a row whose head is one of them need not walk it again (see `walkHeadOnce`).
    let rec private walkDefinition
        (loggerFactory : ILoggerFactory)
        (dotnetRuntimeDirs : AssemblySource)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (operation : string)
        (inProgress : Set<ResolvedTypeIdentity>)
        (walked : HashSet<ResolvedTypeIdentity>)
        (state : TypeSystemState)
        (identity : ResolvedTypeIdentity)
        : TypeSystemState * Result<WalkedDefinition, TypeBindingFailure>
        =
        let owner = ConcreteMethodTable.ownerOfDefinition operation state identity

        let assembly, typeInfo =
            ConcreteMethodTable.definitionMetadata operation state identity

        if inProgress.Contains identity then
            state, Error (recursiveLoad operation typeInfo)
        else

        let inProgress = Set.add identity inProgress

        let state, baseOfDefinition =
            ConcreteMethodTable.baseOfDefinition
                loggerFactory
                dotnetRuntimeDirs
                baseClassTypes
                operation
                state
                owner
                typeInfo

        match baseOfDefinition with
        | Error failure -> state, Error failure
        | Ok baseOfDefinition ->

        let state, inherited =
            match baseOfDefinition with
            | None ->
                state,
                Ok
                    {
                        Entries = []
                        RowsLastFirst = []
                    }
            | Some (baseIdentity, arguments) ->
                match
                    walkDefinition
                        loggerFactory
                        dotnetRuntimeDirs
                        baseClassTypes
                        operation
                        inProgress
                        walked
                        state
                        baseIdentity
                with
                | state, Error failure -> state, Error failure
                | state, Ok parentMap ->

                let outOfScope =
                    arguments
                    |> Seq.tryPick (fun argument ->
                        match argument with
                        | TypeConcretization.SubstitutionArgument.Spelled (_, spelling, _) ->
                            firstOutOfScope typeInfo.Generics.Length spelling
                        | TypeConcretization.SubstitutionArgument.Closed _
                        | TypeConcretization.SubstitutionArgument.Formal _ -> None
                    )

                match outOfScope with
                | Some refusal -> state, Error (TypeBindingFailure.Refused refusal)
                | None -> state, Ok (rebaseMap baseIdentity arguments parentMap)

        match inherited with
        | Error failure -> state, Error failure
        | Ok inherited ->

        // "Checking for further expanded interfaces isn't necessary for the system module, as we can
        // rely on the C# compiler to have found all of the interfaces that the type implements"
        // (methodtablebuilder.cpp, `ExpandApproxInterface`): a value type or interface declared in
        // CoreLib does not expand its rows' parents. The rule is keyed on the type whose map is being
        // built, not on the interface being expanded, so a type elsewhere that implements a CoreLib
        // interface expands that interface's parents. Over CoreLib as Roslyn compiles it the rule
        // changes nothing, because every such type lists all its interfaces itself, which
        // `TestGetInterfacesOrder` checks; it is kept because CoreCLR's text is the specification,
        // and a CoreLib compiled otherwise would observe it.
        let expandParents =
            not (
                identity.AssemblyFullName = baseClassTypes.Corelib.DefinitionFullName
                && (typeInfo.IsInterface
                    || LoadedTypeInfo.isValueType baseClassTypes state._LoadedAssemblies typeInfo)
            )

        let refused (state : TypeSystemState) (refusal : TypeLoadRefusal) =
            state, Error (TypeBindingFailure.Refused refusal)

        // `inProgress` is the path to the row: this definition, and each interface whose rows are being
        // expanded.
        let rec expand
            (declared : bool)
            (spellingAssembly : DumpedAssembly)
            (spellingContext : TypeConcretization.SubstitutionContext)
            (inProgress : Set<ResolvedTypeIdentity>)
            (state : TypeSystemState)
            (map : WalkedDefinition)
            (row : WoofWare.PawPrint.InterfaceImplementation)
            : TypeSystemState * Result<WalkedDefinition, TypeBindingFailure>
            =
            let rowAssembly =
                match state.LoadedAssembly row.RelativeToAssembly.FullName with
                | Some assembly -> assembly
                | None -> spellingAssembly

            let state, rowSpelling =
                TypeSystemState.resolveTypeMetadataToken
                    loggerFactory
                    dotnetRuntimeDirs
                    baseClassTypes
                    state
                    rowAssembly
                    row.InterfaceHandle

            match rowSpelling with
            | Error failure -> state, Error failure
            | Ok (rowSpelling, rowResolvedAssembly) ->

            // The row's interface itself, spelled in the token space the row's interface resolved in
            // and read in the context of the type that wrote the row, as an extends clause's arguments
            // are.
            let spelling =
                (TypeConcretization.SubstitutionContext.forBase
                    rowResolvedAssembly.DefinitionFullName
                    (ImmutableArray.Create rowSpelling)
                    spellingContext)
                    .Arguments.[0]

            let unreadable (state : TypeSystemState) (failure : TypeBindingFailure) =
                state,
                Ok
                    { map with
                        RowsLastFirst = WalkedRow.Unreadable (spelling, failure) :: map.RowsLastFirst
                    }

            // The row, classified once, before anything it names is resolved. A TypeDef or TypeRef token
            // is read by `resolveTypeMetadataToken` as a nominal type, at its own variables if generic.
            // A TypeSpec is accepted here by CoreCLR's approximate load only as `GENERICINST` over a type
            // token (`ClassLoader::LoadApproxTypeThrowing`), and anything else is refused for its shape.
            // Only the interface's definition is resolved now; its arguments are loaded when the map is
            // closed.
            let refuseRow (diagnostic : string) =
                Error (
                    TypeBindingFailure.Unmodelled
                        {
                            Diagnostic =
                                $"%s{operation}: an InterfaceImpl row in %s{rowAssembly.Name.Name} %s{diagnostic}; CoreCLR refuses to load the type"
                        }
                )

            let classified =
                match row.InterfaceHandle, TypeDefn.stripCustomModifiers rowSpelling with
                | MetadataToken.TypeSpecification _,
                  TypeDefn.GenericInstantiation ((TypeDefn.FromDefinition (_, spelledKind) as head), arguments)
                | MetadataToken.TypeSpecification _,
                  TypeDefn.GenericInstantiation ((TypeDefn.FromReference (_, spelledKind) as head), arguments) ->
                    Ok (head, spelledKind, Some arguments)
                | MetadataToken.TypeSpecification _, other ->
                    refuseRow $"is the TypeSpec %O{other}, which is not a generic instantiation over a type token"
                | _, (TypeDefn.FromDefinition (_, spelledKind) as head) -> Ok (head, spelledKind, None)
                | _, TypeDefn.GenericInstantiation ((TypeDefn.FromDefinition (_, spelledKind) as head), arguments) ->
                    Ok (head, spelledKind, Some arguments)
                | _, other -> refuseRow $"names %O{other}, which is not an interface"

            match classified with
            | Error failure -> state, Error failure
            | Ok (head, spelledKind, rowArguments) ->

            let state, interfaceIdentity =
                ConcreteMethodTable.nominalIdentityOfSpelling
                    loggerFactory
                    dotnetRuntimeDirs
                    baseClassTypes
                    operation
                    state
                    rowResolvedAssembly
                    head

            match interfaceIdentity with
            | Error failure -> state, Error failure
            | Ok interfaceIdentity ->

            let interfaceAssembly, interfaceTypeInfo =
                ConcreteMethodTable.definitionMetadata operation state interfaceIdentity

            if inProgress.Contains interfaceIdentity then
                state, Error (recursiveLoad operation interfaceTypeInfo)
            else

            // What CoreCLR's approximate load of a row checks, before any argument is loaded: the
            // interface's base chain, a generic definition named with no instantiation, and the head's
            // kind. Only a TypeSpec can spell either of the last two wrongly; a TypeDef or TypeRef row
            // is read at the definition's own kind.
            let isTypeSpec =
                match row.InterfaceHandle with
                | MetadataToken.TypeSpecification _ -> true
                | _ -> false

            let state, baseChain =
                if isTypeSpec then
                    TypeSystemState.lookupTypeDefn
                        loggerFactory
                        dotnetRuntimeDirs
                        baseClassTypes
                        state
                        interfaceAssembly
                        interfaceIdentity.TypeDefinition.Get
                    |> fun (state, result) -> state, result |> Result.map ignore<TypeDefn>
                else
                    state, Ok ()

            match baseChain with
            | Error failure -> state, Error failure
            | Ok () ->

            let kindMismatch =
                isTypeSpec
                && TypeResolution.spellingMismatches
                    baseClassTypes
                    state._LoadedAssemblies
                    interfaceIdentity
                    spelledKind

            // A TypeDef or TypeRef row has no instantiation of its own: `resolveTypeMetadataToken`
            // reads a generic one at the definition's own variables.
            let uninstantiated = not interfaceTypeInfo.Generics.IsEmpty && not isTypeSpec

            // The approximate load loads the type a row names, its own interfaces included, before
            // it asks whether that type is an interface or names it bare; a failure there comes
            // first.
            // A walk that has already succeeded within this question cannot fail on another path: its
            // failures other than a recursive load do not depend on the path, and had a recursive load
            // reached this head from a path here, its own walk would have met itself and failed. So
            // the second row naming a head does not walk it again, which keeps two rows a level from
            // doubling the work at every level.
            let walkHeadOnce (state : TypeSystemState) : TypeSystemState * Result<unit, TypeBindingFailure> =
                if walked.Contains interfaceIdentity then
                    state, Ok ()
                else
                    match
                        walkDefinition
                            loggerFactory
                            dotnetRuntimeDirs
                            baseClassTypes
                            operation
                            inProgress
                            walked
                            state
                            interfaceIdentity
                    with
                    | state, Error headFailure -> state, Error headFailure
                    | state, Ok _ -> state, Ok ()

            let walkHead (state : TypeSystemState) (refusal : TypeBindingFailure) =
                match walkHeadOnce state with
                | state, Error headFailure -> state, Error headFailure
                | state, Ok () -> state, Error refusal

            match rowArguments with
            | _ when kindMismatch -> refused state (TypeLoadRefusal.KindMismatch (interfaceIdentity, spelledKind))
            | _ when uninstantiated ->
                walkHead state (TypeBindingFailure.Refused (TypeLoadRefusal.UninstantiatedDefinition interfaceIdentity))
            | _ when not interfaceTypeInfo.IsInterface ->
                walkHead
                    state
                    (TypeBindingFailure.Unmodelled
                        {
                            Diagnostic =
                                $"%s{operation}: an InterfaceImpl row in %s{rowAssembly.Name.Name} names %s{interfaceTypeInfo.Namespace}.%s{interfaceTypeInfo.Name}, which is not an interface; CoreCLR refuses the type, for that (IDS_CLASSLOAD_NOTINTERFACE) or for an earlier failure of the row's approximate instantiation, which is not modelled (#2329)"
                        })
            | _ ->

            let outOfScope =
                rowArguments
                |> Option.map (Seq.tryPick (firstOutOfScope spellingContext.Arguments.Length))
                |> Option.flatten

            // What only loading the arguments finds: a variable out of scope, then the arity
            // (`IDS_CLASSLOAD_TYPEWRONGNUMGENERICARGS`). The row cannot be compared with the entries
            // without both, so it adds none, and closing loads it in its turn. The approximate load
            // still expands the interface's own parents, in the interface's own vocabulary, and a
            // parent that does not resolve fails there first.
            let unreadableRow (state : TypeSystemState) (failure : TypeBindingFailure) =
                if not expandParents then
                    unreadable state failure
                else
                    match walkHeadOnce state with
                    | state, Error parentFailure -> state, Error parentFailure
                    | state, Ok () -> unreadable state failure

            match outOfScope, rowArguments with
            | Some refusal, _ -> unreadableRow state (TypeBindingFailure.Refused refusal)
            | None, Some arguments when arguments.Length <> interfaceTypeInfo.Generics.Length ->
                unreadableRow
                    state
                    (TypeBindingFailure.Refused (
                        TypeLoadRefusal.WrongArity (
                            interfaceIdentity,
                            interfaceTypeInfo.Generics.Length,
                            arguments.Length
                        )
                    ))
            | None, _ ->

            let substitution =
                spelledInterfaceSubstitution
                    operation
                    spellingAssembly
                    spellingContext
                    interfaceTypeInfo
                    row.InterfaceHandle

            let rec findExisting
                (state : TypeSystemState)
                (i : int)
                (entries : DefinitionInterfaceMapEntry list)
                : TypeSystemState * Result<int option, TypeBindingFailure>
                =
                match entries with
                | [] -> state, Ok None
                | entry :: rest when entry.Interface <> interfaceIdentity -> findExisting state (i + 1) rest
                | entry :: rest ->
                    match
                        TypeSystemState.substitutionsEquivalent
                            loggerFactory
                            dotnetRuntimeDirs
                            baseClassTypes
                            state
                            entry.Substitution
                            substitution
                    with
                    | state, Error failure -> state, Error failure
                    | state, Ok true -> state, Ok (Some i)
                    | state, Ok false -> findExisting state (i + 1) rest

            match findExisting state 0 map.Entries with
            | state, Error failure -> state, Error failure
            | state, Ok (Some existing) ->
                // Already present: an entry is added once, and its parents with it. Re-declaring it
                // on this type is recorded, since that is what makes it re-implemented here.
                state,
                Ok
                    {
                        Entries =
                            if declared then
                                map.Entries
                                |> List.mapi (fun i entry ->
                                    if i = existing then
                                        { entry with
                                            DeclaredOnType = true
                                        }
                                    else
                                        entry
                                )
                            else
                                map.Entries
                        RowsLastFirst =
                            WalkedRow.Read
                                {
                                    Spelling = spelling
                                    Entry = existing
                                }
                            :: map.RowsLastFirst
                    }
            | state, Ok None ->

            let entry =
                {
                    Interface = interfaceIdentity
                    TypeInfo = interfaceTypeInfo
                    Substitution = substitution
                    DeclaredOnType = declared
                    ImplementedByParent = false
                }

            let map =
                {
                    Entries = map.Entries @ [ entry ]
                    RowsLastFirst =
                        WalkedRow.Read
                            {
                                Spelling = spelling
                                Entry = map.Entries.Length
                            }
                        :: map.RowsLastFirst
                }

            if not expandParents then
                state, Ok map
            else

            (state, map, interfaceTypeInfo.ImplementedInterfaces)
            |||> StateResult.fold (expand false interfaceAssembly substitution (Set.add interfaceIdentity inProgress))

        match
            (state, inherited, typeInfo.ImplementedInterfaces)
            |||> StateResult.fold (expand true assembly owner.Substitution inProgress)
        with
        | state, Error failure -> state, Error failure
        | state, Ok walkedDefinition ->
            walked.Add identity |> ignore<bool>
            state, Ok walkedDefinition

    /// The interface map of the generic definition `identity` (or of a non-generic type, which is its
    /// own definition), in CoreCLR's order: the parent definition's entries first, re-read in this
    /// definition's vocabulary through its extends clause, then each interface the type declares
    /// followed by its own parents, depth-first, each instantiation of the definition appearing once
    /// (`MethodTableBuilder::ExpandApproxInheritedInterfaces` and `ExpandApproxDeclaredInterfaces`,
    /// methodtablebuilder.cpp). Two rows are the same instantiation when they name the same interface
    /// and their arguments are the same types *of the definition*, so `C<T, U> : I<T>, I<U>` has two
    /// entries.
    ///
    /// Nothing is closed, so a row's interface is resolved to its definition and its arguments are not
    /// loaded. The failure is the first row, in the order read, whose interface does not resolve or
    /// whose base chain does not load, or whose spelling names the interface with the wrong kind or
    /// a generic interface with no instantiation; failing those, the first row that names a variable
    /// its context does not supply, gives the wrong number of arguments, or names no interface.
    /// Not every extends clause CoreCLR refuses is refused: one spelled as a bare TypeSpec, or naming
    /// a value type, is read as if it were well formed (#2336).
    let internal interfaceMapOfDefinition
        (loggerFactory : ILoggerFactory)
        (dotnetRuntimeDirs : AssemblySource)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (operation : string)
        (state : TypeSystemState)
        (identity : ResolvedTypeIdentity)
        : TypeSystemState * Result<DefinitionInterfaceMap, TypeBindingFailure>
        =
        match
            walkDefinition
                loggerFactory
                dotnetRuntimeDirs
                baseClassTypes
                operation
                Set.empty
                (HashSet ())
                state
                identity
        with
        | state, Error failure -> state, Error failure
        | state, Ok walked ->

        let rows = List.rev walked.RowsLastFirst

        let unreadable =
            rows
            |> List.tryPick (fun row ->
                match row with
                | WalkedRow.Unreadable (_, failure) -> Some failure
                | WalkedRow.Read _ -> None
            )

        match unreadable with
        | Some failure -> state, Error failure
        | None ->

        state,
        Ok
            {
                Entries = walked.Entries
                Rows =
                    rows
                    |> List.choose (fun row ->
                        match row with
                        | WalkedRow.Read row -> Some row
                        | WalkedRow.Unreadable _ -> None
                    )
            }

    /// Whether `map`, the interface map of the generic interface definition `definition`
    /// (`interfaceMapOfDefinition`), holds an entry which CoreCLR's `LoadExactInterfaceMap`
    /// (methodtablebuilder.cpp, its "case 5") cannot store as a special marker relative to
    /// `definition`: a generic interface whose arguments mention a type variable, without being
    /// `definition`'s first type variable throughout, at most eight of them
    /// (`ClassLoader::EligibleForSpecialMarkerTypeUsage`).
    let private holdsEntryUnmarkableOverFirstParameter
        (definition : ResolvedTypeIdentity)
        (map : DefinitionInterfaceMap)
        : bool
        =
        // Per context, whether each of its arguments mentions a type variable. Keyed on the array
        // itself, which `ImmutableArray` compares by reference: a chain of interfaces nests one
        // context inside the next, and reading each occurrence afresh would take time exponential in
        // the chain's length.
        let mentionsByContext =
            Dictionary<ImmutableArray<TypeConcretization.SubstitutionArgument>, bool[]> ()

        let rec argumentMentionsVariable (argument : TypeConcretization.SubstitutionArgument) : bool =
            match argument with
            | TypeConcretization.SubstitutionArgument.Closed _ -> false
            | TypeConcretization.SubstitutionArgument.Formal _ -> true
            | TypeConcretization.SubstitutionArgument.Spelled (_, spelling, context) ->
                spellingMentionsVariable (contextMentions context) spelling

        and contextMentions (context : ImmutableArray<TypeConcretization.SubstitutionArgument>) : bool[] =
            match mentionsByContext.TryGetValue context with
            | true, mentions -> mentions
            | false, _ ->
                let mentions = context |> Seq.map argumentMentionsVariable |> Array.ofSeq
                mentionsByContext.[context] <- mentions
                mentions

        // A custom modifier is not part of the type loaded (`SigPointer::GetTypeHandleThrowing`
        // skips it), so only the unmodified type counts.
        and spellingMentionsVariable (contextMentions : bool[]) (spelling : TypeDefn) : bool =
            match spelling with
            | TypeDefn.GenericTypeParameter index ->
                if index >= contextMentions.Length then
                    failwith
                        $"logic error: the interface map of %O{definition} holds a spelling of !%d{index}, outside its context of %d{contextMentions.Length}"
                else
                    contextMentions.[index]
            | TypeDefn.GenericMethodParameter _ ->
                failwith
                    $"logic error: the interface map of %O{definition} holds a spelling of a method's type variable"
            | TypeDefn.Array (element, _)
            | TypeDefn.Pinned element
            | TypeDefn.Pointer element
            | TypeDefn.Byref element
            | TypeDefn.OneDimensionalArrayLowerBoundZero element -> spellingMentionsVariable contextMentions element
            | TypeDefn.Modified modified -> spellingMentionsVariable contextMentions modified.Unmodified
            | TypeDefn.GenericInstantiation (generic, arguments) ->
                spellingMentionsVariable contextMentions generic
                || (arguments |> Seq.exists (spellingMentionsVariable contextMentions))
            | TypeDefn.FunctionPointer signature ->
                (match signature.ReturnType with
                 | MethodReturnType.Void -> false
                 | MethodReturnType.Returns ty -> spellingMentionsVariable contextMentions ty)
                || (signature.ParameterTypes
                    |> List.exists (spellingMentionsVariable contextMentions))
            | TypeDefn.PrimitiveType _
            | TypeDefn.FromDefinition _
            | TypeDefn.FromReference _
            | TypeDefn.Void -> false

        // Whether `argument` denotes `definition`'s first type variable, seeing through a spelling
        // that is a bare variable or a modified one.
        let rec isFirstParameter (argument : TypeConcretization.SubstitutionArgument) : bool =
            match argument with
            | TypeConcretization.SubstitutionArgument.Formal (owner, index) -> owner = definition && index = 0
            | TypeConcretization.SubstitutionArgument.Closed _ -> false
            | TypeConcretization.SubstitutionArgument.Spelled (assembly, spelling, context) ->
                match spelling with
                | TypeDefn.GenericTypeParameter index when index < context.Length -> isFirstParameter context.[index]
                | TypeDefn.Modified modified ->
                    isFirstParameter (
                        TypeConcretization.SubstitutionArgument.Spelled (assembly, modified.Unmodified, context)
                    )
                | _ -> false

        map.Entries
        |> List.exists (fun entry ->
            let arguments = entry.Substitution.Arguments

            not arguments.IsEmpty
            && (arguments |> Seq.exists argumentMentionsVariable)
            && not (arguments.Length <= 8 && Seq.forall isFirstParameter arguments)
        )

    /// The interface map of a class, value type or interface, in CoreCLR's order: the parent's
    /// entries first, then each interface the type declares followed by its own parents,
    /// depth-first, each instantiation appearing once. This is the list `Type.GetInterfaces()`
    /// reports, entry for entry. An interface has no parent, so its map is its own rows, each followed
    /// by its parents.
    ///
    /// It is the map of the type's generic definition (`interfaceMapOfDefinition`), each entry closed
    /// under the type's arguments, in the same order and with the same duplicates. Instantiations are
    /// told apart as CoreCLR tells them apart, on the generic definition, so a type naming two
    /// instantiations that its own arguments make coincide -- `C<T, U> : I<T>, I<U>` at
    /// `C<int, int>` -- has two entries with one closed handle.
    ///
    /// The type's base chain is loaded first, as CoreCLR loads a type's parent before the type, so a
    /// closed type whose ancestor does not bind has no map. Then every row the definition's map read
    /// is loaded as written, in the order read, and the first that does not load is the failure.
    let internal interfaceMapOf
        (loggerFactory : ILoggerFactory)
        (dotnetRuntimeDirs : AssemblySource)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (operation : string)
        (state : TypeSystemState)
        (typeHandle : ConcreteTypeHandle)
        : TypeSystemState * Result<InterfaceMapEntry list, TypeBindingFailure>
        =
        let ty, _ =
            match TypeSystemState.tryGetConcreteTypeInfo state typeHandle with
            | Some found -> found
            | None -> failwith $"%s{operation}: %O{typeHandle} has no TypeDef row, so it has no interface map"

        let rec loadBaseChain
            (state : TypeSystemState)
            (handle : ConcreteTypeHandle)
            : TypeSystemState * Result<unit, TypeBindingFailure>
            =
            match
                TypeSystemState.resolveBaseConcreteType loggerFactory dotnetRuntimeDirs baseClassTypes state handle
            with
            | state, Error failure -> state, Error failure
            | state, Ok None -> state, Ok ()
            | state, Ok (Some parent) -> loadBaseChain state parent

        match loadBaseChain state typeHandle with
        | state, Error failure -> state, Error failure
        | state, Ok () ->

        match
            walkDefinition
                loggerFactory
                dotnetRuntimeDirs
                baseClassTypes
                operation
                Set.empty
                (HashSet ())
                state
                ty.Identity
        with
        | state, Error failure -> state, Error failure
        | state, Ok walked ->

        let loader = TypeResolution.directoryLoader loggerFactory dotnetRuntimeDirs

        // Each context the map shares is closed once: a chain of interfaces nests one context inside
        // the next, and closing each occurrence afresh would take time exponential in its length.
        // Keyed on the array itself, which `ImmutableArray` compares by reference.
        let closedContexts =
            Dictionary<ImmutableArray<TypeConcretization.SubstitutionArgument>, ImmutableArray<ConcreteTypeHandle>> ()

        let rec closeArgument
            (ctx : TypeConcretization.ConcretizationContext<DumpedAssembly>)
            (argument : TypeConcretization.SubstitutionArgument)
            : Result<ConcreteTypeHandle, TypeBindingFailure> * TypeConcretization.ConcretizationContext<DumpedAssembly>
            =
            match argument with
            | TypeConcretization.SubstitutionArgument.Closed handle -> Ok handle, ctx
            | TypeConcretization.SubstitutionArgument.Formal (owner, index) ->
                if owner <> ty.Identity || index >= ty.Generics.Length then
                    failwith
                        $"%s{operation}: an interface-map row of %O{typeHandle} mentions variable !%d{index} of %s{owner.AssemblyFullName}/%O{owner.TypeDefinition.Get}, which is not one of its definition's"

                Ok ty.Generics.[index], ctx
            | TypeConcretization.SubstitutionArgument.Spelled (assembly, spelling, inner) ->
                match closeContext ctx inner with
                | Error failure, ctx -> Error failure, ctx
                | Ok generics, ctx ->
                    TypeConcretization.concretizeType ctx loader assembly generics ImmutableArray.Empty spelling

        and closeContext
            (ctx : TypeConcretization.ConcretizationContext<DumpedAssembly>)
            (context : ImmutableArray<TypeConcretization.SubstitutionArgument>)
            : Result<ImmutableArray<ConcreteTypeHandle>, TypeBindingFailure> *
              TypeConcretization.ConcretizationContext<DumpedAssembly>
            =
            match closedContexts.TryGetValue context with
            | true, closed -> Ok closed, ctx
            | false, _ ->
                let rec go
                    ctx
                    (acc : ConcreteTypeHandle list)
                    (arguments : TypeConcretization.SubstitutionArgument list)
                    =
                    match arguments with
                    | [] -> Ok (ImmutableArray.CreateRange (List.rev acc)), ctx
                    | argument :: rest ->
                        match closeArgument ctx argument with
                        | Error failure, ctx -> Error failure, ctx
                        | Ok handle, ctx -> go ctx (handle :: acc) rest

                match go ctx [] (List.ofSeq context) with
                | Ok closed, ctx ->
                    closedContexts.[context] <- closed
                    Ok closed, ctx
                | Error failure, ctx -> Error failure, ctx

        let entries = Array.ofList walked.Entries

        let state, closedEntries =
            ConcreteMethodTable.inContext
                baseClassTypes
                state
                (fun ctx ->
                    let rec go
                        (ctx : TypeConcretization.ConcretizationContext<DumpedAssembly>)
                        (closed : Map<int, ConcreteTypeHandle>)
                        (rows : WalkedRow list)
                        =
                        match rows with
                        | [] -> ctx, Ok closed
                        | WalkedRow.Unreadable (spelling, failure) :: _ ->
                            match closeArgument ctx spelling with
                            | Error failure, ctx -> ctx, Error failure
                            | Ok _, ctx -> ctx, Error failure
                        | WalkedRow.Read row :: rest ->
                            match closeArgument ctx row.Spelling with
                            | Error failure, ctx -> ctx, Error failure
                            | Ok handle, ctx ->
                                match Map.tryFind row.Entry closed with
                                | None -> go ctx (Map.add row.Entry handle closed) rest
                                | Some first when first = handle -> go ctx closed rest
                                | Some first ->
                                    failwith
                                        $"%s{operation}: two rows of %O{typeHandle}'s interface map name the same instantiation of its definition, but close to %O{first} and %O{handle}"

                    go ctx Map.empty (List.rev walked.RowsLastFirst)
                )

        match closedEntries with
        | Error failure -> state, Error failure
        | Ok closedEntries ->

        let closed =
            entries
            |> Array.mapi (fun i entry ->
                let handle =
                    match Map.tryFind i closedEntries with
                    | Some handle -> handle
                    | None -> failwith $"%s{operation}: no row of %O{typeHandle}'s interface map added its entry %d{i}"

                let interfaceTy =
                    match TypeSystemState.tryGetConcreteTypeInfo state handle with
                    | Some (interfaceTy, _) -> interfaceTy
                    | None ->
                        failwith
                            $"%s{operation}: an interface of %O{typeHandle} closed to %O{handle}, which was not registered or has no TypeDef row"

                if interfaceTy.Identity <> entry.Interface then
                    failwith
                        $"%s{operation}: an interface-map entry of %O{typeHandle} names %s{entry.Interface.AssemblyFullName}/%O{entry.Interface.TypeDefinition.Get} on the definition but closes to %O{handle}, an instantiation of %s{interfaceTy.Identity.AssemblyFullName}/%O{interfaceTy.Identity.TypeDefinition.Get}"

                {
                    Definition = entry
                    Interface = handle
                    Type = interfaceTy
                }
            )
            |> List.ofArray

        state, Ok closed

    /// CoreCLR's `MayHaveOpenInterfacesInInterfaceMap` flag of `typeHandle`, a closed value type or
    /// closed interface. While the flag is clear, CoreCLR may store an interface instantiated wholly
    /// over the type's "special instantiation type" (the type itself for a value type, its first
    /// generic argument for a generic interface) as that interface's generic definition, and so
    /// refuses to scan the type's interface map for a definition (`MethodTable::CanCastToInterface`).
    ///
    /// `MethodTableBuilder::LoadExactInterfaceMap` (methodtablebuilder.cpp) sets the flag when its
    /// compressed pass gives up and retries with exact interfaces. For a closed type outside CoreLib,
    /// the one retry that can happen is its "case 5": the type declares an interface `D` instantiated
    /// wholly over the special instantiation type, with at most eight arguments, which loads as `D`'s
    /// definition; and the interface map of that definition holds an entry that mentions a type
    /// variable without being instantiated wholly over `D`'s first parameter. Every other retry needs
    /// the type being loaded, or `D` as instantiated, to be open. CoreLib's value types and interfaces
    /// skip that pass altogether (`#SpecialCorelibInterfaceExpansionAlgorithm`).
    ///
    /// A type shared by generic instantiations, one instantiated over `System.__Canon` as reflection
    /// can construct, takes the exact pass from the start, and so carries the flag whenever its map
    /// holds a generic interface.
    ///
    /// The failure is the first declared interface, or the first such definition's map, that does
    /// not load.
    let internal closedMayHaveOpenInterfacesInInterfaceMap
        (loggerFactory : ILoggerFactory)
        (dotnetRuntimeDirs : AssemblySource)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (operation : string)
        (state : TypeSystemState)
        (typeHandle : ConcreteTypeHandle)
        : TypeSystemState * Result<bool, TypeBindingFailure>
        =
        let ty, typeInfo =
            match TypeSystemState.tryGetConcreteTypeInfo state typeHandle with
            | Some found -> found
            | None -> failwith $"%s{operation}: %O{typeHandle} has no TypeDef row, so it has no interface map"

        if
            not typeInfo.IsInterface
            && not (LoadedTypeInfo.isValueType baseClassTypes state._LoadedAssemblies typeInfo)
        then
            failwith
                $"logic error: %s{operation}: %s{typeInfo.Namespace}.%s{typeInfo.Name} is neither a value type nor an interface, so carries the flag unconditionally"

        let isCanon (argumentTy : ConcreteType<ConcreteTypeHandle>) : bool =
            argumentTy.Identity.AssemblyFullName = baseClassTypes.Corelib.DefinitionFullName
            && argumentTy.Namespace = "System"
            && argumentTy.Name = "__Canon"

        // Per handle, as a chain of instantiations may name one argument many times over.
        let canonicalSubtypes = Dictionary<ConcreteTypeHandle, bool> ()

        // `TypeHandle::IsCanonicalSubtype`: `__Canon` itself, or a type shared by generic
        // instantiations, which is an instantiation over a canonical subtype, or a byref, pointer or
        // array whose element is one, or a function pointer one of whose types is one
        // (`TypeDesc::IsSharedByGenericInstantiations`).
        let rec isCanonicalSubtype (handle : ConcreteTypeHandle) : bool =
            match canonicalSubtypes.TryGetValue handle with
            | true, known -> known
            | false, _ ->
                let result =
                    match handle with
                    | ConcreteTypeHandle.Concrete _ ->
                        match TypeSystemState.tryGetConcreteTypeInfo state handle with
                        | Some (argumentTy, _) ->
                            isCanon argumentTy || Seq.exists isCanonicalSubtype argumentTy.Generics
                        | None -> failwith $"%s{operation}: %O{handle} has no TypeDef row"
                    | ConcreteTypeHandle.OneDimArrayZero element
                    | ConcreteTypeHandle.Array (element, _)
                    | ConcreteTypeHandle.Byref element
                    | ConcreteTypeHandle.Pointer element -> isCanonicalSubtype element
                    | ConcreteTypeHandle.FunctionPointer signature ->
                        (match signature.ReturnType with
                         | MethodReturnType.Void -> false
                         | MethodReturnType.Returns returned -> isCanonicalSubtype returned)
                        || List.exists isCanonicalSubtype signature.ParameterTypes
                    | ConcreteTypeHandle.Continuation _ -> false

                canonicalSubtypes.[handle] <- result
                result

        // Whether `handle`, as a generic argument, is its own canonical form
        // (`ClassLoader::CanonicalizeGenericArg`): `__Canon` for a reference type, and for a value type
        // the type over arguments each their own canonical form.
        let rec isCanonicalForm (handle : ConcreteTypeHandle) : bool =
            match handle with
            | ConcreteTypeHandle.Concrete _ ->
                match TypeSystemState.tryGetConcreteTypeInfo state handle with
                | Some (argumentTy, _) ->
                    if TypeSystemState.isReferenceTypeHandle baseClassTypes operation state handle then
                        isCanon argumentTy
                    else
                        Seq.forall isCanonicalForm argumentTy.Generics
                | None -> failwith $"%s{operation}: %O{handle} has no TypeDef row"
            // An array is a reference type, so its canonical form is `__Canon`.
            | ConcreteTypeHandle.OneDimArrayZero _
            | ConcreteTypeHandle.Array _ -> false
            | ConcreteTypeHandle.Byref _
            | ConcreteTypeHandle.Pointer _
            | ConcreteTypeHandle.FunctionPointer _
            | ConcreteTypeHandle.Continuation _ ->
                failwith $"logic error: %s{operation}: %O{handle} is a generic argument of %O{typeHandle}"

        if Seq.exists isCanonicalSubtype ty.Generics then
            // CoreCLR loads any instantiation over a canonical subtype as its canonical instantiation
            // (`ClassLoader::LoadGenericInstantiationThrowing`), whose interfaces are its own; only the
            // canonical instantiation itself is the type PawPrint holds.
            if not (Seq.forall isCanonicalForm ty.Generics) then
                failwith
                    $"TODO: %s{operation}: %s{typeInfo.Namespace}.%s{typeInfo.Name} is instantiated over a canonical subtype of System.__Canon, so CoreCLR loads it as its canonical instantiation, which PawPrint does not"

            match interfaceMapOf loggerFactory dotnetRuntimeDirs baseClassTypes operation state typeHandle with
            | state, Error failure -> state, Error failure
            | state, Ok map ->
                state, Ok (map |> List.exists (fun entry -> not entry.Definition.TypeInfo.Generics.IsEmpty))
        elif ty.Identity.AssemblyFullName = baseClassTypes.Corelib.DefinitionFullName then
            state, Ok false
        else

        // `MethodTable::GetSpecialInstantiationType`.
        let specialInstantiationType =
            if typeInfo.IsInterface && not ty.Generics.IsEmpty then
                ty.Generics.[0]
            else
                typeHandle

        // `ClassLoader::EligibleForSpecialMarkerTypeUsage`, for a generic interface's arguments.
        let loadsAsMarker (declared : ConcreteType<ConcreteTypeHandle>) : bool =
            not declared.Generics.IsEmpty
            && declared.Generics.Length <= 8
            && Seq.forall (fun argument -> argument = specialInstantiationType) declared.Generics

        match
            (state, [], typeInfo.ImplementedInterfaces)
            |||> StateResult.fold (fun state markers impl ->
                match resolveImplementedInterface loggerFactory dotnetRuntimeDirs baseClassTypes ty impl state with
                | state, Error failure -> state, Error failure
                | state, Ok (_, declared, _) ->
                    if loadsAsMarker declared && not (List.contains declared.Identity markers) then
                        state, Ok (markers @ [ declared.Identity ])
                    else
                        state, Ok markers
            )
        with
        | state, Error failure -> state, Error failure
        | state, Ok markers ->

        (state, false, markers)
        |||> StateResult.fold (fun state found definition ->
            if found then
                state, Ok true
            else
                match
                    interfaceMapOfDefinition loggerFactory dotnetRuntimeDirs baseClassTypes operation state definition
                with
                | state, Error failure -> state, Error failure
                | state, Ok map -> state, Ok (holdsEntryUnmarkableOverFirstParameter definition map)
        )

    /// The interface method a MethodImpl declaration names, together with the interface instantiation
    /// it names it on -- closed, and read in the vocabulary of the owner's generic definition, whose
    /// substitution is `ownerSubstitution`. Only static interface methods are named when `statics`
    /// is set, and only instance ones when not; `None` when the declaration is not an interface method
    /// of that kind. An instance declaration that is not an interface method makes the row a vtable
    /// write (see `ConcreteMethodTable.contentVtableOfDefinition`); a static one implements a static
    /// virtual, which `StaticVirtualDispatch` reads the rows for, and which is not in this map. A type
    /// the declaration names that does not bind is the failure, as is a declaration naming a method
    /// its interface does not declare (`MethodImplDeclarationAbsent`), and one naming a generic
    /// interface's method by MethodDef, which is not modelled.
    let internal interfaceMethodImplDeclaration
        (loggerFactory : ILoggerFactory)
        (dotnetRuntimeDirs : AssemblySource)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (operation : string)
        (statics : bool)
        (state : TypeSystemState)
        (ownerTy : ConcreteType<ConcreteTypeHandle>)
        (ownerDescription : string)
        (ownerSubstitution : TypeConcretization.SubstitutionContext)
        (assembly : DumpedAssembly)
        (declaration : MetadataToken)
        : TypeSystemState *
          Result<(ConcreteTypeHandle * TypeConcretization.SubstitutionContext * SlotIdentity) option, TypeBindingFailure>
        =
        let concretizeParent
            (state : TypeSystemState)
            (parent : MetadataToken)
            : TypeSystemState *
              Result<
                  ConcreteTypeHandle * ConcreteType<ConcreteTypeHandle> * TypeInfo<GenericParamFromMetadata, TypeDefn>,
                  TypeBindingFailure
               >
            =
            let state, parentTypeDefnResult =
                TypeSystemState.resolveTypeMetadataToken
                    loggerFactory
                    dotnetRuntimeDirs
                    baseClassTypes
                    state
                    assembly
                    parent

            match parentTypeDefnResult with
            | Error failure -> state, Error failure
            | Ok (parentTypeDefn, parentAssembly) ->

            match
                TypeSystemState.concretizeType
                    loggerFactory
                    dotnetRuntimeDirs
                    baseClassTypes
                    state
                    parentAssembly.DefinitionFullName
                    ownerTy.Generics
                    ImmutableArray.Empty
                    parentTypeDefn
            with
            | state, Error failure -> state, Error failure
            | state, Ok parentHandle ->

            match TypeSystemState.tryGetConcreteTypeInfo state parentHandle with
            | Some (parentTy, parentTypeInfo) -> state, Ok (parentHandle, parentTy, parentTypeInfo)
            | None ->
                failwith
                    $"%s{operation}: a MethodImpl on %s{ownerDescription} names its declaration on %O{parentHandle}, which has no TypeDef row"

        match declaration with
        | MetadataToken.MethodDef handle ->
            let method = assembly.Methods.[handle]

            if method.IsStatic <> statics then
                state, Ok None
            else

            let declaringTypeInfo =
                assembly.TypeDefs.[method.RequiredDeclaringType.Definition.Get]

            if not declaringTypeInfo.IsInterface then
                state, Ok None
            elif not declaringTypeInfo.Generics.IsEmpty then
                // A MethodDef token carries no instantiation, so it can name a generic interface only
                // at its typical instantiation, which no class implements.
                state,
                Error (
                    TypeBindingFailure.Unmodelled
                        {
                            Diagnostic =
                                $"%s{operation}: a MethodImpl on %s{ownerDescription} names %s{method.Name} on the generic interface %s{declaringTypeInfo.Name} by MethodDef, which carries no instantiation; that is not modelled"
                        }
                )
            else
                match
                    concretizeParent state (MetadataToken.TypeDefinition method.RequiredDeclaringType.Definition.Get)
                with
                | state, Error failure -> state, Error failure
                | state, Ok (interfaceHandle, _, _) ->

                state,
                Ok (
                    Some (
                        interfaceHandle,
                        {
                            TypeConcretization.SubstitutionContext.Arguments = ImmutableArray.Empty
                        },
                        (assembly.DefinitionFullName, method.IdentityKey)
                    )
                )
        | MetadataToken.MemberReference handle ->
            let memberRef = assembly.Members.[handle]

            match memberRef.Signature with
            | MemberSignature.Field _ ->
                failwith $"%s{operation}: a MethodImpl on %s{ownerDescription} names a field as its declaration"
            | MemberSignature.Method signature ->

            if signature.Header.Get.IsInstance = statics then
                state, Ok None
            else

            match memberRef.Parent with
            | MetadataToken.TypeDefinition _
            | MetadataToken.TypeReference _
            | MetadataToken.TypeSpecification _ ->
                match concretizeParent state memberRef.Parent with
                | state, Error failure -> state, Error failure
                | state, Ok (interfaceHandle, interfaceTy, interfaceTypeInfo) ->

                if not interfaceTypeInfo.IsInterface then
                    state, Ok None
                else

                // Compared in the interface's own open vocabulary, as `FindDeclMethodOnClassInHierarchy`
                // compares the named type: neither side substituted, nominal tokens resolved against
                // whichever assembly spelled them.
                let openContext =
                    TypeConcretization.SubstitutionContext.forDefinition
                        interfaceTy.Identity
                        interfaceTypeInfo.Generics.Length

                let state, matches =
                    (state, [], interfaceTypeInfo.Methods)
                    |||> StateResult.fold (fun state acc candidate ->
                        if candidate.Name <> memberRef.PrettyName || candidate.IsStatic <> statics then
                            state, Ok acc
                        else

                        match
                            TypeSystemState.signaturesEquivalent
                                loggerFactory
                                dotnetRuntimeDirs
                                baseClassTypes
                                state
                                false
                                {
                                    Signature = signature
                                    AssemblyFullName = assembly.DefinitionFullName
                                    DeclaringTypeGenerics = openContext
                                }
                                {
                                    Signature = candidate.Signature
                                    AssemblyFullName = candidate.DeclaringAssemblyFullName
                                    DeclaringTypeGenerics = openContext
                                }
                        with
                        | state, Error failure -> state, Error failure
                        | state, Ok equivalent -> state, Ok (if equivalent then acc @ [ candidate ] else acc)
                    )

                match matches with
                | Error failure -> state, Error failure
                | Ok matches ->

                // The first in declaration order (`FindDeclMethodOnInterfaceEntry`). Two can match
                // legitimately: overloads spelled against two assemblies become one signature once
                // one assembly forwards the type to the other.
                match matches with
                | interfaceMethod :: _ ->
                    let substitution =
                        spelledInterfaceSubstitution
                            operation
                            assembly
                            ownerSubstitution
                            interfaceTypeInfo
                            memberRef.Parent

                    state,
                    Ok (
                        Some (
                            interfaceHandle,
                            substitution,
                            (interfaceMethod.DeclaringAssemblyFullName, interfaceMethod.IdentityKey)
                        )
                    )
                | [] ->
                    // `FindDeclMethodOnInterfaceEntry` searches the named interface alone, and its
                    // finding nothing is a `MissingMethodException` (methodtablebuilder.cpp:5939-5968).
                    let miss : MethodImplDeclarationMiss =
                        {
                            Type = ownerTy.Identity
                            Declaration = handle
                            Name = memberRef.PrettyName
                        }

                    state, Error (TypeBindingFailure.MethodImplDeclarationAbsent miss)
            | _ ->
                // A ModuleRef or MethodDef parent (the vararg case) cannot name an interface method.
                state, Ok None
        | other ->
            failwith
                $"%s{operation}: a MethodImpl on %s{ownerDescription} names its declaration with the token %O{other}, which is neither a MethodDef nor a MemberRef; ECMA-335 II.22.27 permits only those two"

    /// The interface dispatch entries `typeHandle` itself contributes, excluding everything it
    /// inherits: `MethodTableBuilder::PlaceInterfaceMethods` followed by the interface half of
    /// `PlaceMethodImpls`.
    ///
    /// For each interface-map entry the type declares, or reaches for the first time through one it
    /// declares, each instance method of the interface is matched by name and exact signature against
    /// the public virtual methods the type itself declares, in declaration order. Only when that
    /// fails, and only for an entry the parent does not already implement, are the parent's vtable
    /// slots searched too, most-derived first. An entry the type merely inherits contributes nothing
    /// here: the parent's own map already answers for it, and dispatch reaches that map by walking up.
    /// The exception is an *abstract* parent: an inherited interface's methods that no class on the
    /// parent's chain implements -- those left to a default body -- are matched against this type's
    /// own public virtuals too.
    ///
    /// A MethodImpl naming an interface method then maps it to its body, whatever placement found.
    ///
    /// A type the map reaches that does not bind is the failure, returned with what loaded before it;
    /// only a computed map is memoised.
    let rec ownDispatchMapOf
        (loggerFactory : ILoggerFactory)
        (dotnetRuntimeDirs : AssemblySource)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (operation : string)
        (state : TypeSystemState)
        (typeHandle : ConcreteTypeHandle)
        : TypeSystemState * Result<InterfaceDispatchMap, TypeBindingFailure>
        =
        match Map.tryFind typeHandle state._InterfaceDispatchMaps with
        | Some cached -> state, Ok cached
        | None ->

        let ty, typeInfo =
            match TypeSystemState.tryGetConcreteTypeInfo state typeHandle with
            | Some found -> found
            | None -> failwith $"%s{operation}: %O{typeHandle} has no TypeDef row, so it has no dispatch map"

        let owner = ConcreteMethodTable.ownerOfDefinition operation state ty.Identity

        let assembly, _ = ConcreteMethodTable.definitionMetadata operation state ty.Identity

        match interfaceMapOf loggerFactory dotnetRuntimeDirs baseClassTypes operation state typeHandle with
        | state, Error failure -> state, Error failure
        | state, Ok interfaceMap ->

        let state, parentHandle =
            TypeSystemState.resolveBaseConcreteType loggerFactory dotnetRuntimeDirs baseClassTypes state typeHandle

        match parentHandle with
        | Error failure -> state, Error failure
        | Ok parentHandle ->

        let parentIsAbstract =
            match parentHandle with
            | None -> false
            | Some parentHandle ->
                match TypeSystemState.tryGetConcreteTypeInfo state parentHandle with
                | Some (_, parentTypeInfo) ->
                    parentTypeInfo.TypeAttributes.HasFlag System.Reflection.TypeAttributes.Abstract
                | None -> false

        match
            ConcreteMethodTable.dispatchTableOfClosed
                loggerFactory
                dotnetRuntimeDirs
                baseClassTypes
                operation
                state
                typeHandle
        with
        | state, Error failure -> state, Error failure
        | _, Ok None -> failwith $"%s{operation}: %s{owner.Description} has no method table"
        | state, Ok (Some table) ->

        let slotOfOwnMethod (method : MethodInfo<GenericParamFromMetadata, GenericParamFromMetadata, TypeDefn>) : int =
            match table.SlotOfDeclaration.TryGetValue ((method.DeclaringAssemblyFullName, method.IdentityKey)) with
            | true, slot -> slot
            | false, _ ->
                // `MethodTableLayout.PlacedVtable` documents the one way a declared virtual can own no slot: two of
                // the type's own virtuals coinciding once the base's arguments are substituted.
                failwith
                    $"%s{operation}: %s{owner.Description} declares the virtual method %s{method.Name}, which owns no slot in its method table"

        // The candidates `PlaceInterfaceMethods` collects from `DeclaredMethodIterator`: "non-publics
        // and statics can legally be exposed via an interface, but only through methodImpls".
        let ownCandidates =
            MethodTableLayout.declaredMethodsOf operation owner typeInfo
            |> List.map fst
            |> List.filter (fun method -> method.IsVirtual && method.IsPublic)

        // The parent's slots as `bmtParent` holds them -- each slot's declaration, not its content --
        // read in this type's vocabulary. Only needed for an interface the parent does not implement,
        // so it is not built until one asks.
        let parentSlots (state : TypeSystemState) : TypeSystemState * Result<VtableSlot list, TypeBindingFailure> =
            let state, baseOfDefinition =
                ConcreteMethodTable.baseOfDefinition
                    loggerFactory
                    dotnetRuntimeDirs
                    baseClassTypes
                    operation
                    state
                    owner
                    typeInfo

            match baseOfDefinition with
            | Error failure -> state, Error failure
            | Ok None -> state, Ok []
            | Ok (Some (baseIdentity, arguments)) ->
                let state, parentVtable =
                    ConcreteMethodTable.vtableOfDefinition
                        loggerFactory
                        dotnetRuntimeDirs
                        baseClassTypes
                        operation
                        state
                        baseIdentity

                state,
                parentVtable
                |> Result.map (
                    List.map (fun slot ->
                        { slot with
                            VtableSlot.DeclaredBy =
                                { slot.DeclaredBy with
                                    SlotOwner.Substitution =
                                        TypeConcretization.SubstitutionContext.rebase
                                            baseIdentity
                                            arguments
                                            slot.DeclaredBy.Substitution
                                }
                        }
                    )
                )

        let equivalent
            (state : TypeSystemState)
            (interfaceComparand : TypeConcretization.SignatureComparand)
            (interfaceMethodName : string)
            (candidateName : string)
            (candidateComparand : TypeConcretization.SignatureComparand)
            : TypeSystemState * Result<bool, TypeBindingFailure>
            =
            // `MethodSignature::Equivalent`: the names, then the whole signature, return type included.
            if interfaceMethodName <> candidateName then
                state, Ok false
            else
                match
                    TypeSystemState.signaturesEquivalent
                        loggerFactory
                        dotnetRuntimeDirs
                        baseClassTypes
                        state
                        false
                        interfaceComparand
                        candidateComparand
                with
                | state, Error failure -> state, Error failure
                | state, Ok equivalent -> state, Ok equivalent

        let rec firstEquivalent
            (state : TypeSystemState)
            (interfaceComparand : TypeConcretization.SignatureComparand)
            (interfaceMethodName : string)
            (candidates : ('candidate * string * TypeConcretization.SignatureComparand) list)
            : TypeSystemState * Result<'candidate option, TypeBindingFailure>
            =
            match candidates with
            | [] -> state, Ok None
            | (candidate, name, comparand) :: rest ->
                match equivalent state interfaceComparand interfaceMethodName name comparand with
                | state, Error failure -> state, Error failure
                | state, Ok true -> state, Ok (Some candidate)
                | state, Ok false -> firstEquivalent state interfaceComparand interfaceMethodName rest

        let ownComparands =
            ownCandidates
            |> List.map (fun method ->
                method,
                method.Name,
                {
                    TypeConcretization.SignatureComparand.Signature = method.Signature
                    TypeConcretization.SignatureComparand.AssemblyFullName = owner.AssemblyFullName
                    TypeConcretization.SignatureComparand.DeclaringTypeGenerics = owner.Substitution
                }
            )

        // Implicit placement, keyed on (interface-map index, interface method).
        let state, placed =
            (state, (None, ImmutableDictionary.Empty), List.indexed interfaceMap)
            |||> StateResult.fold (fun state (parentSlotsIfBuilt, placed) (index, entry) ->
                // Inherited and not re-declared, so the parent's map answers -- unless the parent is
                // abstract and so may have left a method to a default body.
                let inheritedOnly =
                    entry.Definition.ImplementedByParent && not entry.Definition.DeclaredOnType

                if inheritedOnly && not parentIsAbstract then
                    state, Ok (parentSlotsIfBuilt, placed)
                else

                let interfaceMethods =
                    entry.Definition.TypeInfo.Methods
                    |> List.filter (fun method -> method.IsVirtual && not method.IsStatic)

                (state, (parentSlotsIfBuilt, placed), interfaceMethods)
                |||> StateResult.fold (fun state (parentSlotsIfBuilt, placed) interfaceMethod ->
                    let interfaceComparand : TypeConcretization.SignatureComparand =
                        {
                            Signature = interfaceMethod.Signature
                            AssemblyFullName = interfaceMethod.DeclaringAssemblyFullName
                            DeclaringTypeGenerics = entry.Definition.Substitution
                        }

                    let interfaceMethodKey : SlotIdentity =
                        interfaceMethod.DeclaringAssemblyFullName, interfaceMethod.IdentityKey

                    let key = index, interfaceMethodKey

                    // Asked of the entry by its position, not its closed handle: an ancestor's map is a
                    // prefix of this one, so the position names the same entry at every level, whereas
                    // two distinct entries can close to one handle.
                    let state, implementedAbove =
                        match parentHandle with
                        | Some parentHandle when inheritedOnly ->
                            isMappedOnChain
                                loggerFactory
                                dotnetRuntimeDirs
                                baseClassTypes
                                operation
                                state
                                parentHandle
                                index
                                interfaceMethodKey
                        | _ -> state, Ok false

                    match implementedAbove with
                    | Error failure -> state, Error failure
                    | Ok true -> state, Ok (parentSlotsIfBuilt, placed)
                    | Ok false ->

                    match firstEquivalent state interfaceComparand interfaceMethod.Name ownComparands with
                    | state, Error failure -> state, Error failure
                    | state, Ok (Some method) ->
                        state, Ok (parentSlotsIfBuilt, placed.SetItem (key, slotOfOwnMethod method))
                    | state, Ok None when entry.Definition.ImplementedByParent ->
                        // "Explicit re-declaration of an inherited interface will try to match only
                        // newslot methods [of this type]": an unmatched slot keeps the parent's mapping,
                        // which dispatch reaches by walking up.
                        state, Ok (parentSlotsIfBuilt, placed)
                    | state, Ok None ->

                    let state, slots =
                        match parentSlotsIfBuilt with
                        | Some slots -> state, Ok slots
                        | None -> parentSlots state

                    match slots with
                    | Error failure -> state, Error failure
                    | Ok slots ->

                    // Backwards through the parent's slots, "to find the most derived method".
                    let candidates =
                        slots
                        |> List.indexed
                        |> List.rev
                        |> List.filter (fun (_, slot) -> slot.Method.IsVirtual && slot.Method.IsPublic)
                        |> List.map (fun (i, slot) ->
                            i,
                            slot.Method.Name,
                            {
                                TypeConcretization.SignatureComparand.Signature = slot.Method.Signature
                                TypeConcretization.SignatureComparand.AssemblyFullName =
                                    slot.DeclaredBy.AssemblyFullName
                                TypeConcretization.SignatureComparand.DeclaringTypeGenerics =
                                    slot.DeclaredBy.Substitution
                            }
                        )

                    match firstEquivalent state interfaceComparand interfaceMethod.Name candidates with
                    | state, Error failure -> state, Error failure
                    | state, Ok (Some slot) -> state, Ok (Some slots, placed.SetItem (key, slot))
                    | state, Ok None -> state, Ok (Some slots, placed)
                )
            )

        match placed with
        | Error failure -> state, Error failure
        | Ok (_, placed) ->

        // `PlaceMethodImpls` runs after `PlaceInterfaceMethods`, so a MethodImpl replaces whatever
        // placement mapped (`AddMethodImplDispatchMapping`).
        let methodImpls = List.ofSeq typeInfo.MethodImpls

        let state, placed =
            (state, (placed, ImmutableDictionary.Empty), methodImpls)
            |||> StateResult.fold (fun state (placed, alreadyImplemented) impl ->
                match
                    interfaceMethodImplDeclaration
                        loggerFactory
                        dotnetRuntimeDirs
                        baseClassTypes
                        operation
                        false
                        state
                        ty
                        owner.Description
                        owner.Substitution
                        assembly
                        impl.Declaration
                with
                | state, Error failure -> state, Error failure
                | state, Ok None -> state, Ok (placed, alreadyImplemented)
                | state, Ok (Some (interfaceHandle, declaredSubstitution, interfaceMethod)) ->

                match
                    ConcreteMethodTable.methodImplBody
                        loggerFactory
                        dotnetRuntimeDirs
                        baseClassTypes
                        operation
                        state
                        owner
                        typeInfo
                        assembly
                        impl.Body
                with
                | state, Error failure -> state, Error failure
                | state, Ok body ->

                // The entry the declaration names, identified on the generic definition as the interface
                // map itself is: the first that is the same instantiation there
                // (`ComputeDispatchMapTypeIDs`), not every entry that happens to close to the same type.
                let rec namedEntry
                    (state : TypeSystemState)
                    (entries : (int * InterfaceMapEntry) list)
                    : TypeSystemState * Result<int option, TypeBindingFailure>
                    =
                    match entries with
                    | [] -> state, Ok None
                    | (_, entry) :: rest when entry.Interface <> interfaceHandle -> namedEntry state rest
                    | (index, entry) :: rest ->
                        match
                            TypeSystemState.substitutionsEquivalent
                                loggerFactory
                                dotnetRuntimeDirs
                                baseClassTypes
                                state
                                entry.Definition.Substitution
                                declaredSubstitution
                        with
                        | state, Error failure -> state, Error failure
                        | state, Ok true -> state, Ok (Some index)
                        | state, Ok false -> namedEntry state rest

                match namedEntry state (List.indexed interfaceMap) with
                | state, Error failure -> state, Error failure
                | state, Ok index ->

                let index =
                    match index with
                    | Some index -> index
                    | None ->
                        failwith
                            $"%s{operation}: a MethodImpl on %s{owner.Description} implements a method of %O{interfaceHandle}, which is not in its interface map; CoreCLR rejects this type at load time"

                // A second row naming the same body is the same mapping; only a different body is a
                // conflict (`AddMethodImplDispatchMapping`).
                match alreadyImplemented.TryGetValue ((index, interfaceMethod)) with
                | true, previous when previous <> body.IdentityKey ->
                    failwith
                        $"%s{operation}: two MethodImpls on %s{owner.Description} implement the same method of %O{interfaceHandle} with different bodies; CoreCLR rejects this type at load time (IDS_CLASSLOAD_MI_MULTIPLEOVERRIDES)"
                | _ -> ()

                let slot = slotOfOwnMethod body

                state,
                Ok (
                    placed.SetItem ((index, interfaceMethod), slot),
                    alreadyImplemented.SetItem ((index, interfaceMethod), body.IdentityKey)
                )
            )

        match placed with
        | Error failure -> state, Error failure
        | Ok (placed, _) ->

        let byInterfaceMethod =
            placed
            |> Seq.map (fun (KeyValue (key, slot)) -> key, slot)
            |> Seq.groupBy (fun ((_, interfaceMethod), _) -> interfaceMethod)
            |> Seq.map (fun (interfaceMethod, entries) ->
                let entries =
                    entries
                    |> Seq.map (fun ((index, _), slot) ->
                        {
                            InterfaceDispatchEntry.Interface = interfaceMap.[index].Interface
                            InterfaceDispatchEntry.InterfaceMapIndex = index
                            InterfaceDispatchEntry.ImplementationSlot = slot
                        }
                    )
                    |> Seq.sortBy _.InterfaceMapIndex
                    |> List.ofSeq

                KeyValuePair.Create (interfaceMethod, entries)
            )
            |> ImmutableDictionary.CreateRange

        let computed =
            {
                InterfaceDispatchMap.ByInterfaceMethod = byInterfaceMethod
            }

        state.WithInterfaceDispatchMap typeHandle computed, Ok computed

    /// Does `level` or any type above it map `interfaceMethod` through the interface-map entry at
    /// `index`? Positions agree down a chain, because each type's interface map begins with its
    /// parent's.
    and private isMappedOnChain
        (loggerFactory : ILoggerFactory)
        (dotnetRuntimeDirs : AssemblySource)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (operation : string)
        (state : TypeSystemState)
        (level : ConcreteTypeHandle)
        (index : int)
        (interfaceMethod : SlotIdentity)
        : TypeSystemState * Result<bool, TypeBindingFailure>
        =
        match ownDispatchMapOf loggerFactory dotnetRuntimeDirs baseClassTypes operation state level with
        | state, Error failure -> state, Error failure
        | state, Ok own ->

        let mapped =
            match own.ByInterfaceMethod.TryGetValue interfaceMethod with
            | true, entries -> entries |> List.exists (fun entry -> entry.InterfaceMapIndex = index)
            | false, _ -> false

        if mapped then
            state, Ok true
        else
            let state, baseType =
                TypeSystemState.resolveBaseConcreteType loggerFactory dotnetRuntimeDirs baseClassTypes state level

            match baseType with
            | Error failure -> state, Error failure
            | Ok baseType ->

            match baseType with
            | None -> state, Ok false
            | Some baseType ->
                isMappedOnChain
                    loggerFactory
                    dotnetRuntimeDirs
                    baseClassTypes
                    operation
                    state
                    baseType
                    index
                    interfaceMethod

    /// The vtable slot whose content implements `interfaceMethod` of the interface instantiation
    /// `target` on a receiver of runtime type `receiver`, or `None` if no type on the receiver's chain
    /// maps it -- in which case only a default interface body can answer.
    ///
    /// Each level is asked for an entry at `target` itself and then, if the interface is variant, for
    /// the first entry in its interface-map order that is variance-compatible with it
    /// (`MethodTable::FindEncodedMapDispatchEntry`). The passes run per level, so a variance-compatible
    /// entry on a more-derived type beats an exact one on its base.
    ///
    /// `walkBaseTypes` false asks the receiver's own level alone: the `constrained.` probe of whether
    /// a value type supplies the method itself.
    ///
    /// A type the search reaches that does not bind is the failure, returned with what loaded before it.
    let tryFindImplementationSlot
        (loggerFactory : ILoggerFactory)
        (dotnetRuntimeDirs : AssemblySource)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (operation : string)
        (state : TypeSystemState)
        (receiver : ConcreteTypeHandle)
        (walkBaseTypes : bool)
        (target : ConcreteTypeHandle)
        (interfaceMethod : SlotIdentity)
        : TypeSystemState * Result<int option, TypeBindingFailure>
        =
        let targetHasVariance =
            match TypeSystemState.tryGetConcreteTypeInfo state target with
            | Some (_, targetTypeInfo) ->
                targetTypeInfo.Generics
                |> Seq.exists (fun (_, metadata) -> metadata.Variance.IsSome)
            | None -> failwith $"%s{operation}: interface %O{target} has no TypeDef row"

        let rec firstCompatible
            (state : TypeSystemState)
            (entries : InterfaceDispatchEntry list)
            : TypeSystemState * Result<int option, TypeBindingFailure>
            =
            match entries with
            | [] -> state, Ok None
            | entry :: rest ->
                match
                    TypeAssignability.isConcreteTypeAssignableTo
                        loggerFactory
                        dotnetRuntimeDirs
                        baseClassTypes
                        state
                        entry.Interface
                        target
                with
                | state, Error failure -> state, Error failure
                | state, Ok true -> state, Ok (Some entry.ImplementationSlot)
                | state, Ok false -> firstCompatible state rest

        let rec atLevel
            (state : TypeSystemState)
            (level : ConcreteTypeHandle)
            : TypeSystemState * Result<int option, TypeBindingFailure>
            =
            match level with
            | ConcreteTypeHandle.Byref _
            | ConcreteTypeHandle.Pointer _
            | ConcreteTypeHandle.FunctionPointer _ -> state, Ok None
            | ConcreteTypeHandle.Concrete _
            | ConcreteTypeHandle.OneDimArrayZero _
            | ConcreteTypeHandle.Array _
            | ConcreteTypeHandle.Continuation _ ->

            let state, found =
                match TypeSystemState.tryGetConcreteTypeInfo state level with
                | None ->
                    // A synthesised array has no TypeDef row and declares nothing; its interfaces
                    // come from `System.Array` above it, or from the SZ-array carve-out. Neither
                    // has a continuation type, whose interfaces are those of CoreLib's
                    // `Continuation`.
                    state, Ok None
                | Some _ ->
                    match ownDispatchMapOf loggerFactory dotnetRuntimeDirs baseClassTypes operation state level with
                    | state, Error failure -> state, Error failure
                    | state, Ok own ->

                    match own.ByInterfaceMethod.TryGetValue interfaceMethod with
                    | false, _ -> state, Ok None
                    | true, entries ->
                        match entries |> List.tryFind (fun entry -> entry.Interface = target) with
                        | Some entry -> state, Ok (Some entry.ImplementationSlot)
                        | None when not targetHasVariance -> state, Ok None
                        | None -> firstCompatible state entries

            match found with
            | Error failure -> state, Error failure
            | Ok (Some slot) -> state, Ok (Some slot)
            | Ok None when not walkBaseTypes -> state, Ok None
            | Ok None ->
                let state, baseType =
                    TypeSystemState.resolveBaseConcreteType loggerFactory dotnetRuntimeDirs baseClassTypes state level

                match baseType with
                | Error failure -> state, Error failure
                | Ok baseType ->

                match baseType with
                | None -> state, Ok None
                | Some baseType -> atLevel state baseType

        atLevel state receiver
