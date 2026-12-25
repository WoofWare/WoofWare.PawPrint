namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.Reflection
open System.Reflection.Metadata
open System.Reflection.Metadata.Ecma335
open System.Reflection.PortableExecutable
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// The default-context binder's version and request rules, and its binding and image refusals
/// against temporary runtime directories, independently of the interpreter's native-call handlers.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestAssemblyBinding =

    let private unspecified = RequestedAssemblyVersion.Unspecified

    /// CoreLib spellings measured on .NET 10, including the comma-led suffix that its
    /// `BaseAssemblySpec::IsCoreLib` accepts and the similar names it does not.
    [<TestCase("System.Private.CoreLib", true)>]
    [<TestCase("system.private.corelib", true)>]
    [<TestCase("System.Private.CoreLib,garbage", true)>]
    [<TestCase("SYSTEM.PRIVATE.CORELIB, Version=9", true)>]
    [<TestCase("System.Private.CoreLib.dll", true)>]
    [<TestCase("system.private.corelib.DLL", true)>]
    [<TestCase("System.Private.CoreLib.dll,x", false)>]
    [<TestCase("System.Private.CoreLibX", false)>]
    [<TestCase("System.Private.CoreLib2", false)>]
    [<TestCase("System.Private.CoreLi", false)>]
    let ``isCoreLibName is the loose CoreLib reference check`` (name : string) (expected : bool) : unit =
        AssemblyBinding.isCoreLibName name |> shouldEqual expected

    let private requested
        (major : uint16)
        (minor : uint16)
        (build : uint16)
        (revision : uint16)
        : RequestedAssemblyVersion
        =
        {
            Major = major
            Minor = minor
            Build = build
            Revision = revision
        }

    /// Rows measured on .NET 10 against the framework's `10.0.0.0`, plus the major-only
    /// requests a display name cannot express.
    [<TestCase(10us, 0us, 0us, 0us, true)>]
    [<TestCase(9us, 9us, 9us, 9us, true)>]
    [<TestCase(10us, 0us, 0us, 1us, false)>]
    [<TestCase(10us, 0us, 1us, 0xFFFFus, false)>]
    [<TestCase(10us, 1us, 0xFFFFus, 0xFFFFus, false)>]
    [<TestCase(10us, 0us, 0xFFFFus, 0xFFFFus, true)>]
    [<TestCase(10us, 0xFFFFus, 0xFFFFus, 0xFFFFus, true)>]
    [<TestCase(11us, 0xFFFFus, 0xFFFFus, 0xFFFFus, false)>]
    [<TestCase(0xFFFFus, 0xFFFFus, 0xFFFFus, 0xFFFFus, true)>]
    [<TestCase(0xFFFFus, 99us, 99us, 99us, true)>]
    let ``isCompatibleVersion against 10.0.0.0``
        (major : uint16)
        (minor : uint16)
        (build : uint16)
        (revision : uint16)
        (expected : bool)
        : unit
        =
        AssemblyBinding.isCompatibleVersion (requested major minor build revision) (Version (10, 0, 0, 0))
        |> shouldEqual expected

    /// A found component of 65535 is itself "unspecified", and a request that names that
    /// component fails against it however small the request is.
    [<Test>]
    let ``a specific request does not match an unspecified found component`` () : unit =
        AssemblyBinding.isCompatibleVersion (requested 1us 0us 0xFFFFus 0xFFFFus) (Version (1, 0xFFFF, 0, 0))
        |> shouldEqual false

        AssemblyBinding.isCompatibleVersion (requested 1us 0xFFFFus 0xFFFFus 0xFFFFus) (Version (1, 0xFFFF, 0, 0))
        |> shouldEqual true

    /// The rule restated: the request's components up to its first unspecified one, compared
    /// lexicographically against the found version's first as-many components, are no greater;
    /// and none of those found components is itself unspecified.
    let private lexicographic (req : RequestedAssemblyVersion) (found : Version) : bool =
        let prefix =
            [ req.Major ; req.Minor ; req.Build ; req.Revision ]
            |> List.takeWhile (fun c -> c <> unspecified)

        let foundPrefix =
            [ found.Major ; found.Minor ; found.Build ; found.Revision ]
            |> List.map uint16
            |> List.truncate prefix.Length

        if foundPrefix |> List.exists (fun c -> c = unspecified) then
            // A specific request against an unspecified found component fails, but only if the
            // comparison reaches it: an earlier strict inequality decides first.
            let decidedEarlier =
                List.zip prefix foundPrefix
                |> List.tryPick (fun (r, f) ->
                    if f = unspecified then Some false
                    elif r < f then Some true
                    elif r > f then Some false
                    else None
                )

            decidedEarlier |> Option.defaultValue true
        else
            compare prefix foundPrefix <= 0

    [<Test>]
    let ``isCompatibleVersion is the lexicographic comparison of the specified prefix`` () : unit =
        let component' =
            Gen.frequency [ 5, Gen.choose (0, 3) |> Gen.map uint16 ; 1, Gen.constant unspecified ]

        let gen =
            gen {
                let! rm = component'
                let! rn = component'
                let! rb = component'
                let! rr = component'
                let! fm = component'
                let! fn = component'
                let! fb = component'
                let! fr = component'
                return requested rm rn rb rr, Version (int fm, int fn, int fb, int fr)
            }

        // Each case is labelled with whether the versions are compatible.
        let property (cover : bool -> unit) (req : RequestedAssemblyVersion, found : Version) : unit =
            let expected = lexicographic req found
            cover expected
            AssemblyBinding.isCompatibleVersion req found |> shouldEqual expected

        let coverage =
            CoverageSample.check (Config.QuickThrowOnFailure.WithMaxTest 2000) (Arb.fromGen gen) property

        coverage.Count true |> shouldBeGreaterThan 200
        coverage.Count false |> shouldBeGreaterThan 200

    /// The image the tests copy about: a small one, because each test here makes copies of its own.
    let private imagePath : string =
        typeof<WoofWare.PawPrint.Logging.LoggingConfig>.Assembly.Location

    /// A directory holding the image under a name of the test's choosing, so that the probe reads
    /// a real image without the suite depending on any other file.
    let private withRuntimeDir (relativePath : string) (body : string -> unit) : unit =
        let root =
            Path.Combine (Path.GetTempPath (), "PawPrint-" + Guid.NewGuid().ToString "N")

        let target = Path.Combine (root, relativePath)

        Directory.CreateDirectory (Path.GetDirectoryName target)
        |> ignore<DirectoryInfo>

        File.Copy (imagePath, target)

        try
            body root
        finally
            Directory.Delete (root, true)

    let private imageSimpleName = "WoofWare.PawPrint.Logging"

    /// The scope of a dynamic assembly with the definition identity of the image at `path`.
    let private dynamicScopeLike (path : string) : EmitScope =
        let _, loggerFactory = LoggerFactory.makeTest ()

        let image =
            use stream = File.OpenRead path
            AssemblyApi.read loggerFactory None stream

        let scope =
            DynamicAssemblyImage.scope
                {
                    SimpleName = image.Name.Name
                    Version = image.Name.Version
                    Culture = image.Name.CultureName
                    PublicKey = image.PublicKey
                    Flags = image.Flags
                    HashAlgorithm = image.HashAlgorithm
                }
                Guid.Empty

        let written =
            use stream = new MemoryStream (EmitScopeImage.write scope)
            AssemblyApi.read loggerFactory None stream

        if written.DefinitionFullName <> image.DefinitionFullName then
            failwith $"the dynamic scope is %s{written.DefinitionFullName}, not %s{image.DefinitionFullName}"

        scope

    /// `TestCandidateRefMatchesDef`: the file was chosen by its name, and the manifest inside it
    /// must agree before it answers.
    [<Test>]
    let ``a file whose manifest names another assembly does not bind`` () : unit =
        withRuntimeDir
            "Alias.dll"
            (fun root ->
                let _messages, loggerFactory = LoggerFactory.makeTest ()

                let request : AssemblyLoadRequest =
                    {
                        SimpleName = "Alias"
                        Version = requested unspecified unspecified unspecified unspecified
                        Architecture = RequestedArchitecture.Unspecified
                    }

                match
                    AssemblyBinding.tryBind
                        loggerFactory
                        [ root ]
                        request
                        (LoadedAssemblies.empty HostImage.nativeRuntime)
                with
                | AssemblyBindResult.NotFound -> ()
                | AssemblyBindResult.Bound (_, bound) -> failwith $"expected NotFound, bound %s{bound.Name.FullName}"
            )

    [<Test>]
    let ``binding registers the assembly once and answers the same instance thereafter`` () : unit =
        withRuntimeDir
            (imageSimpleName + ".dll")
            (fun root ->
                let _messages, loggerFactory = LoggerFactory.makeTest ()

                let request (major : uint16) : AssemblyLoadRequest =
                    {
                        SimpleName = imageSimpleName.ToUpperInvariant ()
                        Version = requested major unspecified unspecified unspecified
                        Architecture = RequestedArchitecture.Unspecified
                    }

                // Too high a version: not found, and nothing registered.
                match
                    AssemblyBinding.tryBind
                        loggerFactory
                        [ root ]
                        (request 999us)
                        (LoadedAssemblies.empty HostImage.nativeRuntime)
                with
                | AssemblyBindResult.NotFound -> ()
                | AssemblyBindResult.Bound _ -> failwith "expected NotFound"

                let assemblies, first =
                    match
                        AssemblyBinding.tryBind
                            loggerFactory
                            [ root ]
                            (request unspecified)
                            (LoadedAssemblies.empty HostImage.nativeRuntime)
                    with
                    | AssemblyBindResult.Bound (assemblies, assy) -> assemblies, assy
                    | AssemblyBindResult.NotFound -> failwith "expected Bound"

                assemblies.DefinitionNamesInLoadOrder
                |> Seq.toList
                |> shouldEqual [ first.Name.FullName ]

                // The second bind is answered from the context, not the disk: the directory is gone.
                Directory.Delete (root, true)
                Directory.CreateDirectory root |> ignore<DirectoryInfo>

                match AssemblyBinding.tryBind loggerFactory [ root ] (request unspecified) assemblies with
                | AssemblyBindResult.Bound (again, second) ->
                    Object.ReferenceEquals (first, second) |> shouldEqual true

                    again.DefinitionNamesInLoadOrder
                    |> Seq.toList
                    |> shouldEqual [ first.Name.FullName ]
                | AssemblyBindResult.NotFound -> failwith "expected Bound from the load context"

                // A version the loaded one cannot satisfy is a miss even though it is loaded.
                match AssemblyBinding.tryBind loggerFactory [ root ] (request 999us) assemblies with
                | AssemblyBindResult.NotFound -> ()
                | AssemblyBindResult.Bound _ -> failwith "expected NotFound against the loaded version"
            )

    let private plainRequest (name : string) : AssemblyLoadRequest =
        {
            SimpleName = name
            Version = requested unspecified unspecified unspecified unspecified
            Architecture = RequestedArchitecture.Unspecified
        }

    [<TestCase("", true, false)>]
    [<TestCase("", true, true)>]
    [<TestCase("fr-FR", false, false)>]
    [<TestCase("fr-FR", false, true)>]
    [<TestCase("C", false, false)>]
    [<TestCase("C", false, true)>]
    [<TestCase("und", false, false)>]
    [<TestCase("und", false, true)>]
    let ``binding checks the raw manifest culture for neutrality``
        (culture : string)
        (shouldBind : bool)
        (alreadyLoaded : bool)
        : unit
        =
        let name = "CultureProbe"

        let image =
            Roslyn.compileAssembly
                name
                Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary
                []
                [
                    $"[assembly: System.Reflection.AssemblyCulture(\"%s{culture}\")] public class C {{ }}"
                ]

        let root =
            Path.Combine (Path.GetTempPath (), "PawPrint-" + Guid.NewGuid().ToString "N")

        Directory.CreateDirectory root |> ignore<DirectoryInfo>

        try
            let _messages, loggerFactory = LoggerFactory.makeTest ()
            use stream = new MemoryStream (image)
            let candidate = AssemblyApi.read loggerFactory None stream
            candidate.CultureName |> shouldEqual culture

            let assemblies, directories =
                if alreadyLoaded then
                    (LoadedAssemblies.empty HostImage.nativeRuntime).WithLoadedAssembly candidate, []
                else
                    File.WriteAllBytes (Path.Combine (root, name + ".dll"), image)
                    (LoadedAssemblies.empty HostImage.nativeRuntime), [ root ]

            match AssemblyBinding.tryBind loggerFactory directories (plainRequest name) assemblies with
            | AssemblyBindResult.NotFound -> shouldBind |> shouldEqual false
            | AssemblyBindResult.Bound (assemblies, bound) ->
                shouldBind |> shouldEqual true
                bound.CultureName |> shouldEqual culture

                assemblies.DefinitionNamesInLoadOrder
                |> Seq.toList
                |> shouldEqual [ candidate.DefinitionFullName ]

                if alreadyLoaded then
                    Object.ReferenceEquals (candidate, bound) |> shouldEqual true
        finally
            Directory.Delete (root, true)

    [<Test>]
    let ``isNeutralCulture is the binder's rule`` () : unit =
        for culture, expected in
            [
                None, true
                Some "", true
                Some "neutral", true
                Some "NEUTRAL", true
                Some "Neutral", true
                Some "fr", false
                Some "neutral2", false
                Some "en-US", false
            ] do
            AssemblyBinding.isNeutralCulture culture |> shouldEqual expected

    /// `BaseAssemblySpec::IsCoreLibSatellite`: the name and the full key must both match.
    [<Test>]
    let ``isCoreLibSatellite needs the name and CoreLib's full key`` () : unit =
        let coreLibKey = typeof<obj>.Assembly.GetName().GetPublicKey ()
        let otherKey = Array.append coreLibKey [| 0uy |]

        for name in
            [
                "System.Private.CoreLib.resources"
                "system.private.corelib.RESOURCES"
                "System.Private.CoreLib.resources, Culture=fr"
            ] do
            AssemblyBinding.isCoreLibSatellite name (Some coreLibKey) coreLibKey
            |> shouldEqual true

        AssemblyBinding.isCoreLibSatellite "System.Private.CoreLib.resources" None coreLibKey
        |> shouldEqual false

        AssemblyBinding.isCoreLibSatellite "System.Private.CoreLib.resources" (Some otherKey) coreLibKey
        |> shouldEqual false

        for name in
            [
                "System.Private.CoreLib.resourcesX"
                "System.Private.CoreLib"
                "System.Private.CoreLib.resource"
            ] do
            AssemblyBinding.isCoreLibSatellite name (Some coreLibKey) coreLibKey
            |> shouldEqual false

    /// Only the public-key bit and the processor architecture are admitted; every other bit is
    /// refused by name rather than bound, because it either makes the binder's unmodelled caches
    /// observable or has an effect nobody has measured.
    [<TestCase(0x0, true)>]
    [<TestCase(0x1, true)>]
    [<TestCase(0x10, true)>] // MSIL
    [<TestCase(0x11, true)>] // MSIL, with a full key
    [<TestCase(0x20, true)>] // x86
    [<TestCase(0x30, true)>] // IA64
    [<TestCase(0x40, true)>] // AMD64
    [<TestCase(0x50, true)>] // ARM
    [<TestCase(0x60, true)>] // ARM64
    [<TestCase(0x70, true)>] // NoPlatform
    [<TestCase(0x80, false)>] // the architecture is specified
    [<TestCase(0x100, false)>] // Retargetable
    [<TestCase(0x200, false)>] // ContentType=WindowsRuntime
    [<TestCase(0x400, false)>] // a reserved content type
    [<TestCase(0x4000, false)>] // EnableJITcompileOptimizer
    [<TestCase(0x8000, false)>] // EnableJITcompileTracking
    let ``unsupportedFlags admits only the public-key bit and the processor architecture``
        (flags : int)
        (admitted : bool)
        : unit
        =
        AssemblyBinding.unsupportedFlags flags |> Option.isNone |> shouldEqual admitted

    /// The architecture CoreCLR reports for each value of the field, measured on .NET 10 for the
    /// values a guest's `AssemblyName` can hold, and empty where it reports none. Bits outside the
    /// field do not disturb it.
    [<TestCase(0x00, "")>]
    [<TestCase(0x10, "MSIL")>]
    [<TestCase(0x20, "x86")>]
    [<TestCase(0x30, "MSIL")>]
    [<TestCase(0x40, "AMD64")>]
    [<TestCase(0x50, "MSIL")>]
    [<TestCase(0x60, "x86")>]
    [<TestCase(0x70, "MSIL")>]
    let ``the architecture field is read bit by bit`` (field : int) (expected : string) : unit =
        for others in [ 0 ; 0x1 ; 0x80 ; 0x100 ; 0xC000 ] do
            NativeRuntimeAssembly.processorArchitectureSegment (field ||| others)
            |> shouldEqual (if expected = "" then None else Some expected)

    let private expectRefusal (containing : string) (bind : unit -> AssemblyBindResult) : unit =
        let exn = Assert.Throws<Exception> (fun () -> bind () |> ignore<AssemblyBindResult>)

        exn.Message |> shouldContainText containing

    /// A class library compiled for `platform` as the assembly `name`, version 1.0.0.0.
    let private compileFor (platform : Microsoft.CodeAnalysis.Platform) (name : string) : byte[] =
        let compilation =
            Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create (
                name,
                [
                    Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText
                        "[assembly: System.Reflection.AssemblyVersion(\"1.0.0.0\")] public class C { }"
                ],
                Roslyn.metadataReferences [],
                Microsoft.CodeAnalysis.CSharp
                    .CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary)
                    .WithPlatform
                    platform
            )

        use stream = new MemoryStream ()
        (compilation.Emit stream).Success |> shouldEqual true
        stream.ToArray ()

    /// What a request naming an architecture gets, against what the same request without one gets.
    /// Where the plain request misses, so does it, and CoreCLR's failure cache then holds nothing
    /// the plain request would not have put there. Where the plain request binds, MSIL binds the
    /// same platform-neutral image, and anything else is refused: a miss would poison the plain
    /// request, and whether CoreCLR misses depends on the process or on what it has loaded.
    [<Test>]
    let ``an architecture is refused exactly where it might change the plain request's answer`` () : unit =
        let name = "ArchitectureProbe"

        let processPlatform =
            match HostImage.nativeRuntime.Architecture with
            | NativeArchitecture.X64 -> Microsoft.CodeAnalysis.Platform.X64
            | NativeArchitecture.Arm64 -> Microsoft.CodeAnalysis.Platform.Arm64

        let _messages, loggerFactory = LoggerFactory.makeTest ()

        for neutral in [ true ; false ] do
            let root =
                Path.Combine (Path.GetTempPath (), "PawPrint-" + Guid.NewGuid().ToString "N")

            Directory.CreateDirectory root |> ignore<DirectoryInfo>

            try
                let platform =
                    if neutral then
                        Microsoft.CodeAnalysis.Platform.AnyCpu
                    else
                        processPlatform

                let image = compileFor platform name
                File.WriteAllBytes (Path.Combine (root, name + ".dll"), image)
                use stream = new MemoryStream (image)
                let candidate = AssemblyApi.read loggerFactory None stream

                let empty = LoadedAssemblies.empty HostImage.nativeRuntime

                for assemblies in [ empty ; empty.WithLoadedAssembly candidate ] do
                    let bind (request : AssemblyLoadRequest) : AssemblyBindResult =
                        AssemblyBinding.tryBind loggerFactory [ root ] request assemblies

                    let tooHigh =
                        { plainRequest name with
                            Version = requested 2us 0us 0us 0us
                        }

                    for plain, binds in
                        [
                            plainRequest name, true
                            tooHigh, false
                            plainRequest "No.Such", false
                            plainRequest "a/b", false
                        ] do
                        match bind plain with
                        | AssemblyBindResult.Bound _ -> binds |> shouldEqual true
                        | AssemblyBindResult.NotFound -> binds |> shouldEqual false

                        for architecture in
                            [
                                RequestedArchitecture.Msil
                                RequestedArchitecture.X86
                                RequestedArchitecture.Amd64
                            ] do
                            let request =
                                { plain with
                                    Architecture = architecture
                                }

                            if not binds then
                                match bind request with
                                | AssemblyBindResult.NotFound -> ()
                                | AssemblyBindResult.Bound _ -> failwith $"%O{request} bound where the plain one missed"
                            elif neutral && architecture = RequestedArchitecture.Msil then
                                match bind request with
                                | AssemblyBindResult.Bound (_, bound) ->
                                    bound.DefinitionFullName |> shouldEqual candidate.DefinitionFullName
                                | AssemblyBindResult.NotFound -> failwith "MSIL missed a platform-neutral image"
                            else
                                expectRefusal
                                    $"for the processor architecture %O{architecture}"
                                    (fun () -> bind request)
            finally
                Directory.Delete (root, true)

    /// Measured on .NET 10: `/tmp/target`, `../target` and `a/b` are each reported not found.
    /// Enumerating the runtime directories fails: a miss alone would not establish that
    /// the path-like request was rejected before probing.
    [<Test>]
    let ``a name with a separator, or a rooted one, is a miss without a probe`` () : unit =
        withRuntimeDir
            "target.dll"
            (fun root ->
                let _messages, loggerFactory = LoggerFactory.makeTest ()

                let directories : seq<string> =
                    Seq.delay (fun () -> failwith "a path-like request must not enumerate runtime directories")

                for name in [ Path.Combine (root, "target") ; "../target" ; "a/b" ; "sub\\target" ] do
                    match
                        AssemblyBinding.tryBind
                            loggerFactory
                            directories
                            (plainRequest name)
                            (LoadedAssemblies.empty HostImage.nativeRuntime)
                    with
                    | AssemblyBindResult.NotFound -> ()
                    | AssemblyBindResult.Bound (_, bound) -> failwith $"'%s{name}' bound %s{bound.Name.FullName}"
            )

    /// A copy of the small fixture image with bytes replaced at the given offset in its
    /// manifest row, written under the given file name.
    let private writeImageWithManifestPatch
        (root : string)
        (fileName : string)
        (offsetInRow : int)
        (patch : byte[])
        : unit
        =
        let bytes = File.ReadAllBytes imagePath

        let rowFileOffset =
            use pe = new PEReader (new MemoryStream (bytes))
            let reader = pe.GetMetadataReader ()

            pe.PEHeaders.MetadataStartOffset
            + reader.GetTableMetadataOffset TableIndex.Assembly

        patch |> Array.iteri (fun i b -> bytes.[rowFileOffset + offsetInRow + i] <- b)

        File.WriteAllBytes (Path.Combine (root, fileName), bytes)

    let private writeImageWithManifestFlags (root : string) (fileName : string) (flags : uint32) : unit =
        writeImageWithManifestPatch root fileName 12 (LittleEndianBytes.GetBytes flags)

    /// `AssemblySpec::PopulateAssemblyNameData` hands the binder `0.0.0.0` for a request whose
    /// major is unspecified, and a found component of 65535 satisfies no specific request: so an
    /// unversioned request misses an assembly versioned `65535.0.0.0`. Explicitly naming
    /// that major still means "unspecified", so it misses too.
    [<Test>]
    let ``an unversioned request misses an assembly whose major is 65535`` () : unit =
        let root =
            Path.Combine (Path.GetTempPath (), "PawPrint-" + Guid.NewGuid().ToString "N")

        Directory.CreateDirectory root |> ignore<DirectoryInfo>

        try
            // The major version is the row's first column after `HashAlgId`.
            writeImageWithManifestPatch root (imageSimpleName + ".dll") 4 (LittleEndianBytes.GetBytes 0xFFFFus)
            let _messages, loggerFactory = LoggerFactory.makeTest ()

            match
                AssemblyBinding.tryBind
                    loggerFactory
                    [ root ]
                    (plainRequest imageSimpleName)
                    (LoadedAssemblies.empty HostImage.nativeRuntime)
            with
            | AssemblyBindResult.NotFound -> ()
            | AssemblyBindResult.Bound (_, bound) -> failwith $"expected NotFound, bound %s{bound.Name.FullName}"

            let versioned =
                { plainRequest imageSimpleName with
                    Version = requested 0xFFFFus unspecified unspecified unspecified
                }

            match
                AssemblyBinding.tryBind
                    loggerFactory
                    [ root ]
                    versioned
                    (LoadedAssemblies.empty HostImage.nativeRuntime)
            with
            | AssemblyBindResult.NotFound -> ()
            | AssemblyBindResult.Bound (_, bound) ->
                // A major of 65535 is itself "unspecified", so it cannot be asked for.
                failwith $"expected NotFound for the unspecifiable major too, bound %s{bound.Name.FullName}"
        finally
            Directory.Delete (root, true)

    /// A probed file whose manifest names it with a dotless i where the request has `gi`: the
    /// names have the same length, CoreCLR's per-character folding may equate them where an
    /// ordinal comparison does not, and that folding is not modelled.
    [<Test>]
    let ``a probed image whose manifest name is not ASCII is refused`` () : unit =
        let root =
            Path.Combine (Path.GetTempPath (), "PawPrint-" + Guid.NewGuid().ToString "N")

        Directory.CreateDirectory root |> ignore<DirectoryInfo>

        try
            let bytes = File.ReadAllBytes imagePath

            let nameOffset, nameLength =
                use pe = new PEReader (new MemoryStream (bytes))
                let reader = pe.GetMetadataReader ()
                let name = reader.GetAssemblyDefinition().Name

                pe.PEHeaders.MetadataStartOffset
                + reader.GetHeapMetadataOffset HeapIndex.String
                + MetadataTokens.GetHeapOffset (StringHandle.op_Implicit name : Handle),
                (reader.GetString name).Length

            // "...Logging" becomes "...Log\u0131ng": the two bytes of `gi` become the two UTF-8
            // bytes of U+0131, so nothing else in the heap moves.
            let gi =
                [ nameOffset .. nameOffset + nameLength - 2 ]
                |> List.findBack (fun i -> bytes.[i] = byte 'g' && bytes.[i + 1] = byte 'i')

            bytes.[gi] <- 0xC4uy
            bytes.[gi + 1] <- 0xB1uy

            let requested = "WoofWare.PawPrint.Loging"
            File.WriteAllBytes (Path.Combine (root, requested + ".dll"), bytes)
            let _messages, loggerFactory = LoggerFactory.makeTest ()

            expectRefusal
                "not ASCII"
                (fun () ->
                    AssemblyBinding.tryBind
                        loggerFactory
                        [ root ]
                        (plainRequest requested)
                        (LoadedAssemblies.empty HostImage.nativeRuntime)
                )
        finally
            Directory.Delete (root, true)

    /// An image marked 32-bit-required alone is x86-only, which CoreCLR refuses to load on any of
    /// the 64-bit platforms PawPrint simulates.
    [<Test>]
    let ``a 32-bit-required image is refused`` () : unit =
        let root =
            Path.Combine (Path.GetTempPath (), "PawPrint-" + Guid.NewGuid().ToString "N")

        Directory.CreateDirectory root |> ignore<DirectoryInfo>

        try
            let bytes = File.ReadAllBytes imagePath

            // `IMAGE_COR20_HEADER.Flags` follows `cb`, the two runtime-version words and the
            // eight-byte `MetaData` directory.
            let flagsOffset =
                use pe = new PEReader (new MemoryStream (bytes))
                pe.PEHeaders.CorHeaderStartOffset + 16

            let flags = LittleEndianBytes.ToUInt32 (bytes, flagsOffset) ||| 0x2u &&& ~~~0x20000u

            LittleEndianBytes.GetBytes flags
            |> Array.iteri (fun i b -> bytes.[flagsOffset + i] <- b)

            File.WriteAllBytes (Path.Combine (root, imageSimpleName + ".dll"), bytes)
            let _messages, loggerFactory = LoggerFactory.makeTest ()

            expectRefusal
                "an image built for X86"
                (fun () ->
                    AssemblyBinding.tryBind
                        loggerFactory
                        [ root ]
                        (plainRequest imageSimpleName)
                        (LoadedAssemblies.empty HostImage.nativeRuntime)
                )
        finally
            Directory.Delete (root, true)

    [<Test>]
    let ``forBinding zeroes a version whose major is unspecified, and only then`` () : unit =
        RequestedAssemblyVersion.forBinding (requested unspecified 1us 2us 3us)
        |> shouldEqual (requested 0us 0us 0us 0us)

        RequestedAssemblyVersion.forBinding (requested 10us unspecified unspecified unspecified)
        |> shouldEqual (requested 10us unspecified unspecified unspecified)

    [<Test>]
    let ``mayFoldToSameName flags names which differ only where one is not ASCII, or by ASCII case`` () : unit =
        AssemblyBinding.mayFoldToSameName "B\u0131ndProbe" "BindProbe"
        |> shouldEqual true

        AssemblyBinding.mayFoldToSameName "B\u0131ndProbe" "Bind" |> shouldEqual false
        AssemblyBinding.mayFoldToSameName "BindProbe" "BINDPROBE" |> shouldEqual false
        AssemblyBinding.mayFoldToSameName "OtherName" "BindProbe" |> shouldEqual false

        AssemblyBinding.mayFoldToSameName "BINDProbe" "b\u0131ndProbe"
        |> shouldEqual true

        AssemblyBinding.mayFoldToSameName "B\u0131ndProbe" "B\u0131ndProbe"
        |> shouldEqual false

        AssemblyBinding.mayFoldToSameName "B\u0131ndProbe" "b\u0131ndprobe"
        |> shouldEqual false

        AssemblyBinding.mayFoldToSameName "B\u0131ndOther" "BindProbe"
        |> shouldEqual false

    /// CoreCLR refuses any manifest that sets a content-type bit, the reserved values as well as
    /// WindowsRuntime; `AssemblyName.ContentType` folds the reserved ones back to `Default`, so
    /// the check must read the row.
    [<TestCase(0x200u)>]
    [<TestCase(0x400u)>]
    [<TestCase(0x800u)>]
    let ``a manifest with a content-type bit is refused`` (contentType : uint32) : unit =
        let root =
            Path.Combine (Path.GetTempPath (), "PawPrint-" + Guid.NewGuid().ToString "N")

        Directory.CreateDirectory root |> ignore<DirectoryInfo>

        try
            writeImageWithManifestFlags root (imageSimpleName + ".dll") contentType
            let _messages, loggerFactory = LoggerFactory.makeTest ()

            let refused =
                try
                    AssemblyBinding.tryBind
                        loggerFactory
                        [ root ]
                        (plainRequest imageSimpleName)
                        (LoadedAssemblies.empty HostImage.nativeRuntime)
                    |> ignore<AssemblyBindResult>

                    false
                with e when e.Message.Contains "set a content type" ->
                    true

            refused |> shouldEqual true
        finally
            Directory.Delete (root, true)

    /// CoreCLR's binder never consults a dynamic assembly: `Assembly.Load` of a name only an
    /// `AssemblyBuilder` defines is not found, as a reference naming it is not
    /// (`LoadedAssemblies.TryResolveReference`).
    [<Test>]
    let ``a dynamic assembly does not answer a request for its name`` () : unit =
        let _messages, loggerFactory = LoggerFactory.makeTest ()

        let assemblies =
            match
                (LoadedAssemblies.empty HostImage.nativeRuntime).WithDynamicAssembly
                    loggerFactory
                    (dynamicScopeLike imagePath)
            with
            | Ok (assemblies, _) -> assemblies
            | Error existing -> failwith $"unexpected collision with %s{existing.DefinitionFullName}"

        match AssemblyBinding.tryBind loggerFactory [] (plainRequest imageSimpleName) assemblies with
        | AssemblyBindResult.NotFound -> ()
        | AssemblyBindResult.Bound (_, bound) -> failwith $"expected NotFound, bound %s{bound.Name.FullName}"

    /// `PEAssembly::ValidateForExecution` refuses an image whose manifest carries
    /// `ReferenceAssemblyAttribute`, raising `BadImageFormatException`, which PawPrint does not
    /// report.
    [<Test>]
    let ``a probed reference assembly is refused`` () : unit =
        let root =
            Path.Combine (Path.GetTempPath (), "PawPrint-" + Guid.NewGuid().ToString "N")

        Directory.CreateDirectory root |> ignore<DirectoryInfo>

        try
            let image =
                Roslyn.compileAssembly
                    "RefOnly"
                    Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary
                    []
                    [
                        "[assembly: System.Runtime.CompilerServices.ReferenceAssembly] public class C { }"
                    ]

            File.WriteAllBytes (Path.Combine (root, "RefOnly.dll"), image)
            let _messages, loggerFactory = LoggerFactory.makeTest ()

            expectRefusal
                "reference assembly"
                (fun () ->
                    AssemblyBinding.tryBind
                        loggerFactory
                        [ root ]
                        (plainRequest "RefOnly")
                        (LoadedAssemblies.empty HostImage.nativeRuntime)
                )
        finally
            Directory.Delete (root, true)

    /// The binder asks an assembly already in the load context whether CoreCLR would load it too:
    /// a caller may build the context from images no probe has read.
    [<Test>]
    let ``an already-loaded reference assembly is refused`` () : unit =
        let image =
            Roslyn.compileAssembly
                "RefLoaded"
                Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary
                []
                [
                    "[assembly: System.Runtime.CompilerServices.ReferenceAssembly] public class C { }"
                ]

        let _messages, loggerFactory = LoggerFactory.makeTest ()
        use stream = new MemoryStream (image)

        let assemblies =
            LoadedAssemblies.ofAssemblies HostImage.nativeRuntime [ Assembly.read loggerFactory None stream ]

        expectRefusal
            "reference assembly"
            (fun () -> AssemblyBinding.tryBind loggerFactory [] (plainRequest "RefLoaded") assemblies)

    /// `PEAssembly::ValidateForExecution` refuses a manifest whose processor-architecture field is
    /// `afPA_NoPlatform` (0x70), raising `BadImageFormatException`, which PawPrint does not report.
    [<Test>]
    let ``a manifest marked NoPlatform is refused`` () : unit =
        let root =
            Path.Combine (Path.GetTempPath (), "PawPrint-" + Guid.NewGuid().ToString "N")

        Directory.CreateDirectory root |> ignore<DirectoryInfo>

        try
            writeImageWithManifestFlags root (imageSimpleName + ".dll") 0x70u
            let _messages, loggerFactory = LoggerFactory.makeTest ()

            expectRefusal
                "NoPlatform"
                (fun () ->
                    AssemblyBinding.tryBind
                        loggerFactory
                        [ root ]
                        (plainRequest imageSimpleName)
                        (LoadedAssemblies.empty HostImage.nativeRuntime)
                )
        finally
            Directory.Delete (root, true)

    /// A PE32 image whose machine is AMD64 has no processor architecture CoreCLR knows
    /// (`TranslatePEToArchitectureType` takes AMD64 only from a PE32+ image), so CoreCLR refuses it
    /// in every process.
    [<Test>]
    let ``a probed PE32 image for AMD64 is refused`` () : unit =
        let root =
            Path.Combine (Path.GetTempPath (), "PawPrint-" + Guid.NewGuid().ToString "N")

        Directory.CreateDirectory root |> ignore<DirectoryInfo>

        try
            let bytes = File.ReadAllBytes imagePath

            let machineOffset =
                use pe = new PEReader (new MemoryStream (bytes))
                pe.PEHeaders.CoffHeaderStartOffset

            LittleEndianBytes.GetBytes (uint16 Machine.Amd64)
            |> Array.iteri (fun i b -> bytes.[machineOffset + i] <- b)

            File.WriteAllBytes (Path.Combine (root, imageSimpleName + ".dll"), bytes)
            let _messages, loggerFactory = LoggerFactory.makeTest ()

            expectRefusal
                "no processor architecture"
                (fun () ->
                    AssemblyBinding.tryBind
                        loggerFactory
                        [ root ]
                        (plainRequest imageSimpleName)
                        (LoadedAssemblies.empty HostImage.nativeRuntime)
                )
        finally
            Directory.Delete (root, true)

    /// A file named with a dotless i where the request has `i`: CoreCLR's map of trusted platform
    /// assemblies may fold the two together, where an ordinal comparison of file names does not,
    /// so neither "not found" nor a bind is known to be right.
    [<Test>]
    let ``a runtime-dir file whose non-ASCII name may fold to the request is refused`` () : unit =
        withRuntimeDir
            "BındProbe.dll"
            (fun root ->
                let _messages, loggerFactory = LoggerFactory.makeTest ()

                expectRefusal
                    "not ASCII"
                    (fun () ->
                        AssemblyBinding.tryBind
                            loggerFactory
                            [ root ]
                            (plainRequest "BindProbe")
                            (LoadedAssemblies.empty HostImage.nativeRuntime)
                    )
            )

    /// An I386 image that is not IL-only holds native code, which CoreCLR does not run on Unix and
    /// PawPrint cannot run at all.
    [<Test>]
    let ``a probed I386 image that is not IL-only is refused`` () : unit =
        let root =
            Path.Combine (Path.GetTempPath (), "PawPrint-" + Guid.NewGuid().ToString "N")

        Directory.CreateDirectory root |> ignore<DirectoryInfo>

        try
            let bytes = File.ReadAllBytes imagePath

            // The COR header's `Flags` follow `cb` (4), the runtime version (2 + 2) and the
            // metadata directory (8).
            let flagsOffset, flags =
                use pe = new PEReader (new MemoryStream (bytes))
                pe.PEHeaders.CorHeaderStartOffset + 16, pe.PEHeaders.CorHeader.Flags

            LittleEndianBytes.GetBytes (uint32 (flags &&& ~~~CorFlags.ILOnly))
            |> Array.iteri (fun i b -> bytes.[flagsOffset + i] <- b)

            File.WriteAllBytes (Path.Combine (root, imageSimpleName + ".dll"), bytes)
            let _messages, loggerFactory = LoggerFactory.makeTest ()

            expectRefusal
                "not IL-only"
                (fun () ->
                    AssemblyBinding.tryBind
                        loggerFactory
                        [ root ]
                        (plainRequest imageSimpleName)
                        (LoadedAssemblies.empty HostImage.nativeRuntime)
                )
        finally
            Directory.Delete (root, true)

    /// The load context cannot represent a dynamic assembly and a disk image under the same
    /// definition identity. Canonicalisation must not make the dynamic assembly answer the bind.
    [<Test>]
    let ``a disk image with a dynamic assembly's identity is refused`` () : unit =
        withRuntimeDir
            (imageSimpleName + ".dll")
            (fun root ->
                let _messages, loggerFactory = LoggerFactory.makeTest ()

                let assemblies =
                    match
                        (LoadedAssemblies.empty HostImage.nativeRuntime).WithDynamicAssembly
                            loggerFactory
                            (dynamicScopeLike imagePath)
                    with
                    | Ok (assemblies, _) -> assemblies
                    | Error existing -> failwith $"unexpected collision with %s{existing.DefinitionFullName}"

                expectRefusal
                    "dynamic assembly"
                    (fun () ->
                        AssemblyBinding.tryBind loggerFactory [ root ] (plainRequest imageSimpleName) assemblies
                    )
            )

    /// A dangling ASCII entry does not answer the probe, so the binder must check non-ASCII
    /// names in subsequent directories before deciding whether the request binds or misses.
    [<Test>]
    let ``a dangling ASCII match does not hide a later non-ASCII candidate`` () : unit =
        withRuntimeDir
            (Path.Combine ("second", "BındProbe.dll"))
            (fun root ->
                let _messages, loggerFactory = LoggerFactory.makeTest ()
                let first = Path.Combine (root, "first")
                let second = Path.Combine (root, "second")
                Directory.CreateDirectory first |> ignore<DirectoryInfo>

                File.CreateSymbolicLink (Path.Combine (first, "BindProbe.dll"), Path.Combine (root, "absent.dll"))
                |> ignore<FileSystemInfo>

                expectRefusal
                    "not ASCII"
                    (fun () ->
                        AssemblyBinding.tryBind
                            loggerFactory
                            [ first ; second ]
                            (plainRequest "BindProbe")
                            (LoadedAssemblies.empty HostImage.nativeRuntime)
                    )
            )

    /// A successful first bind must stop enumerating runtime directories, in both the
    /// name check and the image probe.
    [<Test>]
    let ``a bound image leaves later runtime directories unread`` () : unit =
        withRuntimeDir
            (imageSimpleName + ".dll")
            (fun root ->
                let _messages, loggerFactory = LoggerFactory.makeTest ()

                let directories : seq<string> =
                    seq {
                        yield root
                        failwith "a successful bind must not enumerate later runtime directories"
                    }

                match
                    AssemblyBinding.tryBind
                        loggerFactory
                        directories
                        (plainRequest imageSimpleName)
                        (LoadedAssemblies.empty HostImage.nativeRuntime)
                with
                | AssemblyBindResult.Bound (_, bound) -> bound.Name.Name |> shouldEqual imageSimpleName
                | AssemblyBindResult.NotFound -> failwith "expected the first directory's image to bind"
            )

    /// A reference to version 1.0.0.0 of `simpleName`, with `flags` and `culture` in its row.
    let private reference (simpleName : string) (flags : AssemblyFlags) (culture : string) : AssemblyReference =
        let _, loggerFactory = LoggerFactory.makeTest ()

        let original =
            (AssemblyApi.readFile loggerFactory imagePath).AssemblyReferences.Values
            |> Seq.head

        let name = AssemblyName simpleName
        name.Version <- Version (1, 0, 0, 0)
        name.CultureName <- ""

        { original with
            Name = name
            FullName = name.FullName
            Version = name.Version
            Flags = flags
            CultureName = culture
        }

    let private noFlags = enum<AssemblyFlags> 0

    let private bindReference
        (dirs : AssemblySource)
        (reference : AssemblyReference)
        (assemblies : LoadedAssemblies)
        : LoadedAssemblies * DumpedAssembly
        =
        let _, loggerFactory = LoggerFactory.makeTest ()

        match AssemblyBinding.tryBindReference loggerFactory dirs reference assemblies with
        | AssemblyBindResult.Bound (assemblies, bound) -> assemblies, bound
        | AssemblyBindResult.NotFound -> failwith $"%s{reference.FullName} did not bind"

    /// CoreCLR answers each of these with the CoreLib it booted with, whatever else the reference asks
    /// for. No file is needed once it is loaded.
    [<TestCase("System.Private.CoreLib", 0)>]
    [<TestCase("system.private.corelib", 0)>]
    [<TestCase("System.Private.CoreLib.dll", 0)>]
    [<TestCase("System.Private.CoreLib", 0x10)>]
    [<TestCase("System.Private.CoreLib", 0x20)>]
    let ``a reference to any name of CoreLib binds CoreLib`` (simpleName : string, flags : int) : unit =
        let reference = reference simpleName (enum<AssemblyFlags> flags) ""

        let read, coreLib =
            bindReference HostImage.runtimeDirs reference (LoadedAssemblies.empty HostImage.nativeRuntime)

        coreLib.Name.Name |> shouldEqual "System.Private.CoreLib"
        (read.TryResolveReference reference).IsSome |> shouldEqual true

        let loaded = LoadedAssemblies.ofAssemblies HostImage.nativeRuntime [ coreLib ]
        let _, again = bindReference [] reference loaded
        Object.ReferenceEquals (again, coreLib) |> shouldEqual true

    /// The rest of the name rules CoreLib out, however CoreCLR folds the start of it.
    [<Test>]
    let ``a reference which only starts like CoreLib is looked for`` () : unit =
        let _, loggerFactory = LoggerFactory.makeTest ()

        AssemblyBinding.tryBindReference
            loggerFactory
            []
            (reference "System.Pr\u0131vate.CoreLib.Helpers" noFlags "")
            (LoadedAssemblies.empty HostImage.nativeRuntime)
        |> function
            | AssemblyBindResult.NotFound -> ()
            | AssemblyBindResult.Bound (_, bound) -> failwith $"bound %s{bound.DefinitionFullName}"

    /// An assembly may be registered without a probe, so nothing may have asked whether CoreCLR would
    /// load its image.
    [<Test>]
    let ``a reference to CoreLib does not bind a loaded reference assembly`` () : unit =
        let _, loggerFactory = LoggerFactory.makeTest ()

        let image =
            Roslyn.compileAssembly
                "System.Private.CoreLib"
                Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary
                []
                [
                    "[assembly: System.Runtime.CompilerServices.ReferenceAssembly] public class C { }"
                ]

        use stream = new MemoryStream (image)

        let loaded =
            LoadedAssemblies.ofAssemblies HostImage.nativeRuntime [ AssemblyApi.read loggerFactory None stream ]

        let e =
            Assert.Throws<Exception> (fun () ->
                bindReference [] (reference "System.Private.CoreLib.dll" noFlags "") loaded
                |> ignore<LoadedAssemblies * DumpedAssembly>
            )

        e.Message |> shouldContainText "is a reference assembly"

    /// CoreCLR on .NET 11 takes the name with a dotless i for CoreLib's.
    [<TestCase("System.Private.CoreLib.resources", "CoreLib's own satellite")>]
    [<TestCase("System.Pr\u0131vate.CoreLib.dll", "may take for CoreLib")>]
    let ``a reference to what may be CoreLib or its satellite is refused``
        (simpleName : string, reason : string)
        : unit
        =
        let reference = reference simpleName noFlags ""

        let e =
            Assert.Throws<Exception> (fun () ->
                bindReference HostImage.runtimeDirs reference (LoadedAssemblies.empty HostImage.nativeRuntime)
                |> ignore<LoadedAssemblies * DumpedAssembly>
            )

        e.Message |> shouldContainText reason

    /// Two references may have one display name and yet not bind alike: it leaves out the architecture
    /// (here x86) and reserved content types, and normalises some cultures to the neutral one. What one
    /// bound is no answer to the other.
    [<TestCase(0x20, "", "processor architecture")>]
    [<TestCase(0x400, "", "content type")>]
    [<TestCase(0, "C", "culture 'C'")>]
    [<TestCase(0, "und", "culture 'und'")>]
    let ``a reference is not answered by one of the same display name that binds otherwise``
        (flags : int, culture : string, reason : string)
        : unit
        =
        let plain = reference "System.Runtime" noFlags ""
        let odd = reference "System.Runtime" (enum<AssemblyFlags> flags) culture
        odd.FullName |> shouldEqual plain.FullName

        let assemblies, _ =
            bindReference HostImage.runtimeDirs plain (LoadedAssemblies.empty HostImage.nativeRuntime)

        (assemblies.TryResolveReference plain).IsSome |> shouldEqual true
        (assemblies.TryResolveReference odd).IsSome |> shouldEqual false

        let e =
            Assert.Throws<Exception> (fun () ->
                bindReference HostImage.runtimeDirs odd assemblies
                |> ignore<LoadedAssemblies * DumpedAssembly>
            )

        e.Message |> shouldContainText reason
