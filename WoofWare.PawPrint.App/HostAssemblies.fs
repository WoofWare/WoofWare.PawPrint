namespace WoofWare.PawPrint

open System
open System.IO
open System.Reflection
open System.Reflection.Metadata
open System.Reflection.PortableExecutable
open System.Text
open System.Text.RegularExpressions
open WoofWare.DotnetRuntimeLocator

/// Why the App cannot say which trusted platform assemblies a real host would give a guest.
[<RequireQualifiedAccess>]
type internal HostAssembliesError =
    /// A file or directory the host reads could not be read.
    | Unreadable of path : string * reason : string
    /// The application has no `deps.json`, which would be at `path`. A real host then trusts every
    /// assembly in the application's directory, by a listing which PawPrint does not reproduce.
    | NoDepsJson of path : string
    /// The frameworks the application runs on could not be resolved.
    | FrameworksUnresolved of reason : string
    /// The directory that should hold the application's runtime holds no CoreLib.
    | NoCoreLib of path : string
    /// The runtime the application runs on is not one PawPrint supports.
    | UnsupportedRuntime of UnsupportedRuntime
    /// The runtime is built for a platform whose host PawPrint does not model.
    | UnsupportedPlatform of native : NativeRuntimeMachine
    /// The installed runtime is built for the target `found`, as its `deps.json` names it, not for the
    /// portable runtime identifier `expected`, so its host may choose assets by other runtime
    /// identifiers.
    | NotPortable of found : string * expected : string
    /// These variables, by which a host chooses frameworks, are not in the launch's environment as
    /// they are in this process's, which is the one the frameworks are resolved in.
    | VariablesDiffer of names : string list
    /// `DOTNET_RUNTIME_ID` is set, so the host chooses assets for that runtime identifier.
    | RuntimeIdSet of value : string
    /// `HostPolicy.resolveTpa` refused the launch.
    | Refused of HostPolicyRefusal
    /// The CoreLib that CoreCLR would load is not the one the trusted platform assemblies name.
    | CoreClrMismatch of reason : string

