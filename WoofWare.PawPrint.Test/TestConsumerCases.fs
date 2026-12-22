namespace WoofWare.PawPrint.Test

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// Whether a library that a consumer guest exercises must show, in a running scenario, that it
/// generated a type at run time.
[<RequireQualifiedAccess>]
type GeneratedTypeWitnessing =
    /// The library generates types: on every runtime where it has a scenario running, it has a
    /// scenario running there that must print the line given for it here, which it prints only when
    /// the library handed it an object of a type the library generated at run time. So agreement
    /// with the real runtime cannot come from a path that never emits code.
    | Required of witnesses : Map<string, string>
    /// The library generates no type, so there is nothing to witness.
    | NotApplicable

/// A guest project of scenarios from the libraries that consumers run under PawPrint, which the
/// harness `ConsumerGuest` publishes, checks and runs under PawPrint and under real .NET.
///
/// Its packages are test dependencies, and the owner's rule is that test dependencies must never
/// become dependencies of a published package, so no project may reference a consumer guest.
type ConsumerGuest =
    {
        /// The project's directory, assembly name and project-file stem.
        ProjectName : string
        /// The project file's name within its directory.
        ProjectFile : string
        /// Every scenario the guest knows, in the order its `list` argument prints them.
        Scenarios : string list
        /// The libraries the scenarios exercise, each named as the prefix of its scenarios' names.
        Libraries : Map<string, GeneratedTypeWitnessing>
        /// Every entry of the publish directory, files and directories alike.
        ExpectedPublishEntries : Set<string>
        /// The packages the restore resolved, as the publish's `deps.json` names them.
        ExpectedPackages : Set<string>
        /// Each package assembly's file version, which, unlike its assembly version, names the
        /// package's release.
        ExpectedFileVersions : Map<string, Version>
        /// Scenarios parked on every runtime, each with why it is parked, what would un-park it,
        /// and how it was verified to behave on real .NET. `onRuntime` folds these into every
        /// runtime's parks.
        ParkedEverywhere : Map<string, string>
        /// How each scenario ends, on every runtime, when that is not a normal exit with code 0.
        /// `onRuntime` folds these into every runtime's endings.
        EndingsEverywhere : Map<string, GuestEnding>
        /// Scenarios parked on .NET 11 alone, each with why it is parked there and what would
        /// un-park it.
        ParkedOnNet11 : Map<string, string>
    }

