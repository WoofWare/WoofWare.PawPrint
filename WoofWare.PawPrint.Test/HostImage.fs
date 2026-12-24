namespace WoofWare.PawPrint.Test

open System.IO
open WoofWare.DotnetRuntimeLocator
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

    /// The native runtime `coreLibPath` names (`NativeRuntimeMachine.ofCoreLibMachine`), for a load
    /// context a test builds by hand: a test about which native runtime a process has names its own.
    let nativeRuntime : NativeRuntimeMachine =
        let machine =
            use stream = File.OpenRead coreLibPath
            use reader = new System.Reflection.PortableExecutable.PEReader (stream)
            reader.PEHeaders.CoffHeader.Machine

        match NativeRuntimeMachine.ofCoreLibMachine machine with
        | Some native -> native
        | None ->
            failwith
                $"The test host's CoreLib %s{coreLibPath} carries COFF machine %O{machine}, which names no native runtime"

    /// The test host's shared framework directory, which holds `coreLibPath`. The framework
    /// assemblies in it are the ones built with that CoreLib, so a fixture that reads `coreLibPath`
    /// and binds further framework assemblies binds them from `assemblies`.
    let frameworkDirectory : string =
        match Path.GetDirectoryName coreLibPath with
        | null -> failwith $"The test host's CoreLib path %s{coreLibPath} has no directory"
        | dir -> dir

    /// The trusted platform assemblies from which to bind framework assemblies alongside
    /// `coreLibPath`, for a same-image oracle: those a host gives an image held in memory on the test
    /// host's shared `Microsoft.NETCore.App` alone.
    let assemblies : TrustedPlatformAssemblies =
        let framework =
            ResolvedFramework ("Microsoft.NETCore.App", Path.GetFileName frameworkDirectory, frameworkDirectory)

        match HostAssemblies.resolveOn HostAssemblies.noSettings [ framework ] None with
        | Ok resolved -> resolved.Resolution.Tpa
        | Error e -> failwith $"The test host's framework cannot be bound from: %s{HostAssemblies.describe e}"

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
