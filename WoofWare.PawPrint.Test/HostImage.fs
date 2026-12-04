namespace WoofWare.PawPrint.Test

open System.IO
open WoofWare.PawPrint

/// The test host's own CoreLib, as an image for PawPrint to read in a test.
///
/// This is not the framework under test. Guests run on `FrameworkUnderTest`, and the fixtures that
/// assert a shape of CoreLib read that framework's images. The test host always runs the oldest
/// supported runtime, so on every leg this is that runtime's CoreLib. A same-image oracle, which
/// compares what PawPrint reads from an image with what the host's reflection says about the same
/// types, must read this one, because it is the image the host has loaded.
///
/// This is the only place in the test project that locates the host's CoreLib file
/// (`TestFrameworkLocatorRatchet` enforces it).
[<RequireQualifiedAccess>]
module HostImage =

    /// The path of the `System.Private.CoreLib.dll` the test host has loaded.
    let coreLibPath : string =
        match typeof<obj>.Assembly.Location with
        | null
        | "" -> failwith "The test host's CoreLib has no file location, so there is no image of it to read"
        | path -> path

    /// The test host's shared framework directory, which holds `coreLibPath`. The framework
    /// assemblies in it are the ones built with that CoreLib, so a fixture that reads `coreLibPath`
    /// and resolves further framework types along a runtime-dir list puts this directory on it.
    let frameworkDirectory : string =
        match Path.GetDirectoryName coreLibPath with
        | null -> failwith $"The test host's CoreLib path %s{coreLibPath} has no directory"
        | dir -> dir

    /// The trusted platform assemblies from which to bind framework assemblies alongside
    /// `coreLibPath`, for a same-image oracle: those of the test host's shared
    /// `Microsoft.NETCore.App` alone, as `HostPolicy.resolveTpa` computes them for an image held in
    /// memory, with no host setting.
    let assemblies : TrustedPlatformAssemblies =
        let orFail (result : Result<'a, HostAssembliesError>) : 'a =
            match result with
            | Ok a -> a
            | Error error -> failwith $"The test host's framework cannot be read: %s{HostAssemblies.describe error}"

        let rids, platform = orFail (HostAssemblies.hostRids ())

        let framework, _, _ =
            orFail (HostAssemblies.readFramework "Microsoft.NETCore.App" frameworkDirectory)

        let runtime =
            match EmulatedRuntime.ofCoreLibMajor (typeof<obj>.Assembly.GetName().Version.Major) with
            | Some runtime -> runtime
            | None -> failwith "The test host runs on a runtime PawPrint does not support"

        let input : HostPolicyInput =
            {
                Runtime = runtime
                Platform = platform
                Launch = HostPolicyLaunch.FrameworkDependent (HostPolicyApplication.InMemory, rids, [], framework)
                Entry = None
                Settings =
                    {
                        UseRidGraph = false
                        SetAppPaths = false
                        AdditionalProbingPaths = []
                        AdditionalDepsJsons = []
                        SharedStores = []
                        ServicingDirectory = None
                    }
            }

        match HostPolicy.resolveTpa input with
        | Ok resolution -> resolution.Tpa
        | Error refusal -> failwith $"The test host's framework's trusted platform assemblies are refused: %A{refusal}"

    /// The test host's `Microsoft.AspNetCore.App` shared framework directory, which a guest that
    /// uses ASP.NET Core is compiled against, as every guest is compiled against the test host's
    /// framework. It runs on `FrameworkUnderTest.aspNetCoreFrameworkDirectory`.
    let aspNetCoreFrameworkDirectory : string =
        let location = typeof<Microsoft.AspNetCore.Builder.WebApplication>.Assembly.Location

        match location with
        | null
        | "" ->
            failwith "The test host's ASP.NET Core has no file location, so there is no image of it to compile against"
        | path ->
            match Path.GetDirectoryName path with
            | null -> failwith $"The test host's ASP.NET Core path %s{path} has no directory"
            | dir -> dir
