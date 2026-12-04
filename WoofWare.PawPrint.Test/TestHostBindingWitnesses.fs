namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.Text.Json.Nodes
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// Guests whose binding depends on the trusted platform assemblies the host computes from the
/// `deps.json` files (issue #2351), each run under PawPrint and on the real runtime, which must
/// agree. Each guest names `System.Web.HttpUtility`, an assembly of the shared framework, or an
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
    /// version, and the framework's copy of a name it also lists replaces it (fact 7 and 10 of the
    /// plan). So both a metadata reference and `Assembly.Load` bind the framework's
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
    let private runWithDepsJson
        (entry : string)
        (entrySource : string)
        (files : CrossAssemblySpec list)
        (deps : string)
        (expected : int)
        : unit
        =
        let directory = Path.Combine (Path.GetTempPath (), Path.GetRandomFileName ())
        Directory.CreateDirectory directory |> ignore<DirectoryInfo>

        try
            let compiled =
                CrossAssemblyHarness.compileAssemblies (
                    files @ [ CrossAssemblySpec.entryPoint entry [] [ entrySource ] ]
                )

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

    /// The `deps.json` lists `System.Web.HttpUtility` above the framework's version, so its entry
    /// stays in the TPA, and its file is missing. The host does not fall back to the framework's
    /// copy (the plan's measured table, "deps says 12.0.0.0, file deleted"), so the load fails.
    [<Test>]
    let ``A file the deps.json lists and which is missing does not bind, though the framework has the name`` () : unit =
        let entry = "BindingWitness.MissingFile"

        runWithDepsJson
            entry
            (loadByName frameworkAssembly)
            []
            (depsJson entry [ frameworkAssembly, "99.0.0", frameworkAssembly + ".dll", "99.0.0.0" ])
            2

    /// The directory holds an assembly its `deps.json` does not list. The TPA holds only what the
    /// `deps.json` lists, and `APP_PATHS` is unset, so the host does not bind it (fact 17 and 18
    /// of the plan).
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

    /// What a process wrote, and how it exited.
    type private ProcessRun =
        {
            ExitCode : int
            Stdout : string
            Stderr : string
        }

    let private runProcess (fileName : string) (arguments : string list) : ProcessRun =
        let psi = Diagnostics.ProcessStartInfo fileName

        for argument in arguments do
            psi.ArgumentList.Add argument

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
    /// guest binds the application's copy (decision 7 of the plan). The guest is run on the real
    /// host through the framework under test's `dotnet exec`, and under PawPrint through
    /// `WoofWare.PawPrint.App`, as a user runs it, on the test host's own runtime.
    [<Test>]
    let ``WoofWare.PawPrint.App binds a self-contained application's own assemblies`` () : unit =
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
    /// would run the file, so startup refuses. The file's own image starts.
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
        finally
            Directory.Delete (directory, true)

    /// A library caller may pass the entry image as `File.Open (path, FileMode.Open,
    /// FileAccess.Read)`, which holds the file with `FileShare.None`; when the trusted platform
    /// assemblies name that same file for the entry, as they do for a publish, startup still checks
    /// it is the image, through the caller's stream. A file the TPA names which another holder
    /// locks, while the image comes from elsewhere, cannot be read, and is refused.
    [<Test>]
    let ``Startup accepts an entry image the caller holds open exclusively`` () : unit =
        let entry = "BindingWitness.Exclusive"

        let image =
            Roslyn.compileOptimizedAssembly
                entry
                Microsoft.CodeAnalysis.OutputKind.ConsoleApplication
                [ "public static class Program { public static int Main() { return 7; } }" ]

        let directory = Path.Combine (Path.GetTempPath (), Path.GetRandomFileName ())
        Directory.CreateDirectory directory |> ignore<DirectoryInfo>

        try
            let path = Path.Combine (directory, entry + ".dll")
            File.WriteAllBytes (path, image)
            let copy = Path.Combine (directory, "copy", entry + ".dll")
            Directory.CreateDirectory (Path.GetDirectoryName copy) |> ignore<DirectoryInfo>
            File.WriteAllBytes (copy, image)

            let assemblies =
                FrameworkUnderTest.assembliesFor GuestFramework.Located GuestApplication.InMemory
                |> TpaFixtures.withEntry entry path

            let _, loggerFactory = LoggerFactory.makeTest ()
            use _loggerFactoryResource = loggerFactory

            let start (image : Stream) : unit =
                Program.beginStartup loggerFactory (Some path) image (HostConfig.Default assemblies)
                |> ignore<Program.Startup>

            // Where startup leaves the image's position when the file opens a second time, which
            // reading the file through the caller's handle must not change.
            let expectedPosition =
                use shared = new FileStream (path, FileMode.Open, FileAccess.Read, FileShare.Read)
                start shared
                shared.Position

            do
                use held = File.Open (path, FileMode.Open, FileAccess.Read)
                start held
                held.Position |> shouldEqual expectedPosition

            do
                use locked = File.Open (path, FileMode.Open, FileAccess.Read)

                for image in
                    [
                        new MemoryStream (image) :> Stream
                        File.Open (copy, FileMode.Open, FileAccess.Read) :> Stream
                    ] do
                    use image = image
                    let e = Assert.Throws<Exception> (fun () -> start image)

                    e.Message
                    |> shouldContainText "CoreCLR would run that file instead of the entry image"
        finally
            Directory.Delete (directory, true)

    /// A publish whose runtimeconfig names a framework other than `Microsoft.NETCore.App` is
    /// refused: the real-runtime oracle runs it on `Microsoft.NETCore.App` alone.
    [<Test>]
    let ``assembliesFor refuses a publish naming a framework the oracle does not run it on`` () : unit =
        let directory = Path.Combine (Path.GetTempPath (), Path.GetRandomFileName ())
        Directory.CreateDirectory directory |> ignore<DirectoryInfo>

        try
            let entry = "BindingWitness.AspNetPublish"
            let dll = Path.Combine (directory, entry + ".dll")

            File.WriteAllBytes (
                dll,
                Roslyn.compileAssembly
                    entry
                    Microsoft.CodeAnalysis.OutputKind.ConsoleApplication
                    []
                    [ "public static class Program { public static void Main() { } }" ]
            )

            File.WriteAllText (Path.Combine (directory, entry + ".deps.json"), depsJson entry [])
            let version = Path.GetFileName (FrameworkUnderTest.sharedFrameworkDirectory ())

            let aspNetVersion =
                Path.GetFileName (FrameworkUnderTest.aspNetCoreFrameworkDirectory ())

            File.WriteAllText (
                Path.Combine (directory, entry + ".runtimeconfig.json"),
                $"""{{"runtimeOptions":{{"frameworks":[{{"name":"Microsoft.NETCore.App","version":"%s{version}"}},{{"name":"Microsoft.AspNetCore.App","version":"%s{aspNetVersion}"}}]}}}}"""
            )

            let guest : PublishedGuest =
                {
                    Directory = directory
                    Dll = dll
                }

            let e =
                Assert.Throws<Exception> (fun () ->
                    FrameworkUnderTest.assembliesFor GuestFramework.Located (GuestApplication.Publish guest)
                    |> ignore<TrustedPlatformAssemblies>
                )

            e.Message |> shouldContainText "Microsoft.AspNetCore.App"
        finally
            Directory.Delete (directory, true)

    /// `image` with its manifest's culture made `culture`, a name the image's string heap already
    /// holds (here, a type's name).
    let internal withCulture (culture : string) (image : byte[]) : byte[] =
        let patched = Array.copy image

        use pe =
            new System.Reflection.PortableExecutable.PEReader (
                System.Collections.Immutable.ImmutableArray.Create<byte> image
            )

        let metadata = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader pe

        let cultureName =
            metadata.TypeDefinitions
            |> Seq.map (fun h -> (metadata.GetTypeDefinition h).Name)
            |> Seq.find (fun h -> metadata.GetString h = culture)

        let heapIndex (heap : System.Reflection.Metadata.Ecma335.HeapIndex) : int =
            if System.Reflection.Metadata.Ecma335.MetadataReaderExtensions.GetHeapSize (metadata, heap) < 65536 then
                2
            else
                4

        // ECMA-335 II.22.2: HashAlgId (4), four version parts (8), Flags (4), PublicKey, Name, Culture.
        let offset =
            pe.PEHeaders.MetadataStartOffset
            + System.Reflection.Metadata.Ecma335.MetadataReaderExtensions.GetTableMetadataOffset (
                metadata,
                System.Reflection.Metadata.Ecma335.TableIndex.Assembly
            )
            + 16
            + heapIndex System.Reflection.Metadata.Ecma335.HeapIndex.Blob
            + heapIndex System.Reflection.Metadata.Ecma335.HeapIndex.String

        let value =
            System.Reflection.Metadata.Ecma335.MetadataTokens.GetHeapOffset cultureName

        if heapIndex System.Reflection.Metadata.Ecma335.HeapIndex.String = 2 then
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian (Span (patched, offset, 2), uint16 value)
        else
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian (Span (patched, offset, 4), value)

        patched

    /// CoreCLR binds an entry assembly with a culture through the satellite directories under its
    /// resource roots (measured; the plan's "As built (stage 3)"), which PawPrint does not model; startup refuses
    /// one, whatever the trusted platform assemblies hold.
    [<Test>]
    let ``Startup refuses an entry assembly with a culture`` () : unit =
        let image =
            Roslyn.compileAssembly
                "BindingWitness.Cultured"
                Microsoft.CodeAnalysis.OutputKind.ConsoleApplication
                []
                [
                    "public static class Program { public static int Main() { return 0; } } public class fr { }"
                ]
            |> withCulture "fr"

        let _, loggerFactory = LoggerFactory.makeTest ()
        use _loggerFactoryResource = loggerFactory
        use peImage = new MemoryStream (image)

        (Assembly.read loggerFactory None (new MemoryStream (image))).CultureName
        |> shouldEqual "fr"

        let assemblies =
            FrameworkUnderTest.assembliesFor GuestFramework.Located GuestApplication.InMemory

        let e =
            Assert.Throws<Exception> (fun () ->
                Program.beginStartup loggerFactory (Some "Guest.cs") peImage (HostConfig.Default assemblies)
                |> ignore<Program.Startup>
            )

        e.Message |> shouldContainText "culture"

    /// The file the TPA names for the entry is compared as it is now, not as an earlier read of the
    /// same path, length and timestamp left it.
    [<Test>]
    let ``Startup compares the entry image with the file's present content`` () : unit =
        let entry = "BindingWitness.Replaced"

        let first =
            Roslyn.compileOptimizedAssembly
                entry
                Microsoft.CodeAnalysis.OutputKind.ConsoleApplication
                [ "public static class Program { public static int Main() { return 7; } }" ]

        let at =
            [ 0 .. first.Length - 3 ]
            |> List.filter (fun i -> first.[i] = 0x0Auy && first.[i + 1] = 0x1Duy && first.[i + 2] = 0x2Auy)
            |> List.exactlyOne

        let second = Array.copy first
        second.[at + 1] <- 0x1Cuy

        let directory = Path.Combine (Path.GetTempPath (), Path.GetRandomFileName ())
        Directory.CreateDirectory directory |> ignore<DirectoryInfo>

        try
            let path = Path.Combine (directory, entry + ".dll")
            File.WriteAllBytes (path, first)
            let stamp = File.GetLastWriteTimeUtc path

            let assemblies =
                FrameworkUnderTest.assembliesFor GuestFramework.Located GuestApplication.InMemory
                |> TpaFixtures.withEntry entry path

            let _, loggerFactory = LoggerFactory.makeTest ()
            use _loggerFactoryResource = loggerFactory

            let start (image : byte[]) : unit =
                use peImage = new MemoryStream (image)

                Program.beginStartup loggerFactory (Some path) peImage (HostConfig.Default assemblies)
                |> ignore<Program.Startup>

            start first

            // The same length and timestamp, other content.
            File.WriteAllBytes (path, second)
            File.SetLastWriteTimeUtc (path, stamp)
            start second
        finally
            Directory.Delete (directory, true)
