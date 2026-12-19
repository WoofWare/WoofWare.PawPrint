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

    /// Every platform the kernel provides is one some native runtime runs on, so the table above
    /// leaves none out.
    [<Test>]
    let ``every platform the kernel provides has a native runtime`` () : unit =
        let reached =
            everyNativeRuntime
            |> List.choose (fun native -> NativeRuntimePlatform.platform native |> Result.toOption)
            |> List.distinct

        reached.Length |> shouldEqual expected.Count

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

    /// The App boots a guest whose runtime dirs bind a pinned pack's CoreLib on that pack's
    /// platform, keeping the host's environment.
    [<TestCaseSource(nameof packPlatforms)>]
    let ``the App boots the platform of the CoreLib the guest binds``
        (flavour : SimulatedUnixFlavour)
        (platform : SimulatedUnixPlatform)
        : unit
        =
        let _messages, loggerFactory = LoggerFactory.makeTest ()

        let dirs =
            ImmutableArray.Create (
                FrameworkUnderTest.requireFrameworkPackDirectoryOf flavour (FrameworkUnderTest.runtime ())
            )

        let environment = [ "PAWPRINT_PROBE=1" ]

        match GuestKernel.forRuntimeDirs loggerFactory environment dirs with
        | Error message -> failwith message
        | Ok config ->
            config.UnixPlatform |> shouldEqual platform
            config.Environment |> shouldEqual environment

            { config with
                UnixPlatform = KernelConfig.Default.UnixPlatform
                Environment = KernelConfig.Default.Environment
            }
            |> shouldEqual KernelConfig.Default