/// The trusted platform assemblies a real host would launch a guest with: the filesystem and
/// environment reads which `HostPolicy.resolveTpa` needs.
///
/// A framework-dependent application is launched as `dotnet <app>.dll` launches it, and a
/// self-contained one as its own executable does.
[<RequireQualifiedAccess>]
module internal HostAssemblies =

    let private coreLibFileName : string = "System.Private.CoreLib.dll"

    let describe (error : HostAssembliesError) : string =
        match error with
        | HostAssembliesError.Unreadable (path, reason) -> $"%s{path} could not be read: %s{reason}"
        | HostAssembliesError.NoDepsJson path ->
            $"there is no %s{path}, which says which assemblies the application has. `dotnet build` and `dotnet publish` write it beside the application, unless GenerateDependencyFile is false."
        | HostAssembliesError.VariablesDiffer names ->
            $"the variables %A{names} choose the frameworks an application runs on, and PawPrint can only follow them as its own environment has them"
        | HostAssembliesError.FrameworksUnresolved reason ->
            $"the frameworks the application runs on could not be resolved: %s{reason}"
        | HostAssembliesError.NoCoreLib path -> $"there is no CoreLib at %s{path}"
        | HostAssembliesError.UnsupportedRuntime unsupported ->
            $"the CoreLib %s{unsupported.CoreLib} is .NET major %d{unsupported.FoundMajor}, which PawPrint does not support"
        | HostAssembliesError.UnsupportedPlatform native ->
            $"the application's runtime is built for %O{native}, whose host PawPrint does not model"
        | HostAssembliesError.NotPortable (found, expected) ->
            $"the installed runtime is built for %s{found}, not for the portable %s{expected}, so PawPrint cannot say which assets its host would choose"
        | HostAssembliesError.RuntimeIdSet value ->
            $"DOTNET_RUNTIME_ID is set to %s{value}, and PawPrint does not model a host told to use another runtime identifier. Unset it."
        | HostAssembliesError.Refused (HostPolicyRefusal.NotReproducible (HostPolicyUnreproducible.UnmodelledSettings settings)) ->
            $"these settings may make a real host look for assemblies outside the application and its frameworks, which PawPrint does not model: %A{settings}. Remove them."
        | HostAssembliesError.Refused (HostPolicyRefusal.HostWouldFail failure) ->
            $"a real host would fail to launch the application: %A{failure}"
        | HostAssembliesError.Refused (HostPolicyRefusal.NotReproducible reason) ->
            $"PawPrint cannot reproduce which assemblies a real host would launch the application with: %A{reason}"
        | HostAssembliesError.CoreClrMismatch reason ->
            $"the application's runtime is not laid out as PawPrint expects: %s{reason}"

    /// `read ()`, which reads the file `path`, or the refusal that says why it could not.
    ///
    /// Any exception is taken for such a refusal: the filesystem, the metadata reader and `read` itself
    /// each refuse what they cannot read in ways of their own.
    let private reading (path : string) (read : unit -> 'a) : Result<'a, HostAssembliesError> =
        // Asked of the path before anything opens it: opening a pipe waits for a writer, and a device
        // may have no end. Each says it holds nothing, as an empty file does, and no file read here
        // can be empty. A file whose target has no name to ask by is not opened either. Where there is
        // no file, `read` decides what that means.
        let target =
            if HostPath.exists path then
                HostPath.realPath path |> Result.map Some
            else
                Ok None

        match target with
        | Error reason -> Error (HostAssembliesError.Unreadable (path, reason))
        | Ok target ->

        try
            match target with
            | Some target when File.Exists target && FileInfo(target).Length = 0L ->
                Error (HostAssembliesError.Unreadable (path, "it is empty, or is not a regular file"))
            | _ -> Ok (read ())
        with e ->
            Error (HostAssembliesError.Unreadable (path, e.Message))

    /// The contents of the file `path`, or `None` if nothing is there.
    let private readIfExists (path : string) : Result<byte[] option, HostAssembliesError> =
        if HostPath.exists path then
            reading path (fun () -> Some (File.ReadAllBytes path))
        else
            Ok None

    /// The name and headers of the CoreLib at `path`. Nothing else is read: not the rest of the image,
    /// and not the symbols that may be beside it.
    let private coreLibOf (path : string) : Result<AssemblyName * PEImageHeaders, HostAssembliesError> =
        reading
            path
            (fun () ->
                use stream = File.OpenRead path
                use pe = new PEReader (stream)
                let name = pe.GetMetadataReader().GetAssemblyDefinition().GetAssemblyName ()

                if name.Name <> "System.Private.CoreLib" then
                    failwith $"it is the assembly %s{name.FullName}, not CoreLib"

                name, PEImageHeaders.ofReader name.FullName pe
            )

    /// The entry assembly at `path`, as its metadata names it.
    let private entryOf (path : string) : Result<HostPolicyEntry, HostAssembliesError> =
        reading
            path
            (fun () ->
                use stream = File.OpenRead path
                use pe = new PEReader (stream)
                let metadata = pe.GetMetadataReader ()
                let definition = metadata.GetAssemblyDefinition ()
                let culture = metadata.GetString definition.Culture

                {
                    Name = metadata.GetString definition.Name
                    Culture =
                        if AssemblyBinding.isNeutralCulture (Some culture) then
                            None
                        else
                            Some culture
                }
            )

    /// Whether a runtimeconfig with these contents may have a member named `name`. This errs towards
    /// saying so: it looks for the quoted name anywhere in the file, comments and values included,
    /// with JSON's `\u` escapes read.
    let internal mayName (name : string) (contents : byte[]) : bool =
        let text =
            Regex.Replace (
                Encoding.UTF8.GetString contents,
                @"\\u([0-9A-Fa-f]{4})",
                fun (m : Match) -> string<char> (char (Convert.ToInt32 (m.Groups.[1].Value, 16)))
            )

        text.Contains ("\"" + name + "\"", StringComparison.Ordinal)

    /// The frameworks a real host resolves for the application, highest level first, through the
    /// `dotnet` at `muxer`, or the one the locator finds. A self-contained application has none.
    let private frameworksOf
        (muxer : string option)
        (application : string)
        : Result<ResolvedFramework list, HostAssembliesError>
        =
        let resolved =
            try
                DotnetRuntime.ResolveFrameworksForDll (application, Option.toObj muxer)
                |> List.ofSeq
                |> Ok
            with e ->
                // It documents what it throws for an application it cannot launch, and throws others
                // when it cannot find or load hostfxr.
                Error (HostAssembliesError.FrameworksUnresolved e.Message)

        // The locator resolves nothing both for a self-contained application and for one whose
        // `frameworks` is an empty array, which the host launches as framework-dependent.
        let rec checkSelfContained (configs : string list) : Result<ResolvedFramework list, HostAssembliesError> =
            match configs with
            | [] -> Ok []
            | config :: rest ->
                match readIfExists config with
                | Error e -> Error e
                | Ok (Some contents) when mayName "frameworks" contents ->
                    Error (
                        HostAssembliesError.FrameworksUnresolved $"%s{config} has a list of frameworks which names none"
                    )
                | Ok _ -> checkSelfContained rest

        match resolved with
        | Ok [] ->
            checkSelfContained
                [
                    RuntimeConfig.pathForAssembly application
                    RuntimeConfig.devPathForAssembly application
                ]
        | resolved -> resolved

    /// The portable runtime identifier of a host built with `native`, and the platform which names
    /// its CoreCLR library.
    let private identifierOf
        (native : NativeRuntimeMachine)
        : Result<string * HostPolicyPlatform, HostAssembliesError>
        =
        let architecture =
            match native.Architecture with
            | NativeArchitecture.X64 -> "x64"
            | NativeArchitecture.Arm64 -> "arm64"

        match native.OperatingSystem with
        | NativeOperatingSystem.Linux -> Ok ($"linux-%s{architecture}", HostPolicyPlatform.Linux)
        | NativeOperatingSystem.Apple -> Ok ($"osx-%s{architecture}", HostPolicyPlatform.MacOS)
        | NativeOperatingSystem.FreeBSD
        | NativeOperatingSystem.OpenBSD
        | NativeOperatingSystem.NetBSD
        | NativeOperatingSystem.SunOS
        | NativeOperatingSystem.WithoutOverride -> Error (HostAssembliesError.UnsupportedPlatform native)

    /// The runtime identifiers which a portable host built for `identifier` (as `identifierOf`
    /// spells it) chooses assets by, most specific first (`s_host_rids`,
    /// `hostpolicy/deps_format.cpp`).
    let private identifiersOf (identifier : string) : string list =
        match identifier.Split '-' with
        | [| os ; architecture |] -> [ identifier ; os ; $"unix-%s{architecture}" ; "unix" ; "any" ]
        | _ -> failwith $"logic error: %s{identifier} is not an OS and an architecture"

    /// Whether `properties` set the host's switch `name`, in any case, to anything but `false`. The
    /// host takes only `true` as on, and one of the two switches only in its exact case.
    let private isOn (name : string) (properties : AppContextProperties list) : bool =
        properties
        |> Seq.collect (AppContextProperties.toMap >> Map.toSeq)
        |> Seq.exists (fun (key, value) ->
            String.Equals (key, name, StringComparison.OrdinalIgnoreCase)
            && not (String.Equals (value, "false", StringComparison.OrdinalIgnoreCase))
        )

    /// The settings that may make the host look beyond the application and its frameworks. A
    /// variable that gives one counts whatever it names, even if nothing is there.
    let private settingsOf
        (environment : string list)
        (properties : AppContextProperties)
        (application : string)
        (frameworks : ResolvedFramework list)
        : Result<HostPolicySettings, HostAssembliesError>
        =
        let variable (name : string) : string list =
            HostRuntimeConfig.environmentVariable name environment
            |> Option.filter (fun value -> value <> "")
            |> Option.toList

        // `<Directory>/<Name>.runtimeconfig.json` is spelled as the runtimeconfig of `<Name>.dll`.
        let configured =
            application
            :: (frameworks |> List.map (fun f -> Path.Combine (f.Directory, f.Name + ".dll")))

        let rec probingPaths (found : string list) (paths : string list) : Result<string list, HostAssembliesError> =
            match paths with
            | [] -> Ok (List.rev found)
            | path :: rest ->
                match readIfExists path with
                | Error e -> Error e
                | Ok (Some contents) when mayName "additionalProbingPaths" contents ->
                    probingPaths ($"additionalProbingPaths in %s{path}" :: found) rest
                | Ok _ -> probingPaths found rest

        let rec frameworkProperties
            (found : AppContextProperties list)
            (dlls : string list)
            : Result<AppContextProperties list, HostAssembliesError>
            =
            match dlls with
            | [] -> Ok found
            | dll :: rest ->
                let path = RuntimeConfig.pathForAssembly dll

                match reading path (fun () -> HostRuntimeConfig.tryForAssembly environment dll) with
                | Error e -> Error e
                | Ok (Error reason) -> Error (HostAssembliesError.Unreadable (path, reason))
                | Ok (Ok properties) -> frameworkProperties (properties :: found) rest

        configured
        |> List.collect (fun dll -> [ RuntimeConfig.pathForAssembly dll ; RuntimeConfig.devPathForAssembly dll ])
        |> probingPaths []
        |> Result.bind (fun probingPaths ->
            frameworkProperties [] (List.tail configured)
            |> Result.map (fun fromFrameworks -> probingPaths, properties :: fromFrameworks)
        )
        |> Result.map (fun (probingPaths, allProperties) ->
            // A framework's directory is `<root>/shared/<name>/<version>`, and the store is beside
            // the `dotnet` in `<root>`.
            let stores =
                frameworks
                |> List.map (fun f -> Path.GetFullPath (Path.Combine (f.Directory, "..", "..", "..", "store")))
                |> List.distinct
                |> List.filter HostPath.exists

            // Where .NET 10.0.15 and 11.0.0 were traced to look when the variable names nothing.
            let servicing =
                variable "CORE_SERVICING"
                @ ([ "/opt/coreservicing" ] |> List.filter HostPath.exists)

            {
                UseRidGraph = isOn "System.Runtime.Loader.UseRidGraph" allProperties
                SetAppPaths = isOn "Microsoft.NETCore.DotNetHostPolicy.SetAppPaths" allProperties
                AdditionalProbingPaths = probingPaths
                AdditionalDepsJsons = variable "DOTNET_ADDITIONAL_DEPS"
                SharedStores = variable "DOTNET_SHARED_STORE" @ stores
                ServicingDirectory = List.tryHead servicing
            }
        )

    /// The check which `HostPolicyResolution.CoreClr` asks of a caller that can see links, and that
    /// the CoreLib is `classified`, the file whose runtime and platform the resolution assumed.
    let private checkCoreClr
        (platform : HostPolicyPlatform)
        (classified : string)
        (resolution : HostPolicyResolution)
        : Result<TrustedPlatformAssemblies, HostAssembliesError>
        =
        let libraryName =
            match platform with
            | HostPolicyPlatform.Linux -> "libcoreclr.so"
            | HostPolicyPlatform.MacOS -> "libcoreclr.dylib"

        let beside (path : string) (name : string) : string =
            Path.Combine (nonNull (Path.GetDirectoryName path), name)

        let mismatch (reason : string) : Result<TrustedPlatformAssemblies, HostAssembliesError> =
            Error (HostAssembliesError.CoreClrMismatch reason)

        match HostPath.realPath resolution.CoreClr with
        | Error reason -> mismatch reason
        | Ok found when (beside found coreLibFileName).Contains ':' ->
            mismatch $"CoreCLR splits the path %s{beside found coreLibFileName} at its colon"
        | Ok found ->

        match HostPath.realPath (beside found libraryName) with
        | Error reason -> mismatch reason
        | Ok loaded when not (File.Exists loaded) ->
            mismatch $"the CoreCLR library %s{loaded} is a directory, which cannot be loaded"
        | Ok loaded ->

        match TrustedPlatformAssemblies.tryFindIgnoringCase "System.Private.CoreLib" resolution.Tpa with
        | None -> failwith "logic error: HostPolicy.resolveTpa gave a TPA without a CoreLib"
        | Some (_, named) ->

        match
            HostPath.realPath (beside loaded coreLibFileName), HostPath.realPath named, HostPath.realPath classified
        with
        | Error reason, _, _
        | _, Error reason, _
        | _, _, Error reason -> mismatch reason
        | Ok loaded, Ok named, Ok classified ->
            if loaded <> named then
                mismatch $"CoreCLR loads the CoreLib %s{loaded}, but the trusted platform assemblies name %s{named}"
            elif named <> classified then
                mismatch
                    $"the trusted platform assemblies name the CoreLib %s{named}, not the runtime's own, %s{classified}"
            else
                Ok resolution.Tpa

    /// The variables by which hostfxr chooses frameworks, which the locator reads from this process's
    /// environment (`DotnetRuntime.ResolveFrameworksForDll`).
    let internal variablesChoosingFrameworks : string list =
        [
            "DOTNET_ROLL_FORWARD"
            "DOTNET_ROLL_FORWARD_TO_PRERELEASE"
            "DOTNET_ROLL_FORWARD_ON_NO_CANDIDATE_FX"
            "DOTNET_DISABLE_RUNTIME_VERSIONS"
        ]

    /// No setting that makes the host look beyond the application and its frameworks.
    let noSettings : HostPolicySettings =
        {
            UseRidGraph = false
            SetAppPaths = false
            AdditionalProbingPaths = []
            AdditionalDepsJsons = []
            SharedStores = []
            ServicingDirectory = None
        }

    /// An application's entry assembly, and what its directory tells the host of the others.
    type Application =
        {
            /// The absolute path of the entry assembly.
            Path : string
            Manifest : HostPolicyAppManifest
        }

    /// What a host launches a guest with, as `resolveOn` finds it.
    type Resolved =
        {
            Resolution : HostPolicyResolution
            /// The platform of the runtime the guest runs on.
            Platform : HostPolicyPlatform
            /// The path of that runtime's CoreLib, which said what the runtime and its platform are.
            CoreLib : string
        }

    /// What the host that comes with a runtime launches a guest with, under `settings`. The guest is
    /// `application`, or, for `None`, an image held in memory, which has no files of its own. It runs
    /// on `frameworks`, highest level first, the last being the one that holds CoreLib; or, for an
    /// application with no frameworks, on the runtime in its own directory.
    ///
    /// The runtime need not be able to run on this machine: a caller that needs one that can makes
    /// the checks which `HostPolicyResolution.CoreClr` asks for.
    let resolveOn
        (settings : HostPolicySettings)
        (frameworks : ResolvedFramework list)
        (application : Application option)
        : Result<Resolved, HostAssembliesError>
        =
        // The host that computes the list comes with the runtime, so the runtime's CoreLib says
        // which host that is.
        let coreLibPath =
            match List.tryLast frameworks, application with
            | Some lowest, _ -> Path.Combine (lowest.Directory, coreLibFileName)
            | None, Some application -> Path.Combine (nonNull (Path.GetDirectoryName application.Path), coreLibFileName)
            | None, None -> failwith "logic error: an image held in memory has no runtime of its own"

        if not (File.Exists coreLibPath) then
            Error (HostAssembliesError.NoCoreLib coreLibPath)
        else

        match coreLibOf coreLibPath with
        | Error e -> Error e
        | Ok (coreLib, headers) ->

        let major = (nonNull coreLib.Version).Major

        match EmulatedRuntime.ofCoreLibMajor major with
        | None ->
            Error (
                HostAssembliesError.UnsupportedRuntime
                    {
                        CoreLib = coreLib.FullName
                        CoreLibPath = Some coreLibPath
                        FoundMajor = major
                    }
            )
        | Some runtime ->

        let native =
            match headers.ReadyToRunHeader with
            | None -> None
            | Some _ -> NativeRuntimeMachine.ofCoreLibMachine headers.Machine

        match native with
        | None ->
            Error (
                HostAssembliesError.Unreadable (
                    coreLibPath,
                    "it does not say which platform it was compiled for, as every shipped CoreLib does"
                )
            )
        | Some native ->

        match identifierOf native with
        | Error e -> Error e
        | Ok (identifier, platform) ->

        let rec read
            (found : HostPolicyFramework list)
            (rest : ResolvedFramework list)
            : Result<HostPolicyFramework list, HostAssembliesError>
            =
            match rest with
            | [] -> Ok (List.rev found)
            | framework :: rest ->
                match readIfExists (Path.Combine (framework.Directory, framework.Name + ".deps.json")) with
                | Error e -> Error e
                | Ok depsJson ->
                    let framework : HostPolicyFramework =
                        {
                            Name = framework.Name
                            Directory = framework.Directory
                            DepsJson = depsJson
                        }

                    read (framework :: found) rest

        let entry =
            match application with
            | None -> Ok None
            | Some application -> entryOf application.Path |> Result.map Some

        match entry, read [] frameworks with
        | Error e, _
        | _, Error e -> Error e
        | Ok entry, Ok frameworks ->

        let onDisk : HostPolicyAppDirectory option =
            application
            |> Option.map (fun application ->
                {
                    Directory = nonNull (Path.GetDirectoryName application.Path)
                    Manifest = application.Manifest
                    EntryFileName = nonNull (Path.GetFileName application.Path)
                }
            )

        let launch =
            match onDisk, List.rev frameworks with
            | None, [] -> failwith "logic error: an image held in memory has no runtime of its own"
            | Some directory, [] -> Ok (HostPolicyLaunch.SelfContained directory)
            | _, lowest :: higher ->
                // The host ships with the lowest framework, and was built for the same target. One not
                // built for the portable identifier, such as a musl build, has a list of its own.
                // `HostPolicy.resolveTpa` says what is wrong with a manifest that names no target.
                match lowest.DepsJson |> Option.map DepsJson.runtimeTarget with
                | Some (Ok target) when not (target.EndsWith ("/" + identifier, StringComparison.Ordinal)) ->
                    Error (HostAssembliesError.NotPortable (target, identifier))
                | _ ->
                    let application =
                        match onDisk with
                        | Some directory -> HostPolicyApplication.OnDisk directory
                        | None -> HostPolicyApplication.InMemory

                    HostPolicyLaunch.FrameworkDependent (application, identifiersOf identifier, List.rev higher, lowest)
                    |> Ok

        match launch with
        | Error e -> Error e
        | Ok launch ->

        HostPolicy.resolveTpa
            {
                Runtime = runtime
                Platform = platform
                Launch = launch
                Entry = entry
                Settings = settings
            }
        |> Result.mapError HostAssembliesError.Refused
        |> Result.map (fun resolution ->
            {
                Resolution = resolution
                Platform = platform
                CoreLib = coreLibPath
            }
        )

    /// The trusted platform assemblies a real host would give the application at `application`, an
    /// absolute path with its links resolved, or why PawPrint cannot say.
    ///
    /// `environment` (as `NAME=value` entries) is the one it is launched in, and `properties` what
    /// `HostRuntimeConfig.forAssembly environment application` gave.
    /// `muxer` is the `dotnet` that launches a framework-dependent application, or `None` for the
    /// one `DotnetRuntime.ResolveFrameworksForDll` finds. `environment` must agree with this process's own on
    /// `variablesChoosingFrameworks`.
    ///
    /// Settings that may make a host look for assemblies elsewhere are refused, not followed.
    let resolve
        (muxer : string option)
        (environment : string list)
        (properties : AppContextProperties)
        (application : string)
        : Result<TrustedPlatformAssemblies, HostAssembliesError>
        =
        match HostRuntimeConfig.environmentVariable "DOTNET_RUNTIME_ID" environment with
        | Some value when value <> "" -> Error (HostAssembliesError.RuntimeIdSet value)
        | _ ->

        let differing =
            variablesChoosingFrameworks
            |> List.filter (fun name ->
                HostRuntimeConfig.environmentVariable name environment
                <> Option.ofObj (Environment.GetEnvironmentVariable name)
            )

        if not differing.IsEmpty then
            Error (HostAssembliesError.VariablesDiffer differing)
        else

        match frameworksOf muxer application with
        | Error e -> Error e
        | Ok frameworks ->

        match settingsOf environment properties application frameworks with
        | Error e -> Error e
        | Ok settings ->

        let depsJson = Path.ChangeExtension (application, ".deps.json")

        match readIfExists depsJson with
        | Error e -> Error e
        | Ok None -> Error (HostAssembliesError.NoDepsJson depsJson)
        | Ok (Some contents) ->

        {
            Path = application
            Manifest = HostPolicyAppManifest.DepsJson contents
        }
        |> Some
        |> resolveOn settings frameworks
        |> Result.bind (fun resolved -> checkCoreClr resolved.Platform resolved.CoreLib resolved.Resolution)