/// The harness every consumer guest's fixture runs: each scenario under PawPrint and under real
/// .NET, with the two runs compared.
///
/// The guest is published framework-dependent once per test run (`GuestPublish`), and each
/// scenario runs under `BoundedRun` on the pack of the default kernel's flavour, with the publish
/// at the head of the runtime-dir list, and alongside it on real .NET through
/// `RealRuntime.captureAssemblyInPlace`. A scenario passes when both runs end as the scenario's
/// expected ending says, both print the same lines to standard output, and, for a scenario that
/// exits 0, neither writes to standard error. The real runtime's output reaches the oracle as
/// lines, so the comparison claims the same lines, not the same bytes: it cannot see a missing
/// final newline.
///
/// Both sides run with the AppContext properties `appContext` and the environment entries
/// `environment`. Of the two statements of invariant globalisation, the environment variable
/// decides: CoreLib reads `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT` in preference to the
/// `System.Globalization.Invariant` property. Every variable `environment` does not name reaches
/// the real runtime from the test host (issue #2334).
///
/// A guest's exit codes: 0 when the scenario ran as expected; 1 when a value it computed was
/// wrong; 2 for an argument that names no scenario; 3 when a scenario threw. The argument `list`
/// prints every scenario's name, one per line, in the order the fixture states them.
[<RequireQualifiedAccess>]
module ConsumerGuest =

    /// The library whose prefix `scenario`'s name begins with.
    let libraryOf (scenario : string) : string =
        match scenario.IndexOf '-' with
        | -1 -> failwith $"consumer scenario %s{scenario} names no library prefix"
        | i -> scenario.Substring (0, i)

    /// The AppContext properties of both sides. Each guest project declares the same values, and
    /// the publish's `runtimeconfig.json` is checked against these.
    let appContext : AppContextProperties =
        [
            "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
            "System.Globalization.Invariant", "true"
        ]
        |> Map.ofList
        |> AppContextProperties.ofMap

    /// The environment entries of both sides: `KernelConfig.Environment` under PawPrint, and the
    /// entries laid over the test host's environment for the real runtime.
    ///
    /// PawPrint's kernel seeds `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1` by default; it is stated
    /// here so that a reader sees what both sides ran with, and a change to that default cannot
    /// separate them. `DOTNET_SYSTEM_GLOBALIZATION_PREDEFINED_CULTURES_ONLY=1` is what invariant
    /// mode already defaults to, so it changes nothing under PawPrint; it is stated so that a test
    /// host which sets it to `0` cannot let the real runtime construct cultures that PawPrint's
    /// guest cannot.
    let environment : string list =
        [
            EnvironmentPal.nameValueEntry "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT" "1"
            EnvironmentPal.nameValueEntry "DOTNET_SYSTEM_GLOBALIZATION_PREDEFINED_CULTURES_ONLY" "1"
        ]

    /// The kernel PawPrint runs every scenario on, whose flavour decides which CoreLib pack it runs.
    let private kernel : KernelConfig =
        { KernelConfig.Default with
            Environment = environment
        }

    /// Which of `guest`'s scenarios are parked on `runtime`, and how each is expected to end there.
    let onRuntime (guest : ConsumerGuest) (runtime : EmulatedRuntime) : GuestCasesOnRuntime<string> =
        match runtime with
        | EmulatedRuntime.Net10 ->
            {
                Parked = guest.ParkedEverywhere
                Endings = guest.EndingsEverywhere
            }
        | EmulatedRuntime.Net11 ->
            {
                Parked = GuestTable.fold "Net11 parks" guest.ParkedEverywhere guest.ParkedOnNet11
                Endings = guest.EndingsEverywhere
            }

    /// `guest`'s scenarios parked on the runtime under test.
    let unimplemented (guest : ConsumerGuest) : string list =
        (onRuntime guest (FrameworkUnderTest.runtime ())).Parked
        |> Map.keys
        |> List.ofSeq

    /// `guest`'s scenarios not parked on the runtime under test.
    let running (guest : ConsumerGuest) : string list =
        let parked = (onRuntime guest (FrameworkUnderTest.runtime ())).Parked

        guest.Scenarios
        |> List.filter (fun scenario -> not (parked.ContainsKey scenario))

    /// The line by which `scenario` shows that its library generated a type at run time, if it has
    /// one.
    let witness (guest : ConsumerGuest) (scenario : string) : string option =
        match Map.tryFind (libraryOf scenario) guest.Libraries with
        | Some (GeneratedTypeWitnessing.Required witnesses) -> Map.tryFind scenario witnesses
        | Some GeneratedTypeWitnessing.NotApplicable -> None
        | None -> failwith $"consumer scenario %s{scenario} names no library of %s{guest.ProjectName}"

    /// Fails unless `guest`'s publish holds exactly the pinned packages, and its
    /// `runtimeconfig.json` gives each property of `appContext` the same value.
    let private checkPublish (guest : ConsumerGuest) (published : PublishedGuest) : unit =
        Directory.EnumerateFileSystemEntries published.Directory
        |> Seq.map Path.GetFileName
        |> Set.ofSeq
        |> shouldEqual guest.ExpectedPublishEntries

        use depsJson =
            Path.Combine (published.Directory, $"%s{guest.ProjectName}.deps.json")
            |> File.ReadAllText
            |> JsonDocument.Parse

        depsJson.RootElement.GetProperty("libraries").EnumerateObject ()
        |> Seq.filter (fun library -> library.Value.GetProperty("type").GetString () = "package")
        |> Seq.map (fun library -> library.Name)
        |> Set.ofSeq
        |> shouldEqual guest.ExpectedPackages

        for KeyValue (file, version) in guest.ExpectedFileVersions do
            // By its parts: the version string is the attribute's text, which need not have four.
            let info = FileVersionInfo.GetVersionInfo (Path.Combine (published.Directory, file))

            let actual =
                Version (info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart)

            if actual <> version then
                failwith $"%s{file} in the publish has file version %O{actual}, but %O{version} is pinned"

        let runtimeConfigPath =
            Path.Combine (published.Directory, $"%s{guest.ProjectName}.runtimeconfig.json")

        let declared =
            let sources : RuntimeConfigSources =
                {
                    Main = Some (File.ReadAllBytes runtimeConfigPath)
                    Dev = None
                    RollForwardVariable = None
                }

            match RuntimeConfig.parse sources with
            | Ok properties -> AppContextProperties.toMap properties
            | Error error -> failwith $"%s{runtimeConfigPath} does not parse: %A{error}"

        for KeyValue (name, value) in AppContextProperties.toMap appContext do
            match Map.tryFind name declared with
            | Some declaredValue when declaredValue = value -> ()
            | declaredValue ->
                failwith
                    $"The fixture gives the AppContext property %s{name} the value %s{value}, but the guest project declares %A{declaredValue} in %s{runtimeConfigPath}. Make the guest project's MSBuild agree with the fixture."

    /// `guest`'s publish, checked by `checkPublish`, and against every framework directory PawPrint
    /// or the oracle runs it on. Each fixture calls this once, under a `lazy`.
    let publish (guest : ConsumerGuest) : PublishedGuest =
        let shared = FrameworkUnderTest.sharedFrameworkDirectory ()

        let packs =
            FrameworkUnderTest.runtimeDirsFor kernel.UnixPlatform
            |> Seq.except (FrameworkUnderTest.runtimeDirs ())
            |> List.ofSeq

        let published =
            GuestPublish.publish
                GuestPublish.thisHost
                guest.ProjectName
                guest.ProjectFile
                guest.ProjectName
                (shared :: packs)

        checkPublish guest published
        published

    /// Removes what `publish` wrote for `guest`, if it was called. Each fixture calls this once its
    /// tests have finished.
    let removePublish (guest : ConsumerGuest) : unit =
        GuestPublish.remove GuestPublish.thisHost guest.ProjectName

    /// `text` as the oracle captures standard output: lines, each ended by `Environment.NewLine`,
    /// a last unterminated line included, with any of `\r`, `\n` and `\r\n` ending a line.
    let private asLines (text : string) : string =
        let builder = StringBuilder ()
        use reader = new StringReader (text)

        let rec go () : unit =
            match reader.ReadLine () with
            | null -> ()
            | line ->
                builder.AppendLine line |> ignore
                go ()

        go ()
        builder.ToString ()

    /// What the guest wrote to `role` under PawPrint, decoded as UTF-8 and put in the form of
    /// `CapturedRun`'s text. Fails on bytes that are not UTF-8, which the comparison could not see.
    let private pawPrintText (state : IlMachineState) (role : FileDescriptorRole) : string =
        let strict = UTF8Encoding (false, true)

        state.Kernel.OutputLog
        |> OutputLogEntry.bytesFor role
        |> Seq.toArray
        |> strict.GetString
        |> asLines

    /// Run `scenario` of `guest`, whose publish is `published`, under PawPrint and under real .NET,
    /// and fail unless the two runs agree as the harness's docstring says.
    let runScenario (guest : ConsumerGuest) (published : PublishedGuest) (scenario : string) : unit =
        let image = File.ReadAllBytes published.Dll
        let messages, loggerFactory = LoggerFactory.makeTest ()
        use _loggerFactoryResource = loggerFactory

        let expected = (onRuntime guest (FrameworkUnderTest.runtime ())).Ending scenario

        let dotnetRuntimes =
            FrameworkUnderTest.assembliesFor
                (GuestFramework.PinnedPackOf kernel.UnixPlatform)
                (GuestApplication.Publish published)

        let hostConfig =
            { HostConfig.Default dotnetRuntimes with
                Guest =
                    { GuestConfig.Default dotnetRuntimes with
                        Kernel = kernel
                        Argv = [ scenario ]
                        AppContext = appContext
                    }
            }

        use peImage = new MemoryStream (image)

        try
            let real, pawPrint =
                DifferentialOracle.alongsideInterpreted
                    (fun () -> RealRuntime.captureAssemblyInPlace appContext environment [| scenario |] published.Dll)
                    (fun () ->
                        BoundedRun.run
                            loggerFactory
                            $"consumer scenario %s{scenario}"
                            (Some published.Dll)
                            peImage
                            hostConfig
                    )

            let state = RunEnd.state pawPrint
            let pawPrintStdout = pawPrintText state FileDescriptorRole.StandardOutput
            let pawPrintStderr = pawPrintText state FileDescriptorRole.StandardError

            let report =
                $"PawPrint's stdout:\n%s{pawPrintStdout}\nPawPrint's stderr:\n%s{pawPrintStderr}\nThe real runtime's stdout:\n%s{real.Stdout}\nThe real runtime's stderr:\n%s{real.Stderr}"

            match GuestEnding.checkReal scenario expected real.Result with
            | Ok () -> ()
            | Error message -> failwith $"%s{message}\n%s{report}"

            // The real runtime has ended as expected, so this is the comparison every differential
            // fixture makes: PawPrint ended the same way, an `Environment.Exit` counting as a normal
            // exit, with its kernel's termination status agreeing.
            let expectedExitCode, expectsUnhandledException =
                match expected with
                | GuestEnding.ExitCode code -> code, false
                | GuestEnding.UnhandledException -> 0, true

            try
                DifferentialOracle.compareOutcomes
                    scenario
                    expectedExitCode
                    expectsUnhandledException
                    real.Result
                    pawPrint
            with e ->
                failwith $"%s{e.Message}\n%s{report}"

            if pawPrintStdout <> real.Stdout then
                failwith
                    $"%s{scenario} wrote different standard output under PawPrint and under the real runtime.\n%s{report}"

            if expected = GuestEnding.ExitCode 0 && (pawPrintStderr <> "" || real.Stderr <> "") then
                failwith $"%s{scenario} exited 0, but wrote to standard error.\n%s{report}"

            match witness guest scenario with
            | None -> ()
            | Some witness ->
                if not (pawPrintStdout.Split Environment.NewLine |> Array.contains witness) then
                    failwith
                        $"%s{scenario} did not print the line by which it shows that its library generated a type at run time, %s{witness}.\n%s{report}"
        with _ ->
            LoggerFactory.writeToTestOutput messages

            reraise ()

    /// Fails unless the guest, run on real .NET with `list`, prints exactly `guest.Scenarios`: a
    /// scenario added to the guest and not to the fixture would never run.
    let checkListsScenarios (guest : ConsumerGuest) (published : PublishedGuest) : unit =
        let run =
            RealRuntime.captureAssemblyInPlace appContext environment [| "list" |] published.Dll

        GuestEnding.assertReal "list" (GuestEnding.ExitCode 0) run.Result

        run.Stdout
        |> shouldEqual (
            guest.Scenarios
            |> List.map (fun s -> s + Environment.NewLine)
            |> String.concat ""
        )

    /// Fails unless the guest refuses a scenario it does not know with its distinct exit code. Both
    /// sides would refuse a misspelt scenario alike, so agreement alone would pass one; that exit
    /// code is what makes each scenario's expected ending catch it.
    let checkRefusesUnknownScenario (published : PublishedGuest) : unit =
        let run =
            RealRuntime.captureAssemblyInPlace appContext environment [| "no-such-scenario" |] published.Dll

        GuestEnding.assertReal "no-such-scenario" (GuestEnding.ExitCode 2) run.Result

    /// Fails unless the parked `scenario` of `guest` ends on real .NET as its table says.
    let checkParkedOnRealRuntime (guest : ConsumerGuest) (published : PublishedGuest) (scenario : string) : unit =
        let expected = (onRuntime guest (FrameworkUnderTest.runtime ())).Ending scenario

        (RealRuntime.captureAssemblyInPlace appContext environment [| scenario |] published.Dll).Result
        |> GuestEnding.assertReal scenario expected

