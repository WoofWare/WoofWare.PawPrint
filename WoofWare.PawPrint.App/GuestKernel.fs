namespace WoofWare.PawPrint

open System.Collections.Immutable
open Microsoft.Extensions.Logging

/// The kernel the App boots a guest on.
[<RequireQualifiedAccess>]
module internal GuestKernel =
    /// <summary>
    /// <c>KernelConfig.Default</c> with <paramref name="environment"/>, on the platform the native
    /// runtime of a run binding along <paramref name="dotnetRuntimeDirs"/> runs on
    /// (<c>NativeRuntimePlatform.platform</c>), or an error naming that runtime if it runs on no
    /// platform the emulated kernel provides. A CoreLib is compiled for one native runtime, and a
    /// native runtime for one OS and architecture, so no real process runs the guest's CoreLib on
    /// any other platform.
    /// </summary>
    /// <remarks>
    /// The rest of <c>KernelConfig</c> keeps its defaults rather than reading this machine: the
    /// guest's <c>Environment.ProcessorCount</c> is the deterministic default rather than this
    /// machine's core count, and its <c>DateTime.UtcNow</c> starts at the Unix epoch rather than at
    /// this machine's clock, so a run recorded here replays identically elsewhere, and at the same
    /// times.
    /// </remarks>
    let forRuntimeDirs
        (loggerFactory : ILoggerFactory)
        (environment : string list)
        (dotnetRuntimeDirs : ImmutableArray<string>)
        : Result<KernelConfig, string>
        =
        let native = NativeRuntimePlatform.ofRuntimeDirs loggerFactory dotnetRuntimeDirs

        NativeRuntimePlatform.platform native
        |> Result.map (fun platform ->
            loggerFactory
                .CreateLogger("GuestKernel")
                .LogInformation (
                    "Booting the guest's kernel on {Platform}, where its native runtime {NativeRuntime} runs",
                    platform,
                    native
                )

            { KernelConfig.Default with
                Environment = environment
                UnixPlatform = platform
            }
        )

    /// <summary>
    /// Whether a run's kernel is on the platform its admitted native runtime runs on
    /// (<c>NativeRuntimePlatform.platform</c>): <paramref name="state"/> is a run's state after
    /// <c>Program.beginStartup</c>, before any guest code runs. The App reads the CoreLib to choose
    /// the kernel, and startup reads it again to admit it, so a CoreLib replaced in between would
    /// otherwise run on the kernel chosen for the one it replaced.
    /// </summary>
    let agreesWithRuntime (state : IlMachineState) : Result<unit, string> =
        let native = state.TypeSystem._LoadedAssemblies.NativeRuntime
        let kernel = state.Kernel.UnixPlatform

        match NativeRuntimePlatform.platform native with
        | Ok platform when platform = kernel -> Ok ()
        | Ok platform ->
            Error
                $"The run admitted a CoreLib compiled for the native runtime %O{native}, which runs on %O{platform}, but its kernel is %O{kernel}: the guest's CoreLib changed after the App chose the kernel from it"
        | Error message ->
            Error
                $"%s{message}. The run's kernel is %O{kernel}: the guest's CoreLib changed after the App chose the kernel from it"
