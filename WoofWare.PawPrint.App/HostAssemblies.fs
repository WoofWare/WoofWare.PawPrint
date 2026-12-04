namespace WoofWare.PawPrint

open System
open System.IO
open System.Reflection.Metadata
open System.Reflection.PortableExecutable
open System.Runtime.InteropServices
open System.Text.Json
open WoofWare.DotnetRuntimeLocator

/// Why `HostAssemblies.forDll` gave no trusted platform assemblies.
[<RequireQualifiedAccess>]
type HostAssembliesError =
    /// The process runs on a platform whose host PawPrint does not model: anything but a portable
    /// Linux (glibc) or macOS runtime, named by its runtime identifier.
    | UnsupportedHost of runtimeIdentifier : string
    /// `DOTNET_RUNTIME_ID` is set. The host would select RID-specific assets for that RID first,
    /// which is not modelled.
    | RuntimeIdSet of value : string
    /// The DLL has no `runtimeconfig.json`. The host would launch it as self-contained, which
    /// PawPrint does not model without a runtimeconfig naming the runtime.
    | NoRuntimeConfig of path : string
    /// A file which the host reads cannot be read, or not as the host reads it.
    | Unreadable of path : string * reason : string
    /// `WoofWare.DotnetRuntimeLocator` did not resolve the frameworks: hostfxr would refuse the
    /// launch, or a setting is in effect which the locator does not model. `kind` is the name of
    /// the exception it threw.
    | FrameworksUnresolved of kind : string * message : string
    /// The `dotnet` the locator chose has no shared framework beside it, so the root a
    /// self-contained launch's shared store sits in cannot be told.
    | NoInstalledFrameworks
    /// The framework directories the locator reported, each of which should be
    /// `<root>/shared/<name>/<version>`, do not all lie so under one root, so the root the shared
    /// store sits in cannot be told.
    | FrameworkRootsDisagree of directories : string list
    /// The runtime the application runs on, by its version, is not one PawPrint supports.
    | UnsupportedRuntime of version : string
    /// `HostPolicy.resolveTpa` refused.
    | Refused of HostPolicyRefusal
    /// A runtimeconfig the host reads sets `APP_PATHS`, from which CoreCLR binds names as well as
    /// from the trusted platform assemblies.
    | AppPathsSet of value : string
    /// The CoreCLR library the host would load, or the CoreLib beside it, is not the one the
    /// trusted platform assemblies name (`HostPolicyResolution.CoreClr`).
    | CoreClrMismatch of reason : string

