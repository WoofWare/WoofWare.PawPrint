namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.IO
open System.Runtime.InteropServices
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

    /// Runs `body` on the path of the console program `source`, built as `dotnet build` would leave
    /// it: a DLL with a `runtimeconfig.json` beside it, which names the framework under test and
    /// sets `configProperties`.
    let private withGuest (configProperties : string) (source : string) (body : string -> 'a) : 'a =
        let directory = (Directory.CreateTempSubdirectory "pawprint-user-guide-").FullName

        try
            let dll = Path.Combine (directory, "Guest.dll")
            File.WriteAllBytes (dll, Roslyn.compileAssembly "Guest" OutputKind.ConsoleApplication [] [ source ])

            let version = Path.GetFileName (FrameworkUnderTest.sharedFrameworkDirectory ())

            File.WriteAllText (
                Path.Combine (directory, "Guest.runtimeconfig.json"),
                $$"""{ "runtimeOptions": {
                    "rollForward": "Disable",
                    "framework": { "name": "Microsoft.NETCore.App", "version": "{{version}}" },
                    "configProperties": {{configProperties}}
                } }"""
            )

            body dll
        finally
            Directory.Delete (directory, true)

    /// What the guest wrote to the stream `role`.
    let private written (role : FileDescriptorRole) (log : ImmutableArray<OutputLogEntry>) : string =
        Encoding.UTF8.GetString (OutputLogEntry.bytesFor role log |> Seq.toArray)

    [<Test>]
    let ``runGuest gives the guest its arguments and configuration, and returns its exit code and output`` () : unit =
        let source =
            """
using System;

class Guest
{
    static int Main(string[] args)
    {
        Console.WriteLine(string.Join(",", args));
        Console.WriteLine(AppContext.GetData("UserGuide.Property"));
        Console.Error.WriteLine(Environment.Version.Major);
        return 3;
    }
}
"""

        let ending, log =
            withGuest
                """{ "UserGuide.Property": "from the runtimeconfig" }"""
                source
                (fun dll -> UserGuide.runGuest dll [ "one" ; "two" ])

        written FileDescriptorRole.StandardOutput log
        |> shouldEqual "one,two\nfrom the runtimeconfig\n"

        let runtime =
            match FrameworkUnderTest.runtime () with
            | EmulatedRuntime.Net10 -> 10
            | EmulatedRuntime.Net11 -> 11

        written FileDescriptorRole.StandardError log |> shouldEqual $"%d{runtime}\n"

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

        let ending, log = withGuest "{}" source (fun dll -> UserGuide.runGuest dll [])

        match ending with
        | Ok exitCode -> failwith $"the guest threw, but runGuest returned the exit code %d{exitCode}"
        | Error description ->
            description |> shouldContainText "System.InvalidOperationException"
            description |> shouldContainText "the guest's message"

        written FileDescriptorRole.StandardOutput log |> shouldEqual "before\n"

    /// The example finds the framework installed on this machine, whose CoreLib was compiled for
    /// this machine's kind.
    [<Test>]
    let ``guestConfig simulates a machine of the kind the guest's framework was compiled for`` () : unit =
        let expected =
            match OperatingSystem.IsMacOS (), RuntimeInformation.ProcessArchitecture with
            | true, Architecture.Arm64 -> SimulatedUnixPlatform.macOsArm64
            | false, Architecture.X64 -> SimulatedUnixPlatform.linuxX64
            | false, Architecture.Arm64 -> SimulatedUnixPlatform.linuxArm64
            | _, architecture -> failwith $"PawPrint emulates no machine of this test host's kind (%O{architecture})"

        let guestConfig =
            withGuest
                "{}"
                "class Guest { static void Main() { } }"
                (fun dll -> UserGuide.guestConfig NullLoggerFactory.Instance dll [])

        guestConfig.Kernel.UnixPlatform |> shouldEqual expected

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
