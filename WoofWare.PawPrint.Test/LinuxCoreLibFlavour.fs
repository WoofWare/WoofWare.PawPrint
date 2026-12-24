namespace WoofWare.PawPrint.Test

open System
open System.IO
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// Running a guest against the pinned linux-x64 framework (`FrameworkUnderTest.requireLinuxFrameworkDirectory`), for
/// the fixtures that need the Linux CoreLib flavour rather than the host's. See
/// `TestLinuxCoreLibFlavour` for why the two differ.
module LinuxCoreLibFlavour =

    let corelibPath (frameworkDir : string) : string =
        Path.Combine (frameworkDir, "System.Private.CoreLib.dll")

    /// `assemblies`, failing unless its CoreLib is the one in `frameworkDir`.
    let private requireCoreLibIn
        (frameworkDir : string)
        (assemblies : TrustedPlatformAssemblies)
        : TrustedPlatformAssemblies
        =
        match TrustedPlatformAssemblies.tryFindIgnoringCase "System.Private.CoreLib" assemblies with
        | Some (_, path) when path = corelibPath frameworkDir -> assemblies
        | found ->
            failwith
                $"The linux-x64 guests must bind the CoreLib of the pinned linux-x64 framework %s{frameworkDir}, but would bind %A{found}."

    /// The assemblies of an image in memory on the linux-x64 platform's pinned pack
    /// (`FrameworkUnderTest.assembliesFor`). Fails unless `frameworkDir` is that pack, as
    /// `FrameworkUnderTest.requireLinuxFrameworkDirectory` names it.
    let linuxAssemblies (frameworkDir : string) : TrustedPlatformAssemblies =
        FrameworkUnderTest.assembliesFor
            (GuestFramework.PinnedPackOf SimulatedUnixPlatform.linuxX64)
            GuestApplication.InMemory
        |> requireCoreLibIn frameworkDir

    /// `linuxAssemblies` with the shared ASP.NET Core as well, for a guest whose oracle runs it on that.
    let linuxAssembliesWithAspNetCore (frameworkDir : string) : TrustedPlatformAssemblies =
        FrameworkUnderTest.assembliesWithAspNetCoreFor
            (GuestFramework.PinnedPackOf SimulatedUnixPlatform.linuxX64)
            GuestApplication.InMemory
        |> requireCoreLibIn frameworkDir

    /// As `runOnLinuxFramework`, on the default kernel as `configure` changes it.
    let runOnLinuxFrameworkWith
        (configure : KernelConfig -> KernelConfig)
        (name : string)
        (frameworkDir : string)
        (source : string)
        : IlMachineState
        =
        let image = Roslyn.compile [ source ]
        let _, loggerFactory = LoggerFactory.makeTest ()
        use _loggerFactoryResource = loggerFactory
        use peImage = new MemoryStream (image)

        let host = HostConfig.Default (linuxAssemblies frameworkDir)

        let host =
            { host with
                Guest =
                    { host.Guest with
                        Kernel = configure host.Guest.Kernel
                    }
            }

        let outcome = Program.run loggerFactory (Some name) peImage host

        match outcome with
        | RunEnd.Ended (RunOutcome.NormalExit (terminalState, _, _)) -> terminalState
        | other -> failwith $"Expected the guest to exit normally on the linux-x64 CoreLib, got %O{other}"

    let runOnLinuxFramework (name : string) (frameworkDir : string) (source : string) : IlMachineState =
        runOnLinuxFrameworkWith id name frameworkDir source

    let loadedCorelibPath (terminalState : IlMachineState) : string =
        (FrameworkUnderTest.loadedCoreLib terminalState).OriginalPath
        |> Option.defaultWith (fun () -> failwith "Loaded CoreLib has no OriginalPath; cannot tell where it came from")
