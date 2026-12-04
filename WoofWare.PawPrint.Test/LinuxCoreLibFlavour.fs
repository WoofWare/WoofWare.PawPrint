namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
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

    /// `tpa`, failing unless its CoreLib is the one in `frameworkDir`.
    let private checkedPreferringLinux
        (frameworkDir : string)
        (tpa : TrustedPlatformAssemblies)
        : TrustedPlatformAssemblies
        =
        match TrustedPlatformAssemblies.tryFindIgnoringCase "System.Private.CoreLib" tpa with
        | Some (_, path) when Path.GetDirectoryName path = frameworkDir -> ()
        | coreLib ->
            failwith
                $"The linux-x64 trusted platform assemblies must name the CoreLib of the pinned linux-x64 framework %s{frameworkDir}, but they name %A{coreLib}."

        tpa

    /// The trusted platform assemblies of an image in memory on the linux-x64 platform's pinned
    /// pack (`FrameworkUnderTest.assembliesFor`), whose CoreLib is the pack's. Fails unless
    /// `frameworkDir` is that pack, as `FrameworkUnderTest.requireLinuxFrameworkDirectory` names it.
    let runtimeDirsPreferringLinux (frameworkDir : string) : TrustedPlatformAssemblies =
        checkedPreferringLinux
            frameworkDir
            (FrameworkUnderTest.assembliesFor
                (GuestFramework.PinnedPackOf SimulatedUnixPlatform.linuxX64)
                GuestApplication.InMemory)

    /// `runtimeDirsPreferringLinux`, with the shared ASP.NET Core as well, for a guest whose oracle
    /// runs it on ASP.NET Core too.
    let runtimeDirsPreferringLinuxWithAspNetCore (frameworkDir : string) : TrustedPlatformAssemblies =
        checkedPreferringLinux
            frameworkDir
            (FrameworkUnderTest.assembliesWithAspNetCoreFor
                (GuestFramework.PinnedPackOf SimulatedUnixPlatform.linuxX64)
                GuestApplication.InMemory)


    let runOnLinuxFramework (name : string) (frameworkDir : string) (source : string) : IlMachineState =
        let image = Roslyn.compile [ source ]
        let _, loggerFactory = LoggerFactory.makeTest ()
        use _loggerFactoryResource = loggerFactory
        use peImage = new MemoryStream (image)

        let outcome =
            Program.run loggerFactory (Some name) peImage (HostConfig.Default (runtimeDirsPreferringLinux frameworkDir))

        match outcome with
        | RunEnd.Ended (RunOutcome.NormalExit (terminalState, _, _)) -> terminalState
        | other -> failwith $"Expected the guest to exit normally on the linux-x64 CoreLib, got %O{other}"

    let loadedCorelibPath (terminalState : IlMachineState) : string =
        (FrameworkUnderTest.loadedCoreLib terminalState).OriginalPath
        |> Option.defaultWith (fun () -> failwith "Loaded CoreLib has no OriginalPath; cannot tell where it came from")
