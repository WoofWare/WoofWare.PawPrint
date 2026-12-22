namespace WoofWare.PawPrint.Test

open System
open System.Reflection.Metadata
open System.Reflection.Metadata.Ecma335
open System.Threading
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// An open target may hold one argument object in several positions: `Pair<X, X>`, where `X` is
/// `Pair<Y, Y>` and so on, is as many objects as it is levels deep, and denotes a tree twice as large at
/// each level. Comparing, hashing, checking and registering a target must cost what the target holds,
/// and answer as if the tree had been walked.
///
/// The answers are checked against `Spelled`, whose equality and ordering are the ones F# derives, over
/// targets small enough to walk as trees. The cost is checked at a depth no walk of the tree finishes at.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestOpenTargetSharing =

    /// `RuntimeTypeHandleTarget` with F#'s derived equality and ordering. Its cases are in the same
    /// order, since the derived ordering is by case first; a function pointer is its signature with the
    /// types left out, then those types, the return type last.
    [<RequireQualifiedAccess>]
    type private Spelled =
        | Closed of ConcreteTypeHandle
        | OpenGenericTypeDefinition of ResolvedTypeIdentity
        | GenericParameter of ResolvedTypeIdentity * int
        | MethodGenericParameter of ResolvedTypeIdentity * ComparableMethodDefinitionHandle * int
        | OpenConstructed of ResolvedTypeIdentity * Spelled list
        | DynamicMethodsClass of string
        | Composite of CompositeShape * Spelled
        | FunctionPointer of TypeMethodSignature<unit> * Spelled list

    let rec private spell (target : RuntimeTypeHandleTarget) : Spelled =
        match target with
        | RuntimeTypeHandleTarget.Closed handle -> Spelled.Closed handle
        | RuntimeTypeHandleTarget.OpenGenericTypeDefinition identity -> Spelled.OpenGenericTypeDefinition identity
        | RuntimeTypeHandleTarget.GenericParameter (owner, position) -> Spelled.GenericParameter (owner, position)
        | RuntimeTypeHandleTarget.MethodGenericParameter (owner, method, position) ->
            Spelled.MethodGenericParameter (owner, method, position)
        | RuntimeTypeHandleTarget.OpenConstructed (definition, arguments) ->
            Spelled.OpenConstructed (definition, List.map spell arguments)
        | RuntimeTypeHandleTarget.DynamicMethodsClass scope -> Spelled.DynamicMethodsClass scope
        | RuntimeTypeHandleTarget.Composite (shape, element) -> Spelled.Composite (shape, spell element)
        | RuntimeTypeHandleTarget.FunctionPointer signature ->
            let returns =
                match signature.ReturnType with
                | MethodReturnType.Void -> []
                | MethodReturnType.Returns ty -> [ spell ty ]

            let shape = TypeMethodSignature.map () (fun () _ -> (), ()) signature |> snd
            Spelled.FunctionPointer (shape, List.map spell signature.ParameterTypes @ returns)

    /// The same target with no object in two positions, and none shared with the original.
    let rec private unshare (target : RuntimeTypeHandleTarget) : RuntimeTypeHandleTarget =
        match target with
        | RuntimeTypeHandleTarget.Closed handle -> RuntimeTypeHandleTarget.Closed handle
        | RuntimeTypeHandleTarget.OpenGenericTypeDefinition identity ->
            RuntimeTypeHandleTarget.OpenGenericTypeDefinition identity
        | RuntimeTypeHandleTarget.GenericParameter (owner, position) ->
            RuntimeTypeHandleTarget.GenericParameter (owner, position)
        | RuntimeTypeHandleTarget.MethodGenericParameter (owner, method, position) ->
            RuntimeTypeHandleTarget.MethodGenericParameter (owner, method, position)
        | RuntimeTypeHandleTarget.OpenConstructed (definition, arguments) ->
            RuntimeTypeHandleTarget.OpenConstructed (definition, List.map unshare arguments)
        | RuntimeTypeHandleTarget.DynamicMethodsClass scope -> RuntimeTypeHandleTarget.DynamicMethodsClass scope
        | RuntimeTypeHandleTarget.Composite (shape, element) ->
            RuntimeTypeHandleTarget.Composite (shape, unshare element)
        | RuntimeTypeHandleTarget.FunctionPointer signature ->
            TypeMethodSignature.map () (fun () target -> (), unshare target) signature
            |> snd
            |> RuntimeTypeHandleTarget.FunctionPointer

    // The factory is intentionally undisposed: the DumpedAssembly loggers close over its sinks.
    let private loggerFactory : Microsoft.Extensions.Logging.ILoggerFactory =
        let _, loggerFactory = LoggerFactory.makeTest ()
        loggerFactory

    let private corelib : DumpedAssembly =
        Assembly.readFile loggerFactory HostImage.coreLibPath

    let private bct : BaseClassTypes<DumpedAssembly> = BaseClassTypes.ofCorelib corelib

    let private coreState : IlMachineState =
        let initial =
            IlMachineState.initial loggerFactory HostImage.runtimeDirs HostImage.nativeRuntime corelib

        { initial with
            TypeSystem =
                { initial.TypeSystem with
                    ConcreteTypes =
                        Corelib.concretizeAll initial.TypeSystem._LoadedAssemblies bct AllConcreteTypes.Empty
                }
        }

    let private corelibIdentity (ns : string) (name : string) : ResolvedTypeIdentity =
        corelib.TryGetTopLevelTypeDef ns name
        |> Option.defaultWith (fun () -> failwith $"expected %s{ns}.%s{name} in corelib")
        |> fun ty -> ty.Identity

    let private keyValuePair : ResolvedTypeIdentity =
        corelibIdentity "System.Collections.Generic" "KeyValuePair`2"

    let private dictionary : ResolvedTypeIdentity =
        corelibIdentity "System.Collections.Generic" "Dictionary`2"

    let private listVariable : RuntimeTypeHandleTarget =
        RuntimeTypeHandleTarget.GenericParameter (corelibIdentity "System.Collections.Generic" "List`1", 0)

    let private header (convention : SignatureCallingConvention) : ComparableSignatureHeader =
        SignatureHeader (SignatureKind.Method, convention, SignatureAttributes.None)
        |> ComparableSignatureHeader.Make

    let private signature
        (convention : SignatureCallingConvention)
        (parameters : RuntimeTypeHandleTarget list)
        (returnType : MethodReturnType<RuntimeTypeHandleTarget>)
        : TypeMethodSignature<RuntimeTypeHandleTarget>
        =
        {
            Header = header convention
            ParameterTypes = parameters
            GenericParameterCount = 0
            RequiredParameterCount = List.length parameters
            ReturnType = returnType
        }

    /// One step of building a pool of targets. An `int` names an earlier target of the pool, counting
    /// back from the latest and wrapping round, so two steps can hold one object.
    [<RequireQualifiedAccess>]
    type private Step =
        | Leaf of RuntimeTypeHandleTarget
        | Construct of ResolvedTypeIdentity * int * int
        | Shape of CompositeShape * int
        | Function of SignatureCallingConvention * parameters : int list * returns : int option

    let private genLeaf : Gen<RuntimeTypeHandleTarget> =
        Gen.elements
            [
                listVariable
                RuntimeTypeHandleTarget.GenericParameter (keyValuePair, 0)
                RuntimeTypeHandleTarget.GenericParameter (keyValuePair, 1)
                RuntimeTypeHandleTarget.MethodGenericParameter (
                    keyValuePair,
                    ComparableMethodDefinitionHandle.Make (MetadataTokens.MethodDefinitionHandle 1),
                    0
                )
                RuntimeTypeHandleTarget.OpenGenericTypeDefinition dictionary
                RuntimeTypeHandleTarget.Closed (ConcreteTypeHandle.Concrete 0)
                RuntimeTypeHandleTarget.Closed (ConcreteTypeHandle.Concrete 1)
                RuntimeTypeHandleTarget.DynamicMethodsClass "Scope"
            ]

    let private genStep : Gen<Step> =
        let earlier = Gen.choose (0, 3)

        Gen.frequency
            [
                1, Gen.map Step.Leaf genLeaf
                4,
                Gen.map3
                    (fun definition a b -> Step.Construct (definition, a, b))
                    (Gen.elements [ keyValuePair ; dictionary ])
                    earlier
                    earlier
                2,
                Gen.map2
                    (fun shape a -> Step.Shape (shape, a))
                    (Gen.elements
                        [
                            CompositeShape.Byref
                            CompositeShape.Pointer
                            CompositeShape.OneDimArrayZero
                            CompositeShape.Array 2
                        ])
                    earlier
                2,
                gen {
                    let! convention =
                        Gen.elements [ SignatureCallingConvention.Default ; SignatureCallingConvention.CDecl ]

                    let! parameters = Gen.choose (0, 2) |> Gen.bind (fun count -> Gen.listOfLength count earlier)
                    let! returns = Gen.optionOf earlier
                    return Step.Function (convention, parameters, returns)
                }
            ]

    /// The pool `steps` build, in canonical form, latest first. A construction all of whose arguments are
    /// closed has no target here, being a `Closed` handle only `AllConcreteTypes` can mint, so the
    /// variable stands in for its first argument.
    let private build (steps : Step list) : RuntimeTypeHandleTarget list =
        ([ listVariable ], steps)
        ||> List.fold (fun pool step ->
            let earlier (index : int) = pool.[index % pool.Length]

            let built =
                match step with
                | Step.Leaf leaf -> leaf
                | Step.Construct (definition, a, b) ->
                    match earlier a, earlier b with
                    | RuntimeTypeHandleTarget.Closed _, (RuntimeTypeHandleTarget.Closed _ as second) ->
                        RuntimeTypeHandleTarget.openConstructed definition [ listVariable ; second ]
                    | first, second -> RuntimeTypeHandleTarget.openConstructed definition [ first ; second ]
                | Step.Shape (shape, a) -> RuntimeTypeHandleTarget.composite shape (earlier a)
                | Step.Function (convention, parameters, returns) ->
                    let returnType =
                        match returns with
                        | None -> MethodReturnType.Void
                        | Some returns -> MethodReturnType.Returns (earlier returns)

                    RuntimeTypeHandleTarget.functionPointer (
                        signature convention (List.map earlier parameters) returnType
                    )

            built :: pool
        )

    /// Two pools, the second built by the same steps but for at most one, so that the pools hold many
    /// equal targets in different objects and many that differ only deep inside.
    let private genPools : Gen<RuntimeTypeHandleTarget list * RuntimeTypeHandleTarget list> =
        gen {
            let! count = Gen.choose (1, 7)
            let! steps = Gen.listOfLength count genStep
            let! replaced = Gen.choose (0, count)
            let! replacement = genStep

            let other =
                steps |> List.mapi (fun i step -> if i = replaced then replacement else step)

            return build steps, build other
        }

    let private config : Config = Config.QuickThrowOnFailure.WithMaxTest 300

    /// The answers a comparison can give that a broken generator would lose.
    [<RequireQualifiedAccess>]
    type private Comparison =
        /// Two distinct objects, each an open construction, that denote one tree.
        | EqualConstructions
        | Less

    [<Test>]
    let ``Equality, ordering and hashing are those of the tree a target denotes`` () : unit =
        let property
            (cover : Comparison -> unit)
            (pool : RuntimeTypeHandleTarget list, other : RuntimeTypeHandleTarget list)
            : unit
            =
            let targets =
                pool @ List.map unshare pool @ other
                |> List.map (fun target -> target, spell target)

            for left, leftSpelled in targets do
                for right, rightSpelled in targets do
                    let expected = compare leftSpelled rightSpelled
                    sign (compare left right) |> shouldEqual (sign expected)
                    (left = right) |> shouldEqual (expected = 0)
                    left.Equals (box right) |> shouldEqual (expected = 0)

                    if expected = 0 then
                        hash left |> shouldEqual (hash right)

                        match left with
                        | RuntimeTypeHandleTarget.OpenConstructed _ when not (obj.ReferenceEquals (left, right)) ->
                            cover Comparison.EqualConstructions
                        | _ -> ()
                    elif expected < 0 then
                        cover Comparison.Less

        let coverage = CoverageSample.check config (Arb.fromGen genPools) property
        coverage.Count Comparison.EqualConstructions |> shouldBeGreaterThan 1000
        coverage.Count Comparison.Less |> shouldBeGreaterThan 1000

    [<Test>]
    let ``Every target sorts after null, and equals it nowhere`` () : unit =
        let target = RuntimeTypeHandleTarget.composite CompositeShape.Pointer listVariable
        let absent = Unchecked.defaultof<RuntimeTypeHandleTarget>

        (target :> IComparable).CompareTo (null : obj) |> shouldEqual 1

        (target :> IComparable<RuntimeTypeHandleTarget>).CompareTo absent
        |> shouldEqual 1

        target.Equals (null : obj) |> shouldEqual false

        Collections.Generic.EqualityComparer<RuntimeTypeHandleTarget>.Default.Equals (target, absent)
        |> shouldEqual false

    let private register
        (state : IlMachineState)
        (target : RuntimeTypeHandleTarget)
        : ManagedHeapAddress * IlMachineState
        =
        IlMachineState.getOrAllocateType loggerFactory bct target state

    [<Test>]
    let ``Two targets are registered at one address exactly when they denote one tree`` () : unit =
        let property (pool : RuntimeTypeHandleTarget list, other : RuntimeTypeHandleTarget list) : unit =
            let targets = pool @ pool @ List.map unshare pool @ other

            let _, registered =
                ((coreState, []), targets)
                ||> List.fold (fun (state, acc) target ->
                    let address, state = register state target
                    state, (spell target, address) :: acc
                )

            let pairs = List.distinct registered
            pairs |> List.distinctBy fst |> List.length |> shouldEqual pairs.Length
            pairs |> List.distinctBy snd |> List.length |> shouldEqual pairs.Length

        Check.One (config, Prop.forAll (Arb.fromGen genPools) property)

    /// How a chain's every level is built over the one below, which it holds more than once.
    [<RequireQualifiedAccess>]
    type SharingLevel =
        /// `KeyValuePair<X, X>`
        | Construction
        /// `delegate*<X, X>`
        | FunctionPointer
        /// `KeyValuePair<X[], X[]>`, one array object in both positions
        | ArrayConstruction

    let private chain (level : SharingLevel) (bottom : RuntimeTypeHandleTarget) (depth : int) =
        (bottom, [ 1..depth ])
        ||> List.fold (fun below _ ->
            match level with
            | SharingLevel.Construction -> RuntimeTypeHandleTarget.openConstructed keyValuePair [ below ; below ]
            | SharingLevel.FunctionPointer ->
                RuntimeTypeHandleTarget.functionPointer (
                    signature SignatureCallingConvention.Default [ below ] (MethodReturnType.Returns below)
                )
            | SharingLevel.ArrayConstruction ->
                let array = RuntimeTypeHandleTarget.composite CompositeShape.OneDimArrayZero below
                RuntimeTypeHandleTarget.openConstructed keyValuePair [ array ; array ]
        )

    /// Deep enough that a walk visiting each occurrence, 2^48 of them, does not finish.
    let private unwalkableDepth : int = 48

    /// Fails if `work` has not finished within a minute, which only a walk of the whole tree fails to:
    /// what the targets hold is a hundred or so objects. The thread is a background one, so that a walk
    /// which never finishes does not keep the test host alive.
    let private finishes (work : unit -> 'a) : 'a =
        let result : Result<'a, exn> option ref = ref None

        let thread =
            Thread (fun () ->
                result.Value <-
                    try
                        Ok (work ()) |> Some
                    with e ->
                        Some (Error e)
            )

        thread.IsBackground <- true
        thread.Start ()

        if not (thread.Join (TimeSpan.FromMinutes 1.0)) then
            failwith "the walk did not finish: it visits each occurrence of a shared argument"

        match result.Value with
        | Some (Ok answer) -> answer
        | Some (Error e) -> raise (AggregateException e)
        | None -> failwith "logic error: the thread ended without an answer"

    let private otherVariable : RuntimeTypeHandleTarget =
        RuntimeTypeHandleTarget.GenericParameter (keyValuePair, 1)

    let private levels : SharingLevel list =
        [
            SharingLevel.Construction
            SharingLevel.FunctionPointer
            SharingLevel.ArrayConstruction
        ]

    [<TestCaseSource(nameof levels)>]
    let ``Checking a deeply shared target finishes`` (level : SharingLevel) : unit =
        let target = chain level listVariable unwalkableDepth
        finishes (fun () -> RuntimeTypeHandleTarget.assertWellFormed target)

    [<TestCaseSource(nameof levels)>]
    let ``Comparing two separately built deeply shared targets finishes`` (level : SharingLevel) : unit =
        let build (bottom : RuntimeTypeHandleTarget) = chain level bottom unwalkableDepth
        let target = build listVariable

        finishes (fun () -> target = build listVariable) |> shouldEqual true
        finishes (fun () -> compare target (build listVariable)) |> shouldEqual 0
        finishes (fun () -> target = build otherVariable) |> shouldEqual false

        finishes (fun () -> sign (compare target (build otherVariable)))
        |> shouldEqual (sign (compare listVariable otherVariable))

    /// One object on the left stands opposite two equal objects on the right at every level, each pair of
    /// which is built over the pair below, so that neither side's object alone names what was compared.
    [<Test>]
    let ``Comparing one shared argument with two equal ones at every level finishes`` () : unit =
        let left = chain SharingLevel.Construction listVariable unwalkableDepth

        let first, second =
            ((listVariable, unshare listVariable), [ 1..unwalkableDepth ])
            ||> List.fold (fun (first, second) _ ->
                let level () =
                    RuntimeTypeHandleTarget.openConstructed keyValuePair [ first ; second ]

                level (), level ()
            )

        finishes (fun () -> compare left first) |> shouldEqual 0
        finishes (fun () -> compare second left) |> shouldEqual 0
        finishes (fun () -> first = second) |> shouldEqual true

    [<TestCaseSource(nameof levels)>]
    let ``Hashing a deeply shared target finishes`` (level : SharingLevel) : unit =
        let build () =
            chain level listVariable unwalkableDepth

        finishes (fun () -> hash (build ())) |> shouldEqual (hash (build ()))

    [<TestCaseSource(nameof levels)>]
    let ``Asking whether a deeply shared target is visible finishes`` (level : SharingLevel) : unit =
        let visible (bottom : RuntimeTypeHandleTarget) =
            finishes (fun () ->
                RuntimeTypeHandleTarget.isExternallyVisible
                    coreState.TypeSystem._LoadedAssemblies
                    coreState.TypeSystem.ConcreteTypes
                    (chain level bottom unwalkableDepth)
            )

        visible listVariable |> shouldEqual true

        // An internal definition at the very bottom.
        let hidden =
            corelib.TypeDefs.Values
            |> Seq.find (fun ty ->
                ty.Generics.Length = 1
                && not (TypeVisibility.isTypeDefExternallyVisible corelib ty)
            )

        visible (RuntimeTypeHandleTarget.OpenGenericTypeDefinition hidden.Identity)
        |> shouldEqual false

    [<TestCaseSource(nameof levels)>]
    let ``Registering every level of a deeply shared target twice finishes, at one address each``
        (level : SharingLevel)
        : unit
        =
        let registerLevels (state : IlMachineState) : ManagedHeapAddress list * IlMachineState =
            (([], state), [ 0..unwalkableDepth ])
            ||> List.fold (fun (addresses, state) depth ->
                let address, state = register state (chain level listVariable depth)
                address :: addresses, state
            )

        let first, second =
            finishes (fun () ->
                let first, state = registerLevels coreState
                let second, _ = registerLevels state
                first, second
            )

        second |> shouldEqual first
        first |> List.distinct |> List.length |> shouldEqual (unwalkableDepth + 1)

    /// A stack overflow ends the test host, so a failure of this test reads as a crash of the run.
    [<Test>]
    let ``A target hundreds of thousands of shapes deep does not exhaust the stack`` () : unit =
        let pointers () =
            (listVariable, [ 1..300_000 ])
            ||> List.fold (fun below _ -> RuntimeTypeHandleTarget.composite CompositeShape.Pointer below)

        let target, again = pointers (), pointers ()
        RuntimeTypeHandleTarget.assertWellFormed target
        compare target again |> shouldEqual 0
        (target = again) |> shouldEqual true
        hash target |> shouldEqual (hash again)

        RuntimeTypeHandleTarget.isExternallyVisible
            coreState.TypeSystem._LoadedAssemblies
            coreState.TypeSystem.ConcreteTypes
            target
        |> shouldEqual true

    /// A function pointer with `width` parameters, every one of them the same function pointer with `width`
    /// parameters: two signatures, each as large as it is wide.
    let private wide (width : int) : RuntimeTypeHandleTarget =
        let over (parameter : RuntimeTypeHandleTarget) =
            RuntimeTypeHandleTarget.functionPointer (
                signature
                    SignatureCallingConvention.Default
                    (List.replicate width parameter)
                    (MethodReturnType.Returns parameter)
            )

        over (over listVariable)

    /// Twice the width allocates about twice as much where a shared signature is read once, and about four
    /// times as much where it is read at each of its occurrences.
    let private linearInWidth (name : string) (work : int -> (unit -> unit)) : unit =
        let allocated (width : int) : int64 =
            let work = work width
            let before = GC.GetAllocatedBytesForCurrentThread ()
            work ()
            GC.GetAllocatedBytesForCurrentThread () - before

        allocated 8 |> ignore<int64>
        let narrow = allocated 400
        let wide = allocated 800
        TestContext.Progress.WriteLine $"%s{name}: %d{narrow} bytes at width 400, %d{wide} at width 800"
        Assert.That (wide, Is.LessThanOrEqualTo (3L * narrow + 1024L))

    [<Test>]
    let ``A wide signature standing in every position of another is read once`` () : unit =
        linearInWidth
            "check"
            (fun width ->
                let target = wide width
                fun () -> RuntimeTypeHandleTarget.assertWellFormed target
            )

        linearInWidth
            "compare"
            (fun width ->
                let left, right = wide width, wide width
                fun () -> compare left right |> shouldEqual 0
            )

        linearInWidth
            "hash"
            (fun width ->
                let target = wide width
                fun () -> hash target |> ignore<int>
            )

    /// `t = typeof(KeyValuePair<,>).MakeGenericType(t, t)`, repeated: the QCall reads both arguments back
    /// from the registry, which gives it one object, and registers the construction over them.
    [<Test>]
    let ``Instantiating a definition over its own previous instantiation finishes`` () : unit =
        let instantiate (state : IlMachineState) : ManagedHeapAddress * IlMachineState =
            let mutable argument = listVariable
            let mutable state = state
            let mutable address = Unchecked.defaultof<ManagedHeapAddress>

            for _ in 1..unwalkableDepth do
                let instantiated, next =
                    NativeRuntimeTypeHelpers.instantiateGenericRuntimeTypeTargetOver
                        loggerFactory
                        bct
                        "test"
                        state
                        (RuntimeTypeHandleTarget.OpenGenericTypeDefinition keyValuePair)
                        [ argument ; argument ]

                let registered, next = register next instantiated
                argument <- instantiated
                state <- next
                address <- registered

            address, state

        finishes (fun () ->
            let first, state = instantiate coreState
            let second, _ = instantiate state
            second |> shouldEqual first
        )
