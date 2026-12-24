namespace WoofWare.PawPrint

open System
open System.IO
open System.Reflection.Metadata
open System.Reflection.PortableExecutable
open System.Text
open System.Text.RegularExpressions
open Microsoft.Extensions.Logging
open WoofWare.DotnetRuntimeLocator

/// Why the App cannot say which trusted platform assemblies a real host would give a guest.
[<RequireQualifiedAccess>]
type internal HostAssembliesError =
    /// A file or directory the host reads could not be read.
    | Unreadable of path : string * reason : string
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

    /// `read ()`, which reads the file or directory `path`, or the refusal that says why it could not.
    ///
    /// Any exception is taken for such a refusal: the filesystem, the metadata reader and
    /// `Assembly.readFile` each refuse what they cannot read in ways of their own, and the last
    /// throws no particular type.
    let private reading (path : string) (read : unit -> 'a) : Result<'a, HostAssembliesError> =
        try
            Ok (read ())
        with e ->
            Error (HostAssembliesError.Unreadable (path, e.Message))

    /// The contents of the file `path`, or `None` if nothing is there.
    let private readIfExists (path : string) : Result<byte[] option, HostAssembliesError> =
        reading
            path
            (fun () ->
                try
                    Some (File.ReadAllBytes path)
                with
                | :? FileNotFoundException
                | :? DirectoryNotFoundException -> None
            )

    /// The simple name and culture (`None` if neutral) of the assembly at `path`, from its metadata.
    let private entryOf (path : string) : Result<string * string option, HostAssembliesError> =
        reading
            path
            (fun () ->
                use stream = File.OpenRead path
                use pe = new PEReader (stream)
                let metadata = pe.GetMetadataReader ()
                let definition = metadata.GetAssemblyDefinition ()
                let culture = metadata.GetString definition.Culture

                metadata.GetString definition.Name,
                (if AssemblyBinding.isNeutralCulture (Some culture) then
                     None
                 else
                     Some culture)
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
            with
            // What `ResolveFrameworksForDll` documents.
            | :? ArgumentException
            | :? FileNotFoundException
            | :? DirectoryNotFoundException
            | :? InvalidDataException
            | :? NotSupportedException as e -> Error (HostAssembliesError.FrameworksUnresolved e.Message)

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

    /// The names in `directory` as the host's `pal::readdir` lists them, which it does when the
    /// application has no `deps.json`: those of regular files and directories, links followed.
    ///
    /// No managed API tells a device, pipe or socket from an empty regular file, so an entry named as
    /// an assembly which is one or the other is refused. Any other entry's kind does not matter,
    /// since the host reads only assemblies from the listing.
    let private listing (directory : string) : Result<string list, HostAssembliesError> =
        let isAssembly (path : string) : bool =
            path.EndsWith (".dll", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith (".exe", StringComparison.OrdinalIgnoreCase)

        // .NET decodes the bytes of a name that are not UTF-8 as this, and then cannot open it.
        let isMisspelt (path : string) : bool =
            isAssembly path && path.Contains '\uFFFD'

        let isEmptyAssembly (path : string) : bool =
            isAssembly path
            && (
                match HostPath.realPath path with
                // A target whose name .NET cannot spell, so nothing can say what it is.
                | Error _ -> true
                | Ok target -> not (Directory.Exists target) && FileInfo(target).Length = 0L
            )

        reading directory (fun () -> Directory.EnumerateFileSystemEntries directory |> List.ofSeq)
        |> Result.bind (fun all ->
            match all |> List.tryFind isMisspelt with
            | Some misspelt ->
                Error (HostAssembliesError.Unreadable (misspelt, "its name is not UTF-8, so .NET cannot name it"))
            | None ->

            let entries = all |> List.filter HostPath.exists

            reading directory (fun () -> entries |> List.tryFind isEmptyAssembly)
            |> Result.bind (fun empty ->
                match empty with
                | Some empty ->
                    Error (
                        HostAssembliesError.Unreadable (
                            empty,
                            "it is empty, or not a regular file, and PawPrint cannot tell which, as the host does. Remove it."
                        )
                    )
                | None -> entries |> List.map (Path.GetFileName >> nonNull) |> List.sort |> Ok
            )
        )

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

    /// The trusted platform assemblies a real host would give the application at `application`, an
    /// absolute path with its links resolved, or why PawPrint cannot say.
    ///
    /// `environment` (as `NAME=value` entries) is the one it is launched in, and `properties` what
    /// `HostRuntimeConfig.forAssembly environment application` gave.
    /// `muxer` is the `dotnet` that launches a framework-dependent application, or `None` for the
    /// one `DotnetRuntime.ResolveFrameworksForDll` finds. That function reads this process's own
    /// `DOTNET_ROLL_FORWARD` variables, not `environment`'s.
    ///
    /// Settings that may make a host look for assemblies elsewhere are refused, not followed.
    let resolve
        (loggerFactory : ILoggerFactory)
        (muxer : string option)
        (environment : string list)
        (properties : AppContextProperties)
        (application : string)
        : Result<TrustedPlatformAssemblies, HostAssembliesError>
        =
        let directory = nonNull (Path.GetDirectoryName application)

        match HostRuntimeConfig.environmentVariable "DOTNET_RUNTIME_ID" environment with
        | Some value when value <> "" -> Error (HostAssembliesError.RuntimeIdSet value)
        | _ ->

        match entryOf application with
        | Error e -> Error e
        | Ok (entryName, entryCulture) ->

        match frameworksOf muxer application with
        | Error e -> Error e
        | Ok frameworks ->

        // The host that computes the list comes with the runtime, so the runtime's CoreLib says
        // which host that is.
        let coreLibPath =
            match List.tryLast frameworks with
            | Some lowest -> Path.Combine (lowest.Directory, coreLibFileName)
            | None -> Path.Combine (directory, coreLibFileName)

        if not (File.Exists coreLibPath) then
            Error (HostAssembliesError.NoCoreLib coreLibPath)
        else

        let coreLib =
            reading coreLibPath (fun () -> Assembly.readFile loggerFactory coreLibPath)

        match coreLib with
        | Error e -> Error e
        | Ok coreLib ->

        match EmulatedRuntime.classify coreLib with
        | Error unsupported -> Error (HostAssembliesError.UnsupportedRuntime unsupported)
        | Ok runtime ->

        let native =
            match coreLib.PEImageHeaders.ReadyToRunHeader with
            | None -> None
            | Some _ -> NativeRuntimeMachine.ofCoreLibMachine coreLib.PEImageHeaders.Machine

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

        match settingsOf environment properties application frameworks with
        | Error e -> Error e
        | Ok settings ->

        let manifest =
            match readIfExists (Path.ChangeExtension (application, ".deps.json")) with
            | Error e -> Error e
            | Ok (Some contents) -> Ok (HostPolicyAppManifest.DepsJson contents)
            | Ok None ->
                listing directory
                |> Result.map (fun names ->
                    let library =
                        match platform with
                        | HostPolicyPlatform.Linux -> "libcoreclr.so"
                        | HostPolicyPlatform.MacOS -> "libcoreclr.dylib"

                    HostPolicyAppManifest.Listing (names, HostPath.exists (Path.Combine (directory, library)))
                )

        match manifest with
        | Error e -> Error e
        | Ok manifest ->

        let appDirectory : HostPolicyAppDirectory =
            {
                Directory = directory
                Manifest = manifest
                EntryFileName = nonNull (Path.GetFileName application)
            }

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

        let launch =
            match read [] frameworks with
            | Error e -> Error e
            | Ok [] -> Ok (HostPolicyLaunch.SelfContained appDirectory)
            | Ok read ->
                let lowest = List.last read

                // The host ships with the lowest framework, and was built for the same target. One not
                // built for the portable identifier, such as a musl build, has a list of its own.
                // `HostPolicy.resolveTpa` says what is wrong with a manifest that names no target.
                match lowest.DepsJson |> Option.map DepsJson.runtimeTarget with
                | Some (Ok target) when not (target.EndsWith ("/" + identifier, StringComparison.Ordinal)) ->
                    Error (HostAssembliesError.NotPortable (target, identifier))
                | _ ->
                    HostPolicyLaunch.FrameworkDependent (
                        HostPolicyApplication.OnDisk appDirectory,
                        identifiersOf identifier,
                        List.take (read.Length - 1) read,
                        lowest
                    )
                    |> Ok

        match launch with
        | Error e -> Error e
        | Ok launch ->

        HostPolicy.resolveTpa
            {
                Runtime = runtime
                Platform = platform
                Launch = launch
                EntryAssemblyName = entryName
                EntryAssemblyCulture = entryCulture
                Settings = settings
            }
        |> Result.mapError HostAssembliesError.Refused
        |> Result.bind (checkCoreClr platform coreLibPath)
