namespace WoofWare.PawPrint.Test

open System
open System.Collections.Concurrent
open System.IO
open System.Reflection
open System.Reflection.Emit
open System.Reflection.Metadata
open System.Reflection.Metadata.Ecma335
open System.Reflection.PortableExecutable
open System.Runtime.InteropServices
open System.Text.RegularExpressions
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// `NativeIdentity` names the native code CoreCLR binds a method with no IL body to. These tests
/// hold it to every native of the runtime under test's pinned packs, to the C++ that binds FCalls
/// and QCalls, and to fabricated images for the cases no real CoreLib has.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestNativeIdentity =

    /// One native method of an image, and what `NativeIdentity.ofMethod` names it.
    type private Classified =
        {
            Assembly : string
            /// The declaring type's namespace and name joined with a dot.
            DeclaringType : string
            Method : string
            IsStatic : bool
            Identity : Result<NativeIdentity, UnnamedNative>
        }

    let private classifyAll (assembly : DumpedAssembly) : Classified list =
        [
            for KeyValue (handle, method) in assembly.Methods do
                match method.Body with
                | MethodBody.InternalCall
                | MethodBody.PInvoke ->
                    let declaringType = assembly.TypeDefs.[method.RequiredDeclaringType.Definition.Get]

                    yield
                        {
                            Assembly = assembly.ThisAssemblyDefinition.Name.Name
                            DeclaringType = declaringType.Namespace + "." + declaringType.Name
                            Method = method.Name
                            IsStatic = method.IsStatic
                            Identity = NativeIdentity.ofMethod assembly handle
                        }
                | MethodBody.Il _
                | MethodBody.AsyncIl _
                | MethodBody.Abstract
                | MethodBody.MissingIl
                | MethodBody.RuntimeProvided _ -> ()
        ]

    let flavours : TestCaseData list =
        [
            TestCaseData(SimulatedUnixFlavour.Linux).SetArgDisplayNames "linux-x64 pack"
            TestCaseData(SimulatedUnixFlavour.Darwin).SetArgDisplayNames "osx-arm64 pack"
        ]

    let private packCache =
        ConcurrentDictionary<SimulatedUnixFlavour, Lazy<Classified list>> ()

    /// Every native of every assembly of the runtime under test's pack of `flavour`. Each image is
    /// read past the process-lifetime parse cache and disposed once classified, so that the whole
    /// pack is never held at once.
    let private nativesOf (flavour : SimulatedUnixFlavour) : Classified list =
        let directory = FrameworkUnderTest.requireFrameworkPackDirectory flavour

        let read () =
            let _, loggerFactory = LoggerFactory.makeTest ()

            [
                for path in Directory.GetFiles (directory, "*.dll") |> Array.sort do
                    use stream = File.OpenRead path
                    use assembly = Assembly.read loggerFactory (Some path) stream
                    yield! classifyAll assembly
            ]

        packCache.GetOrAdd(flavour, (fun _ -> lazy (read ()))).Value

    /// The runtime under test's pinned `src/coreclr/vm/<file>`.
    let private vmSource (file : string) : string =
        File.ReadAllText (Path.Combine (FrameworkUnderTest.requireRuntimeSource (), "src", "coreclr", "vm", file))

    [<TestCaseSource(nameof flavours)>]
    let ``every native of the pack has an identity, and only CoreLib's are FCalls or QCalls``
        (flavour : SimulatedUnixFlavour)
        : unit
        =
        let natives = nativesOf flavour

        natives
        |> List.filter (fun n -> Result.isError n.Identity)
        |> List.map (fun n -> $"%s{n.Assembly}: %s{n.DeclaringType}::%s{n.Method} is %A{n.Identity}")
        |> shouldEqual []

        for n in natives do
            let isStringConstructor =
                n.Assembly = "System.Private.CoreLib"
                && n.DeclaringType = "System.String"
                && n.Method = ".ctor"

            match n.Identity with
            | Ok (NativeIdentity.CoreLib (TabulatedNative.FCall (declaringType, method))) ->
                n.Assembly |> shouldEqual "System.Private.CoreLib"

                (declaringType, method, n.IsStatic)
                |> shouldEqual (n.DeclaringType, n.Method, true)

                isStringConstructor |> shouldEqual false
            | Ok (NativeIdentity.CoreLib (TabulatedNative.InstanceFCall (declaringType, method))) ->
                n.Assembly |> shouldEqual "System.Private.CoreLib"

                (declaringType, method, n.IsStatic)
                |> shouldEqual (n.DeclaringType, n.Method, false)

                isStringConstructor |> shouldEqual false
            | Ok (NativeIdentity.CoreLib (TabulatedNative.QCall _)) ->
                n.Assembly |> shouldEqual "System.Private.CoreLib"
            | Ok NativeIdentity.StringConstructor -> isStringConstructor |> shouldEqual true
            | Ok (NativeIdentity.PInvoke _) -> isStringConstructor |> shouldEqual false
            | Error _ -> failwith "unreachable: refusals are asserted absent above"

        let count (predicate : NativeIdentity -> bool) : int =
            natives
            |> List.filter (fun n ->
                match n.Identity with
                | Ok identity -> predicate identity
                | Error _ -> false
            )
            |> List.length

        count (
            function
            | NativeIdentity.CoreLib (TabulatedNative.FCall _) -> true
            | _ -> false
        )
        |> shouldBeGreaterThan 100

        count (
            function
            | NativeIdentity.CoreLib (TabulatedNative.InstanceFCall _) -> true
            | _ -> false
        )
        |> shouldBeGreaterThan 0

        count (
            function
            | NativeIdentity.CoreLib (TabulatedNative.QCall _) -> true
            | _ -> false
        )
        |> shouldBeGreaterThan 200

        count (
            function
            | NativeIdentity.StringConstructor -> true
            | _ -> false
        )
        |> shouldBeGreaterThan 5

        count (
            function
            | NativeIdentity.PInvoke _ -> true
            | _ -> false
        )
        |> shouldBeGreaterThan 500

    [<TestCaseSource(nameof flavours)>]
    let ``every FCall names a method that vm/ecalllist.h binds by name in its class``
        (flavour : SimulatedUnixFlavour)
        : unit
        =
        let ecalls = vmSource "ecalllist.h"

        let blocks : Map<string, string> =
            Regex.Matches (ecalls, @"FCFuncStart\((\w+)\)(.*?)FCFuncEnd\(\)", RegexOptions.Singleline)
            |> Seq.map (fun m -> m.Groups.[1].Value, m.Groups.[2].Value)
            |> Map.ofSeq

        let classes : Map<string, string> =
            Regex.Matches (ecalls, @"FCClassElement\(""([^""]+)"",\s*""([^""]*)"",\s*(\w+)\)")
            |> Seq.map (fun m -> m.Groups.[2].Value + "." + m.Groups.[1].Value, m.Groups.[3].Value)
            |> Map.ofSeq

        let blockOf (declaringType : string) : string =
            match Map.tryFind declaringType classes with
            | None -> failwith $"vm/ecalllist.h has no FCClassElement for %s{declaringType}"
            | Some block ->
                match Map.tryFind block blocks with
                | None -> failwith $"vm/ecalllist.h names %s{block} for %s{declaringType} but defines no such block"
                | Some body -> body

        // An entry that binds by name alone; an entry carrying a signature is `...Sig`.
        let boundByName (declaringType : string) : Set<string> =
            Regex.Matches (blockOf declaringType, @"\bFC(?:FuncElement|Dynamic)\(""([^""]+)""")
            |> Seq.map (fun m -> m.Groups.[1].Value)
            |> Set.ofSeq

        let mutable fcalls = 0
        let mutable stringConstructors = 0

        for n in nativesOf flavour do
            match n.Identity with
            | Ok (NativeIdentity.CoreLib (TabulatedNative.FCall (declaringType, method)))
            | Ok (NativeIdentity.CoreLib (TabulatedNative.InstanceFCall (declaringType, method))) ->
                fcalls <- fcalls + 1

                if not (boundByName declaringType |> Set.contains method) then
                    failwith $"vm/ecalllist.h's table for %s{declaringType} binds no %s{method} by name"
            | Ok NativeIdentity.StringConstructor -> stringConstructors <- stringConstructors + 1
            | Ok (NativeIdentity.CoreLib (TabulatedNative.QCall _))
            | Ok (NativeIdentity.PInvoke _)
            | Error _ -> ()

        fcalls |> shouldBeGreaterThan 100
        stringConstructors |> shouldBeGreaterThan 5

        (Regex.Matches (blockOf "System.String", @"\bFCDynamicSig\(COR_CTOR_METHOD_NAME\b")).Count
        |> shouldBeGreaterThan 5

    /// The QCalls each runtime's CoreLib declares that `vm/qcallentrypoints.cpp` does not list, so that
    /// CoreCLR binds them to nothing. .NET 10's are implemented only by NativeAOT
    /// (`nativeaot/Runtime/runtimeeventinternal.cpp`).
    let private unlistedQCalls (runtime : EmulatedRuntime) : Set<string> =
        match runtime with
        | EmulatedRuntime.Net10 ->
            Set.ofList
                [
                    "NativeRuntimeEventSource_LogWaitHandleWaitStart"
                    "NativeRuntimeEventSource_LogWaitHandleWaitStop"
                ]
        | EmulatedRuntime.Net11 -> Set.empty

    [<TestCaseSource(nameof flavours)>]
    let ``every QCall names an entry point vm/qcallentrypoints.cpp lists, but for the known unlisted ones``
        (flavour : SimulatedUnixFlavour)
        : unit
        =
        let entryPoints = vmSource "qcallentrypoints.cpp"

        let qcalls =
            nativesOf flavour
            |> List.choose (fun n ->
                match n.Identity with
                | Ok (NativeIdentity.CoreLib (TabulatedNative.QCall entryPoint)) -> Some entryPoint
                | _ -> None
            )
            |> Set.ofList

        qcalls.Count |> shouldBeGreaterThan 200

        qcalls
        |> Set.filter (fun entryPoint -> not (entryPoints.Contains $"DllImportEntry(%s{entryPoint})"))
        |> shouldEqual (unlistedQCalls (FrameworkUnderTest.runtime ()))

    let private hostCoreLibVersion : Version = typeof<obj>.Assembly.GetName().Version

    let private staticMethod : MethodAttributes =
        MethodAttributes.Public ||| MethodAttributes.Static

    let private save (builder : PersistedAssemblyBuilder) : DumpedAssembly =
        use image = new MemoryStream ()
        builder.Save image
        image.Position <- 0L
        let _, loggerFactory = LoggerFactory.makeTest ()
        Assembly.read loggerFactory None image

    let private defineInternalCall (ty : TypeBuilder) (name : string) (attributes : MethodAttributes) : MethodBuilder =
        let m = ty.DefineMethod (name, attributes, typeof<Void>, [||])
        m.SetImplementationFlags MethodImplAttributes.InternalCall
        m

    let private definePInvokeTaking
        (ty : TypeBuilder)
        (name : string)
        (library : string)
        (entryPoint : string)
        (parameters : Type[])
        : MethodBuilder
        =
        ty.DefinePInvokeMethod (
            name,
            library,
            entryPoint,
            staticMethod ||| MethodAttributes.PinvokeImpl,
            CallingConventions.Standard,
            typeof<Void>,
            parameters,
            CallingConvention.Cdecl,
            CharSet.Ansi
        )

    let private definePInvoke
        (ty : TypeBuilder)
        (name : string)
        (library : string)
        (entryPoint : string)
        : MethodBuilder
        =
        definePInvokeTaking ty name library entryPoint [||]

    /// A P/Invoke flagged `InternalCall` too, which CoreCLR binds as a P/Invoke since it has an import
    /// (`MethodTableBuilder`, `vm/methodtablebuilder.cpp`, through `PInvoke::HasNAT_LAttribute`).
    let private definePInvokeAlsoInternalCall
        (ty : TypeBuilder)
        (name : string)
        (library : string)
        (entryPoint : string)
        (parameters : Type[])
        : unit
        =
        let m = definePInvokeTaking ty name library entryPoint parameters
        m.SetImplementationFlags (m.GetMethodImplementationFlags () ||| MethodImplAttributes.InternalCall)

    /// An image named `assemblyName` declaring one native of each shape a CoreLib's natives can
    /// take, and of each that no supported CoreLib declares.
    let private fabricate (assemblyName : string) : DumpedAssembly =
        let builder =
            PersistedAssemblyBuilder (AssemblyName (assemblyName, Version = hostCoreLibVersion), typeof<obj>.Assembly)

        let modul = builder.DefineDynamicModule assemblyName

        let natives =
            modul.DefineType ("System.Natives", TypeAttributes.Public ||| TypeAttributes.Class)

        defineInternalCall natives "Static" staticMethod |> ignore<MethodBuilder>

        defineInternalCall natives "Instance" MethodAttributes.Public
        |> ignore<MethodBuilder>

        defineInternalCall natives "Shared" staticMethod |> ignore<MethodBuilder>

        natives.DefineMethod("Shared", MethodAttributes.Public, typeof<Void>, [| typeof<int> |]).SetImplementationFlags
            MethodImplAttributes.InternalCall

        let generic = defineInternalCall natives "Generic" staticMethod

        generic.DefineGenericParameters [| "T" |]
        |> ignore<GenericTypeParameterBuilder[]>

        definePInvoke natives "ToQCall" "QCall" "Some_QCall" |> ignore<MethodBuilder>

        definePInvoke natives "ToLibrary" "libSomething" "some_function"
        |> ignore<MethodBuilder>

        definePInvokeAlsoInternalCall natives "BothToQCall" "QCall" "Both_QCall" [||]
        definePInvokeAlsoInternalCall natives "BothToLibrary" "libSomething" "both_function" [||]
        // A QCall the contract table describes, which must not lend this method its contract.
        definePInvokeAlsoInternalCall natives "BothToTabulated" "QCall" "TypeHandle_GetCorElementType" [||]
        // Shares the name of the FCall `Static`, which it must not make ambiguous: CoreCLR binds it as
        // a P/Invoke.
        definePInvokeAlsoInternalCall natives "Static" "libSomething" "static_function" [| typeof<int> |]

        (definePInvoke natives "GenericImport" "libSomething" "generic_function").DefineGenericParameters [| "T" |]
        |> ignore<GenericTypeParameterBuilder[]>

        let nested =
            natives.DefineNestedType ("Nested", TypeAttributes.NestedPublic ||| TypeAttributes.Class)

        defineInternalCall nested "InNested" staticMethod |> ignore<MethodBuilder>

        let genericType =
            modul.DefineType ("System.GenericNatives`1", TypeAttributes.Public ||| TypeAttributes.Class)

        genericType.DefineGenericParameters [| "T" |]
        |> ignore<GenericTypeParameterBuilder[]>

        defineInternalCall genericType "InGeneric" staticMethod |> ignore<MethodBuilder>

        definePInvoke genericType "ImportInGeneric" "libSomething" "in_generic_function"
        |> ignore<MethodBuilder>

        let delegateType =
            modul.DefineType (
                "System.SomeDelegate",
                TypeAttributes.Public ||| TypeAttributes.Sealed ||| TypeAttributes.Class,
                typeof<MulticastDelegate>
            )

        delegateType
            .DefineConstructor(
                MethodAttributes.Public
                ||| MethodAttributes.HideBySig
                ||| MethodAttributes.RTSpecialName
                ||| MethodAttributes.SpecialName,
                CallingConventions.Standard,
                [| typeof<obj> ; typeof<nativeint> |]
            )
            .SetImplementationFlags
            MethodImplAttributes.Runtime

        defineInternalCall delegateType "OnDelegate" staticMethod
        |> ignore<MethodBuilder>

        let comImportType =
            modul.DefineType (
                "System.SomeComImport",
                TypeAttributes.Public ||| TypeAttributes.Class ||| TypeAttributes.Import
            )

        defineInternalCall comImportType "OnComImport" staticMethod
        |> ignore<MethodBuilder>

        let stringType =
            modul.DefineType ("System.String", TypeAttributes.Public ||| TypeAttributes.Class)

        for parameters in [ [| typeof<char[]> |] ; [| typeof<char> ; typeof<int> |] ] do
            stringType
                .DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, parameters)
                .SetImplementationFlags
                MethodImplAttributes.InternalCall

        for ty in [ natives ; nested ; genericType ; delegateType ; comImportType ; stringType ] do
            ty.CreateType () |> ignore<Type>

        save builder

    /// Sorted by method, then by identity, so that methods of one name compare in any order.
    let private sorted
        (identities : (string * Result<NativeIdentity, UnnamedNative>) list)
        : (string * Result<NativeIdentity, UnnamedNative>) list
        =
        identities |> List.sortBy (fun (method, identity) -> method, $"%A{identity}")

    let private identities (assembly : DumpedAssembly) : (string * Result<NativeIdentity, UnnamedNative>) list =
        classifyAll assembly
        |> List.map (fun n -> $"%s{n.DeclaringType}::%s{n.Method}", n.Identity)
        |> sorted

    [<Test>]
    let ``a fabricated CoreLib's natives are named as CoreCLR binds them, or refused`` () : unit =
        identities (fabricate "System.Private.CoreLib")
        |> shouldEqual (
            sorted
                [
                    "System.Natives::Static",
                    Ok (NativeIdentity.CoreLib (TabulatedNative.FCall ("System.Natives", "Static")))
                    "System.Natives::Instance",
                    Ok (NativeIdentity.CoreLib (TabulatedNative.InstanceFCall ("System.Natives", "Instance")))
                    "System.Natives::Shared", Error UnnamedNative.InternalCallNameShared
                    "System.Natives::Shared", Error UnnamedNative.InternalCallNameShared
                    "System.Natives::Generic", Error UnnamedNative.GenericInternalCall
                    "System.Natives::ToQCall", Ok (NativeIdentity.CoreLib (TabulatedNative.QCall "Some_QCall"))
                    "System.Natives::ToLibrary", Ok (NativeIdentity.PInvoke ("libSomething", "some_function"))
                    "System.Natives::BothToQCall", Ok (NativeIdentity.CoreLib (TabulatedNative.QCall "Both_QCall"))
                    "System.Natives::BothToLibrary", Ok (NativeIdentity.PInvoke ("libSomething", "both_function"))
                    "System.Natives::BothToTabulated",
                    Ok (NativeIdentity.CoreLib (TabulatedNative.QCall "TypeHandle_GetCorElementType"))
                    "System.Natives::Static", Ok (NativeIdentity.PInvoke ("libSomething", "static_function"))
                    ".Nested::InNested", Error UnnamedNative.InternalCallOnNestedType
                    "System.GenericNatives`1::InGeneric", Error UnnamedNative.InternalCallOnGenericType
                    "System.GenericNatives`1::ImportInGeneric", Error UnnamedNative.GenericPInvoke
                    "System.Natives::GenericImport", Error UnnamedNative.GenericPInvoke
                    "System.SomeDelegate::OnDelegate", Error UnnamedNative.InternalCallOnDelegate
                    "System.SomeComImport::OnComImport", Error UnnamedNative.InternalCallOnComImport
                    "System.String::.ctor", Ok NativeIdentity.StringConstructor
                    "System.String::.ctor", Ok NativeIdentity.StringConstructor
                ]
        )

    [<Test>]
    let ``outside CoreLib, an InternalCall is refused and a QCall import is an ordinary P/Invoke`` () : unit =
        identities (fabricate "NotCoreLib")
        |> shouldEqual (
            sorted
                [
                    "System.Natives::Static", Error UnnamedNative.InternalCallOutsideCoreLib
                    "System.Natives::Instance", Error UnnamedNative.InternalCallOutsideCoreLib
                    "System.Natives::Shared", Error UnnamedNative.InternalCallOutsideCoreLib
                    "System.Natives::Shared", Error UnnamedNative.InternalCallOutsideCoreLib
                    "System.Natives::Generic", Error UnnamedNative.InternalCallOutsideCoreLib
                    "System.Natives::ToQCall", Ok (NativeIdentity.PInvoke ("QCall", "Some_QCall"))
                    "System.Natives::ToLibrary", Ok (NativeIdentity.PInvoke ("libSomething", "some_function"))
                    "System.Natives::BothToQCall", Ok (NativeIdentity.PInvoke ("QCall", "Both_QCall"))
                    "System.Natives::BothToLibrary", Ok (NativeIdentity.PInvoke ("libSomething", "both_function"))
                    "System.Natives::BothToTabulated",
                    Ok (NativeIdentity.PInvoke ("QCall", "TypeHandle_GetCorElementType"))
                    "System.Natives::Static", Ok (NativeIdentity.PInvoke ("libSomething", "static_function"))
                    ".Nested::InNested", Error UnnamedNative.InternalCallOutsideCoreLib
                    "System.GenericNatives`1::InGeneric", Error UnnamedNative.InternalCallOutsideCoreLib
                    "System.GenericNatives`1::ImportInGeneric", Error UnnamedNative.GenericPInvoke
                    "System.Natives::GenericImport", Error UnnamedNative.GenericPInvoke
                    "System.SomeDelegate::OnDelegate", Error UnnamedNative.InternalCallOutsideCoreLib
                    "System.SomeComImport::OnComImport", Error UnnamedNative.InternalCallOutsideCoreLib
                    "System.String::.ctor", Error UnnamedNative.InternalCallOutsideCoreLib
                    "System.String::.ctor", Error UnnamedNative.InternalCallOutsideCoreLib
                ]
        )

    [<Test>]
    let ``a P/Invoke flagged InternalCall too is not taken for a maths FCall`` () : unit =
        let name = "System.Private.CoreLib"

        let builder =
            PersistedAssemblyBuilder (AssemblyName (name, Version = hostCoreLibVersion), typeof<obj>.Assembly)

        let math =
            (builder.DefineDynamicModule name)
                .DefineType ("System.Math", TypeAttributes.Public ||| TypeAttributes.Abstract ||| TypeAttributes.Sealed)

        let sin =
            math.DefinePInvokeMethod (
                "Sin",
                "libm",
                "sin",
                staticMethod ||| MethodAttributes.PinvokeImpl,
                CallingConventions.Standard,
                typeof<double>,
                [| typeof<double> |],
                CallingConvention.Cdecl,
                CharSet.Ansi
            )

        sin.SetImplementationFlags (sin.GetMethodImplementationFlags () ||| MethodImplAttributes.InternalCall)
        math.CreateType () |> ignore<Type>
        let corelib = save builder

        let handle, method =
            corelib.Methods
            |> Seq.exactlyOne
            |> fun (KeyValue (handle, method)) -> handle, method

        match method.Body with
        | MethodBody.PInvoke -> ()
        | other -> failwith $"Sin was read as %A{other}, not as a P/Invoke"

        NativeIdentity.ofMethod corelib handle
        |> shouldEqual (Ok (NativeIdentity.PInvoke ("libm", "sin")))

        NativeMethod.recognise corelib handle |> shouldEqual None

    [<Test>]
    let ``an FCall on a type whose name holds a dot is refused, not taken for a namespaced type`` () : unit =
        // Reflection.Emit splits a type's full name at its last dot, so this image is built by hand.
        let metadata = MetadataBuilder ()

        metadata.AddModule (
            0,
            metadata.GetOrAddString "System.Private.CoreLib.dll",
            metadata.GetOrAddGuid (Guid "5d0b3c4e-8f61-4a2b-9c7d-1e2f3a4b5c6d"),
            GuidHandle (),
            GuidHandle ()
        )
        |> ignore<ModuleDefinitionHandle>

        metadata.AddAssembly (
            metadata.GetOrAddString "System.Private.CoreLib",
            hostCoreLibVersion,
            StringHandle (),
            BlobHandle (),
            enum<AssemblyFlags> 0,
            AssemblyHashAlgorithm.None
        )
        |> ignore<AssemblyDefinitionHandle>

        let voidSignature =
            let blob = BlobBuilder ()

            BlobEncoder(blob).MethodSignature().Parameters (0, (fun returnType -> returnType.Void ()), (fun _ -> ()))

            metadata.GetOrAddBlob blob

        let addInternalCall () : MethodDefinitionHandle =
            metadata.AddMethodDefinition (
                MethodAttributes.Public ||| MethodAttributes.Static,
                MethodImplAttributes.InternalCall,
                metadata.GetOrAddString "Start",
                voidSignature,
                -1,
                ParameterHandle ()
            )

        let dotted = addInternalCall ()
        let namespaced = addInternalCall ()

        for ns, name, methods in
            [
                "", "<Module>", dotted
                "System", "Threading.Thread", dotted
                "System.Threading", "Thread", namespaced
            ] do
            metadata.AddTypeDefinition (
                TypeAttributes.Public ||| TypeAttributes.Class,
                (if ns = "" then
                     StringHandle ()
                 else
                     metadata.GetOrAddString ns),
                metadata.GetOrAddString name,
                EntityHandle (),
                MetadataTokens.FieldDefinitionHandle 1,
                methods
            )
            |> ignore<TypeDefinitionHandle>

        let image = BlobBuilder ()

        ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader (), MetadataRootBuilder metadata, BlobBuilder ()).Serialize
            image
        |> ignore<BlobContentId>

        use stream = new MemoryStream (image.ToArray ())
        let _, loggerFactory = LoggerFactory.makeTest ()
        use corelib = Assembly.read loggerFactory None stream

        identities corelib
        |> shouldEqual (
            sorted
                [
                    "System.Threading.Thread::Start", Error UnnamedNative.InternalCallOnDottedTypeName
                    "System.Threading.Thread::Start",
                    Ok (NativeIdentity.CoreLib (TabulatedNative.FCall ("System.Threading.Thread", "Start")))
                ]
        )

    /// A library name, biased towards `QCall` and the names that differ from it only in case, which
    /// CoreCLR (`strcmp`) does not treat as `QCall`.
    let private genLibrary : Gen<string> =
        Gen.frequency
            [
                3, Gen.constant "QCall"
                1, Gen.elements [ "qcall" ; "QCALL" ; "QCall.dll" ; "libSystem.Native" ]
                2,
                Gen.nonEmptyListOf (Gen.elements ([ 'a' .. 'z' ] @ [ 'A' .. 'Z' ] @ [ '0' .. '9' ] @ [ '.' ; '_' ]))
                |> Gen.map (fun chars -> System.String (List.toArray chars))
            ]

    let private genEntryPoint : Gen<string> =
        Gen.nonEmptyListOf (Gen.elements ([ 'a' .. 'z' ] @ [ 'A' .. 'Z' ] @ [ '0' .. '9' ] @ [ '_' ]))
        |> Gen.map (fun chars -> System.String (List.toArray chars))

    [<Test>]
    let ``a P/Invoke is named by its import's library and entry point, and is a QCall exactly in CoreLib`` () : unit =
        let gen =
            gen {
                let! inCoreLib = Gen.elements [ true ; false ]
                let! imports = Gen.nonEmptyListOf (Gen.zip genLibrary genEntryPoint)
                return inCoreLib, imports
            }

        let property (inCoreLib : bool, imports : (string * string) list) : unit =
            let assemblyName = if inCoreLib then "System.Private.CoreLib" else "Generated"

            let builder =
                PersistedAssemblyBuilder (
                    AssemblyName (assemblyName, Version = hostCoreLibVersion),
                    typeof<obj>.Assembly
                )

            let ty =
                (builder.DefineDynamicModule assemblyName)
                    .DefineType ("Imports", TypeAttributes.Public ||| TypeAttributes.Class)

            imports
            |> List.iteri (fun i (library, entryPoint) ->
                definePInvoke ty $"M%d{i}" library entryPoint |> ignore<MethodBuilder>
            )

            ty.CreateType () |> ignore<Type>

            let expected =
                imports
                |> List.mapi (fun i (library, entryPoint) ->
                    let identity =
                        if inCoreLib && library = "QCall" then
                            NativeIdentity.CoreLib (TabulatedNative.QCall entryPoint)
                        else
                            NativeIdentity.PInvoke (library, entryPoint)

                    $".Imports::M%d{i}", Ok identity
                )
                |> List.sortBy fst

            identities (save builder) |> shouldEqual expected

        Check.One (Config.QuickThrowOnFailure.WithMaxTest 200, Prop.forAll (Arb.fromGen gen) property)