/// `Result`'s bind and return, for `HostAssemblies`.
type internal HostResultBuilder () =
    member _.Bind (r : Result<'a, 'e>, f : 'a -> Result<'b, 'e>) : Result<'b, 'e> = Result.bind f r
    member _.Return (x : 'a) : Result<'a, 'e> = Ok x
    member _.ReturnFrom (r : Result<'a, 'e>) : Result<'a, 'e> = r
    member _.Zero () : Result<unit, 'e> = Ok ()

/// The host reads of `WoofWare.PawPrint.App`: what it gathers from the filesystem and the
/// environment to compute, as the host would, the trusted platform assemblies a guest binds from
/// (`HostPolicy.resolveTpa`). It models launching the application as `dotnet app.dll`, through the
/// `dotnet` which `WoofWare.DotnetRuntimeLocator` chooses: `WOOFWARE_DOTNET_LOCATOR_DOTNET_EXE`, else
/// the first on `PATH`.
[<RequireQualifiedAccess>]
module HostAssemblies =

    let private result = HostResultBuilder ()

    [<DllImport("libc", SetLastError = true)>]
    extern int private access(string pathname, int mode)

    /// The remedy for a `dotnet` with no frameworks for the application, which a version manager's
    /// shim gives: the locator, as the host, cannot see through a script.
    let private shimRemedy : string =
        "One possible cause: the dotnet first on PATH forwards to another installation (a version manager's shim, for example), whose frameworks the locator cannot see through it; if so, set WOOFWARE_DOTNET_LOCATOR_DOTNET_EXE to the real dotnet executable. A framework which is really missing gives the same refusal."

    [<DllImport("libc", SetLastError = true)>]
    extern IntPtr private realpath(string path, IntPtr resolved)

    [<DllImport("libc")>]
    extern void private free(IntPtr pointer)

    /// Whether `path` names something, following links, as the host's `pal::file_exists` asks
    /// (`access (path, F_OK)`). A relative path is relative to the working directory.
    let exists (path : string) : bool = access (path, 0) = 0

    /// `path` with every link along it resolved, as the host's `pal::fullpath` gives it
    /// (`realpath`), or `None` if `realpath` fails, as it does for a path which does not exist.
    let realPath (path : string) : string option =
        let resolved = realpath (path, IntPtr.Zero)

        if resolved = IntPtr.Zero then
            None
        else
            try
                Marshal.PtrToStringUTF8 resolved |> Option.ofObj
            finally
                free resolved

    /// The RID list a portable host built for `runtimeIdentifier` selects RID-specific assets by,
    /// most specific first (`s_host_rids`, `hostpolicy/deps_format.cpp`), and the platform which
    /// names its CoreCLR library; or `None` for a runtime identifier whose host PawPrint does not
    /// model.
    let ridsFor (runtimeIdentifier : string) : (string list * HostPolicyPlatform) option =
        match runtimeIdentifier.Split '-' with
        | [| "osx" ; ("arm64" | "x64") as arch |] ->
            Some ([ $"osx-%s{arch}" ; "osx" ; $"unix-%s{arch}" ; "unix" ; "any" ], HostPolicyPlatform.MacOS)
        | [| "linux" ; ("arm64" | "x64") as arch |] ->
            Some ([ $"linux-%s{arch}" ; "linux" ; $"unix-%s{arch}" ; "unix" ; "any" ], HostPolicyPlatform.Linux)
        | _ -> None

    /// The architecture's name in the host's paths (`get_current_arch_name`).
    let private archName () : string =
        match RuntimeInformation.ProcessArchitecture with
        | Architecture.Arm64 -> "arm64"
        | Architecture.X64 -> "x64"
        | other -> failwith $"logic error: ridsFor admitted a host of architecture %O{other}"

    /// The host's RID list and platform, from this process's runtime identifier.
    let hostRids () : Result<string list * HostPolicyPlatform, HostAssembliesError> =
        match ridsFor RuntimeInformation.RuntimeIdentifier with
        | Some found -> Ok found
        | None -> Error (HostAssembliesError.UnsupportedHost RuntimeInformation.RuntimeIdentifier)

    /// The entry assembly as the image at `dllPath` names itself.
    let entryOf (dllPath : string) : Result<HostPolicyEntry, HostAssembliesError> =
        try
            use stream = File.OpenRead dllPath
            use pe = new PEReader (stream)
            let metadata = pe.GetMetadataReader ()
            let definition = metadata.GetAssemblyDefinition ()
            let culture = metadata.GetString definition.Culture

            Ok
                {
                    Name = metadata.GetString definition.Name
                    // `neutral`, in any case, is the neutral culture to CoreCLR.
                    Culture =
                        if AssemblyBinding.isNeutralCulture (Some culture) then
                            None
                        else
                            Some culture
                }
        with
        | :? IOException
        | :? UnauthorizedAccessException
        | :? BadImageFormatException
        | :? InvalidOperationException as e -> Error (HostAssembliesError.Unreadable (dllPath, e.Message))

    /// What `HostAssemblies` reads of a runtimeconfig's `runtimeOptions`, beyond its properties.
    type private ConfigOptions =
        {
            /// `additionalProbingPaths`: a string, or an array of strings.
            ProbingPaths : string list
            /// `tfm`, if it is a string.
            Tfm : string option
            /// The version of `Microsoft.NETCore.App` in `includedFrameworks`, if it names one.
            IncludedRuntimeVersion : string option
            /// Every member of `configProperties`, duplicates included, in document order: a
            /// string's value, or any other value's JSON text, as the host renders it, each name
            /// and value ending at NUL as the host's strings do.
            Properties : (string * string) list
            /// Why the host fails to parse the file, having read `Properties` first, if it does.
            HostParseFailure : string option
        }

    let private noOptions : ConfigOptions =
        {
            ProbingPaths = []
            Tfm = None
            IncludedRuntimeVersion = None
            Properties = []
            HostParseFailure = None
        }

    /// The `runtimeOptions` of the runtimeconfig `bytes`, read as hostfxr reads them: one UTF-8
    /// byte order mark skipped, comments allowed, and the first of two members of one name
    /// (`RuntimeConfig.parseRootValue`, `RuntimeConfig.tryFindFirstMember`). `Error` with
    /// `HostWouldReject` is a file the host cannot parse.
    let private optionsIn
        (path : string)
        (bytes : byte[])
        : Result<Result<ConfigOptions, RuntimeConfigError>, HostAssembliesError>
        =
        match RuntimeConfig.parseRootValue bytes with
        | Error e -> Ok (Error e)
        | Ok document ->

        use document = document
        let root = document.RootElement

        // `GetString` throws on a string which is not UTF-8, which the host does not validate.
        let undecodable =
            Error (HostAssembliesError.Unreadable (path, "a string in runtimeOptions is not UTF-8"))

        let stringOf (element : JsonElement) : string option =
            if element.ValueKind = JsonValueKind.String then
                Some (element.GetString ())
            else
                None

        try
            if root.ValueKind <> JsonValueKind.Object then
                Ok (Error (RuntimeConfigError.HostWouldReject "the root is not an object"))
            else

            match RuntimeConfig.tryFindFirstMember "runtimeOptions" root with
            | None -> Ok (Error (RuntimeConfigError.HostWouldReject "it has no runtimeOptions"))
            | Some options when options.ValueKind = JsonValueKind.Null -> Ok (Ok noOptions)
            | Some options when options.ValueKind <> JsonValueKind.Object ->
                Ok (Error (RuntimeConfigError.HostWouldReject "runtimeOptions is not an object"))
            | Some options ->

            let probing =
                match RuntimeConfig.tryFindFirstMember "additionalProbingPaths" options with
                | None -> Ok (Ok [])
                | Some value when value.ValueKind = JsonValueKind.String -> Ok (Ok [ value.GetString () ])
                | Some value when value.ValueKind = JsonValueKind.Array ->
                    let elements = value.EnumerateArray () |> List.ofSeq

                    match elements |> List.map stringOf with
                    | strings when List.forall Option.isSome strings -> Ok (Ok (List.choose id strings))
                    | _ ->
                        // The host calls `GetString` on each element unchecked.
                        Error (
                            HostAssembliesError.Unreadable (
                                path,
                                "additionalProbingPaths holds a value which is not a string"
                            )
                        )
                // The host logs this and fails to parse the file.
                | Some _ ->
                    Ok (
                        Error (
                            RuntimeConfigError.HostWouldReject "additionalProbingPaths is neither a string nor an array"
                        )
                    )

            let included =
                match RuntimeConfig.tryFindFirstMember "includedFrameworks" options with
                | Some frameworks when frameworks.ValueKind = JsonValueKind.Array ->
                    frameworks.EnumerateArray ()
                    |> Seq.tryPick (fun framework ->
                        if framework.ValueKind <> JsonValueKind.Object then
                            None
                        else
                            let name = RuntimeConfig.tryFindFirstMember "name" framework |> Option.bind stringOf

                            match name with
                            | Some "Microsoft.NETCore.App" ->
                                RuntimeConfig.tryFindFirstMember "version" framework |> Option.bind stringOf
                            | _ -> None
                    )
                | _ -> None

            // The host calls `GetObject` on `configProperties` unchecked.
            let properties =
                match RuntimeConfig.tryFindFirstMember "configProperties" options with
                | None -> Ok []
                | Some properties when properties.ValueKind = JsonValueKind.Object ->
                    properties.EnumerateObject ()
                    |> Seq.map (fun property ->
                        AppContextProperties.truncateAtNul property.Name,
                        (if property.Value.ValueKind = JsonValueKind.String then
                             AppContextProperties.truncateAtNul (property.Value.GetString ())
                         else
                             property.Value.GetRawText ())
                    )
                    |> List.ofSeq
                    |> Ok
                | Some _ -> Error (HostAssembliesError.Unreadable (path, "configProperties is not an object"))

            // `parse_opts` reads `configProperties`, then `additionalProbingPaths`, and stops
            // there if it rejects them.
            properties
            |> Result.bind (fun properties ->
                probing
                |> Result.map (fun probing ->
                    match probing with
                    | Ok probing ->
                        Ok
                            {
                                ProbingPaths = probing
                                Tfm = RuntimeConfig.tryFindFirstMember "tfm" options |> Option.bind stringOf
                                IncludedRuntimeVersion = included
                                Properties = properties
                                HostParseFailure = None
                            }
                    | Error (RuntimeConfigError.HostWouldReject reason) ->
                        Ok
                            { noOptions with
                                Properties = properties
                                HostParseFailure = Some reason
                            }
                    | Error e -> Error e
                )
            )
        with :? InvalidOperationException ->
            undecodable


    /// The bytes of `path`, or `None` if nothing is there, as the host's `file_exists` asks.
    let private readIfExists (path : string) : Result<byte[] option, HostAssembliesError> =
        if not (exists path) then
            Ok None
        else
            try
                Ok (Some (File.ReadAllBytes path))
            with
            | :? IOException
            | :? UnauthorizedAccessException as e -> Error (HostAssembliesError.Unreadable (path, e.Message))

    /// `append_path` (`hostmisc/utils.cpp`): `suffix` after `path`, with one `/` between them
    /// unless either side supplies it. Unlike `Path.Combine`, a suffix beginning with `/` does
    /// not replace the path.
    let private appendPath (path : string) (suffix : string) : string =
        if suffix = "" then
            path
        elif path = "" then
            suffix
        elif path.EndsWith '/' || suffix.StartsWith '/' then
            path + suffix
        else
            path + "/" + suffix

    /// Where the host looks for its fallback servicing directory, `opt/coreservicing`, which
    /// `pal::get_default_servicing_directory` (`hostmisc/pal.unix.cpp`) spells relative to the
    /// launch's working directory.
    [<RequireQualifiedAccess>]
    type ServicingFallback =
        /// Under the launch's working directory, an absolute path.
        | UnderWorkingDirectory of workingDirectory : string
        /// The caller knows that `opt/coreservicing` does not exist under the launch's working
        /// directory.
        | KnownAbsent

    /// The settings of decision 10 of the host-binding plan, as the host would find them.
    /// `environment` reads an environment variable; `muxerRoot`, when the application is launched
    /// through the `dotnet` muxer, is that muxer's directory; `servicingFallback` is where the
    /// host looks for its servicing directory when `CORE_SERVICING` names none that exists;
    /// `frameworkDependent` is whether the launch is, which alone reads `DOTNET_ADDITIONAL_DEPS`;
    /// `tfm` is the application's runtimeconfig's; `probingPaths` are the `additionalProbingPaths`
    /// of the runtimeconfigs the host reads; `properties` are every `configProperties` entry of
    /// those runtimeconfigs. Which of two values of one property wins depends on the launching
    /// hostfxr (.NET 10's takes the main runtimeconfig's over the dev one's, .NET 11's the first
    /// read, the dev one's), so a switch any of them sets on counts as on.
    let gatherSettings
        (environment : string -> string option)
        (muxerRoot : string option)
        (servicingFallback : ServicingFallback)
        (frameworkDependent : bool)
        (tfm : string option)
        (probingPaths : string list)
        (properties : (string * string) list)
        : HostPolicySettings
        =
        let arch = archName ()

        let isTrue (value : string) : bool =
            String.Equals (value, "true", StringComparison.OrdinalIgnoreCase)

        // `append_probe_fullpath` (`fxr/fx_muxer.cpp`): the path if it exists, else with its first
        // `|arch|/|tfm|` expanded, with the empty TFM if there is none, if that exists.
        let admitted (path : string) : string option =
            match realPath path with
            | Some full -> Some full
            | None ->
                let placeholder =
                    [ "|arch|\\|tfm|" ; "|arch|/|tfm|" ]
                    |> List.tryFind (fun p -> path.Contains (p, StringComparison.Ordinal))

                match placeholder with
                | Some placeholder ->
                    let at = path.IndexOf (placeholder, StringComparison.Ordinal)
                    let tfm = tfm |> Option.defaultValue ""

                    realPath (
                        path.Substring (0, at)
                        + $"%s{arch}/%s{tfm}"
                        + path.Substring (at + placeholder.Length)
                    )
                | None -> None

        // `shared_store::get_paths` (`hostpolicy/shared_store.cpp`), less the stores which do not
        // exist (`setup_shared_store_probes`). Old runtimeconfigs with no `tfm` have no store.
        let sharedStores =
            match tfm with
            | None
            | Some "" -> []
            | Some tfm ->
                [
                    match environment "DOTNET_SHARED_STORE" with
                    | None -> ()
                    | Some value ->
                        for token in value.Split ':' do
                            match realPath token with
                            | Some full -> yield appendPath (appendPath full arch) tfm
                            | None -> ()
                    match muxerRoot with
                    | Some root -> yield appendPath (appendPath (appendPath root "store") arch) tfm
                    | None -> ()
                ]
                |> List.filter exists

        // `pal::get_default_servicing_directory` (`hostmisc/pal.unix.cpp`).
        let servicing =
            let fromEnvironment =
                environment "CORE_SERVICING" |> Option.bind realPath |> Option.filter exists

            match fromEnvironment with
            | Some dir -> Some dir
            | None ->
                match servicingFallback with
                | ServicingFallback.KnownAbsent -> None
                | ServicingFallback.UnderWorkingDirectory workingDirectory ->
                    if not (workingDirectory.StartsWith '/') then
                        invalidArg (nameof servicingFallback) $"%s{workingDirectory} is not an absolute path"

                    // `append_path` of `opt` and then `coreservicing` to the empty string, which the
                    // host's existence check resolves against its working directory.
                    let fallback = appendPath (appendPath workingDirectory "opt") "coreservicing"
                    if exists fallback then Some fallback else None

        {
            UseRidGraph =
                properties
                |> List.exists (fun (key, value) -> key = "System.Runtime.Loader.UseRidGraph" && isTrue value)
            // The host compares this key ignoring case, and the last of several spellings wins in
            // an order PawPrint does not reproduce, so any spelling set to `true` counts.
            SetAppPaths =
                properties
                |> List.exists (fun (key, value) ->
                    String.Equals (
                        key,
                        "Microsoft.NETCore.DotNetHostPolicy.SetAppPaths",
                        StringComparison.OrdinalIgnoreCase
                    )
                    && isTrue value
                )
            AdditionalProbingPaths = probingPaths |> List.choose admitted
            // Any value at all: the host ignores a missing `.deps.json` file there, and searches
            // a directory for a framework's, which is not modelled either way.
            AdditionalDepsJsons =
                match environment "DOTNET_ADDITIONAL_DEPS" with
                | Some value when frameworkDependent && value <> "" -> [ value ]
                | _ -> []
            SharedStores = sharedStores
            ServicingDirectory = servicing
        }

    /// The check which `HostPolicyResolution.CoreClr` asks of a caller that can read the
    /// filesystem: the CoreCLR library of the platform's name is in the directory of the found
    /// library's real path; the CoreLib path the host appends there holds no `:`; and the CoreLib
    /// beside that library's real path is the trusted platform assemblies' file of that name.
    let checkCoreClr
        (platform : HostPolicyPlatform)
        (resolution : HostPolicyResolution)
        : Result<unit, HostAssembliesError>
        =
        let fixedName =
            match platform with
            | HostPolicyPlatform.Linux -> "libcoreclr.so"
            | HostPolicyPlatform.MacOS -> "libcoreclr.dylib"

        match realPath resolution.CoreClr with
        | None ->
            Error (HostAssembliesError.CoreClrMismatch $"the CoreCLR library %s{resolution.CoreClr} does not exist")
        | Some found ->
            let directory = Path.GetDirectoryName found
            let opened = Path.Combine (directory, fixedName)
            let appended = Path.Combine (directory, "System.Private.CoreLib.dll")

            if appended.Contains ':' then
                Error (
                    HostAssembliesError.CoreClrMismatch
                        $"the host appends %s{appended} to the trusted platform assemblies, which CoreCLR splits at ':'"
                )
            else

            match realPath opened with
            | None -> Error (HostAssembliesError.CoreClrMismatch $"the host opens %s{opened}, which does not exist")
            | Some loaded ->
                let beside =
                    realPath (Path.Combine (Path.GetDirectoryName loaded, "System.Private.CoreLib.dll"))

                let named =
                    TrustedPlatformAssemblies.tryFindIgnoringCase "System.Private.CoreLib" resolution.Tpa
                    |> Option.bind (snd >> realPath)

                match beside, named with
                | Some beside, Some named when beside = named -> Ok ()
                | _ ->
                    Error (
                        HostAssembliesError.CoreClrMismatch
                            $"CoreCLR loads the CoreLib beside %s{loaded} (%A{beside}), but the trusted platform assemblies name %A{named}"
                    )

    /// What `HostAssemblies` reads of the `runtimeOptions` of `path`: nothing if it does not
    /// exist, or if it is a dev runtimeconfig (`isDev`) the host cannot read or parse.
    let private optionsOf (isDev : bool) (path : string) : Result<ConfigOptions, HostAssembliesError> =
        match readIfExists path with
        | Error _ when isDev -> Ok noOptions
        | Error e -> Error e
        | Ok None -> Ok noOptions
        | Ok (Some bytes) ->
            match optionsIn path bytes with
            | Error e -> Error e
            | Ok (Ok options) ->
                match options.HostParseFailure with
                | None -> Ok options
                // A dev runtimeconfig the host fails to parse leaves what it read before failing.
                | Some _ when isDev -> Ok options
                | Some reason -> Error (HostAssembliesError.Unreadable (path, reason))
            | Ok (Error (RuntimeConfigError.HostWouldReject _)) when isDev -> Ok noOptions
            | Ok (Error e) -> Error (HostAssembliesError.Unreadable (path, e.Message))

    /// The supported runtime whose version is `version` (`10.0.14`, `11.0.0-rc.3.26522.148`).
    let private runtimeOf (version : string) : Result<EmulatedRuntime, HostAssembliesError> =
        let major =
            match version.IndexOf '.' with
            | -1 -> None
            | dot ->
                match Int32.TryParse (version.Substring (0, dot), Globalization.CultureInfo.InvariantCulture) with
                | true, major -> Some major
                | false, _ -> None

        match major |> Option.bind EmulatedRuntime.ofCoreLibMajor with
        | Some runtime -> Ok runtime
        | None -> Error (HostAssembliesError.UnsupportedRuntime version)

    /// The entries of `directory` the host's `pal::readdir` gives: regular files and directories,
    /// following links, and nothing a link fails to reach.
    /// A directory the host cannot open lists nothing.
    let listing (directory : string) : string list =
        try
            Directory.EnumerateFileSystemEntries directory
            |> Seq.filter (fun entry -> File.Exists entry || Directory.Exists entry)
            |> Seq.filter (fun entry -> isNull (FileInfo(entry).LinkTarget) || exists entry)
            |> Seq.map Path.GetFileName
            |> Seq.sort
            |> List.ofSeq
        with
        | :? UnauthorizedAccessException
        | :? IOException -> []

    /// `runtime_config_t::combine_properties`: the properties of each runtimeconfig in order, the
    /// application's first, the first of a name winning.
    let combineProperties (properties : (string * string) list) : (string * string) list =
        properties
        |> List.fold
            (fun (seen : Set<string>, kept : (string * string) list) (key, value) ->
                if seen.Contains key then
                    seen, kept
                else
                    seen.Add key, kept @ [ key, value ]
            )
            (Set.empty, [])
        |> snd

    /// The framework `name` in `directory`, as the host reads it: its `deps.json`, if it exists, and
    /// the `additionalProbingPaths` and every `configProperties` entry of its runtimeconfig and its
    /// dev runtimeconfig, the main one's first.
    let readFramework
        (name : string)
        (directory : string)
        : Result<HostPolicyFramework * string list * (string * string) list, HostAssembliesError>
        =
        let frameworkConfig = Path.Combine (directory, name + ".runtimeconfig.json")
        let frameworkDevConfig = Path.Combine (directory, name + ".runtimeconfig.dev.json")

        result {
            let! deps = readIfExists (Path.Combine (directory, name + ".deps.json"))
            let! options = optionsOf false frameworkConfig
            let! devOptions = optionsOf true frameworkDevConfig
            let probing = options.ProbingPaths @ devOptions.ProbingPaths
            // Which of the two wins depends on the launching hostfxr: see `gatherSettings`.
            let properties = options.Properties @ devOptions.Properties

            return
                {
                    Name = name
                    Directory = directory
                    DepsJson = deps
                },
                probing,
                properties
        }

    /// Fails when the merged runtimeconfig properties of a launch, the application's first, set
    /// `APP_PATHS`, which CoreCLR binds from as well as the trusted platform assemblies.
    let checkProperties (properties : (string * string) list) : Result<unit, HostAssembliesError> =
        match properties |> List.tryFind (fun (key, _) -> key = "APP_PATHS") with
        | Some (_, value) -> Error (HostAssembliesError.AppPathsSet value)
        | None -> Ok ()

    /// The dotnet root holding each of `frameworks`, a name, version and directory, when every
    /// directory is `<root>/shared/<name>/<version>` under one root: the directory of the muxer
    /// whose root it is, beside which `shared_store::get_paths` (`hostpolicy/shared_store.cpp`)
    /// looks for the shared store, since hostfxr on Unix lists only the frameworks of its own root.
    /// No frameworks is `NoInstalledFrameworks`; any other shape `FrameworkRootsDisagree`.
    let muxerRootOf (frameworks : (string * string * string) list) : Result<string, HostAssembliesError> =
        // The parent of `path` if `path`'s last component is `expected`.
        let parentNamed (expected : string) (path : string) : string option =
            if Path.GetFileName path = expected then
                Path.GetDirectoryName path |> Option.ofObj
            else
                None

        let rootOf (name : string, version : string, directory : string) : string option =
            Some directory
            |> Option.bind (parentNamed version)
            |> Option.bind (parentNamed name)
            |> Option.bind (parentNamed "shared")

        match frameworks with
        | [] -> Error HostAssembliesError.NoInstalledFrameworks
        | _ ->
            match frameworks |> List.map rootOf |> List.distinct with
            | [ Some root ] -> Ok root
            | _ ->
                Error (
                    HostAssembliesError.FrameworkRootsDisagree (
                        frameworks |> List.map (fun (_, _, directory) -> directory)
                    )
                )

    /// What `resolveFor` computes the trusted platform assemblies of.
    [<RequireQualifiedAccess>]
    type private Subject =
        /// The application at the DLL's path.
        | Dll
        /// An image held in memory, run on the frameworks the DLL's runtimeconfig names.
        | InMemory of entry : HostPolicyEntry option

    let private resolveFor
        (chosenMuxer : string option)
        (dllPath : string)
        (subject : Subject)
        : Result<TrustedPlatformAssemblies, HostAssembliesError>
        =
        let environment (name : string) : string option =
            match Environment.GetEnvironmentVariable name with
            | null
            | "" -> None
            | value -> Some value

        // The modelled `dotnet app.dll` runs in this process's working directory.
        let workingDirectory = Environment.CurrentDirectory

        result {
            let! rids, platform = hostRids ()

            do!
                match environment "DOTNET_RUNTIME_ID" with
                | Some value -> Error (HostAssembliesError.RuntimeIdSet value)
                | None -> Ok ()

            // hostfxr resolves links in the DLL's path before it looks for the runtimeconfig.
            let! dll =
                match realPath dllPath with
                | Some path -> Ok path
                | None -> Error (HostAssembliesError.Unreadable (dllPath, "the file does not exist"))

            let directory = Path.GetDirectoryName dll
            let entryFileName = Path.GetFileName dll
            let configPath = RuntimeConfig.pathForAssembly dll

            do!
                if exists configPath then
                    Ok ()
                else
                    Error (HostAssembliesError.NoRuntimeConfig configPath)

            let! mainOptions = optionsOf false configPath
            let! devOptions = optionsOf true (RuntimeConfig.devPathForAssembly dll)

            // The application's properties as the host refuses them; then every entry of both
            // files, for the switches.
            let! _ =
                HostRuntimeConfig.tryForAssembly dll
                |> Result.mapError (fun reason -> HostAssembliesError.Unreadable (configPath, reason))


            // hostfxr reads the dev runtimeconfig first, and the main one's tfm replaces it only
            // if there is one.
            let tfm = mainOptions.Tfm |> Option.orElse devOptions.Tfm

            let! entry =
                match subject with
                | Subject.Dll -> entryOf dll |> Result.map Some
                | Subject.InMemory entry -> Ok entry

            let manifest () =
                let depsPath =
                    Path.Combine (directory, Path.GetFileNameWithoutExtension entryFileName + ".deps.json")

                readIfExists depsPath
                |> Result.map (fun bytes ->
                    match bytes with
                    | Some bytes -> HostPolicyAppManifest.DepsJson bytes
                    | None ->
                        let coreClr =
                            match platform with
                            | HostPolicyPlatform.Linux -> "libcoreclr.so"
                            | HostPolicyPlatform.MacOS -> "libcoreclr.dylib"

                        HostPolicyAppManifest.Listing (listing directory, exists (Path.Combine (directory, coreClr)))
                )

            // An image held in memory has no application directory, so nothing of it is read.
            let! application =
                match subject with
                | Subject.InMemory _ -> Ok None
                | Subject.Dll ->
                    manifest ()
                    |> Result.map (fun manifest ->
                        Some
                            {
                                Directory = directory
                                Manifest = manifest
                                EntryFileName = entryFileName
                            }
                    )

            // The launch is `dotnet app.dll`, through the `dotnet` the locator chooses, unless the
            // caller chose one. The locator is given the path already resolved, so that it reads the
            // same file as the entry, the runtimeconfig and the manifest above.
            let! frameworks =
                try
                    DotnetRuntime.ResolveFrameworksForDll (dll, Option.toObj chosenMuxer)
                    |> List.ofSeq
                    |> Ok
                with
                | :? ArgumentException
                | :? FileNotFoundException
                | :? DirectoryNotFoundException
                | :? InvalidDataException
                | :? NotSupportedException as e ->
                    Error (HostAssembliesError.FrameworksUnresolved (e.GetType().Name, e.Message))

            // `shared_store::get_paths` asks for no store when the runtimeconfig names no TFM, so then
            // the muxer's root is not needed, and is not looked for.
            let needsMuxerRoot =
                match tfm with
                | None
                | Some "" -> false
                | Some _ -> true

            let! launch, muxerRoot, runtime, frameworkDependent, frameworkProbingPaths, frameworkProperties =
                match List.rev frameworks, application with
                | [], None ->
                    Error (
                        HostAssembliesError.Unreadable (
                            configPath,
                            "it names no framework, so it describes a self-contained application, which an image held in memory cannot be"
                        )
                    )
                | [], Some application ->
                    match mainOptions.IncludedRuntimeVersion with
                    | None ->
                        Error (
                            HostAssembliesError.Unreadable (
                                configPath,
                                "it names no framework, so the application is self-contained, and its includedFrameworks names no Microsoft.NETCore.App"
                            )
                        )
                    | Some version ->
                        result {
                            let! runtime = runtimeOf version

                            // `dotnet app.dll` runs in muxer mode whatever the application
                            // (`detect_operating_mode`, `fxr/fx_muxer.cpp`), so the store beside the
                            // muxer is probed for a self-contained application too. The locator
                            // does not say which muxer it chose
                            // (WoofWare/WoofWare.DotnetRuntimeLocator#229), so its root is taken
                            // from where the same choice finds the installed frameworks.
                            let! root =
                                if not needsMuxerRoot then
                                    Ok None
                                else
                                    result {
                                        let! installed =
                                            // Both are documented to throw `Exception` on any failure.
                                            try
                                                let info =
                                                    match chosenMuxer with
                                                    | Some muxer -> DotnetEnvironmentInfo.GetSpecific (FileInfo muxer)
                                                    | None -> DotnetEnvironmentInfo.Get ()

                                                Ok info
                                            with e ->
                                                Error (
                                                    HostAssembliesError.FrameworksUnresolved (
                                                        e.GetType().Name,
                                                        e.Message
                                                    )
                                                )

                                        let! root =
                                            installed.Frameworks
                                            |> Seq.map (fun f -> f.Name, f.Version, Path.Combine (f.Path, f.Version))
                                            |> List.ofSeq
                                            |> muxerRootOf

                                        return Some root
                                    }

                            return HostPolicyLaunch.SelfContained application, root, runtime, false, [], []
                        }
                | lowest :: higherReversed, _ ->
                    let read (framework : ResolvedFramework) =
                        readFramework framework.Name framework.Directory

                    result {
                        let! readHigher =
                            List.rev higherReversed
                            |> List.fold
                                (fun acc framework ->
                                    acc
                                    |> Result.bind (fun acc -> read framework |> Result.map (fun r -> acc @ [ r ]))
                                )
                                (Ok [])

                        let! readLowest = read lowest
                        let! runtime = runtimeOf lowest.Version

                        // The locator does not say which muxer it chose
                        // (WoofWare/WoofWare.DotnetRuntimeLocator#229); the frameworks it resolved
                        // lie under that muxer's root.
                        let! root =
                            if not needsMuxerRoot then
                                Ok None
                            else
                                frameworks
                                |> List.map (fun f -> f.Name, f.Version, f.Directory)
                                |> muxerRootOf
                                |> Result.map Some

                        let all = readHigher @ [ readLowest ]
                        let fst3 (a, _, _) = a

                        let launchedApplication =
                            match application with
                            | Some application -> HostPolicyApplication.OnDisk application
                            | None -> HostPolicyApplication.InMemory

                        return
                            HostPolicyLaunch.FrameworkDependent (
                                launchedApplication,
                                rids,
                                readHigher |> List.map fst3,
                                fst3 readLowest
                            ),
                            root,
                            runtime,
                            true,
                            all |> List.collect (fun (_, probing, _) -> probing),
                            all |> List.collect (fun (_, _, properties) -> properties)
                    }

            let properties =
                mainOptions.Properties @ devOptions.Properties @ frameworkProperties

            do! checkProperties properties

            let settings =
                gatherSettings
                    environment
                    muxerRoot
                    (ServicingFallback.UnderWorkingDirectory workingDirectory)
                    frameworkDependent
                    tfm
                    (mainOptions.ProbingPaths @ devOptions.ProbingPaths @ frameworkProbingPaths)
                    properties

            let input : HostPolicyInput =
                {
                    Runtime = runtime
                    Platform = platform
                    Launch = launch
                    Entry = entry
                    Settings = settings
                }

            let! resolution = HostPolicy.resolveTpa input |> Result.mapError HostAssembliesError.Refused
            do! checkCoreClr platform resolution
            return resolution.Tpa
        }

    /// The application a launch runs: its path as given, which the guest sees as its own, and that
    /// path resolved once, with links followed as hostfxr follows them, from which the image, its
    /// runtimeconfig and its sidecar PDB are read and the trusted platform assemblies computed.
    type ApplicationPath =
        {
            Given : string
            /// `Given` itself if it does not exist.
            Resolved : string
        }

    /// The application at `dllPath`, its links resolved once.
    let applicationPath (dllPath : string) : ApplicationPath =
        {
            Given = dllPath
            Resolved = realPath dllPath |> Option.defaultValue dllPath
        }

    /// The trusted platform assemblies the host would give CoreCLR to run the application at
    /// `dllPath` as `dotnet app.dll`, with this process's environment and working directory,
    /// computed by `HostPolicy.resolveTpa` from the files the host would read, and checked as
    /// `HostPolicyResolution.CoreClr` asks.
    let forDll (dllPath : string) : Result<TrustedPlatformAssemblies, HostAssembliesError> =
        resolveFor None dllPath Subject.Dll

    /// `forDll`, launched through the `dotnet` muxer at `muxer` rather than the one the locator
    /// chooses.
    let forDllThrough (muxer : string) (dllPath : string) : Result<TrustedPlatformAssemblies, HostAssembliesError> =
        resolveFor (Some muxer) dllPath Subject.Dll

    /// The trusted platform assemblies for an image held in memory, run on the frameworks which
    /// hostfxr resolves for the application at `dllPath`, with that application's runtimeconfig
    /// settings: the frameworks' entries alone. `entry` is the image's identity, or `None` to leave
    /// it to the check `Program`'s startup makes.
    let forImageOnFrameworksOf
        (dllPath : string)
        (entry : HostPolicyEntry option)
        : Result<TrustedPlatformAssemblies, HostAssembliesError>
        =
        resolveFor None dllPath (Subject.InMemory entry)

    /// A human-readable account of `error`.
    let describe (error : HostAssembliesError) : string =
        match error with
        | HostAssembliesError.UnsupportedHost rid ->
            $"PawPrint does not model the host of this platform (runtime identifier %s{rid}); it models portable Linux and macOS hosts on arm64 and x64."
        | HostAssembliesError.RuntimeIdSet value ->
            $"DOTNET_RUNTIME_ID is set (to %s{value}); the host would select RID-specific assets for it first, which PawPrint does not model. Unset it."
        | HostAssembliesError.NoRuntimeConfig path ->
            $"%s{path} does not exist. The host would launch the application as self-contained, and PawPrint takes the runtime of a self-contained application from its runtimeconfig."
        | HostAssembliesError.Unreadable (path, reason) ->
            $"The host's read of %s{path} cannot be reproduced: %s{reason}"
        | HostAssembliesError.FrameworksUnresolved (kind, message) ->
            $"The frameworks of the application cannot be resolved as hostfxr would (%s{kind}): %s{message}\n%s{shimRemedy}"
        | HostAssembliesError.NoInstalledFrameworks ->
            $"The dotnet the locator chose has no shared framework beside it, so the shared store beside it cannot be told.\n%s{shimRemedy}"
        | HostAssembliesError.FrameworkRootsDisagree directories ->
            let listed = directories |> String.concat ", "
            $"The framework directories the locator reported are not all <root>/shared/<name>/<version> under one root, so the root of the dotnet whose shared store the host would probe cannot be told: %s{listed}"
        | HostAssembliesError.UnsupportedRuntime version ->
            $"The application runs on .NET %s{version}, whose host PawPrint does not model; it supports CoreLib majors %s{EmulatedRuntime.describeSupported ()}."
        | HostAssembliesError.Refused refusal ->
            $"The trusted platform assemblies cannot be computed as the host would: %A{refusal}"
        | HostAssembliesError.AppPathsSet value ->
            $"A runtimeconfig the host reads sets APP_PATHS (to %s{value}), from which CoreCLR binds names outside the trusted platform assemblies; PawPrint does not model that."
        | HostAssembliesError.CoreClrMismatch reason ->
            $"The CoreLib CoreCLR would load is not the one the trusted platform assemblies name: %s{reason}"
