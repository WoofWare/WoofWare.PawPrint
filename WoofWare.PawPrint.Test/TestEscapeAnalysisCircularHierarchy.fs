namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.Reflection
open System.Reflection.Metadata
open System.Reflection.Metadata.Ecma335
open System.Reflection.PortableExecutable
open System.Runtime.ExceptionServices
open System.Runtime.Loader
open System.Threading
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PawPrint.Analysis

/// The escape analysis on calls dispatched over a type hierarchy with a cycle in it, which C# refuses
/// to compile and CoreCLR refuses to load: the call never happens, because compiling its caller
/// raises a `TypeLoadException`. The analysis must answer, and must not claim to know which method
/// such a call runs. If it follows the cycle for ever, it overflows the stack, and the failure is a
/// crash of the test host whose report names the function recursing.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestEscapeAnalysisCircularHierarchy =

    /// `f`'s answer, failing instead if there is none after several minutes.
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
            failwith "still running after the time allowed: a type hierarchy is being followed without end"

        match result with
        | None -> failwith "BUG: the thread ended with no result"
        | Some (Ok result) -> result
        | Some (Error e) ->
            e.Throw ()
            failwith "unreachable"

    /// A type of the hand-made assembly, whose method `M` returns at once. Types are named by their
    /// index in the assembly's list of them.
    [<RequireQualifiedAccess>]
    type private Declared =
        /// An interface extending `extends`, with a default body for `M`.
        | Interface of extends : int list
        /// A class extending the class `baseClass`, or `Object`, and implementing `implements`.
        | Class of baseClass : int option * implements : int list

    /// A static method `Case<n>` of the class `Cases`: `newobj` of `Receiver`, then `callvirt` of the
    /// method `M` that `Called` declares.
    type private Case =
        {
            Receiver : int
            Called : int
        }

    /// Whether the interfaces of an assembly each have a type parameter, which every mention of one
    /// instantiates at `int`.
    [<RequireQualifiedAccess>]
    type private Interfaces =
        | Plain
        | Generic

    let private emit (interfaces : Interfaces) (types : Declared list) (cases : Case list) : byte[] =
        let md = MetadataBuilder ()
        let bodies = BlobBuilder ()
        let text (s : string) : StringHandle = md.GetOrAddString s

        md.AddModule (0, text "Circular.dll", md.GetOrAddGuid (Guid.NewGuid ()), GuidHandle (), GuidHandle ())
        |> ignore<ModuleDefinitionHandle>

        md.AddAssembly (
            text "Circular",
            Version (1, 0, 0, 0),
            StringHandle (),
            BlobHandle (),
            enum<AssemblyFlags> 0,
            AssemblyHashAlgorithm.None
        )
        |> ignore<AssemblyDefinitionHandle>

        let objectRef : EntityHandle =
            let coreLib = typeof<obj>.Assembly.GetName ()

            let coreLibRef =
                md.AddAssemblyReference (
                    text coreLib.Name,
                    coreLib.Version,
                    StringHandle (),
                    md.GetOrAddBlob (coreLib.GetPublicKeyToken ()),
                    enum<AssemblyFlags> 0,
                    BlobHandle ()
                )

            md.AddTypeReference (AssemblyReferenceHandle.op_Implicit coreLibRef, text "System", text "Object")
            |> TypeReferenceHandle.op_Implicit

        // Row 1 is `<Module>`. Each type declares two methods, `M` and then a constructor, except
        // that an interface declares only `M`.
        let typeRow (index : int) : TypeDefinitionHandle =
            MetadataTokens.TypeDefinitionHandle (index + 2)

        let typeArray = Array.ofList types

        let methodsOf (declared : Declared) : int =
            match declared with
            | Declared.Interface _ -> 1
            | Declared.Class _ -> 2

        let firstMethod : int[] =
            types
            |> List.scan (fun row declared -> row + methodsOf declared) 1
            |> Array.ofList

        let instanceSignature = md.GetOrAddBlob [| 0x20uy ; 0x00uy ; 0x01uy |] // HASTHIS, void ()
        let staticSignature = md.GetOrAddBlob [| 0x00uy ; 0x00uy ; 0x01uy |] // void ()

        /// The instantiation at `int` of each generic interface.
        let instantiations : Map<int, EntityHandle> =
            match interfaces with
            | Interfaces.Plain -> Map.empty
            | Interfaces.Generic ->
                List.indexed types
                |> List.choose (fun (index, declared) ->
                    match declared with
                    | Declared.Class _ -> None
                    | Declared.Interface _ ->
                        let blob = BlobBuilder ()
                        blob.WriteBytes [| 0x15uy ; 0x12uy |] // GENERICINST CLASS

                        blob.WriteCompressedInteger (
                            CodedIndex.TypeDefOrRef (TypeDefinitionHandle.op_Implicit (typeRow index))
                        )

                        blob.WriteBytes [| 0x01uy ; 0x08uy |] // one argument, I4

                        let spec : EntityHandle =
                            md.AddTypeSpecification (md.GetOrAddBlob blob)
                            |> TypeSpecificationHandle.op_Implicit

                        Some (index, spec)
                )
                |> Map.ofList

        let interfaceToken (index : int) : EntityHandle =
            match instantiations.TryFind index with
            | Some instantiation -> instantiation
            | None -> TypeDefinitionHandle.op_Implicit (typeRow index)

        let methodToken (index : int) : EntityHandle =
            match instantiations.TryFind index with
            | Some instantiation ->
                md.AddMemberReference (instantiation, text "M", instanceSignature)
                |> MemberReferenceHandle.op_Implicit
            | None ->
                MetadataTokens.MethodDefinitionHandle firstMethod.[index]
                |> MethodDefinitionHandle.op_Implicit

        let constructorRow (index : int) : EntityHandle =
            match typeArray.[index] with
            | Declared.Interface _ -> failwith $"type %d{index} is an interface, which has no constructor"
            | Declared.Class _ ->
                MetadataTokens.MethodDefinitionHandle (firstMethod.[index] + 1)
                |> MethodDefinitionHandle.op_Implicit

        let addType (attributes : TypeAttributes) (name : string) (baseType : EntityHandle) (firstMethod : int) =
            md.AddTypeDefinition (
                attributes,
                StringHandle (),
                text name,
                baseType,
                MetadataTokens.FieldDefinitionHandle 1,
                MetadataTokens.MethodDefinitionHandle firstMethod
            )
            |> ignore<TypeDefinitionHandle>

        let methodBodies = MethodBodyStreamEncoder bodies

        let addMethod (attributes : MethodAttributes) (name : string) (signature : BlobHandle) (il : byte[]) =
            let encoder = InstructionEncoder (BlobBuilder ())
            encoder.CodeBuilder.WriteBytes il

            md.AddMethodDefinition (
                attributes,
                MethodImplAttributes.IL,
                text name,
                signature,
                methodBodies.AddMethodBody encoder,
                MetadataTokens.ParameterHandle 1
            )
            |> ignore<MethodDefinitionHandle>

        let ret : byte[] = [| 0x2Auy |]

        addType TypeAttributes.NotPublic "<Module>" (EntityHandle ()) 1

        for index, declared in List.indexed types do
            let implemented =
                match declared with
                | Declared.Interface extends ->
                    addType
                        (TypeAttributes.Public ||| TypeAttributes.Interface ||| TypeAttributes.Abstract)
                        $"T%d{index}"
                        (EntityHandle ())
                        firstMethod.[index]

                    extends
                | Declared.Class (baseClass, implements) ->
                    let baseType =
                        match baseClass with
                        | None -> objectRef
                        | Some baseClass -> TypeDefinitionHandle.op_Implicit (typeRow baseClass)

                    addType TypeAttributes.Public $"T%d{index}" baseType firstMethod.[index]
                    implements

            for implemented in List.sort implemented do
                md.AddInterfaceImplementation (typeRow index, interfaceToken implemented)
                |> ignore<InterfaceImplementationHandle>

            if instantiations.ContainsKey index then
                md.AddGenericParameter (
                    (TypeDefinitionHandle.op_Implicit (typeRow index) : EntityHandle),
                    GenericParameterAttributes.None,
                    text "T",
                    0
                )
                |> ignore<GenericParameterHandle>

            addMethod
                (MethodAttributes.Public
                 ||| MethodAttributes.Virtual
                 ||| MethodAttributes.HideBySig
                 ||| MethodAttributes.NewSlot)
                "M"
                instanceSignature
                ret

            match declared with
            | Declared.Interface _ -> ()
            | Declared.Class _ ->
                addMethod
                    (MethodAttributes.Public
                     ||| MethodAttributes.HideBySig
                     ||| MethodAttributes.SpecialName
                     ||| MethodAttributes.RTSpecialName)
                    ".ctor"
                    instanceSignature
                    ret

        addType TypeAttributes.Public "Cases" objectRef firstMethod.[typeArray.Length]

        for index, case in List.indexed cases do
            let token (handle : EntityHandle) : byte[] =
                BitConverter.GetBytes (MetadataTokens.GetToken handle)

            addMethod
                (MethodAttributes.Public ||| MethodAttributes.Static)
                $"Case%d{index}"
                staticSignature
                (Array.concat
                    [
                        [| 0x73uy |] // newobj
                        token (constructorRow case.Receiver)
                        [| 0x6Fuy |] // callvirt
                        token (methodToken case.Called)
                        ret
                    ])

        let image = BlobBuilder ()

        ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader (), MetadataRootBuilder md, bodies).Serialize image
        |> ignore<BlobContentId>

        image.ToArray ()

    /// For each case, whether the host refuses to load a type it names. A case that raises anything
    /// but a `TypeLoadException` fails the test.
    let private hostRefuses (image : byte[]) (cases : Case list) : bool list =
        let context = AssemblyLoadContext ("CircularHierarchy", isCollectible = true)

        try
            let declaring = context.LoadFromStream(new MemoryStream (image)).GetType "Cases"

            cases
            |> List.mapi (fun index _ ->
                try
                    declaring.GetMethod($"Case%d{index}").Invoke ((null : obj), Array.empty<obj>)
                    |> ignore<obj>

                    false
                with :? TargetInvocationException as e when (e.InnerException :? TypeLoadException) ->
                    true
            )
        finally
            context.Unload ()

    let private analysisOf (image : byte[]) : DumpedAssembly * EscapeAnalysisState =
        let _, loggerFactory = LoggerFactory.makeTest ()

        let fixture =
            Assembly.read loggerFactory (Some "Circular.dll") (new MemoryStream (image))

        let corelib = Assembly.readFile loggerFactory HostImage.coreLibPath
        let baseClassTypes = BaseClassTypes.ofCorelib corelib

        let loaded =
            LoadedAssemblies.ofAssemblies (NativeRuntimeMachine.ofCoreLib corelib) [ corelib ; fixture ]

        let target =
            match Runtime.InteropServices.RuntimeInformation.ProcessArchitecture with
            | Runtime.InteropServices.Architecture.Arm64 -> JitTarget.Arm64
            | Runtime.InteropServices.Architecture.X64 -> JitTarget.X64
            | other -> failwith $"No JIT table describes the host's architecture, %O{other}"

        fixture,
        EscapeAnalysis.create
            loggerFactory
            TpaFixtures.empty
            target
            HardwareIntrinsicsProfile.ScalarOnly
            Assumption.all
            {
                ConcreteTypes = Corelib.concretizeAll loaded baseClassTypes AllConcreteTypes.Empty
                LoadedAssemblies = loaded
                BaseTypes = baseClassTypes
            }

    /// For each case, whether the analysis leaves what its call runs undecided, asked in order of one
    /// analysis, so that each answer may rest on what the earlier ones worked out.
    let private undecided (image : byte[]) (cases : Case list) : bool list =
        let fixture, analysis = analysisOf image

        let keys =
            fixture.Methods
            |> Seq.map (fun (KeyValue (handle, method)) -> method.Name, MethodKey.make fixture handle)
            |> Seq.filter (fun (name, _) -> name.StartsWith ("Case", StringComparison.Ordinal))
            |> Map.ofSeq

        ((analysis, []), List.indexed cases)
        ||> List.fold (fun (analysis, answers) (index, _) ->
            let analysis, sources =
                EscapeAnalysis.unknownSources analysis keys.[$"Case%d{index}"]

            let isUndecidedCall (site : OpaqueSite) : bool = site.Reason = Opacity.VirtualCall

            if not (Set.forall isUndecidedCall sources) then
                failwith $"case %d{index} is unknown for some other reason: %A{sources}"

            analysis, not sources.IsEmpty :: answers
        )
        |> snd
        |> List.rev

    /// Whether following `edges` from `start` can go on for ever.
    let private reachesCycle (edges : int -> int list) (start : int) : bool =
        let rec go (path : Set<int>) (at : int) : bool =
            path.Contains at || List.exists (go (path.Add at)) (edges at)

        go Set.empty start

    /// The host refuses the calls whose hierarchy has a cycle, and the analysis leaves those, and no
    /// others, undecided.
    let private check (interfaces : Interfaces) (types : Declared list) (cases : Case list) : unit =
        let types = Array.ofList types

        let edges (index : int) : int list =
            match types.[index] with
            | Declared.Interface extends -> extends
            | Declared.Class (baseClass, implements) -> Option.toList baseClass @ implements

        let circular =
            cases
            |> List.map (fun case -> reachesCycle edges case.Receiver || reachesCycle edges case.Called)

        circular |> shouldContain true
        circular |> shouldContain false

        let image = emit interfaces (List.ofArray types) cases
        hostRefuses image cases |> shouldEqual circular
        terminates (fun () -> undecided image cases) |> shouldEqual circular

    /// Every hierarchy of three interfaces, each extending any of the three, itself included. Every
    /// labelling of a hierarchy is among them, so asking about the interfaces of each in one order
    /// asks about those of every hierarchy in every order. A receiver of a class implementing an
    /// interface, and one implementing nothing, on which only a circular interface is called.
    let private interfaceHierarchies () : Declared list * Case list =
        let unrelated = 0

        let extensions =
            [
                for mask in 0..7 -> [ 0..2 ] |> List.filter (fun bit -> mask &&& (1 <<< bit) <> 0)
            ]

        let hierarchies =
            [
                for a in extensions do
                    for b in extensions do
                        for c in extensions -> [ a ; b ; c ]
            ]

        let types =
            Declared.Class (None, [])
            :: (hierarchies
                |> List.indexed
                |> List.collect (fun (number, hierarchy) ->
                    let first = 1 + 6 * number

                    [
                        for extends in hierarchy -> Declared.Interface (extends |> List.map (fun e -> first + e))
                        for index in 0..2 -> Declared.Class (None, [ first + index ])
                    ]
                ))

        let cases =
            hierarchies
            |> List.indexed
            |> List.collect (fun (number, hierarchy) ->
                let first = 1 + 6 * number

                [
                    for index in 0..2 do
                        if reachesCycle (fun at -> hierarchy.[at]) index then
                            yield
                                {
                                    Receiver = unrelated
                                    Called = first + index
                                }

                        yield
                            {
                                Receiver = first + 3 + index
                                Called = first + index
                            }
                ]
            )

        types, cases

    [<Test>]
    let ``a call on a circular interface hierarchy is left undecided`` () : unit =
        let types, cases = interfaceHierarchies ()
        check Interfaces.Plain types cases

    /// CoreCLR loads a generic interface's definition before any instantiation of it, so it refuses a
    /// cycle of definitions whatever instantiations the cycle goes through.
    [<Test>]
    let ``a call on a circular hierarchy of generic interfaces is left undecided`` () : unit =
        let types, cases = interfaceHierarchies ()
        check Interfaces.Generic types cases

    /// Every hierarchy of three classes, each extending `Object` or any of the three, itself
    /// included. A method of a circular class is called on a receiver of an unrelated class, and
    /// that of any other class on a receiver of the class itself.
    [<Test>]
    let ``a call of a method of a class with a circular base type chain is left undecided`` () : unit =
        let unrelated = 0
        let bases = [ None ; Some 0 ; Some 1 ; Some 2 ]

        let hierarchies =
            [
                for a in bases do
                    for b in bases do
                        for c in bases -> [ a ; b ; c ]
            ]

        let types =
            Declared.Class (None, [])
            :: (hierarchies
                |> List.indexed
                |> List.collect (fun (number, hierarchy) ->
                    hierarchy
                    |> List.map (fun baseClass ->
                        Declared.Class (baseClass |> Option.map (fun b -> 1 + 3 * number + b), [])
                    )
                ))

        let cases =
            hierarchies
            |> List.indexed
            |> List.collect (fun (number, hierarchy) ->
                [ 0..2 ]
                |> List.map (fun index ->
                    let called = 1 + 3 * number + index

                    {
                        Receiver =
                            if reachesCycle (fun at -> Option.toList hierarchy.[at]) index then
                                unrelated
                            else
                                called
                        Called = called
                    }
                )
            )

        check Interfaces.Plain types cases
