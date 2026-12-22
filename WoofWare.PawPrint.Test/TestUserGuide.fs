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
    /// `dotnet publish --self-contained` does for a machine of `flavour`: the DLL, its
    /// `runtimeconfig.json` and the framework, in one directory.
    ///
    /// The framework is the runtime under test's pinned pack of `flavour`, so the example runs the
    /// guest on the same CoreLib on every host. Outside the Nix devshell, which names the packs, the
    /// calling test is ignored.
    let private withGuest (flavour : SimulatedUnixFlavour) (source : string) (body : string -> 'a) : 'a =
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
                    "includedFrameworks": [ { "name": "Microsoft.NETCore.App", "version": "{{frameworkVersion ()}}" } ]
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
    let ``runGuest gives the guest its arguments, and returns its exit code and output``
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
        Console.Error.WriteLine($"{Environment.Version.Major} {OperatingSystem.IsMacOS()}");
        return 3;
    }
}
"""

        let ending, log =
            withGuest flavour source (fun dll -> UserGuide.runGuest dll [ "one" ; "two" ])

        written FileDescriptorRole.StandardOutput log |> shouldEqual "one,two\n"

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
            withGuest SimulatedUnixFlavour.Linux source (fun dll -> UserGuide.runGuest dll [])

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

    /// How the guest `source` ends with each of `seeds`, on the machine that `configure` makes.
    let private sweep
        (configure : GuestConfig -> GuestConfig)
        (seeds : uint64 list)
        (source : string)
        : (uint64 * Result<int, string>) list
        =
        withGuest
            SimulatedUnixFlavour.Linux
            source
            (fun dll ->
                let guest = UserGuide.guestConfig NullLoggerFactory.Instance dll [] |> configure
                UserGuide.sweep NullLoggerFactory.Instance dll guest seeds
            )

    [<Test>]
    let ``sweep finds a race, and Program.run repeats what it found`` () : unit =
        let source =
            """
using System.Threading;

class Guest
{
    static int counter;

    static void Work()
    {
        for (int i = 0; i < 60; i++) { counter++; }
    }

    static int Main()
    {
        var threads = new[] { new Thread(Work), new Thread(Work) };
        foreach (var thread in threads) { thread.Start(); }
        foreach (var thread in threads) { thread.Join(); }
        return counter == 120 ? 0 : 1;
    }
}
"""

        withGuest
            SimulatedUnixFlavour.Linux
            source
            (fun dll ->
                let guest = UserGuide.guestConfig NullLoggerFactory.Instance dll []
                let seeds = [ 0UL .. 63UL ]
                let endings = UserGuide.sweep NullLoggerFactory.Instance dll guest seeds

                endings |> List.map fst |> shouldEqual seeds

                endings
                |> List.map snd
                |> List.distinct
                |> List.sort
                |> shouldEqual [ Ok 0 ; Ok 1 ]

                let racing = endings |> List.find (fun (_, ending) -> ending = Ok 1) |> fst
                use peImage = File.OpenRead dll

                let hostConfig =
                    {
                        Guest = guest
                        PctSeed = Some racing
                    }

                match Program.run NullLoggerFactory.Instance (Some dll) peImage hostConfig with
                | RunEnd.Ended outcome -> UserGuide.ending outcome |> shouldEqual (Ok 1)
            )

    /// The guest has one thread, so this is also the case in which a seed has nothing to choose.
    [<Test>]
    let ``withProcessors sets the number of processors the guest sees`` () : unit =
        "class Guest { static int Main() { return System.Environment.ProcessorCount; } }"
        |> sweep (UserGuide.withProcessors 4) [ 0UL ; 1UL ]
        |> shouldEqual [ 0UL, Ok 4 ; 1UL, Ok 4 ]

    [<Test>]
    let ``withClockJitter reaches a timeout which no seed reaches without it`` () : unit =
        let source =
            """
using System.Threading;

class Guest
{
    static int done;

    static int Main()
    {
        var worker = new Thread(() => { for (int i = 0; i < 1000; i++) { done++; } });
        worker.Start();
        // Ignores whether the worker finished or the time ran out.
        worker.Join(200);
        return done == 1000 ? 0 : 1;
    }
}
"""

        source
        |> sweep id [ 0UL .. 3UL ]
        |> List.map snd
        |> List.distinct
        |> shouldEqual [ Ok 0 ]

        [ 0UL .. 2UL ]
        |> List.collect (fun jitterSeed -> source |> sweep (UserGuide.withClockJitter jitterSeed) [ 0UL ])
        |> List.map snd
        |> shouldContain (Ok 1)

    /// The first deadlocks before two threads were ever ready to run at once, and the second after.
    [<TestCase("new ManualResetEvent(false).WaitOne();")>]
    [<TestCase("var worker = new Thread(() => new ManualResetEvent(false).WaitOne()); worker.Start(); worker.Join();")>]
    let ``sweep reports a deadlock`` (body : string) : unit =
        let source =
            $"using System.Threading; class Guest {{ static void Main() {{ %s{body} }} }}"

        let endings = source |> sweep id [ 0UL ; 1UL ]
        endings |> List.map fst |> shouldEqual [ 0UL ; 1UL ]

        for seed, ending in endings do
            match ending with
            | Error description -> description |> shouldContainText "deadlocked"
            | Ok exitCode -> failwith $"with seed %d{seed} the guest should have deadlocked, but exited %d{exitCode}"

    /// The guide tells a reader that .NET 11 guests cannot be run with several processors yet. This
    /// fails once they can, so that the guide stops saying so.
    [<Test>]
    let ``threads compete for a lock on several processors, except on .NET 11, as the guide says`` () : unit =
        let source =
            """
using System.Threading;

class Guest
{
    static readonly object gate = new object();
    static int counter;

    static void Work()
    {
        for (int i = 0; i < 20; i++) { lock (gate) { counter++; } }
    }

    static int Main()
    {
        var threads = new Thread[4];
        for (int i = 0; i < threads.Length; i++) { threads[i] = new Thread(Work); threads[i].Start(); }
        foreach (var thread in threads) { thread.Join(); }
        return counter == 80 ? 0 : 1;
    }
}
"""

        let endings () : Result<int, string> list =
            source
            |> sweep (UserGuide.withProcessors 4) [ 0UL .. 3UL ]
            |> List.map snd
            |> List.distinct

        match FrameworkUnderTest.runtime () with
        | EmulatedRuntime.Net10 -> endings () |> shouldEqual [ Ok 0 ]
        | EmulatedRuntime.Net11 ->
            let failure =
                try
                    Choice1Of2 (endings ())
                // How `sweep`, which runs its seeds in parallel, reports that one of them failed.
                with :? AggregateException as e ->
                    Choice2Of2 (e.GetBaseException().Message)

            match failure with
            | Choice2Of2 message -> message |> shouldContainText "invalid mul operation"
            | Choice1Of2 endings ->
                failwith
                    $"PawPrint ran a .NET 11 guest whose threads compete for a lock on four processors, which ended %A{endings}. docs/user/fuzz-over-thread-scheduler.md says that does not work yet: take that out of it, and make this test expect the same of .NET 11 as of .NET 10."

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
