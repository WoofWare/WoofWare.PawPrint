namespace WoofWare.PawPrint.Test

open System
open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// `HostPath.realPath`, which the App names a guest's assembly by, as hostfxr names an app by
/// the `realpath(3)` of the path it was given. Checked against `FrameworkUnderTest.resolveLinks`,
/// which resolves links by a separate walk.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestHostPath =

    /// A scratch tree holding `releases/v1/Guest.dll`, with `current` a relative link to
    /// `releases/v1` and `Linked.dll` an absolute link to the assembly.
    let private withTree (body : string -> unit) : unit =
        if OperatingSystem.IsWindows () then
            Assert.Ignore "realpath(3) and this tree's symbolic links are a Unix host's."

        let root = Directory.CreateTempSubdirectory "pawprint-host-path-"

        try
            let release =
                Directory.CreateDirectory (Path.Combine (root.FullName, "releases", "v1"))

            File.WriteAllBytes (Path.Combine (release.FullName, "Guest.dll"), [||])

            Directory.CreateSymbolicLink (Path.Combine (root.FullName, "current"), Path.Combine ("releases", "v1"))
            |> ignore<FileSystemInfo>

            File.CreateSymbolicLink (
                Path.Combine (root.FullName, "Linked.dll"),
                Path.Combine (release.FullName, "Guest.dll")
            )
            |> ignore<FileSystemInfo>

            body root.FullName
        finally
            root.Delete true

    [<Test>]
    let ``Every link along the path is resolved, as realpath does`` () : unit =
        withTree (fun root ->
            let expected =
                FrameworkUnderTest.resolveLinks (Path.Combine (root, "releases", "v1", "Guest.dll"))

            for spelling in
                [
                    Path.Combine (root, "releases", "v1", "Guest.dll")
                    Path.Combine (root, "current", "Guest.dll")
                    Path.Combine (root, "Linked.dll")
                    Path.Combine (root, "current", "..", "v1", "Guest.dll")
                ] do
                HostPath.realPath spelling |> shouldEqual (Ok expected)

            expected |> shouldContainText (Path.Combine ("releases", "v1", "Guest.dll"))
        )

    [<Test>]
    let ``A path's bytes decode exactly when they are UTF-8`` () : unit =
        let utf8 = Text.UTF8Encoding (false, true)

        let property (bytes : byte[]) : bool =
            let strict =
                try
                    Some (utf8.GetString bytes)
                with :? Text.DecoderFallbackException ->
                    None

            match HostPath.decodePath bytes, strict with
            | Ok decoded, Some expected -> decoded = expected
            | Error _, None -> true
            | _ -> false

        FsCheck.Check.One (
            FsCheck.Config.QuickThrowOnFailure.WithMaxTest 2000,
            FsCheck.FSharp.Prop.forAll
                (FsCheck.FSharp.ArbMap.defaults |> FsCheck.FSharp.ArbMap.arbitrary<byte[]>)
                property
        )

        let accented = "/opt/caf\u00e9/Guest.dll"

        HostPath.decodePath (Text.Encoding.UTF8.GetBytes accented)
        |> shouldEqual (Ok accented)

        match HostPath.decodePath [| 0x2Fuy ; 0xFFuy |] with
        | Ok s -> failwith $"decoded invalid UTF-8 as %A{s}"
        | Error message -> message |> shouldContainText "FF"

    [<Test>]
    let ``A path that does not exist is refused, naming it`` () : unit =
        withTree (fun root ->
            let missing = Path.Combine (root, "absent", "Guest.dll")

            match HostPath.realPath missing with
            | Ok resolved -> failwith $"%s{missing} resolved to %s{resolved}"
            | Error message -> message |> shouldContainText missing
        )

    [<Test>]
    let ``On a Unix host, the App reads the assembly from the path it names it by`` () : unit =
        withTree (fun root ->
            let launch =
                HostPath.parse (Path.Combine (root, "current", "Guest.dll"))
                |> Result.defaultWith failwith

            let expected =
                FrameworkUnderTest.resolveLinks (Path.Combine (root, "releases", "v1", "Guest.dll"))

            launch.Image |> shouldEqual expected
            launch.AssemblyPath |> shouldEqual (Some expected)
        )

    [<Test>]
    let ``Paths a real host might launch differently are refused, naming them`` () : unit =
        withTree (fun root ->
            let release = Path.Combine (root, "releases", "v1")
            File.WriteAllBytes (Path.Combine (release, "Guest.exe"), [||])
            File.WriteAllBytes (Path.Combine (release, "ver\\Guest.dll"), [||])

            let links =
                [
                    "ToExe.dll", Path.Combine (release, "Guest.exe")
                    "ToBackslash.dll", Path.Combine (release, "ver\\Guest.dll")
                    "NoExtension", Path.Combine (release, "Guest.dll")
                ]

            for name, target in links do
                File.CreateSymbolicLink (Path.Combine (root, name), target)
                |> ignore<FileSystemInfo>

            for name, _ in links do
                let spelling = Path.Combine (root, name)

                match HostPath.parse spelling with
                | Ok launch -> failwith $"%s{spelling} was accepted, as %s{launch.Image}"
                | Error message -> message |> shouldContainText spelling
        )

