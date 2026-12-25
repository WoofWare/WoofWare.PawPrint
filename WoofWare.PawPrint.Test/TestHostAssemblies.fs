namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.Text
open System.Text.Json.Nodes
open FsUnitTyped
open Microsoft.CodeAnalysis
open NUnit.Framework
open WoofWare.PawPrint

/// What `HostAssemblies.resolve` refuses. `TestHostPolicyRealHost` checks what it gives against the
/// real host.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestHostAssemblies =

    let private guestName : string = "HostAssembliesGuest"

    let private guestImage : Lazy<byte[]> =
        lazy
            (Roslyn.compileOptimizedAssembly
                guestName
                OutputKind.ConsoleApplication
                [ "public static class Program { public static int Main() => 0; }" ])

    let private runtimeConfig (options : string) : string =
        let version = Path.GetFileName (FrameworkUnderTest.sharedFrameworkDirectory ())
        let tfm = "net" + version.Substring (0, version.IndexOf '.') + ".0"

        $"""{{"runtimeOptions":{{"tfm":"%s{tfm}","rollForward":"Disable","framework":{{"name":"Microsoft.NETCore.App","version":"%s{version}"}}%s{options}}}}}"""

    /// The `deps.json` of a guest whose directory holds the assemblies `files` too, and the native
    /// library `native`, if any.
    let private depsJson (files : string list) (native : string option) : string =
        let object (members : (string * JsonNode) list) : JsonNode =
            let o = JsonObject ()

            for name, value in members do
                o.Add (name, value)

            o :> JsonNode

        let value (v : 'a) : JsonNode = JsonValue.Create<'a> v :> JsonNode

        let assets (names : string list) : JsonNode =
            names |> List.map (fun name -> name, object []) |> object

        let library = guestName + "/1.0.0"

        let target =
            [
                "runtime", assets (guestName + ".dll" :: files)
                match native with
                | Some native -> "native", assets [ native ]
                | None -> ()
            ]

        object
            [
                "runtimeTarget", object [ "name", value "T/r" ; "signature", value "" ]
                "targets", object [ "T/r", object [ library, object target ] ]
                "libraries",
                object
                    [
                        library, object [ "type", value "project" ; "serviceable", value false ; "sha512", value "" ]
                    ]
            ]
        |> _.ToJsonString()

    /// An application, and a directory for what a test puts elsewhere.
    type private Launch =
        {
            Application : string
            Elsewhere : string
        }

    let private withLaunch (options : string) (body : Launch -> unit) : unit =
        HostPlatform.onUnixHost
        <| fun _ ->

            for place in
                [
                    Path.Combine (Path.GetDirectoryName RealRuntime.muxerPath, "store")
                    "/opt/coreservicing"
                ] do
                if Path.Exists place then
                    Assert.Inconclusive $"%s{place} exists, so the App refuses every launch on this machine."

            if not InheritedFrameworkChoice.set.IsEmpty then
                Assert.Inconclusive
                    $"%A{InheritedFrameworkChoice.set} are set, so the App may not run a launch on the framework it names."

            let root = Directory.CreateTempSubdirectory "pawprint-host-assemblies-"

            try
                let root' = FrameworkUnderTest.resolveLinks root.FullName
                let application = Path.Combine (root', "app", guestName + ".dll")
                let elsewhere = Path.Combine (root', "elsewhere")
                Directory.CreateDirectory elsewhere |> ignore<DirectoryInfo>

                Directory.CreateDirectory (Path.GetDirectoryName application)
                |> ignore<DirectoryInfo>

                File.WriteAllBytes (application, guestImage.Force ())
                File.WriteAllText (RuntimeConfig.pathForAssembly application, runtimeConfig options)
                File.WriteAllText (Path.ChangeExtension (application, ".deps.json"), depsJson [] None)

                body
                    {
                        Application = application
                        Elsewhere = elsewhere
                    }
            finally
                root.Delete true

    /// Resolve `launch` in an environment of `environment` and then `InheritedFrameworkChoice.environment`.
    let private resolveThrough
        (muxer : string)
        (environment : string list)
        (launch : Launch)
        : Result<TrustedPlatformAssemblies, HostAssembliesError>
        =
        let environment = environment @ InheritedFrameworkChoice.environment

        HostAssemblies.resolve
            (Some muxer)
            environment
            (HostRuntimeConfig.forAssembly environment launch.Application)
            launch.Application

    let private resolve : string list -> Launch -> Result<TrustedPlatformAssemblies, HostAssembliesError> =
        resolveThrough RealRuntime.muxerPath

    /// Make `launch` a self-contained application on the runtime pack in `pack`, whose CoreCLR
    /// library, named `library`, the caller supplies.
    let private containPack (pack : string) (library : string) (launch : Launch) : unit =
        let directory = Path.GetDirectoryName launch.Application
        let files = Directory.GetFiles (pack, "*.dll") |> List.ofArray

        for file in files do
            File.Copy (file, Path.Combine (directory, Path.GetFileName file))

        File.WriteAllText (
            Path.ChangeExtension (launch.Application, ".deps.json"),
            depsJson (files |> List.map Path.GetFileName) (Some library)
        )

        File.WriteAllText (
            RuntimeConfig.pathForAssembly launch.Application,
            """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.0"}]}}"""
        )

    let private refusedSettings
        (result : Result<TrustedPlatformAssemblies, HostAssembliesError>)
        : HostPolicySetting list
        =
        match result with
        | Error (HostAssembliesError.Refused (HostPolicyRefusal.NotReproducible (HostPolicyUnreproducible.UnmodelledSettings settings))) ->
            settings
        | other -> failwith $"expected a refusal of settings, got %A{other}"

    /// The control: what every other case changes one thing about.
    [<Test>]
    let ``An ordinary application resolves, itself and its framework both`` () : unit =
        withLaunch
            ""
            (fun launch ->
                match resolve [ "PATH=/usr/bin" ; "CORE_SERVICING=" ; "DOTNET_RUNTIME_ID=" ] launch with
                | Error e -> failwith (HostAssemblies.describe e)
                | Ok tpa ->
                    let paths = TrustedPlatformAssemblies.toMap tpa
                    paths.[guestName] |> shouldEqual launch.Application
                    paths |> Map.containsKey "System.Private.CoreLib" |> shouldEqual true
            )

    [<Test>]
    let ``Each variable that adds places to look is refused by its value`` () : unit =
        withLaunch
            ""
            (fun launch ->
                resolve [ "DOTNET_ADDITIONAL_DEPS=/nowhere" ] launch
                |> refusedSettings
                |> shouldEqual [ HostPolicySetting.AdditionalDepsJson "/nowhere" ]

                resolve [ "DOTNET_SHARED_STORE=/nowhere" ] launch
                |> refusedSettings
                |> shouldEqual [ HostPolicySetting.SharedStore "/nowhere" ]

                resolve [ "CORE_SERVICING=/nowhere" ] launch
                |> refusedSettings
                |> shouldEqual [ HostPolicySetting.ServicingDirectory "/nowhere" ]

                match resolve [ "DOTNET_RUNTIME_ID=alpine-x64" ] launch with
                | Error (HostAssembliesError.RuntimeIdSet "alpine-x64") -> ()
                | other -> failwith $"expected RuntimeIdSet, got %A{other}"
            )

    /// The host launches this as framework-dependent, on no framework, and fails.
    [<Test>]
    let ``An empty list of frameworks is not a self-contained application`` () : unit =
        withLaunch
            ""
            (fun launch ->
                File.WriteAllText (
                    RuntimeConfig.pathForAssembly launch.Application,
                    """{"runtimeOptions":{"frameworks":[]}}"""
                )

                match resolve [] launch with
                | Error (HostAssembliesError.FrameworksUnresolved _) -> ()
                | other -> failwith $"expected FrameworksUnresolved, got %A{other}"
            )

    /// In the main runtimeconfig, in the dev one, and with its name written in escapes.
    [<Test>]
    let ``Additional probing paths are refused wherever they are written`` () : unit =
        withLaunch
            ""","additionalProbingPaths":["/nowhere"]"""
            (fun launch -> resolve [] launch |> refusedSettings |> List.length |> shouldEqual 1)

        withLaunch
            ""
            (fun launch ->
                File.WriteAllText (
                    RuntimeConfig.devPathForAssembly launch.Application,
                    """{"runtimeOptions":{"\u0061dditionalProbingP\u0061ths":["/nowhere"]}}"""
                )

                resolve [] launch |> refusedSettings |> List.length |> shouldEqual 1
            )

    /// Whichever characters of the name are escaped, in either case of hex digit.
    [<Test>]
    let ``Every escaped spelling of additionalProbingPaths is seen`` () : unit =
        let name = "additionalProbingPaths"

        let property (escaped : bool list, upper : bool) : bool =
            let spelled =
                name
                |> Seq.mapi (fun i c ->
                    match List.tryItem i escaped with
                    | Some true ->
                        let hex = (int c).ToString (if upper then "X4" else "x4")
                        $"\\u%s{hex}"
                    | _ -> string<char> c
                )
                |> String.concat ""

            HostAssemblies.mayName name (Encoding.UTF8.GetBytes $"""{{"%s{spelled}":[]}}""")

        FsCheck.Check.QuickThrowOnFailure property

        HostAssemblies.mayName name (Encoding.UTF8.GetBytes (runtimeConfig ""))
        |> shouldEqual false

    [<Test>]
    let ``The host's switches are refused when on, and not when off`` () : unit =
        let withSwitch (name : string) (value : string) (body : Result<unit, HostAssembliesError> -> unit) : unit =
            withLaunch
                $""","configProperties":{{"%s{name}":%s{value}}}"""
                (fun launch -> resolve [] launch |> Result.map ignore<TrustedPlatformAssemblies> |> body)

        let refusedAs (expected : HostPolicyUnreproducible) (result : Result<unit, HostAssembliesError>) : unit =
            match result with
            | Error (HostAssembliesError.Refused (HostPolicyRefusal.NotReproducible reason)) when reason = expected ->
                ()
            | other -> failwith $"expected %A{expected}, got %A{other}"

        let accepted (result : Result<unit, HostAssembliesError>) : unit =
            match result with
            | Ok () -> ()
            | Error e -> failwith (HostAssemblies.describe e)

        withSwitch "System.Runtime.Loader.UseRidGraph" "true" (refusedAs HostPolicyUnreproducible.UsesRidGraph)
        withSwitch "System.Runtime.Loader.UseRidGraph" "false" accepted

        withSwitch
            "microsoft.netcore.dotnethostpolicy.setapppaths"
            "\"TRUE\""
            (refusedAs HostPolicyUnreproducible.SetsAppPaths)

        withSwitch "Microsoft.NETCore.DotNetHostPolicy.SetAppPaths" "false" accepted

    [<Test>]
    let ``An application with no deps.json, or an empty one, is refused`` () : unit =
        withLaunch
            ""
            (fun launch ->
                let deps = Path.ChangeExtension (launch.Application, ".deps.json")
                File.Delete deps

                match resolve [] launch with
                | Error (HostAssembliesError.NoDepsJson path) -> path |> shouldEqual deps
                | other -> failwith $"expected NoDepsJson, got %A{other}"

                // A link to nothing is nothing; a link to a device is not read to its end.
                File.CreateSymbolicLink (deps, deps + ".nowhere") |> ignore<FileSystemInfo>

                match resolve [] launch with
                | Error (HostAssembliesError.NoDepsJson path) -> path |> shouldEqual deps
                | other -> failwith $"expected NoDepsJson, got %A{other}"

                File.Delete deps
                File.CreateSymbolicLink (deps, "/dev/zero") |> ignore<FileSystemInfo>

                match resolve [] launch with
                | Error (HostAssembliesError.Unreadable (path, _)) -> path |> shouldEqual deps
                | other -> failwith $"expected Unreadable, got %A{other}"
            )

    /// A link's target can have a name the App cannot ask about: here, a path longer than `realpath`
    /// gives, which can still be opened through links along the way. What the App cannot tell is a
    /// regular file, it does not open.
    [<Test>]
    let ``A deps.json whose target cannot be named is refused`` () : unit =
        withLaunch
            ""
            (fun launch ->
                let deps = Path.ChangeExtension (launch.Application, ".deps.json")

                // Each layer is a directory 449 characters below the last, and a short link to it. Both
                // platforms refuse a path of more than 4096 characters, and macOS one that passes 1024
                // while a link in it is followed.
                let segments = List.init 3 (fun i -> String.replicate 149 (string<int> i))
                let below = String.concat "/" segments

                let layers =
                    ((launch.Elsewhere, []), [ 1..10 ])
                    ||> List.fold (fun (directory, made) _ ->
                        Directory.CreateDirectory (Path.Combine (directory, below))
                        |> ignore<DirectoryInfo>

                        let link = Path.Combine (directory, "l")
                        File.CreateSymbolicLink (link, below) |> ignore<FileSystemInfo>
                        link, directory :: made
                    )

                let deepest, made = layers

                try
                    let target = Path.Combine (deepest, "target.json")
                    File.Move (deps, target)
                    File.CreateSymbolicLink (deps, target) |> ignore<FileSystemInfo>
                    File.ReadAllText deps |> shouldEqual (depsJson [] None)

                    match resolve [] launch with
                    | Error (HostAssembliesError.Unreadable (path, _)) -> path |> shouldEqual deps
                    | other -> failwith $"expected Unreadable, got %A{other}"
                finally
                    // From the deepest up, since the paths from the top are too long to delete by.
                    for directory in made do
                        Directory.Delete (Path.Combine (directory, segments.[0]), true)
            )

    /// The frameworks are resolved in this process's environment.
    [<Test>]
    let ``Variables that choose frameworks must be as this process has them`` () : unit =
        withLaunch
            ""
            (fun launch ->
                for name in HostAssemblies.variablesChoosingFrameworks do
                    let policies = [ "LatestMajor" ; "LatestMinor" ]

                    // The first entry of a name is the one that counts.
                    let other =
                        policies
                        |> List.find (fun value -> Environment.GetEnvironmentVariable name <> value)

                    match resolve [ $"%s{name}=%s{other}" ] launch with
                    | Error (HostAssembliesError.VariablesDiffer names) -> names |> shouldEqual [ name ]
                    | other -> failwith $"expected VariablesDiffer, got %A{other}"
            )

    [<Test>]
    let ``An application with no runtimeconfig is refused`` () : unit =
        withLaunch
            ""
            (fun launch ->
                File.Delete (RuntimeConfig.pathForAssembly launch.Application)

                match resolve [] launch with
                | Error (HostAssembliesError.FrameworksUnresolved _) -> ()
                | other -> failwith $"expected FrameworksUnresolved, got %A{other}"
            )

    [<Test>]
    let ``A runtimeconfig that cannot be read is refused`` () : unit =
        withLaunch
            ""
            (fun launch ->
                File.WriteAllText (RuntimeConfig.pathForAssembly launch.Application, """{"runtimeOptions":{}}""")
                let dev = RuntimeConfig.devPathForAssembly launch.Application
                File.WriteAllText (dev, """{"runtimeOptions":{}}""")
                File.SetUnixFileMode (dev, UnixFileMode.None)

                let readable =
                    try
                        File.ReadAllBytes dev |> ignore<byte[]>
                        true
                    with :? UnauthorizedAccessException ->
                        false

                if readable then
                    Assert.Ignore "permissions are not enforced for this user"

                match resolve [] launch with
                | Error (HostAssembliesError.Unreadable (path, _)) -> path |> shouldEqual dev
                | other -> failwith $"expected Unreadable, got %A{other}"
            )

    [<Test>]
    let ``A self-contained application without its runtime is refused`` () : unit =
        withLaunch
            ""
            (fun launch ->
                File.WriteAllText (
                    RuntimeConfig.pathForAssembly launch.Application,
                    """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.0"}]}}"""
                )

                match resolve [] launch with
                | Error (HostAssembliesError.NoCoreLib path) ->
                    path
                    |> shouldEqual (
                        Path.Combine (Path.GetDirectoryName launch.Application, "System.Private.CoreLib.dll")
                    )
                | other -> failwith $"expected NoCoreLib, got %A{other}"
            )

    /// A self-contained application is held to its own runtime's platform, not this machine's: the
    /// pinned pack of each flavour, laid out as such an application with a CoreCLR library of that
    /// platform's name, resolves on any host.
    [<Test>]
    let ``A self-contained application of either platform resolves on this one`` () : unit =
        for flavour, library in
            [
                WoofWare.PosixKernel.SimulatedUnixFlavour.Linux, "libcoreclr.so"
                WoofWare.PosixKernel.SimulatedUnixFlavour.Darwin, "libcoreclr.dylib"
            ] do
            let pack = FrameworkUnderTest.requireFrameworkPackDirectory flavour

            withLaunch
                ""
                (fun launch ->
                    let directory = Path.GetDirectoryName launch.Application

                    containPack pack library launch
                    File.WriteAllBytes (Path.Combine (directory, library), [||])

                    match resolve [] launch with
                    | Error e -> failwith $"%A{flavour}: %s{HostAssemblies.describe e}"
                    | Ok tpa ->
                        TrustedPlatformAssemblies.toMap tpa
                        |> Map.forall (fun _ path -> Path.GetDirectoryName path = directory)
                        |> shouldEqual true
                )

    /// The CoreLib is read to say what the runtime is, which its symbols have no part in.
    [<Test>]
    let ``A named pipe where CoreLib's symbols would be does not stop an application resolving`` () : unit =
        let pack =
            FrameworkUnderTest.requireFrameworkPackDirectory WoofWare.PosixKernel.SimulatedUnixFlavour.Linux

        withLaunch
            ""
            (fun launch ->
                let directory = Path.GetDirectoryName launch.Application
                containPack pack "libcoreclr.so" launch
                File.WriteAllBytes (Path.Combine (directory, "libcoreclr.so"), [||])

                let pipe = Path.Combine (directory, "System.Private.CoreLib.pdb")

                match UnopenedFifo.during pipe (fun () -> resolve [] launch) with
                | Error e -> failwith (HostAssemblies.describe e)
                | Ok _ -> ()
            )

    /// Text, an empty file, and an image that holds no metadata, which are not refused by the same
    /// exception.
    [<Test>]
    let ``A self-contained application whose CoreLib is not an assembly is refused`` () : unit =
        let withoutMetadata =
            let builder =
                Reflection.PortableExecutable.ManagedPEBuilder (
                    Reflection.PortableExecutable.PEHeaderBuilder (),
                    Reflection.Metadata.Ecma335.MetadataRootBuilder (Reflection.Metadata.Ecma335.MetadataBuilder ()),
                    Reflection.Metadata.BlobBuilder ()
                )

            let image = Reflection.Metadata.BlobBuilder ()
            builder.Serialize image |> ignore<Reflection.Metadata.BlobContentId>
            let image = image.ToArray ()

            // Zero the data directory's entry for the CLI header.
            use reader = new Reflection.PortableExecutable.PEReader (new MemoryStream (image))

            let optionalHeader = reader.PEHeaders.PEHeaderStartOffset

            let directories =
                match (nonNull reader.PEHeaders.PEHeader).Magic with
                | Reflection.PortableExecutable.PEMagic.PE32 -> optionalHeader + 96
                | Reflection.PortableExecutable.PEMagic.PE32Plus -> optionalHeader + 112
                | other -> failwith $"unexpected magic %O{other}"

            Array.fill image (directories + 14 * 8) 8 0uy
            image

        for contents in [ Encoding.UTF8.GetBytes "not an assembly" ; [||] ; withoutMetadata ] do
            withLaunch
                ""
                (fun launch ->
                    let coreLib =
                        Path.Combine (Path.GetDirectoryName launch.Application, "System.Private.CoreLib.dll")

                    File.WriteAllBytes (coreLib, contents)

                    File.WriteAllText (
                        RuntimeConfig.pathForAssembly launch.Application,
                        """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.0"}]}}"""
                    )

                    match resolve [] launch with
                    | Error (HostAssembliesError.Unreadable (path, _)) -> path |> shouldEqual coreLib
                    | other -> failwith $"expected Unreadable, got %A{other}"
                )

    /// A device with no end stands for any file that would not finish being read.
    [<Test>]
    let ``A CoreLib that is a device is refused without reading it`` () : unit =
        withLaunch
            ""
            (fun launch ->
                let coreLib =
                    Path.Combine (Path.GetDirectoryName launch.Application, "System.Private.CoreLib.dll")

                File.CreateSymbolicLink (coreLib, "/dev/zero") |> ignore<FileSystemInfo>

                File.WriteAllText (
                    RuntimeConfig.pathForAssembly launch.Application,
                    """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.0"}]}}"""
                )

                match resolve [] launch with
                | Error (HostAssembliesError.Unreadable (path, _)) -> path |> shouldEqual coreLib
                | other -> failwith $"expected Unreadable, got %A{other}"
            )

    [<Test>]
    let ``A muxer that is no installation's is refused`` () : unit =
        withLaunch
            ""
            (fun launch ->
                let muxer = Path.Combine (launch.Elsewhere, "dotnet")
                File.WriteAllText (muxer, "not a muxer")

                match resolveThrough muxer [] launch with
                | Error (HostAssembliesError.FrameworksUnresolved _) -> ()
                | other -> failwith $"expected FrameworksUnresolved, got %A{other}"
            )

    /// The stub is an IL-only CoreLib of a supported version.
    [<Test>]
    let ``A CoreLib that names no platform is refused`` () : unit =
        withLaunch
            ""
            (fun launch ->
                let major = uint16 (EmulatedRuntime.major (FrameworkUnderTest.runtime ()))
                let coreLib = StubCoreLib.write major (Path.GetDirectoryName launch.Application)

                File.WriteAllText (
                    RuntimeConfig.pathForAssembly launch.Application,
                    """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.0"}]}}"""
                )

                match resolve [] launch with
                | Error (HostAssembliesError.Unreadable (path, _)) -> path |> shouldEqual coreLib
                | other -> failwith $"expected Unreadable, got %A{other}"
            )

    /// The `deps.json` puts CoreLib and the CoreCLR library, which agree with each other, somewhere
    /// other than the runtime whose platform and version decided how to read it.
    [<Test>]
    let ``A CoreLib other than the runtime's own is refused`` () : unit =
        let pack =
            FrameworkUnderTest.requireFrameworkPackDirectory WoofWare.PosixKernel.SimulatedUnixFlavour.Linux

        withLaunch
            ""
            (fun launch ->
                let directory = Path.GetDirectoryName launch.Application
                let elsewhere = Path.Combine (directory, "sub")
                Directory.CreateDirectory elsewhere |> ignore<DirectoryInfo>
                let coreLib = "System.Private.CoreLib.dll"

                for target in [ directory ; elsewhere ] do
                    File.Copy (Path.Combine (pack, coreLib), Path.Combine (target, coreLib))
                    File.WriteAllBytes (Path.Combine (target, "libcoreclr.so"), [| 0uy |])

                File.WriteAllText (
                    RuntimeConfig.pathForAssembly launch.Application,
                    """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.0"}]}}"""
                )

                File.WriteAllText (
                    Path.ChangeExtension (launch.Application, ".deps.json"),
                    """{"runtimeTarget":{"name":"T/r","signature":""},"targets":{"T/r":{"GUEST/1.0.0":{"runtime":{"GUEST.dll":{},"System.Private.CoreLib.dll":{"localPath":"sub/System.Private.CoreLib.dll"}},"native":{"libcoreclr.so":{"localPath":"sub/libcoreclr.so"}}}}},"libraries":{"GUEST/1.0.0":{"type":"project","serviceable":false,"sha512":""}}}"""
                        .Replace ("GUEST", guestName)
                )

                match resolve [] launch with
                | Error (HostAssembliesError.CoreClrMismatch reason) ->
                    reason |> shouldContainText "not the runtime's own"
                | other -> failwith $"expected CoreClrMismatch, got %A{other}"
            )

    /// CoreCLR loads the CoreLib beside the file its library's links lead to.
    [<Test>]
    let ``A CoreCLR library whose links lead to another CoreLib is refused`` () : unit =
        let flavour = WoofWare.PosixKernel.SimulatedUnixFlavour.Linux
        let pack = FrameworkUnderTest.requireFrameworkPackDirectory flavour

        withLaunch
            ""
            (fun launch ->
                let directory = Path.GetDirectoryName launch.Application

                containPack pack "libcoreclr.so" launch
                let coreLib = "System.Private.CoreLib.dll"
                File.WriteAllBytes (Path.Combine (launch.Elsewhere, "libcoreclr.so"), [||])
                File.Copy (Path.Combine (pack, coreLib), Path.Combine (launch.Elsewhere, coreLib))

                File.CreateSymbolicLink (
                    Path.Combine (directory, "libcoreclr.so"),
                    Path.Combine (launch.Elsewhere, "libcoreclr.so")
                )
                |> ignore<FileSystemInfo>

                match resolve [] launch with
                | Error (HostAssembliesError.CoreClrMismatch _) -> ()
                | other -> failwith $"expected CoreClrMismatch, got %A{other}"
            )

    /// The host finds the library, since it asks only whether the name exists, and cannot load it.
    [<Test>]
    let ``A directory named as the CoreCLR library is refused`` () : unit =
        let pack =
            FrameworkUnderTest.requireFrameworkPackDirectory WoofWare.PosixKernel.SimulatedUnixFlavour.Linux

        withLaunch
            ""
            (fun launch ->
                containPack pack "libcoreclr.so" launch

                Directory.CreateDirectory (Path.Combine (Path.GetDirectoryName launch.Application, "libcoreclr.so"))
                |> ignore<DirectoryInfo>

                match resolve [] launch with
                | Error (HostAssembliesError.CoreClrMismatch _) -> ()
                | other -> failwith $"expected CoreClrMismatch, got %A{other}"
            )

    /// Every assembly of the framework has the version and the headers of its CoreLib.
    [<Test>]
    let ``Another assembly of the framework in CoreLib's place is refused`` () : unit =
        let pack =
            FrameworkUnderTest.requireFrameworkPackDirectory WoofWare.PosixKernel.SimulatedUnixFlavour.Linux

        withLaunch
            ""
            (fun launch ->
                let directory = Path.GetDirectoryName launch.Application
                let coreLib = Path.Combine (directory, "System.Private.CoreLib.dll")
                containPack pack "libcoreclr.so" launch
                File.WriteAllBytes (Path.Combine (directory, "libcoreclr.so"), [||])
                File.Delete coreLib
                File.Copy (Path.Combine (pack, "System.Console.dll"), coreLib)

                match resolve [] launch with
                | Error (HostAssembliesError.Unreadable (path, _)) -> path |> shouldEqual coreLib
                | other -> failwith $"expected Unreadable, got %A{other}"
            )

    /// A copy of the installation whose `dotnet` runs the oracle, holding only the framework under
    /// test, so that a test can change it.
    let private copyInstallation (target : string) : string =
        let muxer = FrameworkUnderTest.resolveLinks RealRuntime.muxerPath
        let framework = FrameworkUnderTest.sharedFrameworkDirectory ()

        let root =
            framework
            |> Path.GetDirectoryName
            |> Path.GetDirectoryName
            |> Path.GetDirectoryName

        let rec copy (source : string) (destination : string) : unit =
            Directory.CreateDirectory destination |> ignore<DirectoryInfo>

            for file in Directory.GetFiles source do
                let copied = Path.Combine (destination, Path.GetFileName file)
                File.Copy (file, copied)
                File.SetUnixFileMode (copied, File.GetUnixFileMode copied ||| UnixFileMode.UserWrite)

            for directory in Directory.GetDirectories source do
                copy directory (Path.Combine (destination, Path.GetFileName directory))

        copy (Path.Combine (root, "host")) (Path.Combine (target, "host"))

        copy framework (Path.Combine (target, "shared", "Microsoft.NETCore.App", Path.GetFileName framework))

        let copied = Path.Combine (target, "dotnet")
        File.Copy (muxer, copied)
        copied

    [<Test>]
    let ``What the installation itself sets is refused`` () : unit =
        withLaunch
            ""
            (fun launch ->
                let root = Path.Combine (launch.Elsewhere, "dotnet-root")
                let muxer = copyInstallation root
                let framework = Path.GetFileName (FrameworkUnderTest.sharedFrameworkDirectory ())

                // The control: the copy is an installation like the original.
                match resolveThrough muxer [] launch with
                | Error e -> failwith (HostAssemblies.describe e)
                | Ok tpa ->
                    (TrustedPlatformAssemblies.toMap tpa).["System.Private.CoreLib"].StartsWith root
                    |> shouldEqual true

                let store = Path.Combine (root, "store")
                Directory.CreateDirectory store |> ignore<DirectoryInfo>

                resolveThrough muxer [] launch
                |> refusedSettings
                |> shouldEqual [ HostPolicySetting.SharedStore store ]

                Directory.Delete store

                let config =
                    Path.Combine (
                        root,
                        "shared",
                        "Microsoft.NETCore.App",
                        framework,
                        "Microsoft.NETCore.App.runtimeconfig.json"
                    )

                File.WriteAllText (config, """{"runtimeOptions":{"additionalProbingPaths":["/nowhere"]}}""")

                resolveThrough muxer [] launch
                |> refusedSettings
                |> List.length
                |> shouldEqual 1

                File.WriteAllText (
                    config,
                    """{"runtimeOptions":{"configProperties":{"System.Runtime.Loader.UseRidGraph":true}}}"""
                )

                match resolveThrough muxer [] launch with
                | Error (HostAssembliesError.Refused (HostPolicyRefusal.NotReproducible HostPolicyUnreproducible.UsesRidGraph)) ->
                    ()
                | other -> failwith $"expected UsesRidGraph, got %A{other}"

                // The host refuses this launch, as it does an application's own `APP_PATHS`.
                File.WriteAllText (config, """{"runtimeOptions":{"configProperties":{"APP_PATHS":"/nowhere"}}}""")

                match resolveThrough muxer [] launch with
                | Error (HostAssembliesError.Unreadable (path, _)) -> path |> shouldEqual config
                | other -> failwith $"expected Unreadable, got %A{other}"

                // A framework need have no runtimeconfig.
                File.Delete config

                match resolveThrough muxer [] launch with
                | Error e -> failwith (HostAssemblies.describe e)
                | Ok _ -> ()

                // A build for one distribution, whose host prefers that distribution's assets.
                File.WriteAllText (config, """{"runtimeOptions":{}}""")
                let deps = Path.ChangeExtension (Path.ChangeExtension (config, null), ".deps.json")
                let contents = File.ReadAllText deps

                // The host skips a byte order mark.
                File.WriteAllText (deps, contents, UTF8Encoding true)

                match resolveThrough muxer [] launch with
                | Error e -> failwith (HostAssemblies.describe e)
                | Ok _ -> ()

                let name = Text.RegularExpressions.Regex "(\"name\": *\"[^\"/]*)/[^\"]*\""
                File.WriteAllText (deps, name.Replace (contents, "$1/fedora.39-x64\"", 1))

                match resolveThrough muxer [] launch with
                | Error (HostAssembliesError.NotPortable (found, _)) -> found |> shouldContainText "/fedora.39-x64"
                | other -> failwith $"expected NotPortable, got %A{other}"
            )
