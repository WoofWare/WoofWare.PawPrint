namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// Instantiating a definition over closed arguments must cost what the arguments' handles hold, not what
/// the types they name would take to spell: `KeyValuePair<X, X>`, where `X` is `KeyValuePair<Y, Y>` and so
/// on, is one handle per level, and its spelling doubles at each.
///
/// The answers are checked against concretising the instantiation spelled out in full, over types small
/// enough to spell.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestClosedInstantiationSharing =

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

    let private corelibType (ns : string) (name : string) : TypeInfo<GenericParamFromMetadata, TypeDefn> =
        corelib.TryGetTopLevelTypeDef ns name
        |> Option.defaultWith (fun () -> failwith $"expected %s{ns}.%s{name} in corelib")

    let private list : ResolvedTypeIdentity =
        (corelibType "System.Collections.Generic" "List`1").Identity

    let private keyValuePair : ResolvedTypeIdentity =
        (corelibType "System.Collections.Generic" "KeyValuePair`2").Identity

    let private closed (info : TypeInfo<GenericParamFromMetadata, TypeDefn>) : ConcreteTypeHandle =
        AllConcreteTypes.getRequiredNonGenericHandle coreState.TypeSystem.ConcreteTypes info

    let private instantiate
        (state : IlMachineState)
        (definition : ResolvedTypeIdentity)
        (arguments : ConcreteTypeHandle list)
        : ConcreteTypeHandle * IlMachineState
        =
        NativeRuntimeTypeHelpers.instantiateGenericRuntimeTypeTarget
            loggerFactory
            bct
            "test"
            state
            (RuntimeTypeHandleTarget.OpenGenericTypeDefinition definition)
            arguments

    /// The reference: `definition` over the arguments' full spellings.
    let private instantiateSpelled
        (state : IlMachineState)
        (definition : ResolvedTypeIdentity)
        (arguments : ConcreteTypeHandle list)
        : ConcreteTypeHandle * IlMachineState
        =
        let spell (handle : ConcreteTypeHandle) : TypeDefn =
            Concretization.concreteHandleToTypeDefn
                bct
                handle
                state.TypeSystem.ConcreteTypes
                state.TypeSystem._LoadedAssemblies

        let kind =
            LoadedTypeInfo.signatureTypeKind
                bct
                state.TypeSystem._LoadedAssemblies
                corelib.TypeDefs.[definition.TypeDefinition.Get]

        let state, handle =
            IlMachineState.concretizeType
                loggerFactory
                bct
                state
                definition.AssemblyFullName
                ImmutableArray.Empty
                ImmutableArray.Empty
                (TypeDefn.GenericInstantiation (
                    TypeDefn.FromDefinition (definition, kind),
                    arguments |> Seq.map spell |> ImmutableArray.CreateRange
                ))

        handle, state

    /// One step of building a pool of closed types. An `int` names an earlier type of the pool, counting
    /// back from the latest and wrapping round, so two steps can use one handle.
    [<RequireQualifiedAccess>]
    type private Step =
        | Leaf of ConcreteTypeHandle
        | List of int
        | Pair of int * int
        | Wrap of (ConcreteTypeHandle -> ConcreteTypeHandle) * name : string * int

    let private genStep : Gen<Step> =
        let earlier = Gen.choose (0, 3)

        Gen.frequency
            [
                2,
                Gen.elements [ closed bct.Int32 ; closed bct.String ; closed bct.Object ]
                |> Gen.map Step.Leaf
                2, Gen.map Step.List earlier
                5, Gen.map2 (fun a b -> Step.Pair (a, b)) earlier earlier
                2,
                Gen.map2
                    (fun (wrap, name) a -> Step.Wrap (wrap, name, a))
                    (Gen.elements
                        [
                            ConcreteTypeHandle.OneDimArrayZero, "szarray"
                            (fun handle -> ConcreteTypeHandle.Array (handle, 2)), "array"
                            ConcreteTypeHandle.Pointer, "pointer"
                            ConcreteTypeHandle.Byref, "byref"
                        ])
                    earlier
            ]

    [<RequireQualifiedAccess>]
    type private Label =
        | Instantiated
        | SharedConstruction
        | Refused

    [<Test>]
    let ``Instantiating over handles is instantiating over what they spell`` () : unit =
        let attempt (work : unit -> ConcreteTypeHandle * IlMachineState) =
            try
                Ok (work ())
            with e ->
                Error (e.GetType (), e.Message)

        let property (cover : Label -> unit) (steps : Step list) : unit =
            let folder (state : IlMachineState, pool : ConcreteTypeHandle list) (step : Step) =
                let earlier (back : int) : ConcreteTypeHandle = pool.[back % pool.Length]

                let construct (definition : ResolvedTypeIdentity) (arguments : ConcreteTypeHandle list) =
                    let actual = attempt (fun () -> instantiate state definition arguments)
                    let expected = attempt (fun () -> instantiateSpelled state definition arguments)

                    match actual, expected with
                    | Ok (actual, next), Ok _ ->
                        // A handle says which type it is only within one state: two states grown from the
                        // same one give their next type the same number, whatever it is. So the reference is
                        // asked where the answer is already interned, and must find it.
                        instantiateSpelled next definition arguments |> fst |> shouldEqual actual
                        // Asked again, it is the type already made.
                        instantiate next definition arguments |> fst |> shouldEqual actual
                        cover Label.Instantiated

                        match arguments with
                        | [ a ; b ] when
                            a = b
                            && AllConcreteTypes.lookup a next.TypeSystem.ConcreteTypes
                               |> Option.exists (fun ty -> not ty.Generics.IsEmpty)
                            ->
                            cover Label.SharedConstruction
                        | _ -> ()

                        next, actual :: pool
                    | Error actual, Error expected ->
                        actual |> shouldEqual expected
                        cover Label.Refused
                        state, pool
                    | _ -> failwith $"over handles: %O{Result.map fst actual}; spelled: %O{Result.map fst expected}"

                match step with
                | Step.Leaf handle -> state, handle :: pool
                | Step.List a -> construct list [ earlier a ]
                | Step.Pair (a, b) -> construct keyValuePair [ earlier a ; earlier b ]
                | Step.Wrap (wrap, _, a) ->
                    match earlier a with
                    // Nothing can be made of a byref but the byref.
                    | ConcreteTypeHandle.Byref _ -> state, pool
                    | element -> state, wrap element :: pool

            ((coreState, [ closed bct.Int32 ]), steps)
            ||> List.fold folder
            |> ignore<IlMachineState * ConcreteTypeHandle list>

        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 200)
                (Arb.fromGen (Gen.choose (1, 9) |> Gen.bind (fun n -> Gen.listOfLength n genStep)))
                property

        coverage.Count Label.Instantiated |> shouldBeGreaterThan 200
        coverage.Count Label.SharedConstruction |> shouldBeGreaterThan 30
        coverage.Count Label.Refused |> shouldBeGreaterThan 30

    /// Bytes allocated by `t = KeyValuePair<t, t>`, from `string`, repeated `depth` times.
    let private chainCost (depth : int) : int64 =
        let before = GC.GetAllocatedBytesForCurrentThread ()

        ((closed bct.String, coreState), seq { 1..depth })
        ||> Seq.fold (fun (argument, state) _ -> instantiate state keyValuePair [ argument ; argument ])
        |> ignore<ConcreteTypeHandle * IlMachineState>

        GC.GetAllocatedBytesForCurrentThread () - before

    [<Test>]
    let ``Instantiating a definition over its own previous instantiation costs work polynomial in the depth``
        ()
        : unit
        =
        // Fills whatever is computed once.
        chainCost 2 |> ignore<int64>

        let shallow = chainCost 7
        let deep = chainCost 14

        TestContext.Progress.WriteLine $"%d{shallow} bytes at depth 7, %d{deep} at depth 14"
        // Twice the levels: about twice the cost where each level is one step, and over a hundred times
        // where each level spells the last one twice.
        Assert.That (deep, Is.LessThanOrEqualTo (4L * shallow))