/// `HostPath.parse` against `dotnet <path>` on the real host, over generated file layouts. Each
/// layout puts the guest under an awkward name and names it by an awkward spelling (a symbolic
/// link to a file or a directory, a chain of links, a relative path, a `..`); wherever `parse`
/// accepts the spelling, the App must launch the guest exactly as the real host does: the same
/// `GetCommandLineArgs()[0]`, the same `AppContext.BaseDirectory`, and the same
/// `runtimeconfig.json`, both for the App's AppContext properties and for its framework choice.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestHostPathRealHost =

    open System.Diagnostics
    open System.Text.Json
    open FsCheck
    open FsCheck.FSharp
    open Microsoft.CodeAnalysis

    let private markerName : string = "PawPrintTest.Marker"

    let private guestSource : string =
        """
public static class Program
{
    public static int Main(string[] args)
    {
        var marker = System.AppContext.GetData("PawPrintTest.Marker") as string ?? "<null>";
        System.IO.File.WriteAllText(
            args[0],
            System.Environment.GetCommandLineArgs()[0] + "\0" + System.AppContext.BaseDirectory + "\0" + marker);
        return 0;
    }
}
"""

    let private guestImage : Lazy<byte[]> =
        lazy (Roslyn.compileOptimizedAssembly "HostPathGuest" OutputKind.ConsoleApplication [ guestSource ])

    /// A runtimeconfig on the framework under test, carrying `marker` as a property, so that the
    /// guest reports which of several candidate files the host read.
    let private runtimeConfig (marker : string) : string =
        let version = Path.GetFileName (FrameworkUnderTest.sharedFrameworkDirectory ())
        let tfm = "net" + version.Substring (0, version.IndexOf '.') + ".0"

        let framework = Nodes.JsonObject ()
        framework.["name"] <- Nodes.JsonValue.Create "Microsoft.NETCore.App"
        framework.["version"] <- Nodes.JsonValue.Create version
        let properties = Nodes.JsonObject ()
        properties.[markerName] <- Nodes.JsonValue.Create marker
        let options = Nodes.JsonObject ()
        options.["tfm"] <- Nodes.JsonValue.Create tfm
        options.["rollForward"] <- Nodes.JsonValue.Create "Disable"
        options.["framework"] <- framework
        options.["configProperties"] <- properties
        let document = Nodes.JsonObject ()
        document.["runtimeOptions"] <- options
        document.ToJsonString ()

    /// How a layout names the guest.
    type private Spelling =
        /// The target's absolute path.
        | Direct
        /// The target's path relative to the test host's working directory.
        | Relative
        /// Through `<root>/up/..`.
        | ThroughParent
        /// Through `<root>/dl`, a link to the target's directory.
        | DirectoryLink
        /// `<root>/l/<name>`, a link to the target, by absolute or relative target.
        | FileLink of name : string * relativeTarget : bool
        /// `<root>/l/<first>`, a link to `<root>/m/<second>`, a link to the target.
        | Chain of first : string * second : string

    type private Layout =
        {
            /// The target's directory is `<root>/t/<TargetDir>`.
            TargetDir : string
            TargetFile : string
            Spelling : Spelling
        }

    /// A path component of up to four characters: any printable ASCII character but `/` (a
    /// backslash is a separator to hostfxr's `get_filename_without_ext` but not to .NET on Unix,
    /// and a colon separates CoreCLR's path lists), a tab and a newline, and non-ASCII letters,
    /// one of them outside the Basic Multilingual Plane.
    let private stemGen : Gen<string> =
        let printable =
            [ 0x20..0x7E ] |> List.map (char >> string) |> List.filter (fun c -> c <> "/")

        Gen.elements (printable @ [ "\t" ; "\n" ; "é" ; "中" ; "\U0001F600" ])
        |> Gen.nonEmptyListOf
        |> Gen.map (fun atoms -> System.String.Concat (List.truncate 4 atoms))

    let private isComponent (name : string) : bool = name <> "." && name <> ".."

    let private nameGen : Gen<string> =
        gen {
            let! stem = stemGen

            let! extension =
                Gen.frequency
                    [
                        3, Gen.constant ".dll"
                        1, Gen.constant ".exe"
                        1, Gen.constant ".DLL"
                        1, Gen.constant ""
                    ]

            return stem + extension
        }
        |> Gen.filter isComponent

    let private layoutGen : Gen<Layout> =
        gen {
            let! targetDir = stemGen |> Gen.filter isComponent
            let! targetFile = nameGen

            let! spelling =
                Gen.oneof
                    [
                        Gen.constant Spelling.Direct
                        Gen.constant Spelling.Relative
                        Gen.constant Spelling.ThroughParent
                        Gen.constant Spelling.DirectoryLink
                        Gen.map2 (fun n r -> Spelling.FileLink (n, r)) nameGen (Gen.elements [ true ; false ])
                        Gen.map2 (fun a b -> Spelling.Chain (a, b)) nameGen nameGen
                    ]

            return
                {
                    TargetDir = targetDir
                    TargetFile = targetFile
                    Spelling = spelling
                }
        }

    /// Build `layout` under `root`, and return the spelling that names the guest.
    let private build (root : string) (layout : Layout) : string =
        let targetDir = Path.Combine (root, "t", layout.TargetDir)
        Directory.CreateDirectory targetDir |> ignore<DirectoryInfo>
        let target = Path.Combine (targetDir, layout.TargetFile)
        File.WriteAllBytes (target, guestImage.Force ())

        match layout.Spelling with
        | Spelling.Direct -> target
        | Spelling.Relative -> Path.GetRelativePath (Environment.CurrentDirectory, target)
        | Spelling.ThroughParent ->
            Directory.CreateDirectory (Path.Combine (root, "up")) |> ignore<DirectoryInfo>
            root + "/up/../t/" + layout.TargetDir + "/" + layout.TargetFile
        | Spelling.DirectoryLink ->
            Directory.CreateSymbolicLink (Path.Combine (root, "dl"), targetDir)
            |> ignore<FileSystemInfo>

            Path.Combine (root, "dl", layout.TargetFile)
        | Spelling.FileLink (name, relativeTarget) ->
            Directory.CreateDirectory (Path.Combine (root, "l")) |> ignore<DirectoryInfo>
            let link = Path.Combine (root, "l", name)

            let pointsAt =
                if relativeTarget then
                    "../t/" + layout.TargetDir + "/" + layout.TargetFile
                else
                    target

            File.CreateSymbolicLink (link, pointsAt) |> ignore<FileSystemInfo>
            link
        | Spelling.Chain (first, second) ->
            Directory.CreateDirectory (Path.Combine (root, "l")) |> ignore<DirectoryInfo>
            Directory.CreateDirectory (Path.Combine (root, "m")) |> ignore<DirectoryInfo>
            let middle = Path.Combine (root, "m", second)
            File.CreateSymbolicLink (middle, target) |> ignore<FileSystemInfo>
            let link = Path.Combine (root, "l", first)
            File.CreateSymbolicLink (link, middle) |> ignore<FileSystemInfo>
            link

    /// Where a host might look for the runtimeconfig of the app at `resolved`, named as
    /// `spelling`. These only place candidates for the real host to choose between; nothing here
    /// decides which one is right.
    let private candidateConfigs (resolved : string) (spelling : string) : string list =
        let directory = resolved.Substring (0, resolved.LastIndexOf '/')
        let name = resolved.Substring (resolved.LastIndexOf '/' + 1)
        let afterBackslash = name.Substring (name.LastIndexOf '\\' + 1)

        let stem =
            match afterBackslash.LastIndexOf '.' with
            | -1 -> afterBackslash
            | dot -> afterBackslash.Substring (0, dot)

        [
            RuntimeConfig.pathForAssembly resolved
            directory + "/" + stem + ".runtimeconfig.json"
            RuntimeConfig.pathForAssembly (Path.GetFullPath spelling)
        ]

    /// The marker `file` carries, or `None` if there is no such file.
    let private markerIn (file : string) : string option =
        if File.Exists file then
            RuntimeConfig.parse
                {
                    Main = Some (File.ReadAllBytes file)
                    Dev = None
                    RollForwardVariable = None
                }
            |> Result.toOption
            |> Option.bind (fun properties -> AppContextProperties.toMap properties |> Map.tryFind markerName)
        else
            None

    /// The real host's `dotnet <spelling>`: the guest's argv[0], base directory and marker, or
    /// `Error` describing how the launch ended without them.
    let private realHost (root : string) (spelling : string) : Result<string * string * string, string> =
        let output = Path.Combine (root, "out.txt")
        let psi = ProcessStartInfo RealRuntime.muxerPath
        psi.ArgumentList.Add spelling
        psi.ArgumentList.Add output
        psi.WorkingDirectory <- Environment.CurrentDirectory
        psi.UseShellExecute <- false
        psi.RedirectStandardOutput <- true
        psi.RedirectStandardError <- true

        for name in [ "DOTNET_STARTUP_HOOKS" ; "DOTNET_ROLL_FORWARD" ] do
            psi.Environment.Remove name |> ignore<bool>

        use proc = Process.Start psi
        let stdout = proc.StandardOutput.ReadToEndAsync ()
        let stderr = proc.StandardError.ReadToEndAsync ()

        if not (proc.WaitForExit (TimeSpan.FromSeconds 60.0)) then
            proc.Kill true
            failwith $"dotnet %s{spelling} did not exit within a minute."

        stdout.Wait ()

        if proc.ExitCode = 0 && File.Exists output then
            match File.ReadAllText(output).Split '\000' with
            | [| argv0 ; baseDirectory ; marker |] -> Ok (argv0, baseDirectory, marker)
            | lines -> Error $"the guest wrote %A{lines}"
        else
            Error $"exit %d{proc.ExitCode}; stdout %s{stdout.Result}; stderr %s{stderr.Result}"

    [<Test>]
    let ``Wherever the App accepts a path, it launches the guest as dotnet does`` () : unit =
        if OperatingSystem.IsWindows () then
            Assert.Ignore "The layouts' symbolic links and the App's realpath are a Unix host's."

        let mutable accepted = 0
        let mutable refused = 0

        let property (layout : Layout) : bool =
            let root = Directory.CreateTempSubdirectory "pawprint-host-path-real-"

            try
                let spelling = build root.FullName layout

                match HostPath.parse spelling with
                | Error _ ->
                    refused <- refused + 1
                    true
                | Ok launch ->
                    accepted <- accepted + 1

                    candidateConfigs launch.Image spelling
                    |> List.iteri (fun i file ->
                        // On a case-insensitive filesystem two candidates can be one file; the
                        // markers are read back from the files, so the first written stands.
                        if not (File.Exists file) then
                            File.WriteAllText (file, runtimeConfig $"m%d{i}")
                    )

                    match realHost root.FullName spelling with
                    | Error reason -> failwith $"The App accepted %s{spelling}, which dotnet does not run: %s{reason}"
                    | Ok (argv0, baseDirectory, marker) ->
                        let appMarker =
                            HostRuntimeConfig.forAssembly [] launch.Image
                            |> AppContextProperties.toMap
                            |> Map.tryFind markerName

                        let locatorMarker =
                            try
                                markerIn (
                                    WoofWare.DotnetRuntimeLocator.DotnetRuntime.RuntimeConfigPathForDll launch.Image
                                )
                            with e ->
                                Some $"<locator threw: %s{e.Message}>"

                        let app =
                            launch.AssemblyPath,
                            launch.AssemblyPath |> Option.map AppContextProperties.baseDirectoryOf,
                            appMarker,
                            locatorMarker

                        let real : string option * Result<string, string> option * string option * string option =
                            Some argv0, Some (Ok baseDirectory), Some marker, Some marker

                        if app <> real then
                            failwith
                                $"The App launches %s{spelling} as %A{app} (argv[0], base directory, runtimeconfig for properties, runtimeconfig for the framework), but dotnet as %A{real}"

                        true
            finally
                root.Delete true

        Check.One (Config.QuickThrowOnFailure.WithMaxTest 300, Prop.forAll (Arb.fromGen layoutGen) property)

        TestContext.Progress.WriteLine $"HostPath.parse accepted %d{accepted} layouts and refused %d{refused}."
        // Both outcomes must be common, or the property says little about one of them.
        accepted |> shouldBeGreaterThan 30
        refused |> shouldBeGreaterThan 30
