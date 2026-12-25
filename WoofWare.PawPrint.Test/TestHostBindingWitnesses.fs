namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.Text.Json.Nodes
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// Guests whose binding depends on the trusted platform assemblies the host computes from the
/// `deps.json` files, each run under PawPrint and on the real runtime, which must agree. Each guest names `System.Web.HttpUtility`, an assembly of the shared framework, or an
/// assembly of its own directory.
///
/// The guests run on the framework as located, with no pinned pack, as the cross-assembly guests
/// do, and exit with a code which says which copy of the assembly each bind found.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestHostBindingWitnesses =

    /// The framework's `System.Web.HttpUtility` is version 10.0.0.0 on .NET 10 and 11.0.0.0 on
    /// .NET 11; the guests' own copies are below that.
    let private frameworkAssembly : string = "System.Web.HttpUtility"

    /// An assembly of `frameworkAssembly`'s name, defining the type the guests name, at version
    /// 0.0.0.0.
    let private fakeFrameworkAssembly : CrossAssemblySpec =
        CrossAssemblySpec.library
            frameworkAssembly
            []
            [
                """
namespace System.Web
{
    public sealed class HttpUtility
    {
    }
}
"""
            ]

    /// With no `deps.json`, the host trusts every assembly in the application's directory at no
    /// version, and the framework's copy of a name it also lists replaces it. So both a metadata reference and `Assembly.Load` bind the framework's
    /// `System.Web.HttpUtility`, and the guest exits 13; had either bound the directory's copy, it
    /// would exit lower.
    [<Test>]
    let ``With no deps.json, the framework's copy of a name beats the application directory's`` () : unit =
        {
            Assemblies =
                [
                    fakeFrameworkAssembly
                    CrossAssemblySpec.entryPoint
                        "BindingWitness.NoDepsJson"
                        []
                        [
                            """
using System;
using System.Reflection;

public static class Program
{
    public static int Main()
    {
        var byReference = typeof(System.Web.HttpUtility).Assembly.GetName().Version;
        var byName = Assembly.Load("System.Web.HttpUtility").GetName().Version;
        Console.WriteLine(byReference + " " + byName);
        return 10 + (byReference.Major >= 10 ? 1 : 0) + (byName.Major >= 10 ? 2 : 0);
    }
}
"""
                        ]
                ]
            EntryAssemblyName = "BindingWitness.NoDepsJson"
            ExpectedReturnCode = 13
        }
        |> CrossAssemblyHarness.runTest

    /// The guest's source for the witnesses below: it loads `name` by name, and exits 1 if that
    /// binds, 2 if it fails with `FileNotFoundException`.
    let private loadByName (name : string) : string =
        $$"""
using System;
using System.IO;
using System.Reflection;

public static class Program
{
    public static int Main()
    {
        try
        {
            var version = Assembly.Load("{{name}}").GetName().Version;
            Console.WriteLine("bound " + version);
            return 1;
        }
        catch (FileNotFoundException)
        {
            Console.WriteLine("not found");
            return 2;
        }
    }
}
"""

    /// A `deps.json` for a framework-dependent application whose entry assembly is `entry`, listing
    /// `packages` too: each a package name, its version, and the file it lists with the assembly
    /// and file version it states.
    let private depsJson (entry : string) (packages : (string * string * string * string) list) : string =
        let target = ".NETCoreApp,Version=v10.0"
        let targets = JsonObject ()
        let libraries = JsonObject ()

        let library (kind : string) : JsonObject =
            let o = JsonObject ()
            o.Add ("type", JsonValue.Create kind)
            o.Add ("serviceable", JsonValue.Create false)
            o.Add ("sha512", JsonValue.Create "")
            o

        let entryTarget = JsonObject ()
        let entryRuntime = JsonObject ()
        entryRuntime.Add (entry + ".dll", JsonObject ())
        entryTarget.Add ("runtime", entryRuntime)
        targets.Add ($"%s{entry}/1.0.0", entryTarget)
        libraries.Add ($"%s{entry}/1.0.0", library "project")

        for name, version, file, assemblyVersion in packages do
            let asset = JsonObject ()
            asset.Add ("assemblyVersion", JsonValue.Create assemblyVersion)
            asset.Add ("fileVersion", JsonValue.Create assemblyVersion)
            let runtime = JsonObject ()
            runtime.Add ($"lib/net10.0/%s{file}", asset)
            let packageTarget = JsonObject ()
            packageTarget.Add ("runtime", runtime)
            targets.Add ($"%s{name}/%s{version}", packageTarget)
            libraries.Add ($"%s{name}/%s{version}", library "package")

        let runtimeTarget = JsonObject ()
        runtimeTarget.Add ("name", JsonValue.Create target)
        runtimeTarget.Add ("signature", JsonValue.Create "")
        let allTargets = JsonObject ()
        allTargets.Add (target, targets)
        let root = JsonObject ()
        root.Add ("runtimeTarget", runtimeTarget)
        root.Add ("compilationOptions", JsonObject ())
        root.Add ("targets", allTargets)
        root.Add ("libraries", libraries)
        root.ToJsonString ()

    /// A runtimeconfig naming `Microsoft.NETCore.App` at the framework under test's version, as the
    /// oracle runs the guest.
    let private runtimeConfig () : string =
        let version = Path.GetFileName (FrameworkUnderTest.sharedFrameworkDirectory ())
        let tfm = "net" + version.Substring (0, version.IndexOf '.') + ".0"

        $"""{{"runtimeOptions":{{"tfm":"%s{tfm}","framework":{{"name":"Microsoft.NETCore.App","version":"%s{version}"}}}}}}"""

    /// Lay out `entry` with `files` (compiled images, by assembly name) and `deps`, run it on the
    /// real runtime and under PawPrint, and fail unless both exit with `expected`.
    let private runSpecWithDepsJson
        (entrySpec : CrossAssemblySpec)
        (files : CrossAssemblySpec list)
        (deps : string)
        (expected : int)
        : unit
        =
        let entry = entrySpec.Name
        let directory = Path.Combine (Path.GetTempPath (), Path.GetRandomFileName ())
        Directory.CreateDirectory directory |> ignore<DirectoryInfo>

        try
            let compiled = CrossAssemblyHarness.compileAssemblies (files @ [ entrySpec ])

            CrossAssemblyHarness.writeAssemblies directory compiled
            File.WriteAllText (Path.Combine (directory, entry + ".deps.json"), deps)
            File.WriteAllText (Path.Combine (directory, entry + ".runtimeconfig.json"), runtimeConfig ())

            let guest : PublishedGuest =
                {
                    Directory = directory
                    Dll = Path.Combine (directory, entry + ".dll")
                }

            match RealRuntime.executeAssemblyInPlace [||] guest.Dll with
            | RealRuntimeResult.NormalExit code when code = expected -> ()
            | other ->
                failwith
                    $"The real runtime ended %A{other}, but the witness expects exit %d{expected}: the witness disagrees with ground truth, so PawPrint was not run."

            let pawPrint =
                CrossAssemblyHarness.executeWithPawPrintFrom (GuestApplication.Publish guest) guest.Dll compiled.[entry]

            if pawPrint <> expected then
                failwith $"PawPrint exited %d{pawPrint}, but the real runtime exited %d{expected}."
        finally
            try
                Directory.Delete (directory, true)
            with
            | :? IOException
            | :? UnauthorizedAccessException -> ()

    /// `runSpecWithDepsJson` for an entry assembly that references none of `files`.
    let private runWithDepsJson
        (entry : string)
        (entrySource : string)
        (files : CrossAssemblySpec list)
        (deps : string)
        (expected : int)
        : unit
        =
        runSpecWithDepsJson (CrossAssemblySpec.entryPoint entry [] [ entrySource ]) files deps expected

    /// The `deps.json` lists `System.Web.HttpUtility` above the framework's version, so its entry
    /// stays in the TPA, and its file is missing. The host does not fall back to the framework's
    /// copy, so the load fails.
    [<Test>]
    let ``A file the deps.json lists and which is missing does not bind, though the framework has the name`` () : unit =
        let entry = "BindingWitness.MissingFile"

        runWithDepsJson
            entry
            (loadByName frameworkAssembly)
            []
            (depsJson entry [ frameworkAssembly, "99.0.0", frameworkAssembly + ".dll", "99.0.0.0" ])
            2

    /// The application and the framework both have `System.Web.HttpUtility`, and the host takes the one
    /// whose `deps.json` states the higher assembly version: the application's at 99.0.0.0, and the
    /// framework's over the application's at 1.0.0.0. The guest exits with the major version it bound.
    [<TestCase 99>]
    [<TestCase 1>]
    let ``Of two copies of a name, the one whose deps.json states the higher version binds``
        (applicationMajor : int)
        : unit
        =
        let entry = "BindingWitness.HigherVersion"
        let version = $"%d{applicationMajor}.0.0.0"

        let frameworkMajor =
            let version = Path.GetFileName (FrameworkUnderTest.sharedFrameworkDirectory ())
            Int32.Parse (version.Substring (0, version.IndexOf '.'))

        let guest =
            $$"""
using System.Reflection;

public static class Program
{
    public static int Main() => Assembly.Load("{{frameworkAssembly}}").GetName().Version.Major;
}
"""

        let applicationCopy =
            $$"""
[assembly: System.Reflection.AssemblyVersion("{{version}}")]

namespace System.Web
{
    public sealed class HttpUtility
    {
    }
}
"""

        runWithDepsJson
            entry
            guest
            [ CrossAssemblySpec.library frameworkAssembly [] [ applicationCopy ] ]
            (depsJson entry [ frameworkAssembly, version, frameworkAssembly + ".dll", version ])
            (max applicationMajor frameworkMajor)

    /// The directory holds an assembly its `deps.json` does not list. The TPA holds only what the
    /// `deps.json` lists, and `APP_PATHS` is unset, so the host does not bind it.
    [<Test>]
    let ``An assembly in the application's directory which its deps.json does not list does not bind`` () : unit =
        let entry = "BindingWitness.Unlisted"
        let sibling = "BindingWitness.Unlisted.Sibling"

        runWithDepsJson
            entry
            (loadByName sibling)
            [ CrossAssemblySpec.library sibling [] [ "public static class Sibling { }" ] ]
            (depsJson entry [])
            2

    /// The `deps.json` does not list the entry assembly, so the TPA does not name it, and a library
    /// was compiled against an older build of it. The library's reference binds the entry assembly
    /// that is loaded.
    [<Test>]
    let ``A library's reference to an older build of an unlisted entry assembly binds the loaded one`` () : unit =
        let entry = "BindingWitness.UnlistedEntry"
        let library = "BindingWitness.UnlistedEntry.Library"

        let shared (version : string) (answer : int) : string =
            $"[assembly: System.Reflection.AssemblyVersion(\"%s{version}\")] public static class Shared {{ public static int Answer() => %d{answer}; }}"

        let deps =
            let deps =
                JsonNode.Parse (depsJson entry [ library, "1.0.0", library + ".dll", "0.0.0.0" ])

            let removeEntry (from : JsonNode) : unit =
                if not (from.AsObject().Remove ($"%s{entry}/1.0.0")) then
                    failwith $"the deps.json does not list %s{entry}"

            removeEntry deps.["targets"].[deps.["runtimeTarget"].["name"].GetValue<string> ()]
            removeEntry deps.["libraries"]
            deps.ToJsonString ()

        runSpecWithDepsJson
            (CrossAssemblySpec.entryPoint
                entry
                [ library ]
                [
                    shared "2.0.0.0" 43
                    "public static class Program { public static int Main() => Library.Run(); }"
                ])
            [
                CrossAssemblySpec.library entry [] [ shared "1.0.0.0" 42 ]
                CrossAssemblySpec.library
                    library
                    [ entry ]
                    [
                        "public static class Library { public static int Run() => Shared.Answer(); }"
                    ]
            ]
            deps
            43

    /// What a process wrote, and how it exited.
    type private ProcessRun =
        {
            ExitCode : int
            Stdout : string
            Stderr : string
        }

    /// Run `fileName` in this process's environment, less what would have .NET's host look for
    /// assemblies elsewhere.
    let private runProcess (fileName : string) (arguments : string list) : ProcessRun =
        let psi = Diagnostics.ProcessStartInfo fileName

        for argument in arguments do
            psi.ArgumentList.Add argument

        for name in List.ofSeq psi.Environment.Keys do
            if RealRuntime.isHostingVariable name then
                psi.Environment.Remove name |> ignore<bool>

        psi.UseShellExecute <- false
        psi.RedirectStandardOutput <- true
        psi.RedirectStandardError <- true

        use proc =
            Diagnostics.Process.Start psi
            |> Option.ofObj
            |> Option.defaultWith (fun () -> failwith $"Process.Start returned null for %s{fileName}")

        let stdout = proc.StandardOutput.ReadToEndAsync ()
        let stderr = proc.StandardError.ReadToEndAsync ()

        if not (proc.WaitForExit (TimeSpan.FromMinutes 10.0)) then
            proc.Kill true
            failwith $"%s{fileName} %A{arguments} did not exit within ten minutes."

        {
            ExitCode = proc.ExitCode
            Stdout = stdout.Result
            Stderr = stderr.Result
        }

    /// A self-contained application: the framework under test's files beside the guest, with the
    /// framework's `System.Web.HttpUtility` replaced by one at version 0.0.0.0, and a self-contained
    /// `deps.json` and runtimeconfig. The host reads only the application's `deps.json`, so the
    /// guest binds the application's copy. The guest is run on the real
    /// host through the framework under test's `dotnet exec`, and under PawPrint through
    /// `WoofWare.PawPrint.App`, as a user runs it, on the test host's own runtime.
    [<Test>]
    let ``WoofWare.PawPrint.App binds a self-contained application's own assemblies`` () : unit =
        let servicing = "/opt/coreservicing"

        if Path.Exists servicing then
            Assert.Inconclusive $"%s{servicing} exists, so the App refuses every launch on this machine."

        let root =
            FrameworkUnderTest.resolveLinks (Directory.CreateTempSubdirectory "pawprint-self-contained-").FullName

        try
            let entry = "BindingWitness.SelfContained"
            let frameworkDir = FrameworkUnderTest.sharedFrameworkDirectory ()

            // The runtime's own files, as a self-contained publish carries them.
            for file in Directory.GetFiles frameworkDir do
                let name = Path.GetFileName file

                if not (name.StartsWith ("Microsoft.NETCore.App.", StringComparison.Ordinal)) then
                    let target = Path.Combine (root, name)
                    File.Copy (file, target)
                    File.SetAttributes (target, FileAttributes.Normal)

            let compiled =
                CrossAssemblyHarness.compileAssemblies
                    [
                        fakeFrameworkAssembly
                        CrossAssemblySpec.entryPoint entry [] [ loadByName frameworkAssembly ]
                    ]

            // Over the framework's copy.
            CrossAssemblyHarness.writeAssemblies root compiled

            // The framework's manifest, with the guest's library added: what the SDK writes for a
            // self-contained publish, less the libraries this guest does not need.
            let deps =
                JsonNode.Parse (File.ReadAllText (Path.Combine (frameworkDir, "Microsoft.NETCore.App.deps.json")))

            let target = deps.["runtimeTarget"].["name"].GetValue<string> ()
            let guestTarget = JsonObject ()
            let runtime = JsonObject ()
            runtime.Add (entry + ".dll", JsonObject ())
            guestTarget.Add ("runtime", runtime)
            deps.["targets"].[target].AsObject().Add ($"%s{entry}/1.0.0", guestTarget)
            let guestLibrary = JsonObject ()
            guestLibrary.Add ("type", JsonValue.Create "project")
            guestLibrary.Add ("serviceable", JsonValue.Create false)
            guestLibrary.Add ("sha512", JsonValue.Create "")
            deps.["libraries"].AsObject().Add ($"%s{entry}/1.0.0", guestLibrary)
            File.WriteAllText (Path.Combine (root, entry + ".deps.json"), deps.ToJsonString ())

            let version = Path.GetFileName frameworkDir
            let tfm = "net" + version.Substring (0, version.IndexOf '.') + ".0"

            File.WriteAllText (
                Path.Combine (root, entry + ".runtimeconfig.json"),
                $"""{{"runtimeOptions":{{"tfm":"%s{tfm}","includedFrameworks":[{{"name":"Microsoft.NETCore.App","version":"%s{version}"}}]}}}}"""
            )

            let dll = Path.Combine (root, entry + ".dll")
            let real = runProcess RealRuntime.muxerPath [ "exec" ; dll ]

            if real.ExitCode <> 1 || real.Stdout.Trim () <> "bound 0.0.0.0" then
                failwith
                    $"The real host exited %d{real.ExitCode} with stdout %A{real.Stdout} and stderr %A{real.Stderr}, but the witness expects exit 1 and \"bound 0.0.0.0\": it disagrees with ground truth, so PawPrint was not run."

            // The App runs on the test host's runtime, whose muxer may be another installation's
            // than the framework under test's: <root>/shared/Microsoft.NETCore.App/<version>.
            let hostMuxer =
                Path.Combine (
                    Path.GetDirectoryName (Path.GetDirectoryName (Path.GetDirectoryName HostImage.frameworkDirectory)),
                    "dotnet"
                )

            let app =
                runProcess hostMuxer [ Path.Combine (AppContext.BaseDirectory, "WoofWare.PawPrint.App.dll") ; dll ]

            if app.ExitCode <> real.ExitCode || app.Stdout <> real.Stdout then
                failwith
                    $"WoofWare.PawPrint.App exited %d{app.ExitCode} with stdout %A{app.Stdout}, but the real host exited %d{real.ExitCode} with stdout %A{real.Stdout}.\nThe App's stderr:\n%s{app.Stderr}"
        finally
            try
                Directory.Delete (root, true)
            with
            | :? IOException
            | :? UnauthorizedAccessException -> ()

    /// CoreCLR runs the file the trusted platform assemblies name for the entry assembly's simple
    /// name in place of the image it was given: measured on .NET 10 and 11, a guest named
    /// `System.Web.HttpUtility` ran the framework's assembly, and failed with
    /// `MissingMethodException`. PawPrint refuses at startup, before any guest code runs.
    [<Test>]
    let ``Startup refuses an entry assembly whose simple name the trusted platform assemblies give another file``
        ()
        : unit
        =
        let image =
            Roslyn.compileAssembly
                frameworkAssembly
                Microsoft.CodeAnalysis.OutputKind.ConsoleApplication
                []
                [ "public static class Program { public static int Main() { return 0; } }" ]

        let _, loggerFactory = LoggerFactory.makeTest ()
        use _loggerFactoryResource = loggerFactory
        use peImage = new MemoryStream (image)

        let assemblies =
            FrameworkUnderTest.assembliesFor GuestFramework.Located GuestApplication.InMemory

        let e =
            Assert.Throws<Exception> (fun () ->
                Program.beginStartup loggerFactory (Some "Guest.cs") peImage (HostConfig.Default assemblies)
                |> ignore<Program.Startup>
            )

        e.Message
        |> shouldContainText "CoreCLR would run that file instead of the entry image"

    /// The trusted platform assemblies name the entry assembly's own file, but the image run is
    /// another build of it with the same module version ID and a different method body: CoreCLR
    /// would run the file, so startup refuses, as it does when the file is not there to compare. The
    /// file's own image starts.
    [<Test>]
    let ``Startup refuses an entry image whose content differs from the file the TPA names for it`` () : unit =
        let entry = "BindingWitness.Rebuilt"

        let original =
            Roslyn.compileOptimizedAssembly
                entry
                Microsoft.CodeAnalysis.OutputKind.ConsoleApplication
                [ "public static class Program { public static int Main() { return 7; } }" ]

        // `Main`'s tiny-format body: header 0x0A, `ldc.i4.7`, `ret`. Made `ldc.i4.6`.
        let at =
            [ 0 .. original.Length - 3 ]
            |> List.filter (fun i -> original.[i] = 0x0Auy && original.[i + 1] = 0x1Duy && original.[i + 2] = 0x2Auy)
            |> List.exactlyOne

        let rebuilt = Array.copy original
        rebuilt.[at + 1] <- 0x1Cuy

        let directory = Path.Combine (Path.GetTempPath (), Path.GetRandomFileName ())
        Directory.CreateDirectory directory |> ignore<DirectoryInfo>

        try
            let path = Path.Combine (directory, entry + ".dll")
            File.WriteAllBytes (path, original)

            let assemblies =
                FrameworkUnderTest.assembliesFor GuestFramework.Located GuestApplication.InMemory
                |> TpaFixtures.withEntry entry path

            let _, loggerFactory = LoggerFactory.makeTest ()
            use _loggerFactoryResource = loggerFactory

            let start (image : byte[]) : unit =
                use peImage = new MemoryStream (image)

                Program.beginStartup loggerFactory (Some path) peImage (HostConfig.Default assemblies)
                |> ignore<Program.Startup>

            start original

            let e = Assert.Throws<Exception> (fun () -> start rebuilt)

            e.Message
            |> shouldContainText "CoreCLR would run that file instead of the entry image"

            // Whatever it is, it cannot be checked.
            File.Delete path
            let e = Assert.Throws<Exception> (fun () -> start original)
            e.Message |> shouldContainText "cannot be read to check"
        finally
            Directory.Delete (directory, true)
