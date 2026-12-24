namespace WoofWare.PawPrint.Test

open System
open System.IO
open FsUnitTyped
open Microsoft.CodeAnalysis
open Microsoft.CodeAnalysis.CSharp
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// Guests whose images are built for one machine, run on each pinned pack: CoreCLR loads such an
/// image in a process whose native runtime is of that machine's architecture, and refuses it in any
/// other. The kernel's architecture plays no part: the pack, not the kernel, says which native
/// runtime executes the run.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestMachineSpecificImages =

    let private compile
        (name : string)
        (outputKind : OutputKind)
        (platform : Platform)
        (references : MetadataReference list)
        (source : string)
        : byte[]
        =
        let compilation =
            CSharpCompilation.Create (
                name,
                [ CSharpSyntaxTree.ParseText source ],
                Roslyn.metadataReferences references,
                CSharpCompilationOptions(outputKind).WithPlatform platform
            )

        use stream = new MemoryStream ()
        let result = compilation.Emit stream

        if not result.Success then
            failwith $"compiling %s{name} for %O{platform} failed: %A{result.Diagnostics}"

        stream.ToArray ()

    let private architectureOf (platform : Platform) : NativeArchitecture =
        match platform with
        | Platform.X64 -> NativeArchitecture.X64
        | Platform.Arm64 -> NativeArchitecture.Arm64
        | other -> failwith $"no 64-bit native runtime is of platform %O{other}"

    /// The kernels whose pinned packs a guest runs on, with each pack's architecture. An Arm64 Linux
    /// kernel runs on the linux-x64 pack.
    let private kernels : (string * SimulatedUnixPlatform * SimulatedUnixFlavour * NativeArchitecture) list =
        [
            "linuxX64", SimulatedUnixPlatform.linuxX64, SimulatedUnixFlavour.Linux, NativeArchitecture.X64
            "linuxArm64", SimulatedUnixPlatform.linuxArm64, SimulatedUnixFlavour.Linux, NativeArchitecture.X64
            "macOsArm64", SimulatedUnixPlatform.macOsArm64, SimulatedUnixFlavour.Darwin, NativeArchitecture.Arm64
        ]

    let private cases : TestCaseData list =
        [
            for platform in [ Platform.X64 ; Platform.Arm64 ] do
                for name, kernel, flavour, packArchitecture in kernels do
                    TestCaseData(platform, kernel, flavour, packArchitecture).SetArgDisplayNames ($"%O{platform}", name)
        ]

    /// How a run ended: the exit code, or the failure PawPrint raised.
    [<RequireQualifiedAccess>]
    type private Ending =
        | Exited of int
        | Refused of message : string

    let private entryPath (dir : string) : string = Path.Combine (dir, "Entry.dll")

    let private write (dir : string) (fileName : string) (image : byte[]) : unit =
        File.WriteAllBytes (Path.Combine (dir, fileName), image)

    /// Run the `Entry.dll` in `dir` on `kernel` and the pinned pack of its flavour, binding its other
    /// assemblies from `dir`.
    let private run (kernel : SimulatedUnixPlatform) (flavour : SimulatedUnixFlavour) (dir : string) : Ending =
        // Outside the devshell `PinnedPackOf` is the host's framework, whose architecture these
        // cases do not predict; ignore them there.
        FrameworkUnderTest.requireFrameworkPackDirectory flavour |> ignore<string>

        let _messages, loggerFactory = LoggerFactory.makeTest ()
        use _loggerFactoryResource = loggerFactory

        let runtimeDirs =
            FrameworkUnderTest.assembliesFor
                (GuestFramework.PinnedPackOf kernel)
                (GuestApplication.DirectoryWithoutDepsJson (dir, "Entry.dll"))

        use peImage = new MemoryStream (File.ReadAllBytes (entryPath dir))

        let config =
            { HostConfig.Default runtimeDirs with
                Guest =
                    { GuestConfig.Default runtimeDirs with
                        Kernel =
                            { KernelConfig.Default with
                                UnixPlatform = kernel
                            }
                    }
            }

        try
            let outcome = Program.run loggerFactory (Some (entryPath dir)) peImage config

            FrameworkUnderTest.assertOutcomeServes outcome

            match ExpectRun.ended outcome with
            | RunOutcome.NormalExit (state, _, _) -> Ending.Exited state.LatchedExitCode
            | other -> failwith $"expected the guest to return from Main, got %O{other}"
        with e ->
            Ending.Refused e.Message

    let private withDirectory (action : string -> 'a) : 'a =
        let dir = Directory.CreateTempSubdirectory "pawprint-machine-specific"

        try
            action dir.FullName
        finally
            dir.Delete true

    let private expectRefusal (platform : Platform) (ending : Ending) : unit =
        match ending with
        | Ending.Exited code -> failwith $"expected a %O{platform} image to be refused, but the guest exited %d{code}"
        | Ending.Refused message -> message |> shouldContainText $"an image built for %O{architectureOf platform}"

    /// An entry image built for one machine runs exactly on the pack of that machine's architecture.
    [<TestCaseSource(nameof cases)>]
    let ``an entry image built for one machine runs on that machine's pack alone``
        (platform : Platform)
        (kernel : SimulatedUnixPlatform)
        (flavour : SimulatedUnixFlavour)
        (packArchitecture : NativeArchitecture)
        : unit
        =
        let entry =
            compile
                "Entry"
                OutputKind.ConsoleApplication
                platform
                []
                "public static class Program { public static int Main() => 42; }"

        let ending =
            withDirectory (fun dir ->
                write dir "Entry.dll" entry
                run kernel flavour dir
            )

        if architectureOf platform = packArchitecture then
            ending |> shouldEqual (Ending.Exited 42)
        else
            expectRefusal platform ending

    let private library (platform : Platform) : byte[] =
        compile
            "Library"
            OutputKind.DynamicallyLinkedLibrary
            platform
            []
            "public static class Library { public static int Value() => 42; }"

    let private entryCalling (library : byte[]) : byte[] =
        compile
            "Entry"
            OutputKind.ConsoleApplication
            Platform.AnyCpu
            [ MetadataReference.CreateFromImage library ]
            "public static class Program { public static int Main() => Library.Value(); }"

    /// A reference binds a library built for one machine exactly on the pack of that machine's
    /// architecture.
    [<TestCaseSource(nameof cases)>]
    let ``a library built for one machine binds on that machine's pack alone``
        (platform : Platform)
        (kernel : SimulatedUnixPlatform)
        (flavour : SimulatedUnixFlavour)
        (packArchitecture : NativeArchitecture)
        : unit
        =
        let library = library platform
        let entry = entryCalling library

        let ending =
            withDirectory (fun dir ->
                write dir "Library.dll" library
                write dir "Entry.dll" entry
                run kernel flavour dir
            )

        if architectureOf platform = packArchitecture then
            ending |> shouldEqual (Ending.Exited 42)
        else
            expectRefusal platform ending

    /// The host's own runtime, which the pack of its flavour and architecture stands for, binds the
    /// library exactly when PawPrint does.
    [<TestCase(Platform.X64)>]
    [<TestCase(Platform.Arm64)>]
    let ``the real runtime binds a library built for one machine exactly when PawPrint does``
        (platform : Platform)
        : unit
        =
        let _messages, loggerFactory = LoggerFactory.makeTest ()

        let hostKernel =
            kernels
            |> List.tryFind (fun (_, _, flavour, _) ->
                let corelib =
                    Path.Combine (
                        FrameworkUnderTest.requireFrameworkPackDirectory flavour,
                        "System.Private.CoreLib.dll"
                    )
                    |> Assembly.readFile loggerFactory

                NativeRuntimeMachine.ofCoreLib corelib = HostImage.nativeRuntime
            )

        match hostKernel with
        | None -> Assert.Ignore $"no pinned pack is of the host's native runtime %O{HostImage.nativeRuntime}"
        | Some (_, kernel, flavour, _) ->

        let library = library platform
        let entry = entryCalling library

        withDirectory (fun dir ->
            write dir "Library.dll" library
            write dir "Entry.dll" entry

            let real = RealRuntime.executeAssemblyInPlace [||] (entryPath dir)
            let pawPrint = run kernel flavour dir

            match real, pawPrint with
            | RealRuntimeResult.NormalExit 42, Ending.Exited 42 -> ()
            // Which exception CoreCLR raises depends on how the load arose (here it reports the
            // library as not found), and PawPrint raises none, so only the refusal is compared.
            | RealRuntimeResult.UnhandledException report, Ending.Refused _ ->
                report |> shouldContainText "Could not load file or assembly 'Library"
                expectRefusal platform pawPrint
            | _ -> failwith $"the real runtime ended %A{real}, PawPrint %A{pawPrint}"
        )
