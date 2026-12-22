namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.IO
open System.Text
open System.Xml.Linq
open FsUnitTyped
open Microsoft.CodeAnalysis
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

    /// The version of the framework under test.
    let private frameworkVersion () : string =
        Path.GetFileName (FrameworkUnderTest.sharedFrameworkDirectory ())

    let private withTempDirectory (body : string -> 'a) : 'a =
        let directory = (Directory.CreateTempSubdirectory "pawprint-user-guide-").FullName

        try
            body directory
        finally
            Directory.Delete (directory, true)

    /// Runs `body` on the path of the console program `source`, laid out as
    /// `dotnet publish --self-contained` does for a machine of `flavour`: the DLL, a
    /// `runtimeconfig.json` which sets `configProperties`, and the framework, in one directory.
    ///
    /// The framework is the runtime under test's pinned pack of `flavour`, so the example runs the
    /// guest on the same CoreLib on every host. Outside the Nix devshell, which names the packs, the
    /// calling test is ignored.
    let private withGuest
        (flavour : SimulatedUnixFlavour)
        (configProperties : string)
        (source : string)
        (body : string -> 'a)
        : 'a
        =
        let pack = FrameworkUnderTest.requireFrameworkPackDirectory flavour

        withTempDirectory (fun directory ->
            for assembly in Directory.GetFiles (pack, "*.dll") do
                File.CreateSymbolicLink (Path.Combine (directory, Path.GetFileName assembly), assembly)
                |> ignore<FileSystemInfo>

            let dll = Path.Combine (directory, "Guest.dll")
            File.WriteAllBytes (dll, Roslyn.compileAssembly "Guest" OutputKind.ConsoleApplication [] [ source ])

            File.WriteAllText (
                Path.Combine (directory, "Guest.runtimeconfig.json"),
                $$"""{ "runtimeOptions": {
                    "includedFrameworks": [ { "name": "Microsoft.NETCore.App", "version": "{{frameworkVersion ()}}" } ],
                    "configProperties": {{configProperties}}
                } }"""
            )

            body dll
        )

    /// What the guest wrote to the stream `role`.
    let private written (role : FileDescriptorRole) (log : ImmutableArray<OutputLogEntry>) : string =
        Encoding.UTF8.GetString (OutputLogEntry.bytesFor role log |> Seq.toArray)

    let flavours : TestCaseData list =
        [ SimulatedUnixFlavour.Linux ; SimulatedUnixFlavour.Darwin ]
        |> List.map (fun flavour -> TestCaseData(flavour).SetArgDisplayNames $"%O{flavour}")

    [<TestCaseSource(nameof flavours)>]
    let ``runGuest gives the guest its arguments and configuration, and returns its exit code and output``
        (flavour : SimulatedUnixFlavour)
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
        Console.WriteLine(AppContext.GetData("UserGuide.Property"));
        Console.Error.WriteLine($"{Environment.Version.Major} {OperatingSystem.IsMacOS()}");
        return 3;
    }
}
"""

        let ending, log =
            withGuest
                flavour
                """{ "UserGuide.Property": "from the runtimeconfig" }"""
                source
                (fun dll -> UserGuide.runGuest dll [ "one" ; "two" ])

        written FileDescriptorRole.StandardOutput log
        |> shouldEqual "one,two\nfrom the runtimeconfig\n"

        let runtime =
            match FrameworkUnderTest.runtime () with
            | EmulatedRuntime.Net10 -> "10"
            | EmulatedRuntime.Net11 -> "11"

        let isMacOs =
            match flavour with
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
            withGuest SimulatedUnixFlavour.Linux "{}" source (fun dll -> UserGuide.runGuest dll [])

        match ending with
        | Ok exitCode -> failwith $"the guest threw, but runGuest returned the exit code %d{exitCode}"
        | Error description ->
            description |> shouldContainText "System.InvalidOperationException"
            description |> shouldContainText "the guest's message"

        written FileDescriptorRole.StandardOutput log |> shouldEqual "before\n"

    [<TestCaseSource(nameof flavours)>]
    let ``guestConfig simulates a machine of the kind the guest's framework was compiled for``
        (flavour : SimulatedUnixFlavour)
        : unit
        =
        let guestConfig =
            withGuest
                flavour
                "{}"
                "class Guest { static void Main() { } }"
                (fun dll -> UserGuide.guestConfig NullLoggerFactory.Instance dll [])

        let expected =
            match flavour with
            | SimulatedUnixFlavour.Linux -> SimulatedUnixPlatform.linuxX64
            | SimulatedUnixFlavour.Darwin -> SimulatedUnixPlatform.macOsArm64

        guestConfig.Kernel.UnixPlatform |> shouldEqual expected

    /// What `dotnet build` leaves, unless it is told to publish: the framework is one installed on
    /// this machine, which the `runtimeconfig.json` names.
    [<Test>]
    let ``guestConfig finds the installed framework a guest names`` () : unit =
        withTempDirectory (fun directory ->
            let dll = Path.Combine (directory, "Guest.dll")
            File.WriteAllBytes (dll, Roslyn.compile [ "class Guest { static void Main() { } }" ])

            File.WriteAllText (
                Path.Combine (directory, "Guest.runtimeconfig.json"),
                $$"""{ "runtimeOptions": {
                    "rollForward": "Disable",
                    "framework": { "name": "Microsoft.NETCore.App", "version": "{{frameworkVersion ()}}" }
                } }"""
            )

            let guestConfig = UserGuide.guestConfig NullLoggerFactory.Instance dll []

            let coreLib =
                guestConfig.DotnetRuntimeDirs
                |> Seq.map (fun directory -> Path.Combine (directory, "System.Private.CoreLib.dll"))
                |> Seq.find File.Exists

            FrameworkUnderTest.resolveLinks coreLib
            |> shouldEqual (FrameworkUnderTest.resolveLinks (FrameworkUnderTest.coreLibPath ()))
        )

    /// `dotnet` finds an app's configuration beside the file which a symbolic link leads to, whatever
    /// is beside the link.
    [<Test>]
    let ``appContext reads both of the guest's configuration files, through a symbolic link`` () : unit =
        withTempDirectory (fun directory ->
            let write (path : string) (contents : string) : unit =
                let path = Path.Combine (directory, path)
                Directory.CreateDirectory (Path.GetDirectoryName path) |> ignore<DirectoryInfo>
                File.WriteAllText (path, contents)

            write "app/Guest.dll" ""

            write
                "app/Guest.runtimeconfig.json"
                """{ "runtimeOptions": { "configProperties": { "Main": "from the main file" } } }"""

            write
                "app/Guest.runtimeconfig.dev.json"
                """{ "runtimeOptions": { "configProperties": { "Dev": "from the dev file" } } }"""

            write
                "links/Guest.runtimeconfig.json"
                """{ "runtimeOptions": { "configProperties": { "Decoy": "from beside the link" } } }"""

            let link = Path.Combine (directory, "links", "Guest.dll")

            File.CreateSymbolicLink (link, Path.Combine (directory, "app", "Guest.dll"))
            |> ignore<FileSystemInfo>

            UserGuide.appContext link
            |> AppContextProperties.toMap
            |> shouldEqual (Map.ofList [ "Dev", "from the dev file" ; "Main", "from the main file" ])
        )

    [<Test>]
    let ``the documents tell a reader to add exactly the packages the examples are compiled against`` () : unit =
        let repoRoot = GuestPublish.repoRoot.Force ()

        let documented =
            Directory.GetFiles (Path.Combine (repoRoot, "docs", "user"), "*.md")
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
