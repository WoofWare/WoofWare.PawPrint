namespace WoofWare.PawPrint

open System
open System.IO

/// The CLI's half of the `runtimeconfig.json` story: the filesystem reads.
///
/// The parsing lives in the library (`RuntimeConfig`), which is pure — a replay must not
/// depend on the machine that produced it, and the test harness compiles its guests straight
/// to a `MemoryStream`, where there is no sibling file to read at all. Touching the disk is
/// something only the host does, so it lives here.
[<RequireQualifiedAccess>]
module HostRuntimeConfig =

    /// The contents of `path`, or `None` if there is no such file.
    ///
    /// Only a genuine absence is absence, because that is the only case the host forgives:
    /// `ensure_parsed` calls `pal::fullpath`, which is `realpath` and returns false *just* for
    /// ENOENT, and anything that resolves goes on to `parse_file`. So a path that exists but is
    /// not a readable file — a directory of that name, most obviously — is one a real host
    /// resolves, fails to read, and refuses to launch on. `File.Exists` would call it a missing
    /// file.
    ///
    /// `Error`, saying why, for a file that is there and cannot be read.
    let private readMain (path : string) : Result<byte[] option, string> =
        try
            Ok (Some (File.ReadAllBytes path))
        with
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> Ok None
        | :? IOException
        | :? UnauthorizedAccessException as e -> Error $"%s{path} cannot be read: %s{e.Message}"

    /// The contents of `path`, or `None` if they cannot be had for any reason. The host ignores
    /// a `runtimeconfig.dev.json` it cannot read just as it ignores a missing one.
    let private readDev (path : string) : byte[] option =
        try
            Some (File.ReadAllBytes path)
        with _ ->
            None

    /// The value of the variable `name` in an environment block of `NAME=value` entries: the
    /// first one's, as `getenv` gives.
    let internal environmentVariable (name : string) (environment : string list) : string option =
        let prefix = name + "="

        environment
        |> List.tryPick (fun entry ->
            if entry.StartsWith (prefix, StringComparison.Ordinal) then
                Some (entry.Substring prefix.Length)
            else
                None
        )

    /// The AppContext properties for a guest assembly launched in `environment` (as `NAME=value`
    /// entries), from the `runtimeconfig.json` and `runtimeconfig.dev.json` beside it, read as a
    /// real host reads them; or, saying why, `Error` if a real host would refuse to launch the guest
    /// with those files, or if PawPrint cannot say what properties it would launch it with.
    ///
    /// With neither file there are no properties, because PawPrint is routinely pointed at a
    /// bare dll. This is a deliberate divergence, recorded in docs/divergences.md: a real host
    /// takes such an app for a self-contained one, and dies looking for `hostpolicy` beside it.
    let tryForAssembly (environment : string list) (dllPath : string) : Result<AppContextProperties, string> =
        match readMain (RuntimeConfig.pathForAssembly dllPath) with
        | Error reason -> Error reason
        | Ok main ->

        let sources : RuntimeConfigSources =
            {
                Main = main
                Dev = readDev (RuntimeConfig.devPathForAssembly dllPath)
                RollForwardVariable = environmentVariable "DOTNET_ROLL_FORWARD" environment
            }

        match RuntimeConfig.parse sources with
        | Ok properties -> Ok properties
        | Error (RuntimeConfigError.HostWouldReject message) ->
            Error
                $"A real .NET host would refuse to launch %s{dllPath} with the runtimeconfig files beside it: %s{message}"
        | Error (RuntimeConfigError.NotReproducible message) ->
            Error
                $"PawPrint cannot reproduce how a real .NET host would launch %s{dllPath} with the runtimeconfig files beside it: %s{message}"

    /// `tryForAssembly`, failing where it gives an error.
    let forAssembly (environment : string list) (dllPath : string) : AppContextProperties =
        match tryForAssembly environment dllPath with
        | Ok properties -> properties
        | Error reason -> failwith reason