/// Scenarios from the mocking libraries of issue #2092 and from Newtonsoft.Json (issue #958), from
/// the C# guest project `WoofWare.PawPrint.Test.ConsumerCases`, run by the `ConsumerGuest` harness.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
// Runs guests under the interpreter; `Explicit` keeps it out of a bare `dotnet test`, and CI
// selects it by category. See AGENTS.md.
[<Category("Guest")>]
[<Explicit>]
module TestConsumerCases =

    let private projectName = "WoofWare.PawPrint.Test.ConsumerCases"

    let guest : ConsumerGuest =
        {
            ProjectName = projectName
            ProjectFile = $"%s{projectName}.csproj"
            Scenarios =
                [
                    "castle-generic"
                    "castle-class"
                    "castle-target"
                    "moq-basic"
                    "moq-verifyfail"
                    "moq-strict"
                    "nsub-basic"
                    "nsub-fail"
                    "nsub-class"
                    "fie-callto"
                    "fie-mhhfail"
                    "fie-generic"
                    "fie-wrap"
                    "newtonsoft-poco"
                    "newtonsoft-collections"
                    "newtonsoft-linq"
                    "newtonsoft-property-settings"
                    "newtonsoft-required"
                ]
            Libraries =
                let witnessedBy (scenario : string) (generatedType : string) : GeneratedTypeWitnessing =
                    Map.ofList [ scenario, $"generated type %s{generatedType} in a dynamic assembly: True" ]
                    |> GeneratedTypeWitnessing.Required

                [
                    "castle", witnessedBy "castle-class" "Castle.Proxies.ConcreteProxy"
                    "moq", witnessedBy "moq-basic" "Castle.Proxies.IThingProxy"
                    "nsub", witnessedBy "nsub-basic" "Castle.Proxies.ObjectProxy"
                    "fie", witnessedBy "fie-generic" "Castle.Proxies.ObjectProxy"
                    // It compiles its accessors to dynamic methods, but defines no type.
                    "newtonsoft", GeneratedTypeWitnessing.NotApplicable
                ]
                |> Map.ofList
            ExpectedPublishEntries =
                Set.ofList
                    [
                        "Castle.Core.dll"
                        "FakeItEasy.dll"
                        "Moq.dll"
                        "NSubstitute.dll"
                        "Newtonsoft.Json.dll"
                        "System.Diagnostics.EventLog.dll"
                        $"%s{projectName}.deps.json"
                        $"%s{projectName}.dll"
                        $"%s{projectName}.runtimeconfig.json"
                        // System.Diagnostics.EventLog's Windows assemblies, which no Unix host loads.
                        "runtimes"
                    ]
            ExpectedPackages =
                Set.ofList
                    [
                        "Castle.Core/5.1.1"
                        "FakeItEasy/8.0.0"
                        "Moq/4.20.72"
                        "NSubstitute/5.1.0"
                        "Newtonsoft.Json/13.0.4"
                        "System.Diagnostics.EventLog/6.0.0"
                    ]
            ExpectedFileVersions =
                [
                    "Castle.Core.dll", Version (5, 1, 1, 0)
                    "FakeItEasy.dll", Version (8, 0, 0, 0)
                    "Moq.dll", Version (4, 20, 72, 0)
                    "NSubstitute.dll", Version (5, 1, 0, 0)
                    "Newtonsoft.Json.dll", Version (13, 0, 4, 30916)
                    "System.Diagnostics.EventLog.dll", Version (6, 0, 21, 52210)
                ]
                |> Map.ofList
            ParkedEverywhere = Map.empty
            EndingsEverywhere = Map.empty
            ParkedOnNet11 = Map.empty
        }

    let private published : Lazy<PublishedGuest> = lazy (ConsumerGuest.publish guest)

    [<OneTimeTearDown>]
    let removePublish () : unit = ConsumerGuest.removePublish guest

    let running () : string list = ConsumerGuest.running guest
    let unimplemented () : string list = ConsumerGuest.unimplemented guest

    [<TestCaseSource(nameof running)>]
    let ``Consumer scenario`` (scenario : string) : unit =
        ConsumerGuest.runScenario guest (published.Force ()) scenario

    /// Each parked scenario, run as an unparked one is. Method-level `Explicit`, so a category
    /// filter skips it and a filter naming the scenario runs it, to see whether it now passes.
    [<TestCaseSource(nameof unimplemented)>]
    [<Explicit>]
    let ``Consumer scenario, parked`` (scenario : string) : unit =
        ConsumerGuest.runScenario guest (published.Force ()) scenario

    /// The checks of the publish, which every other test here makes first, by themselves.
    [<Test>]
    let ``The publish holds exactly the pinned packages, configured as the fixture states`` () : unit =
        published.Force () |> ignore<PublishedGuest>

    [<Test>]
    let ``The guest lists exactly the fixture's scenarios`` () : unit =
        ConsumerGuest.checkListsScenarios guest (published.Force ())

    [<Test>]
    let ``The guest refuses a scenario it does not know`` () : unit =
        ConsumerGuest.checkRefusesUnknownScenario (published.Force ())

    [<TestCaseSource(nameof unimplemented)>]
    let ``Parked consumer scenarios have correct real-runtime behaviour`` (scenario : string) : unit =
        ConsumerGuest.checkParkedOnRealRuntime guest (published.Force ()) scenario

