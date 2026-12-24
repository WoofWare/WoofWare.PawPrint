namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.Text
open FsUnitTyped
open Microsoft.CodeAnalysis
open Microsoft.Extensions.Logging.Abstractions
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

    /// An application, with no `deps.json`, launched in a directory of its own.
    type private Launch =
        {
            Application : string
            WorkingDirectory : string
        }

    let private withLaunch (options : string) (body : Launch -> unit) : unit =
        let root = Directory.CreateTempSubdirectory "pawprint-host-assemblies-"

        try
            let root' = FrameworkUnderTest.resolveLinks root.FullName
            let application = Path.Combine (root', "app", guestName + ".dll")
            let workingDirectory = Path.Combine (root', "work")
            Directory.CreateDirectory workingDirectory |> ignore<DirectoryInfo>

            Directory.CreateDirectory (Path.GetDirectoryName application)
            |> ignore<DirectoryInfo>

            File.WriteAllBytes (application, guestImage.Force ())
            File.WriteAllText (RuntimeConfig.pathForAssembly application, runtimeConfig options)

            body
                {
                    Application = application
                    WorkingDirectory = workingDirectory
                }
        finally
            root.Delete true

    let private resolveThrough
        (muxer : string)
        (environment : string list)
        (launch : Launch)
        : Result<TrustedPlatformAssemblies, HostAssembliesError>
        =
        HostAssemblies.resolve
            NullLoggerFactory.Instance
            (Some muxer)
            environment
            launch.WorkingDirectory
            (HostRuntimeConfig.forAssembly environment launch.Application)
            launch.Application

    let private resolve : string list -> Launch -> Result<TrustedPlatformAssemblies, HostAssembliesError> =
        resolveThrough RealRuntime.muxerPath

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

    [<Test>]
    let ``A servicing directory under the working directory is refused`` () : unit =
        withLaunch
            ""
            (fun launch ->
                let servicing = Path.Combine (launch.WorkingDirectory, "opt", "coreservicing")
                Directory.CreateDirectory servicing |> ignore<DirectoryInfo>

                resolve [] launch
                |> refusedSettings
                |> shouldEqual [ HostPolicySetting.ServicingDirectory servicing ]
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

            HostAssemblies.mayAddProbingPaths (Encoding.UTF8.GetBytes $"""{{"%s{spelled}":[]}}""")

        FsCheck.Check.QuickThrowOnFailure property

        HostAssemblies.mayAddProbingPaths (Encoding.UTF8.GetBytes (runtimeConfig ""))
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

                    for file in Directory.GetFiles (pack, "*.dll") do
                        File.Copy (file, Path.Combine (directory, Path.GetFileName file))

                    File.WriteAllBytes (Path.Combine (directory, library), [||])

                    File.WriteAllText (
                        RuntimeConfig.pathForAssembly launch.Application,
                        """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.0"}]}}"""
                    )

                    match resolve [] launch with
                    | Error e -> failwith $"%A{flavour}: %s{HostAssemblies.describe e}"
                    | Ok tpa ->
                        TrustedPlatformAssemblies.toMap tpa
                        |> Map.forall (fun _ path -> Path.GetDirectoryName path = directory)
                        |> shouldEqual true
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

                for file in Directory.GetFiles (pack, "*.dll") do
                    File.Copy (file, Path.Combine (directory, Path.GetFileName file))

                let coreLib = "System.Private.CoreLib.dll"
                File.WriteAllBytes (Path.Combine (launch.WorkingDirectory, "libcoreclr.so"), [||])
                File.Copy (Path.Combine (pack, coreLib), Path.Combine (launch.WorkingDirectory, coreLib))

                File.CreateSymbolicLink (
                    Path.Combine (directory, "libcoreclr.so"),
                    Path.Combine (launch.WorkingDirectory, "libcoreclr.so")
                )
                |> ignore<FileSystemInfo>

                File.WriteAllText (
                    RuntimeConfig.pathForAssembly launch.Application,
                    """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.0"}]}}"""
                )

                match resolve [] launch with
                | Error (HostAssembliesError.CoreClrMismatch _) -> ()
                | other -> failwith $"expected CoreClrMismatch, got %A{other}"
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
                let root = Path.Combine (launch.WorkingDirectory, "dotnet-root")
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
            )
