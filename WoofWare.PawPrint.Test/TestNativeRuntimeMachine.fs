namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.Reflection.PortableExecutable
open System.Text.RegularExpressions
open FsUnitTyped
open Microsoft.CodeAnalysis
open Microsoft.CodeAnalysis.CSharp
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// `NativeRuntimeMachine`, which says which native CoreCLR build executes a run, read from the COFF
/// machine of the CoreLib built with it.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestNativeRuntimeMachine =

    let private coffMachine (path : string) : Machine =
        use stream = File.OpenRead path
        use reader = new PEReader (stream)
        reader.PEHeaders.CoffHeader.Machine

    /// `IMAGE_FILE_MACHINE_NATIVE_OS_OVERRIDE` of the OS each pinned pack's flavour is built for
    /// (pedecoder.h), and the architecture the devshell pins it for.
    let private packs : (SimulatedUnixFlavour * NativeArchitecture * Machine * uint16) list =
        [
            SimulatedUnixFlavour.Linux, NativeArchitecture.X64, Machine.Amd64, 0x7B79us
            SimulatedUnixFlavour.Darwin, NativeArchitecture.Arm64, Machine.Arm64, 0x4644us
        ]

    /// The OS a pinned pack of `flavour` is built for.
    let private operatingSystemOf (flavour : SimulatedUnixFlavour) : NativeOperatingSystem =
        match flavour with
        | SimulatedUnixFlavour.Linux -> NativeOperatingSystem.Linux
        | SimulatedUnixFlavour.Darwin -> NativeOperatingSystem.Apple

    let private flavourPacks : TestCaseData list =
        [
            for runtime in EmulatedRuntime.supported do
                for flavour, architecture, native, osOverride in packs do
                    TestCaseData(runtime, flavour, architecture, native, osOverride)
                        .SetArgDisplayNames (FrameworkUnderTest.name runtime, $"%A{flavour}", $"%A{architecture}")
        ]

    /// The devshell pins linux-x64 and osx-arm64 packs, so each flavour's CoreLib names the native
    /// runtime of its architecture and OS.
    [<TestCaseSource(nameof flavourPacks)>]
    let ``each pinned pack's CoreLib names its native runtime``
        (runtime : EmulatedRuntime)
        (flavour : SimulatedUnixFlavour)
        (architecture : NativeArchitecture)
        (native : Machine)
        (osOverride : uint16)
        : unit
        =
        let directory = FrameworkUnderTest.requireFrameworkPackDirectoryOf flavour runtime
        let machine = coffMachine (Path.Combine (directory, "System.Private.CoreLib.dll"))

        machine
        |> shouldEqual (LanguagePrimitives.EnumOfValue<uint16, Machine> (uint16 native ^^^ osOverride))

        match NativeRuntimeMachine.ofCoreLibMachine machine with
        | None -> failwith $"%s{directory}'s CoreLib carries machine %O{machine}, which names no native runtime"
        | Some found ->
            found.Architecture |> shouldEqual architecture
            found.OperatingSystem |> shouldEqual (operatingSystemOf flavour)
            found.Native |> shouldEqual native
            found.NativeImage |> shouldEqual machine

    /// The OS `pedecoder.h` gives an override under the guard `defined(macro)`, or, for no macro
    /// (its `#else`), every other OS.
    let private operatingSystemOfMacro (path : string) (macro : string option) : NativeOperatingSystem =
        match macro with
        | Some "__APPLE__" -> NativeOperatingSystem.Apple
        | Some "__FreeBSD__" -> NativeOperatingSystem.FreeBSD
        | Some "__OpenBSD__" -> NativeOperatingSystem.OpenBSD
        | Some "__linux__" -> NativeOperatingSystem.Linux
        | Some "__NetBSD__" -> NativeOperatingSystem.NetBSD
        | Some "__sun" -> NativeOperatingSystem.SunOS
        | None -> NativeOperatingSystem.WithoutOverride
        | Some other ->
            failwith $"%s{path} gives an OS override under defined(%s{other}), which names no NativeOperatingSystem"

    /// Every `IMAGE_FILE_MACHINE_NATIVE_OS_OVERRIDE` the pinned runtimes' `pedecoder.h` defines,
    /// including the `0` of an OS without one, with the OS it is defined for.
    let private osOverrides () : Set<uint16 * NativeOperatingSystem> =
        EmulatedRuntime.supported
        |> List.collect (fun runtime ->
            let path =
                Path.Combine (
                    FrameworkUnderTest.requireRuntimeSourceOf runtime,
                    "src",
                    "coreclr",
                    "inc",
                    "pedecoder.h"
                )

            let text = File.ReadAllText path

            let definitions =
                Regex.Matches(text, @"^#define IMAGE_FILE_MACHINE_NATIVE_OS_OVERRIDE ", RegexOptions.Multiline).Count

            let found =
                Regex.Matches (
                    text,
                    @"^#(?:(?:el)?if defined\((\w+)\)|else)[ \t]*\r?\n#define IMAGE_FILE_MACHINE_NATIVE_OS_OVERRIDE (0x[0-9A-Fa-f]+|0)[ \t]*$",
                    RegexOptions.Multiline
                )
                |> Seq.map (fun m ->
                    let macro =
                        if m.Groups.[1].Success then
                            Some m.Groups.[1].Value
                        else
                            None

                    Convert.ToUInt16 (m.Groups.[2].Value, 16), operatingSystemOfMacro path macro
                )
                |> List.ofSeq

            if found.Length <> definitions then
                failwith
                    $"%s{path} defines %d{definitions} OS overrides, but %d{found.Length} of them follow a guard naming their OS"

            if found.Length < 2 then
                failwith $"%s{path} defines %d{found.Length} OS overrides; expected one per OS"

            found
        )
        |> Set.ofList

    /// CoreCLR's native-image machine is the architecture's `IMAGE_FILE_MACHINE_*` XORed with the
    /// OS's override, so the machines naming a native runtime are exactly those, and no machine
    /// names two.
    [<Test>]
    let ``the machines naming a native runtime are its machine under each OS override`` () : unit =
        let overrides = osOverrides ()

        let expected =
            [
                NativeArchitecture.X64, Machine.Amd64
                NativeArchitecture.Arm64, Machine.Arm64
            ]
            |> List.collect (fun (architecture, machine) ->
                overrides
                |> Seq.map (fun (o, os) -> uint16 machine ^^^ o, (architecture, os, machine))
                |> List.ofSeq
            )
            |> Map.ofList

        expected.Count |> shouldEqual (2 * overrides.Count)

        for raw in 0 .. int UInt16.MaxValue do
            let machine = LanguagePrimitives.EnumOfValue<uint16, Machine> (uint16 raw)

            NativeRuntimeMachine.ofCoreLibMachine machine
            |> Option.map (fun found -> found.Architecture, found.OperatingSystem, found.Native, found.NativeImage)
            |> shouldEqual (
                Map.tryFind (uint16 raw) expected
                |> Option.map (fun (architecture, os, native) -> architecture, os, native, machine)
            )

    /// An IL-only image compiled for `platform`: its COFF machine is the architecture's own, with no
    /// OS override, because only a ReadyToRun image's machine encodes one.
    let private ilOnlyImage (platform : Platform) : DumpedAssembly =
        let compilation =
            CSharpCompilation.Create (
                "IlOnlyCoreLib",
                [ CSharpSyntaxTree.ParseText "public static class C { }" ],
                Roslyn.metadataReferences [],
                CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary).WithPlatform platform
            )

        use stream = new MemoryStream ()
        let result = compilation.Emit stream

        if not result.Success then
            failwith $"compiling an IL-only %O{platform} image failed: %A{result.Diagnostics}"

        stream.Position <- 0L
        let _messages, loggerFactory = LoggerFactory.makeTest ()
        Assembly.read loggerFactory None stream

    /// A machine-specific IL-only CoreLib states its architecture but not the OS its native runtime
    /// was built for, so it names no native runtime: its machine reads as the no-override OS's
    /// `IMAGE_FILE_MACHINE_NATIVE_NI` only by coincidence.
    [<TestCase(Platform.X64, Machine.Amd64)>]
    [<TestCase(Platform.Arm64, Machine.Arm64)>]
    let ``an IL-only CoreLib names no native runtime, whatever its machine``
        (platform : Platform, machine : Machine)
        : unit
        =
        let image = ilOnlyImage platform
        image.PeReader.PEHeaders.CoffHeader.Machine |> shouldEqual machine
        image.PEImageHeaders.ReadyToRunHeader.IsNone |> shouldEqual true

        NativeRuntimeMachine.ofCoreLibMachine machine
        |> Option.isSome
        |> shouldEqual true

        let e =
            Assert.Throws<Exception> (fun () -> NativeRuntimeMachine.ofCoreLib image |> ignore<NativeRuntimeMachine>)

        e.Message |> shouldContainText "not ReadyToRun"

    let private packDirectory (flavour : SimulatedUnixFlavour) : string =
        FrameworkUnderTest.requireFrameworkPackDirectoryOf flavour (FrameworkUnderTest.runtime ())

    let private architectureOf (flavour : SimulatedUnixFlavour) : NativeArchitecture =
        packs
        |> List.pick (fun (f, architecture, _, _) -> if f = flavour then Some architecture else None)

    let private orders : TestCaseData list =
        [
            TestCaseData(SimulatedUnixFlavour.Linux, SimulatedUnixFlavour.Darwin)
                .SetArgDisplayNames ("Linux first", "Darwin second")
            TestCaseData(SimulatedUnixFlavour.Darwin, SimulatedUnixFlavour.Linux)
                .SetArgDisplayNames ("Darwin first", "Linux second")
        ]

    /// The CoreLib read ahead of the base-type walk is the one the runtime dirs bind: the first dir's
    /// that holds one, skipping a dir that does not exist and one that holds no CoreLib, as the probe
    /// binds any assembly.
    [<TestCaseSource(nameof orders)>]
    let ``the CoreLib read ahead is the one the runtime dirs bind``
        (first : SimulatedUnixFlavour)
        (second : SimulatedUnixFlavour)
        : unit
        =
        let _messages, loggerFactory = LoggerFactory.makeTest ()
        let empty = Directory.CreateTempSubdirectory "pawprint-native-runtime"

        try
            let dirs =
                [
                    Path.Combine (empty.FullName, "absent")
                    empty.FullName
                    packDirectory first
                    packDirectory second
                ]

            let ahead =
                AssemblyProbe.tryReadCoreLib loggerFactory dirs
                |> Option.defaultWith (fun () -> failwith "no CoreLib read ahead")

            (NativeRuntimeMachine.ofCoreLib ahead).Architecture
            |> shouldEqual (architectureOf first)

            let bound =
                AssemblyProbe.tryReadFromRuntimeDirs
                    loggerFactory
                    (NativeRuntimeMachine.ofCoreLib ahead)
                    dirs
                    "System.Private.CoreLib"
                |> Option.defaultWith (fun () -> failwith "the runtime dirs bind no CoreLib")

            ahead.OriginalPath |> shouldEqual bound.OriginalPath
        finally
            empty.Delete true

    let private platforms : TestCaseData list =
        [
            TestCaseData(SimulatedUnixPlatform.linuxX64, SimulatedUnixFlavour.Linux).SetArgDisplayNames ("linuxX64")
            TestCaseData(SimulatedUnixPlatform.macOsArm64, SimulatedUnixFlavour.Darwin)
                .SetArgDisplayNames ("macOsArm64")
            // The kernel's architecture is a fact the guest reads, not the native runtime: an Arm64
            // Linux kernel runs on the pinned linux-x64 pack, so the process's runtime is X64.
            TestCaseData(SimulatedUnixPlatform.linuxArm64, SimulatedUnixFlavour.Linux).SetArgDisplayNames ("linuxArm64")
        ]

    /// A process started on a platform's pinned pack carries that pack's native runtime in its
    /// load context, before `Main` runs.
    [<TestCaseSource(nameof platforms)>]
    let ``startup gives the process its pack's native runtime``
        (platform : SimulatedUnixPlatform)
        (flavour : SimulatedUnixFlavour)
        : unit
        =
        let _messages, loggerFactory = LoggerFactory.makeTest ()
        use _loggerFactoryResource = loggerFactory
        // Outside the devshell `PinnedPackOf` is the host's framework, whose machine this test cannot
        // predict; ignore the case there.
        FrameworkUnderTest.requireFrameworkPackDirectory flavour |> ignore<string>

        let runtimeDirs =
            FrameworkUnderTest.assembliesFor (GuestFramework.PinnedPackOf platform) GuestApplication.InMemory

        use peImage =
            new MemoryStream (Roslyn.compile [ "public static class Program { public static void Main() { } }" ])

        let startup =
            Program.beginStartup
                loggerFactory
                (Some "Trivial.cs")
                peImage
                { HostConfig.Default runtimeDirs with
                    Guest =
                        { GuestConfig.Default runtimeDirs with
                            Kernel =
                                { KernelConfig.Default with
                                    UnixPlatform = platform
                                }
                        }
                }

        let _, architecture, native, osOverride =
            packs |> List.find (fun (f, _, _, _) -> f = flavour)

        let found = startup.State.TypeSystem._LoadedAssemblies.NativeRuntime
        found.Architecture |> shouldEqual architecture
        found.Native |> shouldEqual native

        found.NativeImage
        |> shouldEqual (LanguagePrimitives.EnumOfValue<uint16, Machine> (uint16 native ^^^ osOverride))

    [<Test>]
    let ``startup refuses runtime dirs that bind no CoreLib`` () : unit =
        let _messages, loggerFactory = LoggerFactory.makeTest ()
        use _loggerFactoryResource = loggerFactory
        let empty = Directory.CreateTempSubdirectory "pawprint-native-runtime"

        try
            AssemblyProbe.tryReadCoreLib loggerFactory [ empty.FullName ]
            |> Option.isNone
            |> shouldEqual true

            let runtimeDirs = System.Collections.Immutable.ImmutableArray.Create empty.FullName

            use peImage =
                new MemoryStream (Roslyn.compile [ "public static class Program { public static void Main() { } }" ])

            let e =
                Assert.Throws<Exception> (fun () ->
                    Program.beginStartup loggerFactory (Some "Trivial.cs") peImage (HostConfig.Default runtimeDirs)
                    |> ignore<Program.Startup>
                )

            e.Message |> shouldContainText "no runtime dir holds System.Private.CoreLib.dll"
            e.Message |> shouldContainText empty.FullName
        finally
            empty.Delete true