/// Scenarios from FSharp.SystemTextJson, which serialises the F# values stock System.Text.Json
/// cannot (unions, tuples, maps with non-string keys), from the F# guest project
/// `WoofWare.PawPrint.Test.FSharpConsumerCases`, run by the `ConsumerGuest` harness.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
// Runs guests under the interpreter; `Explicit` keeps it out of a bare `dotnet test`, and CI
// selects it by category. See AGENTS.md.
[<Category("Guest")>]
[<Explicit>]
module TestFSharpConsumerCases =

    let private projectName = "WoofWare.PawPrint.Test.FSharpConsumerCases"

    let guest : ConsumerGuest =
        {
            ProjectName = projectName
            ProjectFile = $"%s{projectName}.fsproj"
            Scenarios =
                [
                    "fsjson-union"
                    "fsjson-single-case"
                    "fsjson-result"
                    "fsjson-option"
                    "fsjson-tuple"
                    "fsjson-map-int-key"
                    "fsjson-collections"
                    "fsjson-unknown-case"
                ]
            // FSharp.SystemTextJson builds its converters from F# reflection and defines no type.
            Libraries = Map.ofList [ "fsjson", GeneratedTypeWitnessing.NotApplicable ]
            ExpectedPublishEntries =
                Set.ofList
                    [
                        "FSharp.Core.dll"
                        "FSharp.SystemTextJson.dll"
                        $"%s{projectName}.deps.json"
                        $"%s{projectName}.dll"
                        $"%s{projectName}.runtimeconfig.json"
                    ]
            // FSharp.Core's version is the one `Directory.Build.targets` gives every F# project, so
            // bumping it there means bumping it here too.
            ExpectedPackages = Set.ofList [ "FSharp.Core/10.1.203" ; "FSharp.SystemTextJson/1.3.13" ]
            ExpectedFileVersions =
                [
                    "FSharp.Core.dll", Version (10, 102, 326, 22005)
                    "FSharp.SystemTextJson.dll", Version (1, 3, 13, 11246)
                ]
                |> Map.ofList
            ParkedEverywhere = Map.empty
            EndingsEverywhere = Map.empty
            ParkedOnNet11 = Map.empty
        }

    let private published : Lazy<PublishedGuest> = lazy (ConsumerGuest.publish guest)

    [<OneTimeTearDown>]
    let removePublish () : unit = ConsumerGuest.removePublish guest

    let running () : string list = ConsumerGuest.running guest
    let unimplemented () : string list = ConsumerGuest.unimplemented guest

    [<TestCaseSource(nameof running)>]
    let ``Consumer scenario`` (scenario : string) : unit =
        ConsumerGuest.runScenario guest (published.Force ()) scenario

    /// Each parked scenario, run as an unparked one is. Method-level `Explicit`, so a category
    /// filter skips it and a filter naming the scenario runs it, to see whether it now passes.
    [<TestCaseSource(nameof unimplemented)>]
    [<Explicit>]
    let ``Consumer scenario, parked`` (scenario : string) : unit =
        ConsumerGuest.runScenario guest (published.Force ()) scenario

    /// The checks of the publish, which every other test here makes first, by themselves.
    [<Test>]
    let ``The publish holds exactly the pinned packages, configured as the fixture states`` () : unit =
        published.Force () |> ignore<PublishedGuest>

    [<Test>]
    let ``The guest lists exactly the fixture's scenarios`` () : unit =
        ConsumerGuest.checkListsScenarios guest (published.Force ())

    [<Test>]
    let ``The guest refuses a scenario it does not know`` () : unit =
        ConsumerGuest.checkRefusesUnknownScenario (published.Force ())

    [<TestCaseSource(nameof unimplemented)>]
    let ``Parked consumer scenarios have correct real-runtime behaviour`` (scenario : string) : unit =
        ConsumerGuest.checkParkedOnRealRuntime guest (published.Force ()) scenario
