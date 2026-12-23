namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.IO
open System.Text
open System.Xml.Linq
open FsUnitTyped
open Microsoft.Extensions.Logging.Abstractions
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// The F# which the documents in `docs/user` show, used as a reader would use it.
///
/// `WoofWare.PawPrint.Test.UserGuide` compiles exactly that F#, as the module `UserGuide`, so an
/// example which falls behind the API fails the build of this project. These tests run it.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestUserGuide =

    /// The project which compiles the documents' F#.
    [<Literal>]
    let private Project = "WoofWare.PawPrint.Test.UserGuide"

    /// Compiles the console program `source`, and runs `body` on the path of its DLL.
    let private withGuest (source : string) (body : string -> 'a) : 'a =
        let directory = (Directory.CreateTempSubdirectory "pawprint-user-guide-").FullName

        try
            let dll = Path.Combine (directory, "Guest.dll")
            File.WriteAllBytes (dll, Roslyn.compile [ source ])
            body dll
        finally
            Directory.Delete (directory, true)

    /// Where a guest on a machine of `platform` loads its assemblies from. Outside the Nix devshell,
    /// which alone names a pack of each platform's CoreLib, the calling test is ignored.
    let private runtimeDirs (platform : SimulatedUnixPlatform) : ImmutableArray<string> =
        FrameworkUnderTest.requireFrameworkPackDirectory (SimulatedUnixPlatform.flavour platform)
        |> ignore<string>

        FrameworkUnderTest.assembliesFor (GuestFramework.PinnedPackOf platform) GuestApplication.InMemory

    /// What the guest wrote to the stream `role`.
    let private written (role : FileDescriptorRole) (log : ImmutableArray<OutputLogEntry>) : string =
        Encoding.UTF8.GetString (OutputLogEntry.bytesFor role log |> Seq.toArray)

    let platforms : TestCaseData list =
        [ SimulatedUnixPlatform.linuxX64 ; SimulatedUnixPlatform.macOsArm64 ]
        |> List.map (fun platform ->
            TestCaseData(platform).SetArgDisplayNames $"%O{SimulatedUnixPlatform.flavour platform}"
        )

    [<TestCaseSource(nameof platforms)>]
    let ``runGuest gives the guest its arguments, and returns its exit code and output``
        (platform : SimulatedUnixPlatform)
        : unit
        =
        let source =
            """
using System;

class Guest
{
    static int Main(string[] args)
    {
        Console.WriteLine(string.Join(",", args));
        Console.Error.WriteLine($"{Environment.Version.Major} {OperatingSystem.IsMacOS()}");
        return 3;
    }
}
"""

        let ending, log =
            withGuest source (fun dll -> UserGuide.runGuest (runtimeDirs platform) dll [ "one" ; "two" ])

        written FileDescriptorRole.StandardOutput log |> shouldEqual "one,two\n"

        let runtime =
            match FrameworkUnderTest.runtime () with
            | EmulatedRuntime.Net10 -> "10"
            | EmulatedRuntime.Net11 -> "11"

        let isMacOs =
            match SimulatedUnixPlatform.flavour platform with
            | SimulatedUnixFlavour.Linux -> "False"
            | SimulatedUnixFlavour.Darwin -> "True"

        written FileDescriptorRole.StandardError log
        |> shouldEqual $"%s{runtime} %s{isMacOs}\n"

        ending |> shouldEqual (Ok 3)

    [<Test>]
    let ``runGuest describes a guest's unhandled exception, and still returns its output`` () : unit =
        let source =
            """
using System;

class Guest
{
    static void Main()
    {
        Console.WriteLine("before");
        throw new InvalidOperationException("the guest's message");
    }
}
"""

        let ending, log =
            withGuest source (fun dll -> UserGuide.runGuest (runtimeDirs SimulatedUnixPlatform.linuxX64) dll [])

        match ending with
        | Ok exitCode -> failwith $"the guest threw, but runGuest returned the exit code %d{exitCode}"
        | Error description ->
            description |> shouldContainText "System.InvalidOperationException"
            description |> shouldContainText "the guest's message"

        written FileDescriptorRole.StandardOutput log |> shouldEqual "before\n"

    [<Test>]
    let ``runGuest describes a guest's deadlock, and still returns its output`` () : unit =
        let source =
            """
using System;
using System.Threading;

class Guest
{
    static void Main()
    {
        Console.WriteLine("before");
        new ManualResetEvent(false).WaitOne();
    }
}
"""

        let ending, log =
            withGuest source (fun dll -> UserGuide.runGuest (runtimeDirs SimulatedUnixPlatform.linuxX64) dll [])

        match ending with
        | Ok exitCode -> failwith $"the guest deadlocked, but runGuest returned the exit code %d{exitCode}"
        | Error description ->
            description |> shouldContainText "deadlocked"
            // Which thread is stuck: the guest's only one.
            description |> shouldContainText "thread 0"

        written FileDescriptorRole.StandardOutput log |> shouldEqual "before\n"

    [<TestCaseSource(nameof platforms)>]
    let ``guestConfig simulates a machine of the kind the core library was compiled for``
        (platform : SimulatedUnixPlatform)
        : unit
        =
        let guestConfig =
            UserGuide.guestConfig NullLoggerFactory.Instance (runtimeDirs platform) []

        guestConfig.Kernel.UnixPlatform |> shouldEqual platform

    [<Test>]
    let ``findRuntimeDirs finds the installed framework a program names`` () : unit =
        withGuest
            "class Guest { static void Main() { } }"
            (fun dll ->
                let version = Path.GetFileName (FrameworkUnderTest.sharedFrameworkDirectory ())

                File.WriteAllText (
                    Path.ChangeExtension (dll, ".runtimeconfig.json"),
                    $$"""{ "runtimeOptions": {
                        "rollForward": "Disable",
                        "framework": { "name": "Microsoft.NETCore.App", "version": "{{version}}" }
                    } }"""
                )

                let coreLib =
                    UserGuide.findRuntimeDirs dll
                    |> Seq.map (fun directory -> Path.Combine (directory, "System.Private.CoreLib.dll"))
                    |> Seq.find File.Exists

                FrameworkUnderTest.resolveLinks coreLib
                |> shouldEqual (FrameworkUnderTest.resolveLinks (FrameworkUnderTest.coreLibPath ()))
            )

    [<Test>]
    let ``the documents tell a reader to add exactly the packages the examples are compiled against`` () : unit =
        let repoRoot = GuestPublish.repoRoot.Force ()

        let documented =
            Directory.GetFiles (Path.Combine (repoRoot, "docs", "user"), "*.md", SearchOption.AllDirectories)
            |> Seq.collect File.ReadLines
            |> Seq.choose (fun line ->
                if line.StartsWith ("dotnet add package ", StringComparison.Ordinal) then
                    Some (line.Substring "dotnet add package ".Length)
                else
                    None
            )
            |> Set.ofSeq

        let project = XDocument.Load (Path.Combine (repoRoot, Project, Project + ".fsproj"))

        let including (item : string) : string list =
            project.Descendants (XName.Get item)
            |> Seq.map (fun reference -> reference.Attribute(XName.Get "Include").Value)
            |> List.ofSeq

        // A reader gets the library from its package, where this project builds it.
        including "ProjectReference"
        |> shouldEqual [ "../WoofWare.PawPrint/WoofWare.PawPrint.fsproj" ]

        documented
        |> shouldEqual (Set.ofList ("WoofWare.PawPrint" :: including "PackageReference"))
