namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.Reflection.PortableExecutable
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// `NativeRuntimePlatform.platform`, the emulated platform a native runtime runs on, and the
/// App's kernel, which boots on it.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestNativeRuntimePlatform =

    /// Every native runtime a CoreLib can name: one per machine `ofCoreLibMachine` accepts.
    let private everyNativeRuntime : NativeRuntimeMachine list =
        [ 0 .. int UInt16.MaxValue ]
        |> List.choose (fun raw ->
            NativeRuntimeMachine.ofCoreLibMachine (LanguagePrimitives.EnumOfValue<uint16, Machine> (uint16 raw))
        )

    /// The platforms the emulated kernel provides, by the OS and architecture of the native runtime
    /// that runs on each.
    let private expected : Map<NativeOperatingSystem * NativeArchitecture, SimulatedUnixPlatform> =
        Map.ofList
            [
                (NativeOperatingSystem.Linux, NativeArchitecture.X64), SimulatedUnixPlatform.linuxX64
                (NativeOperatingSystem.Linux, NativeArchitecture.Arm64), SimulatedUnixPlatform.linuxArm64
                (NativeOperatingSystem.Apple, NativeArchitecture.Arm64), SimulatedUnixPlatform.macOsArm64
            ]

    /// A runtime built for Linux or Apple on x64 or Arm64 runs on the kernel's platform of that OS
    /// and architecture where there is one, and any other is refused, naming its machine.
    [<Test>]
    let ``a native runtime runs on the platform of its OS and architecture, or is refused`` () : unit =
        everyNativeRuntime.Length |> shouldBeGreaterThan 0

        for native in everyNativeRuntime do
            match
                NativeRuntimePlatform.platform native,
                Map.tryFind (native.OperatingSystem, native.Architecture) expected
            with
            | Ok platform, Some expected -> platform |> shouldEqual expected
            | Error message, None -> message |> shouldContainText $"0x%04X{uint16 native.NativeImage}"
            | found, wanted -> failwith $"%O{native} ran on %A{found}; expected %A{wanted}"

    /// The OS and architecture of every platform the emulated kernel can build: those
    /// `SimulatedUnixPlatform.create` admits, over every architecture and page size, for each kernel
    /// it has a platform of.
    let private buildable : Set<SimulatedUnixFlavour * SimulatedUnixArchitecture> =
        let kernels =
            [
                SimulatedUnixPlatform.linuxX64
                SimulatedUnixPlatform.linuxArm64
                SimulatedUnixPlatform.macOsArm64
            ]
            |> List.map SimulatedUnixPlatform.kernel
            |> List.distinct

        [
            for kernel in kernels do
                for architecture in [ SimulatedUnixArchitecture.X64 ; SimulatedUnixArchitecture.Arm64 ] do
                    for pageSize in
                        [
                            SimulatedPageSize.FourKiB
                            SimulatedPageSize.SixteenKiB
                            SimulatedPageSize.SixtyFourKiB
                        ] do
                        match SimulatedUnixPlatform.create kernel architecture pageSize "1.0.0" with
                        | Ok platform ->
                            yield SimulatedUnixPlatform.flavour platform, SimulatedUnixPlatform.architecture platform
                        | Error _ -> ()
        ]
        |> Set.ofList

    /// Every OS and architecture the kernel can build a platform of is one some native runtime runs
    /// on, and no other, so the mapping leaves none out.
    [<Test>]
    let ``native runtimes run on exactly the platforms the kernel can build`` () : unit =
        buildable
        |> Set.map fst
        |> shouldEqual (Set.ofList [ SimulatedUnixFlavour.Linux ; SimulatedUnixFlavour.Darwin ])

        everyNativeRuntime
        |> List.choose (fun native -> NativeRuntimePlatform.platform native |> Result.toOption)
        |> List.map (fun platform ->
            SimulatedUnixPlatform.flavour platform, SimulatedUnixPlatform.architecture platform
        )
        |> Set.ofList
        |> shouldEqual buildable

    /// The platform's own flavour and architecture are the runtime's OS and architecture.
    [<Test>]
    let ``the platform a native runtime runs on agrees with it`` () : unit =
        for native in everyNativeRuntime do
            match NativeRuntimePlatform.platform native with
            | Error _ -> ()
            | Ok platform ->
                match SimulatedUnixPlatform.flavour platform, native.OperatingSystem with
                | SimulatedUnixFlavour.Linux, NativeOperatingSystem.Linux
                | SimulatedUnixFlavour.Darwin, NativeOperatingSystem.Apple -> ()
                | flavour, os -> failwith $"%O{native}, built for %A{os}, ran on a %A{flavour} platform"

                match SimulatedUnixPlatform.architecture platform, native.Architecture with
                | SimulatedUnixArchitecture.X64, NativeArchitecture.X64
                | SimulatedUnixArchitecture.Arm64, NativeArchitecture.Arm64 -> ()
                | architecture, wanted ->
                    failwith $"%O{native}, built for %A{wanted}, ran on a %A{architecture} platform"

    let private packPlatforms : TestCaseData list =
        [
            TestCaseData(SimulatedUnixFlavour.Linux, SimulatedUnixPlatform.linuxX64)
                .SetArgDisplayNames ("linux-x64 pack")
            TestCaseData(SimulatedUnixFlavour.Darwin, SimulatedUnixPlatform.macOsArm64)
                .SetArgDisplayNames ("osx-arm64 pack")
        ]

    /// The App boots a guest that binds a pinned pack's CoreLib on that pack's
    /// platform, keeping the host's environment.
    [<TestCaseSource(nameof packPlatforms)>]
    let ``the App boots the platform of the CoreLib the guest binds``
        (flavour : SimulatedUnixFlavour)
        (platform : SimulatedUnixPlatform)
        : unit
        =
        let _messages, loggerFactory = LoggerFactory.makeTest ()

        FrameworkUnderTest.requireFrameworkPackDirectory flavour |> ignore<string>

        let assemblies =
            FrameworkUnderTest.assembliesFor (GuestFramework.PinnedPackOf platform) GuestApplication.InMemory

        let environment = [ "PAWPRINT_PROBE=1" ]

        match GuestKernel.forAssemblies loggerFactory environment assemblies with
        | Error message -> failwith message
        | Ok config ->
            config.UnixPlatform |> shouldEqual platform
            config.Environment |> shouldEqual environment

            { config with
                UnixPlatform = KernelConfig.Default.UnixPlatform
                Environment = KernelConfig.Default.Environment
            }
            |> shouldEqual KernelConfig.Default

    let private pairings : TestCaseData list =
        [
            for corelib in [ SimulatedUnixPlatform.linuxX64 ; SimulatedUnixPlatform.macOsArm64 ] do
                for kernel in [ SimulatedUnixPlatform.linuxX64 ; SimulatedUnixPlatform.macOsArm64 ] do
                    TestCaseData(corelib, kernel)
                        .SetArgDisplayNames (
                            $"%A{SimulatedUnixPlatform.flavour corelib} CoreLib",
                            $"%A{SimulatedUnixPlatform.flavour kernel} kernel"
                        )
        ]

    /// A run whose kernel is not on the platform of the CoreLib startup admitted is refused, naming
    /// both, before any guest code runs; one whose kernel is, is not.
    [<TestCaseSource(nameof pairings)>]
    let ``the App refuses a run whose kernel is not its admitted runtime's platform``
        (corelib : SimulatedUnixPlatform)
        (kernel : SimulatedUnixPlatform)
        : unit
        =
        let _messages, loggerFactory = LoggerFactory.makeTest ()
        use _loggerFactoryResource = loggerFactory

        // Outside the Nix devshell `PinnedPackOf` falls back to the host's framework, whose CoreLib
        // need not be `corelib`'s, so the test is ignored there instead.
        FrameworkUnderTest.requireFrameworkPackDirectory (SimulatedUnixPlatform.flavour corelib)
        |> ignore<string>

        let dotnetRuntimes =
            FrameworkUnderTest.assembliesFor (GuestFramework.PinnedPackOf corelib) GuestApplication.InMemory

        use image =
            new IO.MemoryStream (Roslyn.compile [ "class Program { static int Main() => 0; }" ])

        let startup =
            Program.beginStartup
                loggerFactory
                None
                image
                {
                    Guest =
                        { GuestConfig.Default dotnetRuntimes with
                            Kernel =
                                { KernelConfig.Default with
                                    UnixPlatform = kernel
                                }
                        }
                    PctSeed = None
                }

        match GuestKernel.agreesWithRuntime startup.State with
        | Ok () -> kernel |> shouldEqual corelib
        | Error message ->
            kernel |> shouldNotEqual corelib
            message |> shouldContainText $"%O{kernel}"
