namespace WoofWare.PawPrint.Test

open System
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Text.Json.Nodes
open FsUnitTyped
open Microsoft.CodeAnalysis
open NUnit.Framework
open WoofWare.PawPrint

/// `HostAssemblies`, the App's host reads: its pieces, and `forDll` against the real host, which
/// runs a guest that writes the trusted platform assemblies it was given.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestHostAssemblies =

    [<TestCase("osx-arm64", "osx-arm64,osx,unix-arm64,unix,any")>]
    [<TestCase("osx-x64", "osx-x64,osx,unix-x64,unix,any")>]
    [<TestCase("linux-x64", "linux-x64,linux,unix-x64,unix,any")>]
    [<TestCase("linux-arm64", "linux-arm64,linux,unix-arm64,unix,any")>]
    let ``ridsFor is the portable host's RID list`` (rid : string) (expected : string) : unit =
        match HostAssemblies.ridsFor rid with
        | Some (rids, _) -> String.concat "," rids |> shouldEqual expected
        | None -> failwith $"%s{rid} was refused"

    [<TestCase "linux-musl-x64">]
    [<TestCase "win-x64">]
    [<TestCase "osx-x86">]
    [<TestCase "freebsd-x64">]
    let ``ridsFor refuses a host it does not model`` (rid : string) : unit =
        HostAssemblies.ridsFor rid |> shouldEqual None

    let private freshDirectory () : string =
        HostAssemblies.realPath (Directory.CreateTempSubdirectory "pawprint-host-assemblies-").FullName
        |> Option.defaultWith (fun () -> failwith "a fresh directory has no real path")

    let private deleteTree (dir : string) : unit =
        try
            Directory.Delete (dir, true)
        with
        | :? IOException
        | :? UnauthorizedAccessException -> ()

    let private arch : string =
        match RuntimeInformation.ProcessArchitecture with
        | Architecture.Arm64 -> "arm64"
        | Architecture.X64 -> "x64"
        | other -> failwith $"no host is modelled for %O{other}"

    let private noEnvironment : string -> string option = fun _ -> None

    [<Test>]
    let ``gatherSettings reports nothing on a host with none of the settings`` () : unit =
        let root = freshDirectory ()

        try
            HostAssemblies.gatherSettings
                noEnvironment
                (Some root)
                (HostAssemblies.ServicingFallback.UnderWorkingDirectory root)
                true
                (Some "net10.0")
                []
                []
            |> fun s ->
                s.SharedStores,
                s.AdditionalProbingPaths,
                s.AdditionalDepsJsons,
                s.UseRidGraph,
                s.SetAppPaths,
                s.ServicingDirectory
            |> shouldEqual ([], [], [], false, false, None)
        finally
            deleteTree root

    /// `shared_store::get_paths`: `<root>/store/<arch>/<tfm>` beside the muxer, and each directory
    /// of `DOTNET_SHARED_STORE` with `<arch>/<tfm>` below it, each reported only if it exists.
    [<Test>]
    let ``gatherSettings reports the shared stores which exist`` () : unit =
        let root = freshDirectory ()

        try
            let beside = Path.Combine (root, "store", arch, "net10.0")
            let fromEnvironment = Path.Combine (root, "shared")
            let missing = Path.Combine (root, "missing")
            Directory.CreateDirectory beside |> ignore<DirectoryInfo>

            Directory.CreateDirectory (Path.Combine (fromEnvironment, arch, "net10.0"))
            |> ignore<DirectoryInfo>

            Directory.CreateDirectory missing |> ignore<DirectoryInfo>

            let environment (name : string) : string option =
                if name = "DOTNET_SHARED_STORE" then
                    Some $"%s{fromEnvironment}:%s{missing}"
                else
                    None

            let settings =
                HostAssemblies.gatherSettings
                    environment
                    (Some root)
                    HostAssemblies.ServicingFallback.KnownAbsent
                    true
                    (Some "net10.0")
                    []
                    []

            settings.SharedStores
            |> shouldEqual [ Path.Combine (fromEnvironment, arch, "net10.0") ; beside ]

            // Old runtimeconfigs name no tfm, and then the host probes no store.
            (HostAssemblies.gatherSettings
                environment
                (Some root)
                HostAssemblies.ServicingFallback.KnownAbsent
                true
                None
                []
                [])
                .SharedStores
            |> shouldEqual []
        finally
            deleteTree root

    /// `append_probe_fullpath`: a path that exists, else one whose `|arch|/|tfm|` expands to one
    /// that exists.
    [<Test>]
    let ``gatherSettings admits the probing paths which exist`` () : unit =
        let root = freshDirectory ()

        try
            let plain = Path.Combine (root, "plain")
            Directory.CreateDirectory plain |> ignore<DirectoryInfo>

            Directory.CreateDirectory (Path.Combine (root, "expanded", arch, "net10.0"))
            |> ignore<DirectoryInfo>

            let settings =
                HostAssemblies.gatherSettings
                    noEnvironment
                    None
                    HostAssemblies.ServicingFallback.KnownAbsent
                    true
                    (Some "net10.0")
                    [
                        plain
                        Path.Combine (root, "expanded", "|arch|/|tfm|")
                        Path.Combine (root, "absent")
                    ]
                    []

            settings.AdditionalProbingPaths
            |> shouldEqual [ plain ; Path.Combine (root, "expanded", arch, "net10.0") ]
        finally
            deleteTree root

    /// The host compares `SetAppPaths`'s key ignoring case and `UseRidGraph`'s exactly, and each
    /// value with `true` ignoring case.
    [<Test>]
    let ``gatherSettings reads the host switches as the host does`` () : unit =
        let settings (properties : (string * string) list) : bool * bool =
            let s =
                HostAssemblies.gatherSettings
                    noEnvironment
                    None
                    HostAssemblies.ServicingFallback.KnownAbsent
                    true
                    None
                    []
                    properties

            s.UseRidGraph, s.SetAppPaths

        settings [ "System.Runtime.Loader.UseRidGraph", "TRUE" ]
        |> shouldEqual (true, false)

        settings [ "system.runtime.loader.useridgraph", "true" ]
        |> shouldEqual (false, false)

        settings [ "System.Runtime.Loader.UseRidGraph", "1" ]
        |> shouldEqual (false, false)

        settings [ "microsoft.netcore.dotnethostpolicy.setapppaths", "True" ]
        |> shouldEqual (false, true)

        settings [ "Microsoft.NETCore.DotNetHostPolicy.SetAppPaths", "false" ]
        |> shouldEqual (false, false)

    /// `DOTNET_ADDITIONAL_DEPS` is read only for a framework-dependent launch.
    [<Test>]
    let ``gatherSettings reports additional deps.json files of a framework-dependent launch`` () : unit =
        let environment (name : string) : string option =
            if name = "DOTNET_ADDITIONAL_DEPS" then
                Some "/nowhere/extra.deps.json"
            else
                None

        (HostAssemblies.gatherSettings
            environment
            (Some "/root")
            HostAssemblies.ServicingFallback.KnownAbsent
            true
            None
            []
            [])
            .AdditionalDepsJsons
        |> shouldEqual [ "/nowhere/extra.deps.json" ]

        (HostAssemblies.gatherSettings environment None HostAssemblies.ServicingFallback.KnownAbsent false None [] [])
            .AdditionalDepsJsons
        |> shouldEqual []

        // A self-contained application launched through the muxer still has the muxer's store.
        (HostAssemblies.gatherSettings
            environment
            (Some "/root")
            HostAssemblies.ServicingFallback.KnownAbsent
            false
            None
            []
            [])
            .AdditionalDepsJsons
        |> shouldEqual []

    /// `pal::get_default_servicing_directory` logs a servicing directory it cannot read, and the
    /// host still probes it.
    [<Test>]
    let ``gatherSettings reports a servicing directory which cannot be read`` () : unit =
        if OperatingSystem.IsWindows () then
            Assert.Ignore "Unix permissions"

        let root = freshDirectory ()
        let servicing = Path.Combine (root, "servicing")
        Directory.CreateDirectory servicing |> ignore<DirectoryInfo>
        File.SetUnixFileMode (servicing, UnixFileMode.UserExecute)

        try
            let environment (name : string) : string option =
                if name = "CORE_SERVICING" then Some servicing else None

            (HostAssemblies.gatherSettings environment None HostAssemblies.ServicingFallback.KnownAbsent true None [] [])
                .ServicingDirectory
            |> shouldEqual (Some servicing)
        finally
            File.SetUnixFileMode (
                servicing,
                UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
            )

            deleteTree root

    /// With `CORE_SERVICING` unset, both pinned hosts append `opt` and then `coreservicing` to the
    /// empty string (`pal::get_default_servicing_directory`), and `append_path` assigns the first:
    /// the servicing directory is `opt/coreservicing` relative to the launch's working directory,
    /// not `/opt/coreservicing`.
    [<Test>]
    let ``gatherSettings looks for the fallback servicing directory under the working directory`` () : unit =
        let root = freshDirectory ()

        try
            let servicing (workingDirectory : string) : string option =
                (HostAssemblies.gatherSettings
                    noEnvironment
                    None
                    (HostAssemblies.ServicingFallback.UnderWorkingDirectory workingDirectory)
                    true
                    None
                    []
                    [])
                    .ServicingDirectory

            servicing root |> shouldEqual None

            let fallback = Path.Combine (root, "opt", "coreservicing")
            Directory.CreateDirectory fallback |> ignore<DirectoryInfo>
            servicing root |> shouldEqual (Some fallback)

            // An entry of any kind: the host's `directory_exists` is its `file_exists`.
            Directory.Delete fallback
            File.WriteAllText (fallback, "")
            servicing root |> shouldEqual (Some fallback)

            (HostAssemblies.gatherSettings
                noEnvironment
                None
                HostAssemblies.ServicingFallback.KnownAbsent
                true
                None
                []
                [])
                .ServicingDirectory
            |> shouldEqual None
        finally
            deleteTree root

    /// `append_probe_fullpath` replaces the first placeholder only, and with the empty TFM when the
    /// runtimeconfig names none.
    [<Test>]
    let ``gatherSettings expands one probing-path placeholder, with the empty TFM when there is none`` () : unit =
        let root = freshDirectory ()

        try
            Directory.CreateDirectory (Path.Combine (root, "noTfm", arch))
            |> ignore<DirectoryInfo>

            Directory.CreateDirectory (Path.Combine (root, "twice", arch, "net10.0", "|arch|", "|tfm|"))
            |> ignore<DirectoryInfo>

            let noTfm = Path.Combine (root, "noTfm", "|arch|/|tfm|")
            let twice = Path.Combine (root, "twice", "|arch|/|tfm|", "|arch|/|tfm|")

            (HostAssemblies.gatherSettings
                noEnvironment
                None
                HostAssemblies.ServicingFallback.KnownAbsent
                true
                None
                [ noTfm ]
                [])
                .AdditionalProbingPaths
            |> shouldEqual [ Path.Combine (root, "noTfm", arch) ]

            (HostAssemblies.gatherSettings
                noEnvironment
                None
                HostAssemblies.ServicingFallback.KnownAbsent
                true
                (Some "net10.0")
                [ twice ]
                [])
                .AdditionalProbingPaths
            |> shouldEqual [ Path.Combine (root, "twice", arch, "net10.0", "|arch|", "|tfm|") ]
        finally
            deleteTree root

    /// hostfxr reads each framework's dev runtimeconfig as well as its main one; which value of a
    /// property wins depends on the hostfxr, so every entry is kept.
    [<Test>]
    let ``readFramework reads the framework's dev runtimeconfig too`` () : unit =
        let root = freshDirectory ()

        try
            File.WriteAllText (
                Path.Combine (root, "Fx.runtimeconfig.json"),
                """{"runtimeOptions":{"configProperties":{"a":"main"}}}"""
            )

            File.WriteAllText (
                Path.Combine (root, "Fx.runtimeconfig.dev.json"),
                """{"runtimeOptions":{"additionalProbingPaths":["/probe"],"configProperties":{"a":"dev","b":"dev"}}}"""
            )

            match HostAssemblies.readFramework "Fx" root with
            | Ok (_, probing, properties) ->
                probing |> shouldEqual [ "/probe" ]
                properties |> List.sort |> shouldEqual [ "a", "dev" ; "a", "main" ; "b", "dev" ]
            | Error error -> failwith (HostAssemblies.describe error)
        finally
            deleteTree root

    /// A runtimeconfig the host reads may set `APP_PATHS`, and CoreCLR then binds from it as well.
    [<Test>]
    let ``checkProperties refuses APP_PATHS`` () : unit =
        HostAssemblies.checkProperties [ "a", "b" ] |> shouldEqual (Ok ())

        match HostAssemblies.checkProperties [ "a", "b" ; "APP_PATHS", "/somewhere" ] with
        | Error _ -> ()
        | Ok () -> failwith "APP_PATHS was accepted"

    /// `runtime_config_t::combine_properties`: the first of a name wins.
    [<Test>]
    let ``combineProperties keeps the first of each name`` () : unit =
        HostAssemblies.combineProperties [ "a", "1" ; "b", "2" ; "a", "3" ; "A", "4" ]
        |> shouldEqual [ "a", "1" ; "b", "2" ; "A", "4" ]

    let private coreClrName : string =
        if RuntimeInformation.IsOSPlatform OSPlatform.OSX then
            "libcoreclr.dylib"
        else
            "libcoreclr.so"

    let private platform : HostPolicyPlatform =
        if RuntimeInformation.IsOSPlatform OSPlatform.OSX then
            HostPolicyPlatform.MacOS
        else
            HostPolicyPlatform.Linux

    /// A resolution whose CoreCLR library is `coreClr` and whose CoreLib is `coreLib`.
    let private resolution (coreClr : string) (coreLib : string) : HostPolicyResolution =
        {
            Tpa = TpaFixtures.ofMap (Map.ofList [ "System.Private.CoreLib", coreLib ])
            CoreClr = coreClr
        }

    [<Test>]
    let ``checkCoreClr follows links to the CoreLib CoreCLR loads`` () : unit =
        let root = freshDirectory ()

        try
            let real = Path.Combine (root, "real")
            let linked = Path.Combine (root, "linked")
            Directory.CreateDirectory real |> ignore<DirectoryInfo>
            Directory.CreateDirectory linked |> ignore<DirectoryInfo>
            File.WriteAllText (Path.Combine (real, coreClrName), "")
            File.WriteAllText (Path.Combine (real, "System.Private.CoreLib.dll"), "")
            File.WriteAllText (Path.Combine (linked, "System.Private.CoreLib.dll"), "")

            File.CreateSymbolicLink (Path.Combine (linked, coreClrName), Path.Combine (real, coreClrName))
            |> ignore<FileSystemInfo>

            // The library is found in the real directory, and CoreCLR loads CoreLib beside it.
            HostAssemblies.checkCoreClr
                platform
                (resolution (Path.Combine (real, coreClrName)) (Path.Combine (real, "System.Private.CoreLib.dll")))
            |> shouldEqual (Ok ())

            // The library found through a link loads the CoreLib beside the link's target, not the
            // one beside the link.
            match
                HostAssemblies.checkCoreClr
                    platform
                    (resolution
                        (Path.Combine (linked, coreClrName))
                        (Path.Combine (linked, "System.Private.CoreLib.dll")))
            with
            | Error (HostAssembliesError.CoreClrMismatch _) -> ()
            | other -> failwith $"expected a mismatch, got %A{other}"

            // A CoreCLR library which does not exist is not one the host loads.
            match
                HostAssemblies.checkCoreClr
                    platform
                    (resolution (Path.Combine (root, coreClrName)) (Path.Combine (real, "System.Private.CoreLib.dll")))
            with
            | Error (HostAssembliesError.CoreClrMismatch _) -> ()
            | other -> failwith $"expected a mismatch, got %A{other}"
        finally
            deleteTree root

    [<Test>]
    let ``forDll refuses an application with no runtimeconfig`` () : unit =
        let root = freshDirectory ()

        try
            let dll = Path.Combine (root, "NoConfig.dll")

            File.WriteAllBytes (
                dll,
                Roslyn.compileAssembly
                    "NoConfig"
                    OutputKind.ConsoleApplication
                    []
                    [ "public static class P { public static void Main() { } }" ]
            )

            match HostAssemblies.forDll dll with
            | Error (HostAssembliesError.NoRuntimeConfig _) -> ()
            | other -> failwith $"expected NoRuntimeConfig, got %A{other}"
        finally
            deleteTree root

    /// Writes the TPA through `System.IO.File`, which CoreLib holds, so that the guest loads no
    /// assembly but itself, `System.Runtime` and CoreLib.
    let private guestName : string = "HostAssembliesGuest"

    let private guestImage : Lazy<byte[]> =
        lazy
            (Roslyn.compileAssembly
                guestName
                OutputKind.ConsoleApplication
                []
                [
                    """
public static class Program
{
    public static int Main(string[] args)
    {
        System.IO.File.WriteAllText(args[0], (string)System.AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"));
        return 0;
    }
}
"""
                ])

    /// CoreCLR's map of a TPA string: the first path for each name, compared ignoring case, the
    /// names given with the first path's spelling, and the paths with their links resolved.
    let private coreClrMap (tpa : string) : Map<string, string> =
        tpa.Split (':', StringSplitOptions.RemoveEmptyEntries)
        |> Array.fold
            (fun (seen : Set<string>, map : Map<string, string>) path ->
                let file = Path.GetFileName path
                let stem = file.Substring (0, file.Length - ".dll".Length)

                if seen.Contains (stem.ToUpperInvariant ()) then
                    seen, map
                else
                    seen.Add (stem.ToUpperInvariant ()), Map.add stem (FrameworkUnderTest.resolveLinks path) map
            )
            (Set.empty, Map.empty)
        |> snd

    /// Run the guest at `dll` on the real host through the muxer, as `dotnet exec` does with the
    /// runtimeconfig beside it, and compare the TPA it was given with `HostAssemblies.forDll`'s.
    let private agreesWithTheHost (dll : string) : unit =
        let output = Path.Combine (Path.GetDirectoryName dll, "tpa.txt")
        let psi = ProcessStartInfo RealRuntime.muxerPath
        psi.ArgumentList.Add "exec"
        psi.ArgumentList.Add dll
        psi.ArgumentList.Add output
        psi.UseShellExecute <- false
        psi.RedirectStandardOutput <- true
        psi.RedirectStandardError <- true

        // Startup hooks would load assemblies the guest does not. The host settings stay as the
        // test host has them, since `forDll` reads them from this process.
        psi.Environment.Remove "DOTNET_STARTUP_HOOKS" |> ignore<bool>

        use proc = Process.Start psi
        let stdout = proc.StandardOutput.ReadToEndAsync ()
        let stderr = proc.StandardError.ReadToEndAsync ()

        if not (proc.WaitForExit (TimeSpan.FromMinutes 1.0)) then
            proc.Kill true
            failwith $"The guest at %s{dll} did not exit within a minute."

        if proc.ExitCode <> 0 || not (File.Exists output) then
            failwith
                $"The guest at %s{dll} exited %d{proc.ExitCode}.\nstdout: %s{stdout.Result}\nstderr: %s{stderr.Result}"

        let host = coreClrMap (File.ReadAllText output)
        File.Delete output

        let computed =
            match HostAssemblies.forDllThrough RealRuntime.muxerPath dll with
            | Ok tpa ->
                TrustedPlatformAssemblies.toMap tpa
                |> Map.map (fun _ path -> FrameworkUnderTest.resolveLinks path)
            | Error error -> failwith $"forDll refused: %s{HostAssemblies.describe error}"

        if computed <> host then
            let onlyComputed =
                Map.toList computed |> List.filter (fun (k, v) -> Map.tryFind k host <> Some v)

            let onlyHost =
                Map.toList host |> List.filter (fun (k, v) -> Map.tryFind k computed <> Some v)

            failwith
                $"forDll differs from the real host.\nOnly forDll's: %A{onlyComputed}\nOnly the host's: %A{onlyHost}"

    /// A runtimeconfig naming the framework under test at its own version, as the oracle's do.
    let private frameworkDependentConfig () : string =
        let version = Path.GetFileName (FrameworkUnderTest.sharedFrameworkDirectory ())
        let tfm = "net" + version.Substring (0, version.IndexOf '.') + ".0"

        $"""{{"runtimeOptions":{{"tfm":"%s{tfm}","rollForward":"Disable","framework":{{"name":"Microsoft.NETCore.App","version":"%s{version}"}}}}}}"""

    /// A directory with no `deps.json`, holding the guest, an assembly of its own and a file named
    /// as a framework assembly, which the framework's replaces. The host reads no assembly but the
    /// guest, so the other two need not be images.
    [<Test>]
    let ``forDll agrees with the real host on an application with no deps.json`` () : unit =
        let root = freshDirectory ()

        try
            let dll = Path.Combine (root, guestName + ".dll")
            File.WriteAllBytes (dll, guestImage.Force ())
            File.WriteAllText (Path.Combine (root, guestName + ".runtimeconfig.json"), frameworkDependentConfig ())
            File.WriteAllText (Path.Combine (root, "Own.dll"), "")
            File.WriteAllText (Path.Combine (root, "System.Web.HttpUtility.dll"), "")
            agreesWithTheHost dll
        finally
            deleteTree root

    /// A `deps.json` listing the guest and a package whose assembly the framework also has, at a
    /// higher version, so that the application's entry wins. The runtimeconfig has a UTF-8 byte
    /// order mark, which the host skips, and a dev runtimeconfig the host cannot parse, which it
    /// ignores.
    [<Test>]
    let ``forDll agrees with the real host on an application with a deps.json`` () : unit =
        let root = freshDirectory ()

        try
            let dll = Path.Combine (root, guestName + ".dll")
            File.WriteAllBytes (dll, guestImage.Force ())

            File.WriteAllBytes (
                Path.Combine (root, guestName + ".runtimeconfig.json"),
                Array.append [| 0xEFuy ; 0xBBuy ; 0xBFuy |] (Text.Encoding.UTF8.GetBytes (frameworkDependentConfig ()))
            )

            File.WriteAllText (Path.Combine (root, guestName + ".runtimeconfig.dev.json"), "not JSON")
            File.WriteAllText (Path.Combine (root, "System.Web.HttpUtility.dll"), "")

            let deps =
                $$"""
{
  "runtimeTarget": { "name": ".NETCoreApp,Version=v10.0", "signature": "" },
  "targets": {
    ".NETCoreApp,Version=v10.0": {
      "{{guestName}}/1.0.0": { "runtime": { "{{guestName}}.dll": {} } },
      "System.Web.HttpUtility/99.0.0": {
        "runtime": {
          "lib/net10.0/System.Web.HttpUtility.dll": { "assemblyVersion": "99.0.0.0", "fileVersion": "99.0.0.0" }
        }
      }
    }
  },
  "libraries": {
    "{{guestName}}/1.0.0": { "type": "project", "serviceable": false, "sha512": "" },
    "System.Web.HttpUtility/99.0.0": { "type": "package", "serviceable": false, "sha512": "" }
  }
}
"""

            File.WriteAllText (Path.Combine (root, guestName + ".deps.json"), deps)
            agreesWithTheHost dll
        finally
            deleteTree root

    /// The framework under test's files beside the guest, with a self-contained `deps.json` and a
    /// runtimeconfig naming `includedFrameworks`: no framework, and the runtime in the
    /// application's directory.
    [<Test>]
    let ``forDll agrees with the real host on a self-contained application`` () : unit =
        let root = freshDirectory ()

        try
            let frameworkDir = FrameworkUnderTest.sharedFrameworkDirectory ()

            for file in Directory.GetFiles frameworkDir do
                let name = Path.GetFileName file

                if not (name.StartsWith ("Microsoft.NETCore.App.", StringComparison.Ordinal)) then
                    let target = Path.Combine (root, name)
                    File.Copy (file, target)
                    File.SetAttributes (target, FileAttributes.Normal)

            let dll = Path.Combine (root, guestName + ".dll")
            File.WriteAllBytes (dll, guestImage.Force ())

            let deps =
                JsonNode.Parse (File.ReadAllText (Path.Combine (frameworkDir, "Microsoft.NETCore.App.deps.json")))

            let target = deps.["runtimeTarget"].["name"].GetValue<string> ()
            let guestTarget = JsonObject ()
            let runtime = JsonObject ()
            runtime.Add (guestName + ".dll", JsonObject ())
            guestTarget.Add ("runtime", runtime)
            deps.["targets"].[target].AsObject().Add ($"%s{guestName}/1.0.0", guestTarget)
            let guestLibrary = JsonObject ()
            guestLibrary.Add ("type", JsonValue.Create "project")
            guestLibrary.Add ("serviceable", JsonValue.Create false)
            guestLibrary.Add ("sha512", JsonValue.Create "")
            deps.["libraries"].AsObject().Add ($"%s{guestName}/1.0.0", guestLibrary)
            File.WriteAllText (Path.Combine (root, guestName + ".deps.json"), deps.ToJsonString ())

            let version = Path.GetFileName frameworkDir
            let tfm = "net" + version.Substring (0, version.IndexOf '.') + ".0"

            File.WriteAllText (
                Path.Combine (root, guestName + ".runtimeconfig.json"),
                $"""{{"runtimeOptions":{{"tfm":"%s{tfm}","includedFrameworks":[{{"name":"Microsoft.NETCore.App","version":"%s{version}"}}]}}}}"""
            )

            agreesWithTheHost dll
        finally
            deleteTree root

    /// hostfxr reads the first of two members of one name. Here the first `runtimeOptions` names a
    /// probing path that exists, which turns on the host's existence checks.
    [<Test>]
    let ``forDll reads the first of two runtimeOptions, as hostfxr does`` () : unit =
        let root = freshDirectory ()

        try
            let dll = Path.Combine (root, guestName + ".dll")
            File.WriteAllBytes (dll, guestImage.Force ())
            let version = Path.GetFileName (FrameworkUnderTest.sharedFrameworkDirectory ())
            let tfm = "net" + version.Substring (0, version.IndexOf '.') + ".0"
            let framework = $"""{{"name":"Microsoft.NETCore.App","version":"%s{version}"}}"""

            File.WriteAllText (
                Path.Combine (root, guestName + ".runtimeconfig.json"),
                $"""{{"runtimeOptions":{{"tfm":"%s{tfm}","framework":%s{framework},"additionalProbingPaths":["%s{root}"]}},"runtimeOptions":{{"tfm":"%s{tfm}","framework":%s{framework}}}}}"""
            )

            match HostAssemblies.forDllThrough RealRuntime.muxerPath dll with
            | Error (HostAssembliesError.Refused (HostPolicyRefusal.NotReproducible (HostPolicyUnreproducible.UnmodelledSettings _))) ->
                ()
            | other -> failwith $"expected the probing path to be refused, got %A{other}"
        finally
            deleteTree root

    /// The App's own refusals of a runtimeconfig come back as errors, not exceptions.
    [<Test>]
    let ``forDll returns a runtimeconfig setting APP_PATHS as an error`` () : unit =
        let root = freshDirectory ()

        try
            let dll = Path.Combine (root, guestName + ".dll")
            File.WriteAllBytes (dll, guestImage.Force ())
            let version = Path.GetFileName (FrameworkUnderTest.sharedFrameworkDirectory ())
            let tfm = "net" + version.Substring (0, version.IndexOf '.') + ".0"

            File.WriteAllText (
                Path.Combine (root, guestName + ".runtimeconfig.json"),
                $"""{{"runtimeOptions":{{"tfm":"%s{tfm}","framework":{{"name":"Microsoft.NETCore.App","version":"%s{version}"}},"configProperties":{{"APP_PATHS":"%s{root}"}}}}}}"""
            )

            match HostAssemblies.forDllThrough RealRuntime.muxerPath dll with
            | Error (HostAssembliesError.Unreadable (_, reason)) when reason.Contains "APP_PATHS" -> ()
            | other -> failwith $"expected APP_PATHS to be refused, got %A{other}"
        finally
            deleteTree root

    /// A runtimeconfig naming the framework under test, with `extra` members in `runtimeOptions`.
    let private configWith (extra : string) : string =
        let version = Path.GetFileName (FrameworkUnderTest.sharedFrameworkDirectory ())
        let tfm = "net" + version.Substring (0, version.IndexOf '.') + ".0"

        $"""{{"runtimeOptions":{{"tfm":"%s{tfm}","framework":{{"name":"Microsoft.NETCore.App","version":"%s{version}"}}%s{extra}}}}}"""

    /// .NET 11's hostfxr takes the first value of a property, reading the dev runtimeconfig first,
    /// and .NET 10's the main one's: measured, `SetAppPaths` set in the dev file alone makes .NET 11
    /// set `APP_PATHS`. Either way the switch may be on, so it is refused.
    [<Test>]
    let ``forDll refuses SetAppPaths set in the dev runtimeconfig alone`` () : unit =
        let root = freshDirectory ()

        try
            let dll = Path.Combine (root, guestName + ".dll")
            File.WriteAllBytes (dll, guestImage.Force ())

            File.WriteAllText (
                Path.Combine (root, guestName + ".runtimeconfig.json"),
                configWith ""","configProperties":{"Microsoft.NETCore.DotNetHostPolicy.SetAppPaths":false}"""
            )

            File.WriteAllText (
                Path.Combine (root, guestName + ".runtimeconfig.dev.json"),
                """{"runtimeOptions":{"configProperties":{"Microsoft.NETCore.DotNetHostPolicy.SetAppPaths":true}}}"""
            )

            match HostAssemblies.forDllThrough RealRuntime.muxerPath dll with
            | Error (HostAssembliesError.Refused (HostPolicyRefusal.NotReproducible HostPolicyUnreproducible.SetsAppPaths)) ->
                ()
            | other -> failwith $"expected SetAppPaths to be refused, got %A{other}"
        finally
            deleteTree root

    /// hostfxr ignores a dev runtimeconfig whose `additionalProbingPaths` is neither a string nor
    /// an array, as it ignores one it cannot parse. A probing path which is not UTF-8 is one the
    /// host keeps, as bytes, and PawPrint cannot read: an error, not an exception.
    [<TestCase("42", true)>]
    [<TestCase("[\"\xff\"]", false)>]
    let ``forDll ignores a dev runtimeconfig the host fails to read`` (probing : string, ignored : bool) : unit =
        let root = freshDirectory ()

        try
            let dll = Path.Combine (root, guestName + ".dll")
            File.WriteAllBytes (dll, guestImage.Force ())
            File.WriteAllText (Path.Combine (root, guestName + ".runtimeconfig.json"), configWith "")

            // Latin-1, so that `\xff` is the single byte 0xFF, which is not UTF-8.
            File.WriteAllBytes (
                Path.Combine (root, guestName + ".runtimeconfig.dev.json"),
                Text.Encoding.Latin1.GetBytes ("{\"runtimeOptions\":{\"additionalProbingPaths\":" + probing + "}}")
            )

            match HostAssemblies.forDllThrough RealRuntime.muxerPath dll, ignored with
            | Ok _, true
            | Error (HostAssembliesError.Unreadable _), false -> ()
            | other, _ -> failwith $"expected the dev runtimeconfig to be ignored (%b{ignored}), got %A{other}"
        finally
            deleteTree root

    /// Two values of one switch in one `configProperties`: which the host takes depends on its
    /// version, so a `true` among them counts.
    [<Test>]
    let ``forDll refuses SetAppPaths set true by either of two members of one name`` () : unit =
        let root = freshDirectory ()

        try
            let dll = Path.Combine (root, guestName + ".dll")
            File.WriteAllBytes (dll, guestImage.Force ())
            let key = "Microsoft.NETCore.DotNetHostPolicy.SetAppPaths"

            File.WriteAllText (
                Path.Combine (root, guestName + ".runtimeconfig.json"),
                configWith $""","configProperties":{{"%s{key}":true,"%s{key}":false}}"""
            )

            match HostAssemblies.forDllThrough RealRuntime.muxerPath dll with
            | Error (HostAssembliesError.Refused (HostPolicyRefusal.NotReproducible HostPolicyUnreproducible.SetsAppPaths)) ->
                ()
            | other -> failwith $"expected SetAppPaths to be refused, got %A{other}"
        finally
            deleteTree root

    /// hostfxr reads a runtimeconfig's `configProperties` before its `additionalProbingPaths`,
    /// so a dev runtimeconfig whose probing paths it rejects still sets the switches it read first
    /// (measured: .NET 10 sets `APP_PATHS` so).
    [<Test>]
    let ``forDll keeps the switches of a dev runtimeconfig whose probing paths the host rejects`` () : unit =
        let root = freshDirectory ()

        try
            let dll = Path.Combine (root, guestName + ".dll")
            File.WriteAllBytes (dll, guestImage.Force ())
            File.WriteAllText (Path.Combine (root, guestName + ".runtimeconfig.json"), configWith "")

            File.WriteAllText (
                Path.Combine (root, guestName + ".runtimeconfig.dev.json"),
                """{"runtimeOptions":{"configProperties":{"Microsoft.NETCore.DotNetHostPolicy.SetAppPaths":true},"additionalProbingPaths":42}}"""
            )

            match HostAssemblies.forDllThrough RealRuntime.muxerPath dll with
            | Error (HostAssembliesError.Refused (HostPolicyRefusal.NotReproducible HostPolicyUnreproducible.SetsAppPaths)) ->
                ()
            | other -> failwith $"expected SetAppPaths to be refused, got %A{other}"
        finally
            deleteTree root

    /// The host's strings end at NUL, so `true` followed by NUL and more is `true` to it.
    [<Test>]
    let ``forDll reads a switch's value up to NUL, as the host does`` () : unit =
        let root = freshDirectory ()

        try
            let dll = Path.Combine (root, guestName + ".dll")
            File.WriteAllBytes (dll, guestImage.Force ())

            File.WriteAllText (
                Path.Combine (root, guestName + ".runtimeconfig.json"),
                configWith ""","configProperties":{"System.Runtime.Loader.UseRidGraph":"true\u0000suffix"}"""
            )

            match HostAssemblies.forDllThrough RealRuntime.muxerPath dll with
            | Error (HostAssembliesError.Refused (HostPolicyRefusal.NotReproducible HostPolicyUnreproducible.UsesRidGraph)) ->
                ()
            | other -> failwith $"expected UseRidGraph to be refused, got %A{other}"
        finally
            deleteTree root

    /// The host appends the TFM to the store's directory with `append_path`, which keeps the
    /// directory when the TFM begins with `/` (a real host traced `<root>/store/<arch>/tmp` for a
    /// TFM of `/tmp`).
    [<Test>]
    let ``gatherSettings appends a TFM beginning with a slash to the store directory`` () : unit =
        let root = freshDirectory ()

        try
            let beside = Path.Combine (root, "store", arch, "storetfm")
            let fromEnvironment = Path.Combine (root, "shared")
            Directory.CreateDirectory beside |> ignore<DirectoryInfo>

            Directory.CreateDirectory (Path.Combine (fromEnvironment, arch, "storetfm"))
            |> ignore<DirectoryInfo>

            let environment (name : string) : string option =
                if name = "DOTNET_SHARED_STORE" then
                    Some fromEnvironment
                else
                    None

            (HostAssemblies.gatherSettings
                environment
                (Some root)
                HostAssemblies.ServicingFallback.KnownAbsent
                true
                (Some "/storetfm")
                []
                [])
                .SharedStores
            |> shouldEqual [ Path.Combine (fromEnvironment, arch, "storetfm") ; beside ]
        finally
            deleteTree root

    /// CoreCLR takes a culture spelled `neutral`, in any case, for the neutral culture.
    [<Test>]
    let ``entryOf reads a culture spelled neutral as no culture`` () : unit =
        let root = freshDirectory ()

        try
            let dll = Path.Combine (root, "NeutralSpelled.dll")

            Roslyn.compileAssembly
                "NeutralSpelled"
                OutputKind.ConsoleApplication
                []
                [
                    "public static class Program { public static void Main() { } } public class Neutral { }"
                ]
            |> TestHostBindingWitnesses.withCulture "Neutral"
            |> fun image -> File.WriteAllBytes (dll, image)

            match HostAssemblies.entryOf dll with
            | Ok entry -> entry.Culture |> shouldEqual None
            | Error error -> failwith (HostAssemblies.describe error)
        finally
            deleteTree root

    // The muxer the App models `dotnet app.dll` through is the one the locator chooses:
    // WOOFWARE_DOTNET_LOCATOR_DOTNET_EXE, else the first `dotnet` on PATH. These run the App as a
    // process, since the locator reads the process's own environment.

    /// What the App wrote, and how it exited.
    type private AppRun =
        {
            ExitCode : int
            Stdout : string
            Stderr : string
        }

    /// Run `WoofWare.PawPrint.App` on `dll`, on the test host's own runtime, with `shim`'s directory
    /// first on PATH if given and WOOFWARE_DOTNET_LOCATOR_DOTNET_EXE set to `locatorDotnet` if
    /// given, and unset otherwise.
    let private runApp (shim : string option) (locatorDotnet : string option) (dll : string) : AppRun =
        // <root>/shared/Microsoft.NETCore.App/<version>
        let hostMuxer =
            Path.Combine (
                Path.GetDirectoryName (Path.GetDirectoryName (Path.GetDirectoryName HostImage.frameworkDirectory)),
                "dotnet"
            )

        let psi = ProcessStartInfo hostMuxer
        psi.ArgumentList.Add (Path.Combine (AppContext.BaseDirectory, "WoofWare.PawPrint.App.dll"))
        psi.ArgumentList.Add dll
        psi.UseShellExecute <- false
        psi.RedirectStandardOutput <- true
        psi.RedirectStandardError <- true
        psi.Environment.Remove "DOTNET_STARTUP_HOOKS" |> ignore<bool>

        match shim with
        | Some shim -> psi.Environment.["PATH"] <- Path.GetDirectoryName shim + ":" + psi.Environment.["PATH"]
        | None -> ()

        match locatorDotnet with
        | Some dotnet -> psi.Environment.["WOOFWARE_DOTNET_LOCATOR_DOTNET_EXE"] <- dotnet
        | None -> psi.Environment.Remove "WOOFWARE_DOTNET_LOCATOR_DOTNET_EXE" |> ignore<bool>

        use proc = Process.Start psi
        let stdout = proc.StandardOutput.ReadToEndAsync ()
        let stderr = proc.StandardError.ReadToEndAsync ()

        if not (proc.WaitForExit (TimeSpan.FromMinutes 10.0)) then
            proc.Kill true
            failwith $"WoofWare.PawPrint.App on %s{dll} did not exit within ten minutes."

        {
            ExitCode = proc.ExitCode
            Stdout = stdout.Result
            Stderr = stderr.Result
        }

    /// A `dotnet` in `root`/shim which forwards to the framework under test's muxer, as a version
    /// manager's shim does: the file is a script, so no link leads from it to the installation.
    let private writeShim (root : string) : string =
        let directory = Path.Combine (root, "shim")
        Directory.CreateDirectory directory |> ignore<DirectoryInfo>
        let shim = Path.Combine (directory, "dotnet")
        File.WriteAllText (shim, $"#!/bin/sh\nexec '%s{RealRuntime.muxerPath}' \"$@\"\n")
        File.SetUnixFileMode (shim, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
        shim

    /// A second dotnet root in `root`/second: a `dotnet` and the framework under test linked in as
    /// its only shared framework, with a shared store, `store/<arch>/<tfm>`, beside them. Returns
    /// the root's `dotnet` and its store.
    let private writeSecondRoot (root : string) : string * string =
        let second = Path.Combine (root, "second")
        let frameworkDir = FrameworkUnderTest.sharedFrameworkDirectory ()
        let version = Path.GetFileName frameworkDir
        let tfm = "net" + version.Substring (0, version.IndexOf '.') + ".0"
        let shared = Path.Combine (second, "shared", "Microsoft.NETCore.App")
        Directory.CreateDirectory shared |> ignore<DirectoryInfo>

        File.CreateSymbolicLink (Path.Combine (shared, version), frameworkDir)
        |> ignore<FileSystemInfo>

        let dotnet = writeShim second
        let rootDotnet = Path.Combine (second, "dotnet")
        File.Move (dotnet, rootDotnet)
        let store = Path.Combine (second, "store", arch, tfm)
        Directory.CreateDirectory store |> ignore<DirectoryInfo>
        rootDotnet, store

    /// A framework-dependent application in `root`/fd whose `Main` returns 42, naming the
    /// framework under test.
    let private writeFrameworkDependent (root : string) : string =
        let directory = Path.Combine (root, "fd")
        Directory.CreateDirectory directory |> ignore<DirectoryInfo>
        let dll = Path.Combine (directory, guestName + ".dll")

        File.WriteAllBytes (
            dll,
            Roslyn.compileAssembly
                guestName
                OutputKind.ConsoleApplication
                []
                [ "public static class Program { public static int Main() { return 42; } }" ]
        )

        File.WriteAllText (Path.Combine (directory, guestName + ".runtimeconfig.json"), configWith "")
        dll

    /// A self-contained application in `root`/sc: the guest alone, with a runtimeconfig whose
    /// `includedFrameworks` names the framework under test. The App's store question is asked
    /// before anything of the runtime's files is needed.
    let private writeSelfContained (root : string) : string =
        let directory = Path.Combine (root, "sc")
        Directory.CreateDirectory directory |> ignore<DirectoryInfo>
        let dll = Path.Combine (directory, guestName + ".dll")
        File.WriteAllBytes (dll, guestImage.Force ())
        let version = Path.GetFileName (FrameworkUnderTest.sharedFrameworkDirectory ())
        let tfm = "net" + version.Substring (0, version.IndexOf '.') + ".0"

        File.WriteAllText (
            Path.Combine (directory, guestName + ".runtimeconfig.json"),
            $"""{{"runtimeOptions":{{"tfm":"%s{tfm}","includedFrameworks":[{{"name":"Microsoft.NETCore.App","version":"%s{version}"}}]}}}}"""
        )

        dll

    /// The remedy the App gives when the chosen `dotnet` has no frameworks for the application.
    let private remedy : string = "WOOFWARE_DOTNET_LOCATOR_DOTNET_EXE"

    /// `main` read WOOFWARE_DOTNET_LOCATOR_DOTNET_EXE through the locator; the App must again. With
    /// it naming a second root, the frameworks are that root's, and so is the store beside them,
    /// which the App refuses as an unmodelled setting.
    [<Test>]
    let ``the App resolves a framework-dependent launch through WOOFWARE_DOTNET_LOCATOR_DOTNET_EXE`` () : unit =
        let root = freshDirectory ()

        try
            let dotnet, store = writeSecondRoot root
            let run = runApp None (Some dotnet) (writeFrameworkDependent root)
            run.ExitCode |> shouldNotEqual 42
            run.Stderr |> shouldContainText store
        finally
            deleteTree root

    /// A self-contained launch through the muxer probes the store beside it as a framework-dependent
    /// one does; the App takes that muxer's root from `DotnetEnvironmentInfo.Get ()`, which must
    /// follow WOOFWARE_DOTNET_LOCATOR_DOTNET_EXE just as `ResolveFrameworksForDll` does.
    [<Test>]
    let ``the App takes a self-contained launch's store from WOOFWARE_DOTNET_LOCATOR_DOTNET_EXE`` () : unit =
        let root = freshDirectory ()

        try
            let dotnet, store = writeSecondRoot root
            let run = runApp None (Some dotnet) (writeSelfContained root)
            run.Stderr |> shouldContainText store
        finally
            deleteTree root

    /// The locator, as the host, cannot see through a shim, so with nothing else to go on the App
    /// finds no framework, and says what may be done about it.
    [<Test>]
    let ``a dotnet shim first on PATH refuses a framework-dependent launch, naming the remedy`` () : unit =
        let root = freshDirectory ()

        try
            let run = runApp (Some (writeShim root)) None (writeFrameworkDependent root)
            run.ExitCode |> shouldNotEqual 42
            run.Stderr |> shouldContainText remedy
        finally
            deleteTree root

    [<Test>]
    let ``a dotnet shim first on PATH refuses a self-contained launch, naming the remedy`` () : unit =
        let root = freshDirectory ()

        try
            let run = runApp (Some (writeShim root)) None (writeSelfContained root)
            run.Stderr |> shouldContainText remedy
        finally
            deleteTree root

    /// With the shim first on PATH and WOOFWARE_DOTNET_LOCATOR_DOTNET_EXE naming the real muxer, the
    /// App runs the application as the real host would.
    [<Test>]
    let ``a dotnet shim first on PATH runs a framework-dependent launch given the real muxer`` () : unit =
        let root = freshDirectory ()

        try
            let run =
                runApp (Some (writeShim root)) (Some RealRuntime.muxerPath) (writeFrameworkDependent root)

            if run.ExitCode <> 42 then
                failwith $"WoofWare.PawPrint.App exited %d{run.ExitCode}, not 42.\nstderr:\n%s{run.Stderr}"
        finally
            deleteTree root

    [<Test>]
    let ``a dotnet shim first on PATH takes a self-contained launch's store from WOOFWARE_DOTNET_LOCATOR_DOTNET_EXE``
        ()
        : unit
        =
        let root = freshDirectory ()

        try
            let dotnet, store = writeSecondRoot root
            let run = runApp (Some (writeShim root)) (Some dotnet) (writeSelfContained root)
            run.Stderr |> shouldContainText store
        finally
            deleteTree root

    /// `shared_store::get_paths` asks for no store when the runtimeconfig names no TFM, so the root of
    /// the muxer is not needed: a self-contained application with no TFM runs through a muxer whose
    /// root holds no shared framework, as it does on real .NET.
    [<Test>]
    let ``a self-contained launch with no TFM needs no muxer root`` () : unit =
        let root = freshDirectory ()

        try
            let bare = Path.Combine (root, "bare")
            Directory.CreateDirectory bare |> ignore<DirectoryInfo>
            let bareDotnet = Path.Combine (bare, "dotnet")
            File.Move (writeShim root, bareDotnet)

            let directory = Path.Combine (root, "app")
            Directory.CreateDirectory directory |> ignore<DirectoryInfo>
            let frameworkDir = FrameworkUnderTest.sharedFrameworkDirectory ()

            // The runtime's own files, as a self-contained publish carries them.
            for file in Directory.GetFiles frameworkDir do
                let name = Path.GetFileName file

                if not (name.StartsWith ("Microsoft.NETCore.App.", StringComparison.Ordinal)) then
                    let target = Path.Combine (directory, name)
                    File.Copy (file, target)
                    File.SetAttributes (target, FileAttributes.Normal)

            let dll = Path.Combine (directory, guestName + ".dll")

            File.WriteAllBytes (
                dll,
                Roslyn.compileAssembly
                    guestName
                    OutputKind.ConsoleApplication
                    []
                    [ "public static class Program { public static int Main() { return 42; } }" ]
            )

            let version = Path.GetFileName frameworkDir

            File.WriteAllText (
                Path.Combine (directory, guestName + ".runtimeconfig.json"),
                $"""{{"runtimeOptions":{{"includedFrameworks":[{{"name":"Microsoft.NETCore.App","version":"%s{version}"}}]}}}}"""
            )

            let run = runApp None (Some bareDotnet) dll

            if run.ExitCode <> 42 then
                failwith $"WoofWare.PawPrint.App exited %d{run.ExitCode}, not 42.\nstderr:\n%s{run.Stderr}"
        finally
            deleteTree root

    /// The store sits beside the muxer whose root holds the frameworks, so the root is the one
    /// every framework directory lies three levels under, as `<root>/shared/<name>/<version>`, or
    /// none: the App never picks one of several.
    [<Test>]
    let ``muxerRootOf is the one root every framework directory lies under, or a refusal naming them`` () : unit =
        let netCore =
            "Microsoft.NETCore.App", "10.0.14", "/a/shared/Microsoft.NETCore.App/10.0.14"

        let aspNet =
            "Microsoft.AspNetCore.App", "10.0.14", "/a/shared/Microsoft.AspNetCore.App/10.0.14"

        HostAssemblies.muxerRootOf [ aspNet ; netCore ] |> shouldEqual (Ok "/a")

        let elsewhere =
            "Microsoft.AspNetCore.App", "10.0.14", "/b/shared/Microsoft.AspNetCore.App/10.0.14"

        for frameworks in
            [
                [ netCore ; elsewhere ]
                [
                    "Microsoft.NETCore.App", "10.0.14", "/a/shared/Microsoft.NETCore.App/10.0.13"
                ]
                [ "Microsoft.NETCore.App", "10.0.14", "/a/shared/Other/10.0.14" ]
                [ "Microsoft.NETCore.App", "10.0.14", "/a/packs/Microsoft.NETCore.App/10.0.14" ]
                [ "Microsoft.NETCore.App", "10.0.14", "Microsoft.NETCore.App/10.0.14" ]
            ] do
            HostAssemblies.muxerRootOf frameworks
            |> shouldEqual (
                Error (HostAssembliesError.FrameworkRootsDisagree (frameworks |> List.map (fun (_, _, d) -> d)))
            )

        HostAssemblies.muxerRootOf []
        |> shouldEqual (Error HostAssembliesError.NoInstalledFrameworks)
