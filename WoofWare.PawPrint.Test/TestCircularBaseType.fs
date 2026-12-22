namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.IO
open System.Reflection
open System.Reflection.Metadata
open System.Reflection.Metadata.Ecma335
open System.Reflection.PortableExecutable
open System.Runtime.ExceptionServices
open System.Runtime.Loader
open System.Threading
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// Classes whose base type chain never ends, which C# refuses to compile and CoreCLR refuses to load:
/// a `TypeLoadException` naming the first definition that following the chain reaches twice.
/// PawPrint must give that answer, and above all must give one rather than follow the chain for ever,
/// on every route to the chain: a type definition's own token, a forwarder, a guest's
/// `Assembly.GetType`, and the class declaring the entry point.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestCircularBaseType =

    let private loggerFactory = snd (LoggerFactory.makeTest ())
    let private corelib = Assembly.readFile loggerFactory HostImage.coreLibPath
    let private bct = BaseClassTypes.ofCorelib corelib

    /// `f`'s answer, failing instead if there is none after several minutes: what this fixture
    /// guards against is a walk that never ends, which would otherwise hang the test run.
    let private terminates (f : unit -> 'a) : 'a =
        let mutable result : Result<'a, ExceptionDispatchInfo> option = None

        let run () : unit =
            try
                result <- Some (Ok (f ()))
            with e ->
                result <- Some (Error (ExceptionDispatchInfo.Capture e))

        let thread = Thread (run, IsBackground = true)
        thread.Start ()

        if not (thread.Join (TimeSpan.FromMinutes 5.0)) then
            failwith "still running after the time allowed: a base type chain is being followed without end"

        match result with
        | None -> failwith "BUG: the thread ended with no result"
        | Some (Ok result) -> result
        | Some (Error e) ->
            e.Throw ()
            failwith "unreachable"

    /// How a class's extends clause spells its base class.
    [<RequireQualifiedAccess>]
    type private Spelling =
        /// As a compiler does: a generic base as a `GENERICINST CLASS`, and any other by its token.
        | WellFormed
        /// By its token, even if it is generic.
        | Token
        /// As a `CLASS` TypeSpec, which CoreCLR refuses.
        | ClassSpec
        /// As a `GENERICINST VALUETYPE` TypeSpec, which CoreCLR refuses.
        | ValueTypeInstantiation

    /// A class of a hand-made set of assemblies.
    type private Class =
        {
            /// The simple name of the assembly that declares it.
            Assembly : string
            Namespace : string
            /// Its name in metadata, with any arity suffix.
            Name : string
            /// How many type parameters it declares: none or one.
            Arity : int
            /// The class enclosing it, by its index in the set, which must be in the same assembly.
            Enclosing : int option
            /// Its base class, by its index in the set; `None` for `System.Object`.
            Base : int option
            BaseSpelling : Spelling
        }

    let private topLevel (assembly : string) (ns : string) (name : string) (baseClass : int option) : Class =
        {
            Assembly = assembly
            Namespace = ns
            Name = name
            Arity = 0
            Enclosing = None
            Base = baseClass
            BaseSpelling = Spelling.WellFormed
        }

    /// The TypeDef row of the class at `index`: `<Module>` is row 1, and an assembly's classes follow
    /// it in the set's order.
    let private rowOf (classes : Class list) (index : int) : int =
        let assembly = classes.[index].Assembly

        2
        + (classes
           |> List.take index
           |> List.filter (fun c -> c.Assembly = assembly)
           |> List.length)

    /// The image of the assembly `name`, declaring those of `classes` that are its own, and
    /// forwarding to their own assemblies the classes at the indices `forwards`. A class extends a
    /// generic one at its own type variable if it has one, and otherwise at `int`. With `entryPoint`,
    /// the image is an executable whose first class declares `static int Main()`, returning 0.
    let private emit (name : string) (classes : Class list) (forwards : int list) (entryPoint : bool) : byte[] =
        let md = MetadataBuilder ()
        let text (s : string) : StringHandle = md.GetOrAddString s

        md.AddModule (0, text $"%s{name}.dll", md.GetOrAddGuid (Guid.NewGuid ()), GuidHandle (), GuidHandle ())
        |> ignore<ModuleDefinitionHandle>

        md.AddAssembly (
            text name,
            Version (1, 0, 0, 0),
            StringHandle (),
            BlobHandle (),
            enum<AssemblyFlags> 0,
            AssemblyHashAlgorithm.None
        )
        |> ignore<AssemblyDefinitionHandle>

        let assemblyRef (name : string) (version : Version) (publicKeyToken : BlobHandle) : EntityHandle =
            md.AddAssemblyReference (
                text name,
                version,
                StringHandle (),
                publicKeyToken,
                enum<AssemblyFlags> 0,
                BlobHandle ()
            )
            |> AssemblyReferenceHandle.op_Implicit

        let objectRef : EntityHandle =
            let coreLib = typeof<obj>.Assembly.GetName ()

            let coreLibRef =
                assemblyRef coreLib.Name coreLib.Version (md.GetOrAddBlob (coreLib.GetPublicKeyToken ()))

            md.AddTypeReference (coreLibRef, text "System", text "Object")
            |> TypeReferenceHandle.op_Implicit

        let others =
            classes
            |> List.map (fun c -> c.Assembly)
            |> List.distinct
            |> List.filter (fun assembly -> assembly <> name)
            |> List.map (fun assembly -> assembly, assemblyRef assembly (Version (1, 0, 0, 0)) (BlobHandle ()))
            |> Map.ofList

        let rec definition (index : int) : EntityHandle =
            let c = classes.[index]

            if c.Assembly = name then
                MetadataTokens.TypeDefinitionHandle (rowOf classes index)
                |> TypeDefinitionHandle.op_Implicit
            else
                let scope =
                    match c.Enclosing with
                    | None -> others.[c.Assembly]
                    | Some enclosing -> definition enclosing

                md.AddTypeReference (scope, text c.Namespace, text c.Name)
                |> TypeReferenceHandle.op_Implicit

        let baseToken (c : Class) : EntityHandle =
            match c.Base with
            | None -> objectRef
            | Some index ->

            let spec (signature : byte list) (arguments : bool) : EntityHandle =
                let blob = BlobBuilder ()
                blob.WriteBytes (Array.ofList signature)
                blob.WriteCompressedInteger (CodedIndex.TypeDefOrRef (definition index))

                if arguments then
                    blob.WriteCompressedInteger 1

                    if c.Arity = 0 then
                        blob.WriteByte 0x08uy // I4
                    else
                        blob.WriteByte 0x13uy // VAR
                        blob.WriteCompressedInteger 0

                md.AddTypeSpecification (md.GetOrAddBlob blob)
                |> TypeSpecificationHandle.op_Implicit

            match c.BaseSpelling with
            | Spelling.WellFormed when classes.[index].Arity = 1 -> spec [ 0x15uy ; 0x12uy ] true // GENERICINST CLASS
            | Spelling.WellFormed
            | Spelling.Token -> definition index
            | Spelling.ClassSpec -> spec [ 0x12uy ] false // CLASS
            | Spelling.ValueTypeInstantiation -> spec [ 0x15uy ; 0x11uy ] true // GENERICINST VALUETYPE

        let mutable nextMethod = 1

        let addType (attributes : TypeAttributes) (ns : string) (typeName : string) (baseType : EntityHandle) =
            md.AddTypeDefinition (
                attributes,
                (if ns = "" then StringHandle () else text ns),
                text typeName,
                baseType,
                MetadataTokens.FieldDefinitionHandle 1,
                MetadataTokens.MethodDefinitionHandle nextMethod
            )

        addType TypeAttributes.NotPublic "" "<Module>" (EntityHandle ())
        |> ignore<TypeDefinitionHandle>

        let bodies = BlobBuilder ()

        // Built when the first class is reached, so that the class owns the row.
        let mutable main = MethodDefinitionHandle ()

        for index, c in List.indexed classes do
            if c.Assembly = name then
                let visibility =
                    if c.Enclosing.IsSome then
                        TypeAttributes.NestedPublic
                    else
                        TypeAttributes.Public

                let handle = addType visibility c.Namespace c.Name (baseToken c)

                MetadataTokens.GetRowNumber (TypeDefinitionHandle.op_Implicit handle : EntityHandle)
                |> shouldEqual (rowOf classes index)

                match c.Enclosing with
                | None -> ()
                | Some enclosing ->
                    md.AddNestedType (handle, MetadataTokens.TypeDefinitionHandle (rowOf classes enclosing))

                if c.Arity = 1 then
                    md.AddGenericParameter (
                        TypeDefinitionHandle.op_Implicit handle,
                        GenericParameterAttributes.None,
                        text "T",
                        0
                    )
                    |> ignore<GenericParameterHandle>

                if entryPoint && main.IsNil then
                    let il = InstructionEncoder (BlobBuilder ())
                    il.LoadConstantI4 0
                    il.OpCode ILOpCode.Ret

                    main <-
                        md.AddMethodDefinition (
                            MethodAttributes.Public ||| MethodAttributes.Static,
                            MethodImplAttributes.IL,
                            text "Main",
                            md.GetOrAddBlob [| 0x00uy ; 0x00uy ; 0x08uy |],
                            MethodBodyStreamEncoder(bodies).AddMethodBody il,
                            MetadataTokens.ParameterHandle 1
                        )

                    nextMethod <- 2

        for index in forwards do
            let c = classes.[index]

            md.AddExportedType (
                enum<TypeAttributes> 0x00200000, // tdForwarder
                text c.Namespace,
                text c.Name,
                others.[c.Assembly],
                0
            )
            |> ignore<ExportedTypeHandle>

        let header =
            if entryPoint then
                PEHeaderBuilder.CreateExecutableHeader ()
            else
                PEHeaderBuilder.CreateLibraryHeader ()

        let image = BlobBuilder ()

        ManagedPEBuilder(header, MetadataRootBuilder md, bodies, entryPoint = main).Serialize image
        |> ignore<BlobContentId>

        image.ToArray ()

    /// Each assembly of the set, by simple name, with its image.
    let private emitAll (classes : Class list) : (string * byte[]) list =
        classes
        |> List.map (fun c -> c.Assembly)
        |> List.distinct
        |> List.map (fun name -> name, emit name classes [] false)

    let private read (images : (string * byte[]) list) : Map<string, DumpedAssembly> =
        images
        |> List.map (fun (name, image) ->
            use stream = new MemoryStream (image)
            name, Assembly.read loggerFactory (Some $"%s{name}.dll") stream
        )
        |> Map.ofList

    /// `IDS_CLASSLOAD_GENERAL`'s message.
    let private couldNotLoad (typeName : string) (assemblyFullName : string) : string =
        $"Could not load type '%s{typeName}' from assembly '%s{assemblyFullName}'."

    /// What loading each class does on the host: `None` if it loads, and otherwise the message of the
    /// `TypeLoadException`.
    let private hostOutcomes (classes : Class list) (images : (string * byte[]) list) : string option list =
        let context = AssemblyLoadContext ("CircularBaseType", isCollectible = true)

        try
            let loaded =
                images
                |> List.map (fun (name, image) ->
                    use stream = new MemoryStream (image)
                    name, context.LoadFromStream stream
                )
                |> Map.ofList

            context.add_Resolving (fun _ name -> Map.tryFind name.Name loaded |> Option.toObj)

            classes
            |> List.mapi (fun index c ->
                try
                    loaded.[c.Assembly].ManifestModule.ResolveType (0x02000000 + rowOf classes index)
                    |> ignore<Type>

                    None
                with :? TypeLoadException as e ->
                    Some e.Message
            )
        finally
            context.Unload ()

    /// The message of the `TypeLoadException` that refusing to load `definition` stands for.
    let private refusalMessage (assemblies : LoadedAssemblies) (definition : ResolvedTypeIdentity) : string =
        let assembly = assemblies.ByDefinitionName definition.AssemblyFullName
        couldNotLoad (AssemblyApi.fullName assembly definition) assembly.DefinitionFullName

    /// What a class's base chain is like.
    [<RequireQualifiedAccess>]
    type private Chain =
        /// It ends at `System.Object`.
        | Ends
        /// The class is its own base.
        | OwnBase
        /// The class is in a cycle of several.
        | InCycle
        /// The class is outside the cycle its chain enters.
        | EntersCycle
        /// The chain's cycle passes through more than one assembly.
        | CycleAcrossAssemblies
        /// The chain's cycle passes through both a generic class and one that is not.
        | CycleThroughGeneric
        /// The chain reaches a cycle by way of a generic class named without an instantiation.
        | CycleThroughBareGeneric
        /// The chain ends, and names a generic class without an instantiation on the way.
        | EndsThroughBareGeneric
        /// The chain reaches, before it repeats a class, a TypeSpec that no base class may have.
        | MalformedSpec

    let private chainOf (classes : Class list) (start : int) : Chain list =
        let rec follow (seen : int list) (bare : bool) (current : int) : Chain list =
            match List.tryFindIndex ((=) current) seen with
            | Some position ->
                let cycle = List.take (position + 1) seen

                [
                    if List.contains start cycle then
                        if cycle.Length = 1 then Chain.OwnBase else Chain.InCycle
                    else
                        Chain.EntersCycle

                    if (cycle |> List.distinctBy (fun i -> classes.[i].Assembly)).Length > 1 then
                        Chain.CycleAcrossAssemblies

                    if (cycle |> List.distinctBy (fun i -> classes.[i].Arity)).Length > 1 then
                        Chain.CycleThroughGeneric

                    if bare then
                        Chain.CycleThroughBareGeneric
                ]
            | None ->
                match classes.[current].Base, classes.[current].BaseSpelling with
                | None, _ ->
                    [
                        if bare then Chain.EndsThroughBareGeneric else Chain.Ends
                    ]
                | Some _, (Spelling.ClassSpec | Spelling.ValueTypeInstantiation) -> [ Chain.MalformedSpec ]
                | Some next, Spelling.WellFormed -> follow (current :: seen) bare next
                | Some next, Spelling.Token -> follow (current :: seen) (bare || classes.[next].Arity = 1) next

        follow [] false start

    let private genClasses : Gen<Class list> =
        gen {
            let! count = Gen.choose (1, 7)

            return!
                [ 0 .. count - 1 ]
                |> List.map (fun index ->
                    gen {
                        let! assembly = Gen.elements [ "Left" ; "Right" ]
                        let! arity = Gen.elements [ 0 ; 1 ]

                        let! baseClass =
                            Gen.frequency [ 1, Gen.constant None ; 3, Gen.choose (0, count - 1) |> Gen.map Some ]

                        let! spelling =
                            Gen.frequency
                                [
                                    7, Gen.constant Spelling.WellFormed
                                    5, Gen.constant Spelling.Token
                                    1, Gen.constant Spelling.ClassSpec
                                    1, Gen.constant Spelling.ValueTypeInstantiation
                                ]

                        let suffix = if arity = 0 then "" else "`1"

                        return
                            { topLevel assembly "N" $"C%d{index}%s{suffix}" baseClass with
                                Arity = arity
                                BaseSpelling = spelling
                            }
                    }
                )
                |> Gen.sequenceToList
        }

    /// Every class of a generated set loads, or is refused naming the same class, as on the host. Where
    /// the host refuses a base's TypeSpec for its shape, that is what the walk stops at too, without
    /// reporting a cycle; and where a chain that ends names a generic base without an instantiation,
    /// which the host refuses once it has followed the rest of the chain, so does the walk.
    [<Test>]
    let ``Loading a base chain agrees with the host, circular or not`` () : unit =
        let property (cover : Chain -> unit) (classes : Class list) : unit =
            let images = emitAll classes
            let host = hostOutcomes classes images
            let dumped = read images

            let assemblies =
                LoadedAssemblies.ofAssemblies HostImage.nativeRuntime (corelib :: List.ofSeq dumped.Values)

            let outcome (index : int) (c : Class) : Result<string option, UnmodelledBinding> =
                let handle = MetadataTokens.TypeDefinitionHandle (rowOf classes index)

                let assemblies, failure =
                    BaseChainLoading.tryEnsureTypeDefinitionBaseAssembliesLoaded
                        (TypeResolution.directoryLoader loggerFactory HostImage.runtimeDirs)
                        assemblies
                        dumped.[c.Assembly]
                        handle

                match failure with
                | None -> Ok None
                | Some (BaseChainFailure.Circular definition) -> Ok (Some (refusalMessage assemblies definition))
                | Some (BaseChainFailure.Unmodelled unmodelled) -> Error unmodelled
                | Some other -> failwith $"unexpected failure: %O{other}"

            for index, (c, host) in List.indexed (List.zip classes host) do
                let chain = chainOf classes index

                match chain, outcome index c with
                | [ Chain.MalformedSpec ], Error _
                | [ Chain.EndsThroughBareGeneric ], Error _ -> host.IsSome |> shouldEqual true
                | ([ Chain.MalformedSpec ] | [ Chain.EndsThroughBareGeneric ]), Ok outcome ->
                    failwith $"%A{chain}: the host answered %A{host}, and PawPrint %A{outcome}"
                | _, Ok outcome -> outcome |> shouldEqual host
                | _, outcome -> failwith $"%A{chain}: the host answered %A{host}, and PawPrint %A{outcome}"

                List.iter cover chain

        let coverage =
            terminates (fun () ->
                CoverageSample.check (Config.QuickThrowOnFailure.WithMaxTest 400) (Arb.fromGen genClasses) property
            )

        for chain in
            [
                Chain.Ends
                Chain.OwnBase
                Chain.InCycle
                Chain.EntersCycle
                Chain.CycleAcrossAssemblies
                Chain.CycleThroughGeneric
                Chain.CycleThroughBareGeneric
                Chain.EndsThroughBareGeneric
                Chain.MalformedSpec
            ] do
            Assert.That (coverage.Count chain, Is.GreaterThanOrEqualTo 20, $"%A{chain}")

    /// `D` is outside the cycle of `K` and `K2`.
    let private entered : Class list =
        [
            topLevel "Left" "N" "K" (Some 1)
            topLevel "Left" "N" "K2" (Some 0)
            topLevel "Left" "N" "D" (Some 0)
        ]

    /// A type definition's token, which is read by loading its base chain.
    [<Test>]
    let ``A type definition token of a class with a circular base is refused`` () : unit =
        let left = (read (emitAll entered)).["Left"]

        let state =
            (TypeSystemState.Empty HostImage.nativeRuntime).WithLoadedAssembly(corelib).WithLoadedAssembly left

        let _, outcome =
            terminates (fun () ->
                TypeSystemState.lookupTypeDefn
                    loggerFactory
                    HostImage.runtimeDirs
                    bct
                    state
                    left
                    (MetadataTokens.TypeDefinitionHandle (rowOf entered 2))
            )

        let k = left.TypeDefs.[MetadataTokens.TypeDefinitionHandle (rowOf entered 0)]

        match outcome with
        | Error (TypeBindingFailure.Refused (TypeLoadRefusal.CircularBaseType definition)) ->
            definition |> shouldEqual k.Identity
        | other -> failwith $"expected a circular base, got %A{other}"

    [<Test>]
    let ``A forwarder arriving at a class with a circular base reports the cycle`` () : unit =
        let dumped = read (("Facade", emit "Facade" entered [ 2 ] false) :: emitAll entered)

        let facade = dumped.["Facade"]

        let exported =
            facade.TryGetTopLevelExportedType (Some "N") "D"
            |> Option.defaultWith (fun () -> failwith "test bug: the facade forwards no N.D")

        let _, outcome =
            terminates (fun () ->
                TypeResolution.tryResolveTypeFromExport
                    loggerFactory
                    HostImage.runtimeDirs
                    facade
                    exported
                    ImmutableArray.Empty
                    (LoadedAssemblies.ofAssemblies HostImage.nativeRuntime (corelib :: List.ofSeq dumped.Values))
            )

        let k =
            dumped.["Left"].TypeDefs.[MetadataTokens.TypeDefinitionHandle (rowOf entered 0)]

        match outcome with
        | ExportedTypeResolution.BaseTypeCircular definition -> definition |> shouldEqual k.Identity
        | other -> failwith $"expected a circular base, got %A{other}"

    /// The exception reaches the guest whether or not it asked `GetType` to throw, naming the class as
    /// CoreCLR does: with the classes enclosing it, reserved characters escaped, and a generic
    /// definition without its parameters. An enclosing class is loaded before the nested name is looked
    /// up in it, so a cycle through it is reported there, whether the nested class is part of the cycle
    /// (`Outer+Inner`), has a base chain that ends (`K+Leaf`), or does not exist.
    [<Test>]
    let ``Assembly.GetType of a class with a circular base throws in the guest`` () : unit =
        let name = "CircularBases"

        let classes =
            [
                topLevel name "N" "Fine" None
                topLevel name "N" "K" (Some 2)
                topLevel name "N" "K2" (Some 1)
                topLevel name "N" "D" (Some 1)
                { topLevel name "" "Inner" (Some 4) with
                    Enclosing = Some 0
                }
                { topLevel name "N" "G`1" (Some 5) with
                    Arity = 1
                }
                topLevel name "" "A+B" (Some 6)
                topLevel name "N" "Outer" (Some 8)
                { topLevel name "" "Inner" (Some 7) with
                    Enclosing = Some 7
                }
                { topLevel name "" "Leaf" None with
                    Enclosing = Some 1
                }
            ]

        let driver =
            """
using System;
using System.Reflection;

public static class Program
{
    static int Check(Assembly assembly, string name, string expected, bool throwOnError)
    {
        try
        {
            assembly.GetType(name, throwOnError);
            return 1;
        }
        catch (TypeLoadException e)
        {
            if (e.TypeName != expected) return 2;
            if (e.Message != "Could not load type '" + expected + "' from assembly '" + assembly.FullName + "'.") return 3;
            return 0;
        }
    }

    public static int Main()
    {
        Assembly assembly = typeof(N.Fine).Assembly;
        string[] names = { "N.K", "N.K2", "N.D", "N.Fine+Inner", "N.G`1", "A\\+B", "N.Outer", "N.Outer+Inner", "N.K+Leaf", "N.K+Missing" };
        string[] refused = { "N.K", "N.K2", "N.K", "N.Fine+Inner", "N.G`1", "A\\+B", "N.Outer", "N.Outer", "N.K", "N.K" };

        for (int i = 0; i < names.Length; i++)
        {
            int silent = Check(assembly, names[i], refused[i], false);
            if (silent != 0) return 10 * (i + 1) + silent;

            int throwing = Check(assembly, names[i], refused[i], true);
            if (throwing != 0) return 10 * (i + 1) + 5 + throwing;
        }

        return assembly.GetType("N.Fine", true) == typeof(N.Fine) ? 0 : 1;
    }
}
"""

        let onHost, onPawPrint =
            terminates (fun () -> FabricatedGuest.runOnBoth name (emit name classes [] false) "Driver" driver)

        onHost |> shouldEqual (RealRuntimeResult.NormalExit 0)
        onPawPrint |> shouldEqual (FabricatedOutcome.Exited 0)

    /// Naming a class whose enclosing types never end must stop too, rather than overflow the stack and
    /// end the process.
    [<Test>]
    let ``A class that encloses itself has no full name`` () : unit =
        let classes =
            [
                { topLevel "Left" "N" "K" (Some 0) with
                    Enclosing = Some 1
                }
                { topLevel "Left" "N" "K2" None with
                    Enclosing = Some 0
                }
            ]

        let left = (read (emitAll classes)).["Left"]

        let k = left.TypeDefs.[MetadataTokens.TypeDefinitionHandle (rowOf classes 0)]

        for render in [ TypeInfo.fullName ; TypeInfo.escapedFullName ] do
            let failure =
                Assert.Catch (fun () -> render (fun h -> left.TypeDefs.[h]) k |> ignore<string>)

            failure.Message
            |> shouldContainText "the types enclosing N.K in Left, Version=1.0.0.0"

    /// As ``A class that encloses itself has no full name``, for a cycle that is reached only through
    /// more enclosing types than the stack has room for.
    [<Test>]
    let ``A long chain of enclosing types leading to a cycle has no full name`` () : unit =
        let classes =
            [
                topLevel "Left" "N" "K" None
                { topLevel "Left" "N" "K2" None with
                    Enclosing = Some 0
                }
            ]

        let nested =
            (read (emitAll classes)).["Left"].TypeDefs.[MetadataTokens.TypeDefinitionHandle (rowOf classes 1)]

        let last = 1_000_000

        let row (handle : TypeDefinitionHandle) : TypeInfo<GenericParamFromMetadata, TypeDefn> =
            let row =
                MetadataTokens.GetRowNumber (TypeDefinitionHandle.op_Implicit handle : EntityHandle)

            { nested with
                TypeDefHandle = handle
                DeclaringType = MetadataTokens.TypeDefinitionHandle (min last (row + 1))
            }

        let failure =
            Assert.Catch (fun () ->
                TypeInfo.fullName row (row (MetadataTokens.TypeDefinitionHandle 1))
                |> ignore<string>
            )

        failure.Message |> shouldContainText "form a cycle"

    /// The image of an assembly `name` that declares no types but `<Module>`, and what `addRows` adds.
    let private emitRows (name : string) (addRows : MetadataBuilder -> unit) : byte[] =
        let md = MetadataBuilder ()

        md.AddModule (
            0,
            md.GetOrAddString $"%s{name}.dll",
            md.GetOrAddGuid (Guid.NewGuid ()),
            GuidHandle (),
            GuidHandle ()
        )
        |> ignore<ModuleDefinitionHandle>

        md.AddAssembly (
            md.GetOrAddString name,
            Version (1, 0, 0, 0),
            StringHandle (),
            BlobHandle (),
            enum<AssemblyFlags> 0,
            AssemblyHashAlgorithm.None
        )
        |> ignore<AssemblyDefinitionHandle>

        md.AddTypeDefinition (
            TypeAttributes.NotPublic,
            StringHandle (),
            md.GetOrAddString "<Module>",
            EntityHandle (),
            MetadataTokens.FieldDefinitionHandle 1,
            MetadataTokens.MethodDefinitionHandle 1
        )
        |> ignore<TypeDefinitionHandle>

        addRows md

        let image = BlobBuilder ()

        ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader (), MetadataRootBuilder md, BlobBuilder ()).Serialize image
        |> ignore<BlobContentId>

        image.ToArray ()

    /// `length` rows that lead to one another and never to a definition: each leads to the next, and
    /// the last back to the row `back`. The longest case has more rows than the stack has room for, had
    /// each a frame of its own.
    [<TestCase(1, 0)>]
    [<TestCase(2, 0)>]
    [<TestCase(3, 0)>]
    [<TestCase(3, 1)>]
    [<TestCase(100_000, 99_999)>]
    let ``A reference that never arrives at a definition is refused`` (length : int, back : int) : unit =
        let next (index : int) : int =
            if index = length - 1 then back else index + 1

        let resolve
            (images : (string * byte[]) list)
            (f : Map<string, DumpedAssembly> -> LoadedAssemblies -> TypeResolutionResult)
            : unit
            =
            let dumped = read images

            let assemblies =
                LoadedAssemblies.ofAssemblies HostImage.nativeRuntime (corelib :: List.ofSeq dumped.Values)

            match terminates (fun () -> f dumped assemblies) with
            | TypeResolutionResult.Unmodelled unmodelled ->
                unmodelled.Diagnostic |> shouldContainText "never arrives at a definition"
            | other -> failwith $"expected a refusal, got %A{other}"

        // Assemblies that each forward `N.T` to the next, which must be few.
        let forwarders =
            [
                for index in 0 .. (if length > 10 then 0 else length - 1) do
                    let name = $"F%d{index}"

                    name,
                    emitRows
                        name
                        (fun md ->
                            let target =
                                md.AddAssemblyReference (
                                    md.GetOrAddString (if length > 10 then "F0" else $"F%d{next index}"),
                                    Version (1, 0, 0, 0),
                                    StringHandle (),
                                    BlobHandle (),
                                    enum<AssemblyFlags> 0,
                                    BlobHandle ()
                                )

                            md.AddExportedType (
                                enum<TypeAttributes> 0x00200000, // tdForwarder
                                md.GetOrAddString "N",
                                md.GetOrAddString "T",
                                AssemblyReferenceHandle.op_Implicit target,
                                0
                            )
                            |> ignore<ExportedTypeHandle>
                        )
            ]

        resolve
            forwarders
            (fun dumped assemblies ->
                let first = dumped.["F0"]

                match first.TryGetTopLevelExportedType (Some "N") "T" with
                | None -> failwith "test bug: F0 forwards no N.T"
                | Some export ->
                    LoadedTypeResolution.resolveTypeFromExport first assemblies ImmutableArray.Empty export
            )

        // One assembly's rows, each nested in the next.
        let exported =
            emitRows
                "Exports"
                (fun md ->
                    for index in 0 .. length - 1 do
                        md.AddExportedType (
                            TypeAttributes.NestedPublic,
                            StringHandle (),
                            md.GetOrAddString $"E%d{index}",
                            ExportedTypeHandle.op_Implicit (MetadataTokens.ExportedTypeHandle (next index + 1)),
                            0
                        )
                        |> ignore<ExportedTypeHandle>
                )

        resolve
            [ "Exports", exported ]
            (fun dumped assemblies ->
                let exports = dumped.["Exports"]

                LoadedTypeResolution.resolveTypeFromExport
                    exports
                    assemblies
                    ImmutableArray.Empty
                    exports.ExportedTypes.[MetadataTokens.ExportedTypeHandle 1]
            )

        let references =
            emitRows
                "References"
                (fun md ->
                    for index in 0 .. length - 1 do
                        md.AddTypeReference (
                            TypeReferenceHandle.op_Implicit (MetadataTokens.TypeReferenceHandle (next index + 1)),
                            StringHandle (),
                            md.GetOrAddString $"R%d{index}"
                        )
                        |> ignore<TypeReferenceHandle>
                )

        resolve
            [ "References", references ]
            (fun dumped assemblies ->
                let references = dumped.["References"]

                LoadedTypeResolution.resolveTypeRef
                    assemblies
                    references
                    ImmutableArray.Empty
                    references.TypeRefs.[MetadataTokens.TypeReferenceHandle 1]
            )

    /// A base class that its assembly does not declare is what the guest is told about, by the name in
    /// the reference to it: for a nested one, without the class it is nested in. The assembly named is the
    /// one the reference gives, even if that forwards the enclosing class to another.
    [<Test>]
    let ``Assembly.GetType of a class with an absent base names the base`` () : unit =
        let name = "AbsentBases"
        let coreLib = typeof<obj>.Assembly.GetName().Name

        let classes =
            [
                topLevel name "N" "Fine" None
                topLevel coreLib "N" "Missing" None
                topLevel name "N" "D" (Some 1)
                topLevel name "N" "Outer" (Some 1)
                { topLevel name "" "Inner" None with
                    Enclosing = Some 3
                }
                topLevel coreLib "System" "String" None
                { topLevel coreLib "M" "Gone" None with
                    Enclosing = Some 5
                }
                topLevel name "N" "E" (Some 6)
                { topLevel coreLib "M" "Lost" None with
                    Enclosing = Some 1
                }
                topLevel name "N" "F" (Some 8)
                topLevel "System.Runtime" "System" "String" None
                { topLevel "System.Runtime" "M" "Gone" None with
                    Enclosing = Some 10
                }
                topLevel name "N" "H" (Some 11)
            ]

        let driver =
            """
using System;
using System.Reflection;

public static class Program
{
    static int Check(Assembly assembly, string name, string expected, string expectedIn, bool throwOnError)
    {
        try
        {
            assembly.GetType(name, throwOnError);
            return 1;
        }
        catch (TypeLoadException e)
        {
            if (e.TypeName != expected) return 2;
            if (e.Message != "Could not load type '" + expected + "' from assembly '" + expectedIn + "'.") return 3;
            return 0;
        }
    }

    public static int Main()
    {
        Assembly assembly = typeof(N.Fine).Assembly;
        string[] names = { "N.D", "N.Outer", "N.Outer+Inner", "N.Outer+Missing", "N.E", "N.F", "N.H" };
        string[] refused = { "N.Missing", "N.Missing", "N.Missing", "N.Missing", "M.Gone", "M.Lost", "M.Gone" };
        string coreLib = typeof(object).Assembly.FullName;
        string facade = Assembly.Load("System.Runtime").FullName;

        for (int i = 0; i < names.Length; i++)
        {
            string refusedIn = names[i] == "N.H" ? facade : coreLib;

            int silent = Check(assembly, names[i], refused[i], refusedIn, false);
            if (silent != 0) return 10 * (i + 1) + silent;

            int throwing = Check(assembly, names[i], refused[i], refusedIn, true);
            if (throwing != 0) return 10 * (i + 1) + 5 + throwing;
        }

        return 0;
    }
}
"""

        let onHost, onPawPrint =
            terminates (fun () -> FabricatedGuest.runOnBoth name (emit name classes [] false) "Driver" driver)

        onHost |> shouldEqual (RealRuntimeResult.NormalExit 0)
        onPawPrint |> shouldEqual (FabricatedOutcome.Exited 0)

    /// PawPrint finds CoreLib by following the base chain of the class declaring `Main`, before any
    /// guest code runs.
    [<Test>]
    let ``An entry point declared by a class with a circular base is refused`` () : unit =
        let name = "CircularEntry"

        let image =
            emit name [ topLevel name "" "Program" (Some 1) ; topLevel name "" "Other" (Some 0) ] [] true

        match RealRuntime.executeWithRealRuntime [||] image with
        | RealRuntimeResult.UnhandledException report ->
            report |> shouldContainText "TypeLoadException"
            report |> shouldContainText "'Program'"
        | other -> failwith $"the real runtime did not throw: %O{other}"

        let dotnetRuntimes =
            FrameworkUnderTest.assembliesFor
                (GuestFramework.PinnedPackOf KernelConfig.Default.UnixPlatform)
                GuestApplication.InMemory

        let failure =
            terminates (fun () ->
                use peImage = new MemoryStream (image)

                Assert.Catch (fun () ->
                    BoundedRun.run loggerFactory name (Some name) peImage (HostConfig.Default dotnetRuntimes)
                    |> ignore<RunEnd>
                )
            )

        failure.Message
        |> shouldContainText
            $"the type definition 0x02000002 of %s{name}, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null with TypeLoadException: its base type chain is circular"
