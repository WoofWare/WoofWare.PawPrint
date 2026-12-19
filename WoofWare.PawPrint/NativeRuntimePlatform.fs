namespace WoofWare.PawPrint

open System.Collections.Immutable
open Microsoft.Extensions.Logging
open WoofWare.PosixKernel

/// Which native runtime executes a run, and the emulated platform that runtime runs on.
[<RequireQualifiedAccess>]
module NativeRuntimePlatform =
    /// <summary>
    /// The native runtime of a run binding along <paramref name="dotnetRuntimeDirs"/>: the one the
    /// CoreLib they bind names (<see cref="AssemblyProbe.tryReadCoreLib"/>,
    /// <see cref="NativeRuntimeMachine.ofCoreLib"/>). Raises <c>UnsupportedRuntimeException</c> if
    /// that CoreLib's <c>AssemblyVersion</c> major is not in <c>EmulatedRuntime.supported</c>, and
    /// fails if no dir holds a CoreLib or the CoreLib names no native runtime.
    /// </summary>
    let ofRuntimeDirs
        (loggerFactory : ILoggerFactory)
        (dotnetRuntimeDirs : ImmutableArray<string>)
        : NativeRuntimeMachine
        =
        match AssemblyProbe.tryReadCoreLib loggerFactory dotnetRuntimeDirs with
        | None ->
            let dirs = dotnetRuntimeDirs |> String.concat " ; "

            failwith
                $"no runtime dir holds System.Private.CoreLib.dll (runtime dirs: %s{dirs}), so PawPrint cannot tell which native runtime executes the run"
        | Some corelib ->
            // A CoreLib of an unsupported runtime may describe its native runtime in a way this
            // one does not, so its major is the reason to give.
            match EmulatedRuntime.classify corelib with
            | Error unsupported -> raise (UnsupportedRuntimeException (unsupported, dotnetRuntimeDirs))
            | Ok _ -> NativeRuntimeMachine.ofCoreLib corelib

    /// <summary>
    /// The emulated platform a native runtime built as <paramref name="native"/> runs on, or an
    /// error naming it if it runs on none the emulated kernel provides.
    /// </summary>
    let platform (native : NativeRuntimeMachine) : Result<SimulatedUnixPlatform, string> =
        match native.OperatingSystem, native.Architecture with
        | NativeOperatingSystem.Linux, NativeArchitecture.X64 -> Ok SimulatedUnixPlatform.linuxX64
        | NativeOperatingSystem.Linux, NativeArchitecture.Arm64 -> Ok SimulatedUnixPlatform.linuxArm64
        | NativeOperatingSystem.Apple, NativeArchitecture.Arm64 -> Ok SimulatedUnixPlatform.macOsArm64
        | NativeOperatingSystem.Apple, NativeArchitecture.X64
        | (NativeOperatingSystem.FreeBSD | NativeOperatingSystem.OpenBSD | NativeOperatingSystem.NetBSD | NativeOperatingSystem.SunOS | NativeOperatingSystem.WithoutOverride),
          _ ->
            Error
                $"The guest's CoreLib is compiled for the native runtime %O{native}, and the emulated kernel provides no platform that runtime runs on: only Linux on x64 or Arm64, and Apple on Arm64"
