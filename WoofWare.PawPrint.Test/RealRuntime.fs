namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.Diagnostics
open System.IO
open System.Reflection.Metadata
open System.Reflection.PortableExecutable
open System.Runtime.InteropServices
open System.Text
open System.Threading
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// What the real runtime's stderr reveals about *which* fatal error killed the guest.
///
/// Different from PawPrint's own <c>FatalErrorCode</c>, and deliberately a different type so the
/// two are not mistaken for the same fact. PawPrint knows which fatal error it raised because it
/// raised it; the oracle can only read what the process printed. CoreCLR reports a fatal error in
/// one of two places. A stack overflow goes to <c>EEPolicy::HandleFatalStackOverflow</c>, which
/// prints its own banner. Every other fatal error goes to <c>EEPolicy::HandleFatalError</c>, whose
/// <c>LogInfoForFatalError</c> picks the banner from the <c>COR_E_*</c> code with a single equality
/// test, <c>exitCode == COR_E_FAILFAST</c>; so of those, stderr separates <c>COR_E_FAILFAST</c>
/// from everything else and nothing finer. The wait status adds nothing: on Unix the process dies
/// of SIGABRT whichever it was.
[<RequireQualifiedAccess>]
type ObservedFatalError =
    /// Banner <c>Process terminated.</c>, so the code was <c>COR_E_FAILFAST</c>: the guest called
    /// <c>Environment.FailFast</c>.
    | FailFast
    /// Banner <c>Stack overflow.</c>: the guest overflowed a thread's stack, which nothing can
    /// catch, and the process died of it. Where the runtime could report it, the report is the
    /// overflowing thread's stack with its repeated frames folded, and the runtime aborted the
    /// process with <c>COR_E_STACKOVERFLOW</c>. A guest that throws a
    /// <c>StackOverflowException</c> itself is not this: that is an ordinary exception.
    | StackOverflow
    /// Banner <c>Fatal error.</c>, so the code was one of the others reported through
    /// <c>EEPolicy::HandleFatalError</c>, <c>COR_E_EXECUTIONENGINE</c> among them. Which is not
    /// recoverable from what the process printed; a test that needs to know reads the report, whose
    /// message is the runtime's own and does identify the situation even though it does not identify
    /// the code.
    | Other

/// How a program terminated when run on the real .NET runtime.
///
/// These cases mirror the terminal `WoofWare.PawPrint.RunOutcome` cases that a real process can
/// actually reach, so that the oracle is comparable against PawPrint.
type RealRuntimeResult =
    /// The program exited with this code: by returning from `Main`, by falling off the end of a
    /// `void` entry point, or by calling `Environment.Exit`. Never a death by signal, even one
    /// whose `128 + signo` a shell would report as the same number.
    ///
    /// Where an entry point returning an integer decided the code, it is that whole integer, so 256
    /// is not reported as 0. Where the program chose the code any other way, it is only the low 8
    /// bits, which are all a wait status keeps: by `Environment.Exit`, or by an
    /// `Environment.ExitCode` which a `void` entry point left standing or which was assigned after
    /// the entry point returned. An assignment that late which leaves the low 8 bits as they were
    /// is not noticed.
    | NormalExit of exitCode : int
    /// The runtime terminated the program because an exception escaped: the process died of
    /// SIGABRT after the runtime's report. The payload is that report, from stderr, which names the
    /// exception type and carries its stack trace.
    | UnhandledException of report : string
    /// A fatal error tore the program down: `Environment.FailFast`, a refusal the runtime itself
    /// raised, or a stack overflow. The process died of SIGABRT (or, for an overflow, of SIGSEGV)
    /// after the runtime's report. The payload is that report, from stderr, banner included.
    | Aborted of observed : ObservedFatalError * report : string
    /// A signal killed the program, and stderr carries none of the runtime's reports that would
    /// make it one of the cases above: the guest was killed, or raised the signal itself, or the
    /// runtime died without reporting why, as .NET 10 does when its C++ runtime terminates on an
    /// exception it cannot handle. What it wrote, if anything, is the run's stderr.
    | SignalTerminated of signal : Signal

/// The shared frameworks a guest's generated `runtimeconfig.json` names. Each is named at the
/// framework under test's version, with roll-forward disabled.
[<RequireQualifiedAccess>]
type OracleFrameworks =
    /// `Microsoft.NETCore.App` alone: a guest that references nothing past the base class library.
    | NetCoreApp
    /// `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App` (from
    /// `FrameworkUnderTest.aspNetCoreFrameworkDirectory`), as an app built with the Web SDK
    /// names them.
    | NetCoreAppAndAspNetCoreApp

/// One of the programs `RealRuntime.executeConcurrently` runs side by side.
type ConcurrentGuest =
    {
        /// The guest's image. The oracle names its file after the assembly, so no two guests of
        /// one run may share an assembly name.
        Image : byte[]
        /// The guest's arguments, after the path of its image.
        Args : string list
    }

/// How a program ended on the real runtime, with everything it wrote.
type CapturedRun =
    {
        Result : RealRuntimeResult
        /// Standard output, as lines, each ended by `Environment.NewLine`, a last unterminated line
        /// included.
        Stdout : string
        /// Standard error, as lines, each ended by `Environment.NewLine`, a last unterminated line
        /// included.
        Stderr : string
    }

[<RequireQualifiedAccess>]
module RealRuntime =

    /// The runtime writes this to stderr immediately before aborting on an escaped exception. It is
    /// a hardcoded literal (`SZ_UNHANDLED_EXCEPTION`, coreclr/vm/excep.cpp), not a localisable
    /// resource, so matching on it does not depend on the machine's locale.
    [<Literal>]
    let private UnhandledExceptionBanner = "Unhandled exception."

    /// As `UnhandledExceptionBanner`, for a fatal error whose code is `COR_E_FAILFAST` --
    /// `Environment.FailFast`, and nothing else. `PrintToStdErrA("Process terminated.\n")` in
    /// coreclr/vm/eepolicy.cpp:378.
    [<Literal>]
    let private FailFastBanner = "Process terminated."

    /// The banner for every *other* fatal error, chosen by the same `if` that chooses the one
    /// above (eepolicy.cpp:374-383) -- so a guest whose runtime refused to continue prints this
    /// one and dies of SIGABRT, exactly as `Environment.FailFast` does. Without this a
    /// runtime-raised abort would be classified as a bare `SignalTerminated SIGABRT`. It says only
    /// "not `COR_E_FAILFAST`": see `ObservedFatalError.Other`.
    [<Literal>]
    let private FatalErrorBanner = "Fatal error."

    /// The banner for a stack overflow, which CoreCLR reports through neither of the above: a
    /// hardcoded literal printed by `DisplayStackOverflowException` (coreclr/vm/eepolicy.cpp) from
    /// `EEPolicy::HandleFatalStackOverflow`, before the overflowing thread's stack and an abort to
    /// 134. The PAL's last-resort reports of an overflow it cannot hand to the VM print the same
    /// string (`StackOverflowMessage`, coreclr/pal/src/include/pal/palinternal.h) with no stack, and
    /// the process then dies by SIGABRT or SIGSEGV.
    [<Literal>]
    let private StackOverflowBanner = "Stack overflow."

    /// What hostpolicy's trace says before the integer the entry point returned, all 32 bits of it in
    /// hexadecimal, or 0 for a `void` entry point whatever `Environment.ExitCode` holds
    /// (`run_app_for_context`, native/corehost/hostpolicy/hostpolicy.cpp). It is written once the
    /// entry point has returned and before the runtime shuts down, so a program which ends in
    /// `Environment.Exit`, or of an unhandled exception, never writes it.
    [<Literal>]
    let private HostTraceExitCode = "Execute managed assembly exit code: 0x"

    /// The variables which have the host trace a run to a directory, which the oracle sets for every
    /// guest.
    let private hostTraceEnvironment (traceDirectory : string) : (string * string) list =
        [
            "DOTNET_HOST_TRACE", "1"
            // Informational messages, `HostTraceExitCode` among them.
            "DOTNET_HOST_TRACE_VERBOSITY", "3"
            "DOTNET_HOST_TRACEFILE", traceDirectory
        ]

    /// The code `HostTraceExitCode` reports in the host's trace, in `traceDirectory`, of the process
    /// `pid`, which has ended.
    let private entryPointExitCode (description : string) (traceDirectory : string) (pid : int) : int option =
        // The host names its file after its own process, so that of a .NET process the guest started,
        // which inherits the variables, is another.
        let tracePath =
            match Directory.GetFiles (traceDirectory, $"*.%d{pid}.log") with
            | [| path |] -> path
            | paths ->
                // Without this, a run which was not traced would pass off the wait status as the
                // whole code.
                failwith
                    $"The host wrote %d{paths.Length} traces of guest %s{description}, so its exit code cannot be read whole."

        let lines = File.ReadAllLines tracePath

        let isRecord (line : string) : bool =
            line.StartsWith (HostTraceExitCode, StringComparison.Ordinal)

        match lines |> Array.filter isRecord with
        | [||] -> None
        | [| record |] when isRecord (Array.last lines) ->
            Some (int (Convert.ToUInt32 (record.Substring HostTraceExitCode.Length, 16)))
        | _ ->
            // Before the guest runs, the host quotes its arguments, which may hold a line spelled like
            // the record; but it goes on to write other lines. After the record it writes only what
            // shutdown brings about, such as a `ProcessExit` handler resolving an assembly's
            // dependencies. So a record followed by anything may be either.
            failwith
                $"The host's trace of guest %s{description} has a line spelled \"%s{HostTraceExitCode}\" which is not its only one or not its last, so it does not say for certain what the guest's exit code is."

    /// The numbering of this host's signals, in which `waitpid` reports the one that killed a
    /// child.
    let private hostSignalNumbering : Lazy<SignalNumbering> =
        lazy
            match HostPlatform.flavour () with
            | Some flavour -> SimulatedUnixPlatform.signalNumbering (HostPlatform.platformOf flavour)
            | None ->
                failwith
                    $"RealRuntime: the test host runs on %s{RuntimeInformation.OSDescription}, whose signal numbering is neither Linux's nor Darwin's"

    /// The signal a child's wait status says killed it.
    let private signalOf (signo : int) : Signal =
        match Signal.ofRawSignoUnder hostSignalNumbering.Value signo with
        | ValueSome signal -> signal
        | ValueNone ->
            failwith
                $"RealRuntime: a guest died of signal %d{signo}, which the %O{hostSignalNumbering.Value} numbering does not name"

    /// A guest that neither exits nor blocks is a bug in the guest, but without a bound it hangs CI
    /// with no diagnostic at all. This only has to be larger than any legitimate guest; the
    /// slowest `sourcesPure` case is orders of magnitude under it, so no passing test's outcome
    /// depends on wall-clock time.
    let private guestTimeout : TimeSpan = TimeSpan.FromSeconds 120.0

    /// The shared framework guests run on: the framework under test, whose CoreLib is the one
    /// PawPrint runs the same guest on.
    let private frameworkDirectory : string =
        FrameworkUnderTest.sharedFrameworkDirectory ()

    let private frameworkVersion : string = Path.GetFileName frameworkDirectory

    /// The `dotnet` muxer. Deriving it from the framework directory rather than from `PATH` keeps
    /// the guest on the framework under test even when several SDKs are installed.
    let muxerPath : string =
        let exeName =
            if RuntimeInformation.IsOSPlatform OSPlatform.Windows then
                "dotnet.exe"
            else
                "dotnet"

        // <root>/shared/Microsoft.NETCore.App/<version>/System.Private.CoreLib.dll
        let derivedRoot =
            frameworkDirectory
            |> Path.GetDirectoryName
            |> Path.GetDirectoryName
            |> Path.GetDirectoryName

        let candidates =
            [
                yield Path.Combine (derivedRoot, exeName)
                match Environment.GetEnvironmentVariable "DOTNET_ROOT" with
                | null
                | "" -> ()
                | root -> yield Path.Combine (root, exeName)
            ]

        match candidates |> List.tryFind File.Exists with
        | Some found -> found
        | None ->
            let tried = String.Join (", ", candidates)

            failwith
                $"Could not locate the dotnet muxer needed to run guests out of process. Tried: %s{tried}. The framework under test is %s{frameworkDirectory}."

    /// A guest is a framework-dependent console app, so it needs a runtimeconfig naming the
    /// frameworks to run on, `frameworks`, and the AppContext properties to start with,
    /// `configProperties`. Generating a minimal one rather than copying the test host's keeps the
    /// guest off the test host's own config properties (the GC heap cap, the ASP.NET Core
    /// framework reference), which a real guest process would not have. Roll-forward is disabled
    /// because each version is by construction the framework under test's, the one PawPrint runs
    /// the guest on, so any roll-forward would silently be a mismatch rather than a convenience.
    ///
    /// Fails on properties that no runtimeconfig can deliver to the guest as given: a name the
    /// hosting layer populates for itself, which the host refuses before the guest starts (with
    /// an exit code that would read as the guest's), and a name or value that is not well-formed
    /// UTF-16, which has no UTF-8 encoding. Fails too on a property which a real host may deliver
    /// as something else, such as `STARTUP_HOOKS`, or which PawPrint refuses to seed
    /// (`AppContextProperties.appPathsRefusal`).
    let private runtimeConfigFor (frameworks : OracleFrameworks) (configProperties : AppContextProperties) : string =
        let strictUtf8 = UTF8Encoding (false, true)

        for KeyValue (key, value) in AppContextProperties.toMap configProperties do
            for text in [ key ; value ] do
                try
                    strictUtf8.GetByteCount text |> ignore<int>
                with :? EncoderFallbackException ->
                    failwith
                        $"RealRuntime: the AppContext property %A{key} has a name or value that is not well-formed UTF-16 (%A{text}), which a runtimeconfig, being UTF-8, cannot carry; the guest would see U+FFFD in its place."

        // Derived rather than hardcoded so this does not quietly start lying when the projects move
        // to a later target framework.
        let tfm =
            "net" + frameworkVersion.Substring (0, frameworkVersion.IndexOf '.') + ".0"

        let named =
            match frameworks with
            | OracleFrameworks.NetCoreApp -> [ "Microsoft.NETCore.App", frameworkVersion ]
            | OracleFrameworks.NetCoreAppAndAspNetCoreApp ->
                [
                    "Microsoft.NETCore.App", frameworkVersion
                    "Microsoft.AspNetCore.App", Path.GetFileName (FrameworkUnderTest.aspNetCoreFrameworkDirectory ())
                ]

        use buffer = new MemoryStream ()

        do
            use writer =
                new Text.Json.Utf8JsonWriter (buffer, Text.Json.JsonWriterOptions (Indented = true))

            writer.WriteStartObject ()
            writer.WriteStartObject "runtimeOptions"
            writer.WriteString ("tfm", tfm)
            writer.WriteString ("rollForward", "Disable")
            writer.WriteStartArray "frameworks"

            for frameworkName, version in named do
                writer.WriteStartObject ()
                writer.WriteString ("name", frameworkName)
                writer.WriteString ("version", version)
                writer.WriteEndObject ()

            writer.WriteEndArray ()

            let properties = AppContextProperties.toMap configProperties

            if not properties.IsEmpty then
                writer.WriteStartObject "configProperties"

                // As strings, which is what hostpolicy hands AppContext whatever JSON type the
                // file used, and what PawPrint seeds from the same properties.
                for KeyValue (key, value) in properties do
                    writer.WriteString (key, value)

                writer.WriteEndObject ()

            writer.WriteEndObject ()
            writer.WriteEndObject ()

        let contents = buffer.ToArray ()

        let sources : RuntimeConfigSources =
            {
                Main = Some contents
                Dev = None
                RollForwardVariable = None
            }

        match RuntimeConfig.parse sources with
        | Error error ->
            failwith $"RealRuntime: the oracle cannot run a guest with these AppContext properties: %s{error.Message}"
        | Ok delivered when delivered <> configProperties ->
            failwith
                $"RealRuntime: logic error: asked for the AppContext properties %O{configProperties}, but wrote a runtimeconfig which delivers %O{delivered}"
        | Ok _ -> Encoding.UTF8.GetString contents

    /// `runtimeConfigFor` a guest of the base class library alone, with no properties.
    let private runtimeConfig : string =
        runtimeConfigFor OracleFrameworks.NetCoreApp AppContextProperties.empty

    /// A seed name as the host path component `System.IO` needs. `validateSeedForOracle`
    /// refuses a name that is not valid UTF-8, since it has no `string` to hand the
    /// host; this refuses it too rather than naming a different file. `parent` names
    /// the directory holding the entry, for the message.
    let private hostName (parent : string) (name : DirectoryEntryName) : string =
        match DirectoryEntryName.tryToString name with
        | Some text -> text
        | None ->
            failwith
                $"The filesystem seed declares the entry %s{parent}/%s{DirectoryEntryName.toEscaped name}, whose name is not valid UTF-8, so this oracle cannot create it on the host through System.IO. Declare the case with a UTF-8 name, or test it against PawPrint alone."

    /// A seed symlink target as the string `System.IO` needs, refusing one that
    /// is not valid UTF-8 for the reason `hostName` gives. `link` names the
    /// symlink, for the message.
    let private hostTarget (link : string) (target : SymlinkTarget) : string =
        match SymlinkTarget.tryToString target with
        | Some text -> text
        | None ->
            failwith
                $"The filesystem seed declares the symlink %s{link} with the target \"%s{SymlinkTarget.toEscaped target}\", which is not valid UTF-8, so this oracle cannot create it on the host through System.IO. Declare the case with a UTF-8 target, or test it against PawPrint alone."

    /// The host locates `<name>.runtimeconfig.json` from the assembly's *file* name, so the two
    /// have to agree; use the image's own assembly name so the guest also sees the name it was
    /// compiled with.
    let private assemblyNameOf (assemblyBytes : byte array) : string =
        use stream = new MemoryStream (assemblyBytes)
        use peReader = new PEReader (stream)
        let metadata = peReader.GetMetadataReader ()
        metadata.GetString (metadata.GetAssemblyDefinition().Name)

    /// The environment variables through which .NET's hosting layer (hostfxr and hostpolicy) lets
    /// the environment change which runtime or files a framework-dependent guest runs on, what the
    /// host prints, or where it writes files of its own: those whose names are here, or begin with one of `hostingVariablePrefixes`.
    let private hostingVariables : Set<string> =
        [
            "DOTNET_ROLL_FORWARD"
            "DOTNET_ROLL_FORWARD_TO_PRERELEASE"
            "DOTNET_ROLL_FORWARD_ON_NO_CANDIDATE_FX"
            "DOTNET_DISABLE_RUNTIME_VERSIONS"
            "DOTNET_ADDITIONAL_DEPS"
            "DOTNET_SHARED_STORE"
            "DOTNET_STARTUP_HOOKS"
            "DOTNET_RUNTIME_ID"
            "CORE_SERVICING"
            "CORE_BREADCRUMBS"
        ]
        |> Set.ofList

    /// The host's tracing settings, which it reads under either prefix, and by which the oracle has
    /// it trace each guest (`hostTraceEnvironment`).
    let private hostingVariablePrefixes : string list = [ "DOTNET_HOST_" ; "COREHOST_" ]

    /// Does .NET's hosting layer read the environment variable `name` before a guest starts, so that
    /// it can change which files the guest runs on, what is printed, or what is written to disk?
    let isHostingVariable (name : string) : bool =
        Set.contains name hostingVariables
        || hostingVariablePrefixes
           |> List.exists (fun prefix -> name.StartsWith (prefix, StringComparison.Ordinal))

    /// Why the oracle does not give a guest the variable `name` with the value `value`, if it does
    /// not: real .NET gives it a meaning that PawPrint does not, or that `runCapturing` cannot
    /// read the guest's output under.
    let private refusedVariable (name : string) (value : string) : string option =
        if isHostingVariable name then
            Some
                ".NET's hosting layer reads it before the guest starts, and it can change which files the guest runs on, what is printed, or what is written to disk"
        else

        match name with
        // Empty is as unset, for which the runtime uses `guestTempDirectory`.
        | "TMPDIR" when value <> "" ->
            Some "the runtime would create its diagnostics files in that directory, where the guest might see them"
        // The variables `EncodingHelper.GetCharset` in System.Console reads, and what it takes for
        // the charset. A charset .NET does not know leaves the console on UTF-8, so refusing
        // every other name refuses some that would do no harm.
        | "LC_ALL"
        | "LC_MESSAGES"
        | "LANG" ->
            match value.IndexOf '.' with
            | -1 -> None
            | dot ->
                match value.Substring(dot + 1).Split('@').[0].ToLowerInvariant () with
                | ""
                | "utf-8"
                | "utf8" -> None
                | charset ->
                    Some $"the guest's console would encode its output as %s{charset}, and the oracle reads it as UTF-8"
        | _ -> None

    /// The directory in which a guest's runtime creates its diagnostics files (`clr-debug-pipe-*`
    /// and `dotnet-diagnostic-*`), since no guest is given a `TMPDIR`.
    let private guestTempDirectory : string = "/tmp"

    /// The whole environment of a guest launched with `entries`, by name: the variables they set,
    /// and each of `EmulatedKernel.defaultEnvironment` whose name they do not. It is what PawPrint's
    /// kernel holds for the same entries, and nothing in it comes from the test host. Neither the
    /// muxer nor the runtime needs a variable to start, so nothing is added for them; `runCapturing`
    /// adds only `hostTraceEnvironment`.
    ///
    /// The child gets each variable once, so this fails on an entry with no `=`, an entry
    /// beginning with `=`, and a second entry naming a variable, all of which PawPrint's kernel can
    /// hold. It also fails on an entry no process could hold intact (see
    /// `EnvironmentPal.tryEncodeEntry`), which PawPrint's kernel refuses and the child would receive
    /// altered; and on one `refusedVariable` names, under which the oracle would answer for a
    /// different launch.
    ///
    /// A variable that configures the runtime itself, such as `DOTNET_gcServer`, is passed on: what
    /// it does to the comparison is the caller's to know.
    let private oracleEnvironment (entries : string list) : Map<string, string> =
        let supplied =
            (Map.empty, entries)
            ||> List.fold (fun acc entry ->
                match EnvironmentPal.tryEncodeEntry entry with
                | Ok _ -> ()
                | Error problem ->
                    failwith
                        $"RealRuntime: the oracle cannot give a guest %s{problem}, since it would reach the guest altered"

                match entry.IndexOf '=' with
                | index when index > 0 ->
                    let name = entry.Substring (0, index)

                    if Map.containsKey name acc then
                        failwith
                            $"RealRuntime: the environment names %s{name} twice, which the oracle cannot give a process"

                    let value = entry.Substring (index + 1)

                    match refusedVariable name value with
                    | None -> ()
                    | Some reason ->
                        failwith
                            $"RealRuntime: the oracle does not give a guest the environment entry %A{entry}: %s{reason}"

                    Map.add name value acc
                | _ ->
                    failwith
                        $"RealRuntime: the environment entry %A{entry} has no name before an '=', which the oracle cannot give a process"
            )

        (supplied, EmulatedKernel.defaultEnvironment)
        ||> List.fold (fun acc entry ->
            let index = entry.IndexOf '='
            let name = entry.Substring (0, index)

            if Map.containsKey name acc then
                acc
            else
                Map.add name (entry.Substring (index + 1)) acc
        )

    /// Run the `dotnet` muxer with `arguments`, started with the signals `inheritedIgnores` (raw
    /// numbers on the host) ignored, to completion, and classify how it terminated.
    ///
    /// We do it in a separate process so that e.g. calling `Environment.Exit` does not terminate the host.
    ///
    /// `environment` is the child's whole environment but for the variables of
    /// `hostTraceEnvironment`, which this adds: it inherits nothing from the test host's.
    ///
    /// `standardStreams` is PawPrint's `KernelConfig.StandardStreams`: its
    /// `Input` is written into the child's standard input, a pipe, and the pipe
    /// then closed; an output stream it calls `Gone` has no reader from before
    /// the child starts, and anything else is read. Guests written for a gone
    /// stream write more than a pipe holds, so that they meet EPIPE however the
    /// child's writes and the reader's close are ordered. A child whose
    /// standard error is gone cannot show the runtime's reports, so a fatal
    /// error there is classified as the signal it died of.
    ///
    /// Echoes nothing: see `runToCompletion` for the echoing variant.
    let private runCapturing
        (timeout : TimeSpan)
        (inheritedIgnores : int list)
        (arguments : string list)
        (workingDirectory : string)
        (environment : Map<string, string>)
        (standardStreams : StandardStreamsConfig)
        (description : string)
        : CapturedRun
        =
        // Outside the guest's working directory, which the guest may look at.
        let traceDirectory =
            Directory.CreateTempSubdirectory("pawprint-host-trace-").FullName

        use _ =
            { new IDisposable with
                member _.Dispose () : unit =
                    try
                        Directory.Delete (traceDirectory, true)
                    with
                    | :? IOException
                    | :? UnauthorizedAccessException -> ()
            }

        let environment =
            (environment, hostTraceEnvironment traceDirectory)
            ||> List.fold (fun acc (name, value) -> Map.add name value acc)

        // A disposition of SIG_IGN survives execve(2), so a shell that
        // ignores the signals and then execs the muxer starts the guest
        // with them ignored, as `nohup` starts its command. The shell exports
        // variables of its own, such as `PWD`, so `env -i` gives the guest its
        // environment afresh.
        let exePath, arguments =
            match inheritedIgnores with
            | [] -> muxerPath, arguments
            | signos ->
                // `env` would take such a path for another variable, and run the guest's image.
                if muxerPath.Contains '=' then
                    failwith
                        $"RealRuntime: the oracle cannot start a guest with signals ignored through the muxer %s{muxerPath}, whose path has an '=' in it. Install .NET at a path without one."

                let trap = signos |> List.map string<int> |> String.concat " "

                "/bin/sh",
                [
                    yield "-c"
                    yield $"trap '' %s{trap}; exec \"$0\" \"$@\""
                    yield "/usr/bin/env"
                    yield "-i"

                    for KeyValue (name, value) in environment do
                        yield $"%s{name}=%s{value}"

                    yield muxerPath
                    yield! arguments
                ]

        // A published app runs from its own directory; match that rather than leaking the test
        // host's working directory, which varies by how the suite was invoked.
        let child =
            HostChild.spawn exePath arguments workingDirectory (Map.toList environment) standardStreams

        // Dedicated threads, since each spends its life blocked on the child.
        let onOwnThread (work : unit -> 'a) : Tasks.Task<'a> =
            Tasks.Task.Factory.StartNew (work, Tasks.TaskCreationOptions.LongRunning)

        let stdout = StringBuilder ()
        let stderr = StringBuilder ()
        // Reading while the child runs is not optional: a guest that writes more than a pipe
        // buffer would block forever if we waited for exit before draining. On the timeout path
        // below we snapshot the buffers while the readers may still be appending, so guard both
        // rather than reason about when each reader has finished.
        let sync = obj ()

        let snapshot (buffer : StringBuilder) : string =
            lock sync (fun () -> buffer.ToString ())

        // Set when this run fails while a process may still hold a pipe's write end: a reader then
        // keeps nothing more it reads, and stops at its next line, rather than holding whatever
        // that process goes on writing. Until that line, or the end of the pipe, the reader's
        // thread stays blocked; the run has failed by then, and nothing waits for it.
        let abandon = new CancellationTokenSource ()

        // As `Process` reads a redirected stream: as UTF-8, a leading U+FEFF included. In bounded
        // chunks, so that nothing is held past `abandon` but the chunk being read.
        let readAll (stream : Stream option) (buffer : StringBuilder) : Tasks.Task =
            match stream with
            | None -> Tasks.Task.CompletedTask
            | Some stream ->
                onOwnThread (fun () ->
                    use reader = new StreamReader (stream, UTF8Encoding (false), false)
                    let chunk = Array.zeroCreate<char> 4096
                    let mutable read = reader.Read (chunk, 0, chunk.Length)

                    while read > 0 && not abandon.IsCancellationRequested do
                        let count = read
                        lock sync (fun () -> buffer.Append (chunk, 0, count) |> ignore)
                        read <- reader.Read (chunk, 0, chunk.Length)
                )
                :> Tasks.Task

        // Split at `\n`, `\r` or `\r\n`, as `Process` splits what it reads into lines, and each line
        // ended by `Environment.NewLine`.
        let asLines (text : string) : string =
            let lines = StringBuilder ()
            use reader = new StringReader (text)
            let mutable line = reader.ReadLine ()

            while not (isNull line) do
                lines.AppendLine line |> ignore
                line <- reader.ReadLine ()

            lines.ToString ()

        let readers = [| readAll child.Output stdout ; readAll child.Error stderr |]

        let standardInput = standardStreams.Input

        // The bytes go in as one write and then the pipe closes, so a guest that reads past them
        // sees a prompt EOF rather than a hang. The write is on another thread because it blocks
        // while the pipe is full: a guest that never reads, or stops before the end, would
        // otherwise hold this thread until the timeout. When such a guest exits, its end of the
        // pipe closes and the write fails with EPIPE (an IOException; .NET ignores SIGPIPE),
        // which is the guest's doing and no fault of the oracle's.
        let standardInputWriter : Tasks.Task =
            match child.Input with
            | None -> Tasks.Task.CompletedTask
            | Some stream ->
                onOwnThread (fun () ->
                    try
                        try
                            stream.Write (standardInput.AsSpan ())
                            stream.Flush ()
                        with :? IOException ->
                            ()
                    finally
                        try
                            stream.Dispose ()
                        with :? IOException ->
                            ()
                )
                :> Tasks.Task

        let status =
            match HostChild.waitFor timeout child.Pid with
            | Some status -> status
            | None ->
                // Give the readers a bounded moment to drain what the guest managed to emit; that
                // output is the only clue to why it hung.
                Tasks.Task.WaitAll (readers, 5_000) |> ignore
                abandon.Cancel ()

                failwith
                    $"Guest %s{description} did not terminate within %g{timeout.TotalSeconds}s under the real runtime, and was killed.\nPartial stdout:\n%s{snapshot stdout}\nPartial stderr:\n%s{snapshot stderr}"

        // The child has exited, so the pipes reach end of file once every descendant that inherited
        // them has closed them too. The bound turns a descendant that outlives the guest into a
        // failure rather than a hang.
        if not (Tasks.Task.WaitAll (readers, TimeSpan.FromSeconds 30.0)) then
            abandon.Cancel ()

            failwith
                $"Guest %s{description} exited under the real runtime, but its standard output or error was still open 30s later, held by a process it started.\nPartial stdout:\n%s{snapshot stdout}\nPartial stderr:\n%s{snapshot stderr}"

        // The guest has exited, so its end of the pipe is closed and the write cannot still be
        // blocked on it; this bound only turns a defect here into a failure rather than a hang.
        if not (standardInputWriter.Wait (TimeSpan.FromSeconds 30.0)) then
            failwith
                $"Guest %s{description} exited under the real runtime, but writing its standard input had not finished 30s later."

        let outputText = asLines (snapshot stdout)
        let errorText = asLines (snapshot stderr)

        // A process that exited did so by `exit`, whatever its status and whatever it wrote: the
        // runtime ends an escaped exception and every fatal error with SIGABRT (on Linux and macOS,
        // .NET 10 and 11 alike), never with `exit (134)`. So only a death by signal is read for a
        // banner, and then only the signal the runtime dies of after that banner. A guest that
        // writes a banner and then raises that signal itself would be misclassified, but it's either
        // impossible or extremely hard to repair that.
        //
        // `Process terminated.` and `Fatal error.` are the two sides of the single equality test
        // CoreCLR's `LogInfoForFatalError` makes on the `COR_E_*` code, so that is exactly what they
        // distinguish and `ObservedFatalError` says no more than that.
        //
        // The order matters where a report can carry text the guest chose after its banner: an
        // unhandled exception's message, or `Environment.FailFast`'s. Such text may spell a later
        // banner, so the banners whose reports can carry it are tested first. The stack overflow
        // report is last because it carries only frames: C# cannot name one with a space, so only
        // a method named in hand-written IL could spell a banner there.
        let result =
            match status with
            | ChildWaitStatus.Exited status ->
                match entryPointExitCode description traceDirectory child.Pid with
                | Some exitCode when (exitCode &&& 0xFF) = status -> RealRuntimeResult.NormalExit exitCode
                // The entry point did not decide the status: it is `void`, or another code was latched
                // after it returned, or it never returned.
                | Some _
                | None -> RealRuntimeResult.NormalExit status
            | ChildWaitStatus.Signaled signo ->
                let signal = signalOf signo
                let aborted = signal = Signal.SIGABRT

                if aborted && errorText.Contains UnhandledExceptionBanner then
                    RealRuntimeResult.UnhandledException (errorText.Trim ())
                elif aborted && errorText.Contains FailFastBanner then
                    RealRuntimeResult.Aborted (ObservedFatalError.FailFast, errorText.Trim ())
                elif aborted && errorText.Contains FatalErrorBanner then
                    RealRuntimeResult.Aborted (ObservedFatalError.Other, errorText.Trim ())
                elif (aborted || signal = Signal.SIGSEGV) && errorText.Contains StackOverflowBanner then
                    RealRuntimeResult.Aborted (ObservedFatalError.StackOverflow, errorText.Trim ())
                else
                    RealRuntimeResult.SignalTerminated signal

        {
            Result = result
            Stdout = outputText
            Stderr = errorText
        }

    /// Write what `run` wrote to the output of the test running on this thread, which NUnit
    /// attaches to that test's result.
    let private echo (run : CapturedRun) : unit =
        if run.Stdout.Length > 0 then
            Console.Out.Write run.Stdout

        // The guest's standard error goes to the test's standard output too: the NUnit adapter
        // prints the test's standard error to the console as the run goes, so a passing test whose
        // guest writes there, as some do on purpose, would fill the run's output.
        //
        // Only when it is not already the payload of `run.Result`, which a caller prints if a case
        // that should not have crashed did.
        match run.Result with
        | RealRuntimeResult.NormalExit _
        | RealRuntimeResult.SignalTerminated _ ->
            if run.Stderr.Length > 0 then
                // Start the header on a line of its own when standard output did not end one.
                if run.Stdout.Length > 0 && not (run.Stdout.EndsWith '\n') then
                    Console.Out.WriteLine ()

                Console.Out.WriteLine "--- the guest's standard error under the real runtime ---"
                Console.Out.Write run.Stderr
        | RealRuntimeResult.UnhandledException _
        | RealRuntimeResult.Aborted _ -> ()

    /// `runCapturing`, echoing what the guest wrote on the calling thread.
    let private runToCompletion
        (timeout : TimeSpan)
        (inheritedIgnores : int list)
        (arguments : string list)
        (workingDirectory : string)
        (environment : Map<string, string>)
        (standardStreams : StandardStreamsConfig)
        (description : string)
        : RealRuntimeResult
        =
        let run =
            runCapturing timeout inheritedIgnores arguments workingDirectory environment standardStreams description

        echo run
        run.Result

    /// Reject a seed the real filesystem cannot faithfully stand in for.
    ///
    /// Every rule here blocks a case where the two sides would silently answer
    /// questions about *different* filesystems while the comparison still
    /// looked like evidence.
    ///
    /// Deliberately narrow: deciding whether a multi-component symlink target
    /// escapes the scratch directory means reimplementing host path
    /// resolution, including the *unclamped* `..` that PawPrint deliberately
    /// does not model. So the oracle accepts only targets it can check by
    /// inspection — a single component, naming something in the same directory
    /// or nothing at all — and refuses the rest with an explanation. Every
    /// seed the differential tests use is of that shape.
    ///
    /// `reserved` are the names the oracle must itself write at the top level
    /// (the guest image and its runtimeconfig).
    let validateSeedForOracle (reserved : string list) (seed : Map<DirectoryEntryName, SeedEntry>) : unit =
        // A stock macOS filesystem folds case *and* Unicode normalisation, so
        // two names PawPrint keeps apart can become one file there. Reproducing
        // that folding faithfully is beyond what this can do: APFS applies full
        // Unicode case folding, under which "ss" aliases the sharp s, and
        // `ToLowerInvariant` does not. So seed names are restricted to an
        // alphabet whose folding is unambiguous, and anything else is refused
        // rather than approximated — every seed the differential tests use is
        // ASCII, and PawPrint's own unit tests, which need no host directory,
        // are unaffected.
        let unambiguous (c : char) : bool =
            (c >= 'a' && c <= 'z')
            || (c >= 'A' && c <= 'Z')
            || (c >= '0' && c <= '9')
            || c = '.'
            || c = '-'
            || c = '_'

        // On that alphabet, case is the only folding left, and ASCII case
        // folding really is `ToLowerInvariant`. Applied whatever *this*
        // machine's filesystem does, so a seed cannot pass on a case-sensitive
        // dev box and compare the wrong thing in CI.
        let fold (name : string) : string = name.ToLowerInvariant ()

        /// Every string `fold` is applied to must be in that alphabet, or the
        /// folding is an approximation of the host's rather than a match for
        /// it. That includes the names the *oracle* contributes: they are
        /// derived from the guest assembly's name, which is ASCII today, but
        /// nothing else here would notice if that changed.
        let requireFoldable (what : string) (candidate : string) : unit =
            match candidate |> Seq.tryFind (unambiguous >> not) with
            | Some c ->
                failwith
                    $"%s{what} \"%s{candidate}\" contains '%c{c}'. The oracle accepts only names whose case folding is unambiguous (ASCII letters, digits, '.', '-' and '_'), because a stock macOS filesystem folds case and Unicode normalisation in ways this cannot reproduce — it aliases \"ss\" with the sharp s, for instance — so two names it folds together would silently become one file on the host while PawPrint kept both."
            | None -> ()

        // An unseeded run materialises nothing, so there is nothing for a
        // reserved name to collide with and nothing for the host to fold it
        // against; checking it anyway would refuse a perfectly good guest
        // whose assembly happened to be named "Paw Print".
        if not (Map.isEmpty seed) then
            for name in reserved do
                requireFoldable "The oracle's own reserved file" name

        /// The set-user-ID, set-group-ID and sticky bits are refused for a seed
        /// the oracle will materialise, because the host does not reliably
        /// reproduce what the seed asked for. Linux's `chmod` silently drops
        /// `S_ISGID` when the caller is not a member of the file's group, and
        /// several filesystems refuse `S_ISUID` outright — so PawPrint would
        /// report the seeded bit while the host reported nothing, and the
        /// differential test would be asserting a difference in the *harness*
        /// rather than in the runtime.
        ///
        /// Only for oracle-visible seeds: a `sourcesImpure` case, which nothing
        /// materialises, may set them freely.
        let requireOraclePermissions (what : string) (isDirectory : bool) (permissions : PermissionBits) : unit =
            // Windows has no Unix modes at all, and `File.SetUnixFileMode`
            // throws there — so the host tree simply cannot be made to match a
            // seed that asks for one. Refusing loudly beats materialising the
            // shape and silently comparing PawPrint's stored bits against
            // whatever Windows synthesises. The *default* modes are permitted,
            // since a case that never mentions a mode is not asking about one.
            if RuntimeInformation.IsOSPlatform OSPlatform.Windows then
                let expected =
                    if isDirectory then
                        SeedEntry.defaultPermsForDirectory
                    else
                        SeedEntry.defaultPermsForRegularFile

                if permissions <> expected then
                    failwith
                        $"The filesystem seed gives %s{what} the mode %o{PermissionBits.toInt permissions}, and this oracle is running on Windows, which has no Unix permission bits to give a real file. Run mode-bearing differential cases on Unix."

            let special = PermissionBits.toInt permissions &&& 0o7000

            if special <> 0 then
                failwith
                    $"The filesystem seed gives %s{what} the mode %o{PermissionBits.toInt permissions}, whose set-user-ID/set-group-ID/sticky bits (%o{special}) this oracle refuses. A host `chmod` may silently drop them — Linux drops S_ISGID for a caller outside the file's group — so the two runtimes would disagree about the harness rather than about themselves. Move the case to sourcesImpure, which materialises nothing."

        let rec go (prefix : string) (depth : int) (entries : Map<DirectoryEntryName, SeedEntry>) : unit =
            let names =
                entries |> Map.toList |> List.map (fun (name, _) -> hostName prefix name)

            for name in names do
                requireFoldable $"The filesystem seed's entry %s{prefix}/%s{name}" name

            names
            |> List.groupBy fold
            |> List.iter (fun (_, group) ->
                if List.length group > 1 then
                    let clashing = String.Join (" and ", group)

                    failwith
                        $"The filesystem seed declares %s{clashing} in %s{prefix}/, which differ only by case or Unicode normalisation. PawPrint's filesystem distinguishes them by their exact bytes; a stock macOS one folds both, so the oracle cannot stand in for one of them."
            )

            // What the host will resolve in this directory: the seed's own
            // names, plus — at the top level — the two files the oracle has to
            // put there to run the guest at all.
            let hostNames = if depth = 0 then names @ reserved else names

            let foldsOntoHost (candidate : string) : string option =
                hostNames |> List.tryFind (fun existing -> fold existing = fold candidate)

            for KeyValue (name, entry) in entries do
                let name = hostName prefix name

                if depth = 0 then
                    match reserved |> List.tryFind (fun r -> fold r = fold name) with
                    | Some clash ->
                        failwith
                            $"The filesystem seed declares \"%s{name}\" at its root, which is also what this oracle must write there to run the guest at all (\"%s{clash}\"). Rename the seeded entry: silently overwriting the guest image would turn the test into a much more confusing failure."
                    | None -> ()

                    // These land beside the guest, where the host reads them to decide which
                    // assemblies the guest can bind and which CoreCLR runs it, and where CoreCLR looks
                    // for native libraries. PawPrint's guest is an image with no directory.
                    let readByHost =
                        [
                            ".dll"
                            ".exe"
                            ".so"
                            ".dylib"
                            ".deps.json"
                            ".runtimeconfig.dev.json"
                        ]
                        |> List.exists (fun suffix -> name.EndsWith (suffix, StringComparison.OrdinalIgnoreCase))

                    if readByHost then
                        failwith
                            $"The filesystem seed declares \"%s{name}\" at its root, which this oracle would write beside the guest, where .NET may take it for part of the guest, and bind or load by it. PawPrint would not. Put it in a subdirectory."

                // The oracle writes every entry as whoever is running the tests,
                // and cannot give one to anyone else without privileges it does
                // not have, so a seeded owner would be compared against the
                // host's answer for a file with a different owner.
                match entry with
                | SeedEntry.File (_, _, Some owner)
                | SeedEntry.Directory (_, _, Some owner)
                | SeedEntry.Symlink (_, Some owner) ->
                    failwith
                        $"The filesystem seed gives %s{prefix}/%s{name} the owner %O{owner}, and this oracle can only create entries owned by the user running it. Leave the owner as None, or move the case to sourcesImpure, which materialises nothing."
                | SeedEntry.File _
                | SeedEntry.Directory _
                | SeedEntry.Symlink _
                // Refused below, whatever its owner.
                | SeedEntry.CharacterDevice _ -> ()

                match entry with
                | SeedEntry.CharacterDevice (number, _, _) ->
                    failwith
                        $"The filesystem seed declares %s{prefix}/%s{name} as the character device %O{number}. Only the device filesystem's contents may hold a device node (no machine boots with a seed that does), and this oracle could not make one without privileges it does not have."
                | SeedEntry.File (_, permissions, _) ->
                    requireOraclePermissions $"%s{prefix}/%s{name}" false permissions
                | SeedEntry.Directory (children, permissions, _) ->
                    requireOraclePermissions $"%s{prefix}/%s{name}" true permissions
                    go (prefix + "/" + name) (depth + 1) children
                | SeedEntry.Symlink (target, _) ->
                    // First, so that a target of several components is refused
                    // for the reason no rewrite of it could fix.
                    hostTarget $"%s{prefix}/%s{name}" target |> ignore<string>
                    let raw = SymlinkTarget.toEscaped target

                    let refuse (why : string) : unit =
                        failwith
                            $"The filesystem seed declares the symlink %s{prefix}/%s{name} with the target \"%s{raw}\", which %s{why}. The oracle only accepts a target naming a single entry in the link's own directory, because that is the only shape it can check by inspection rather than by reimplementing the host's path resolution."

                    let asPath = SymlinkTarget.toUnixPath target

                    if UnixPath.isRooted asPath then
                        // PawPrint would resolve this against its own root; the
                        // host against the real one.
                        refuse "is absolute"

                    match UnixPath.components asPath with
                    | [ PathComponent.Name only ] ->
                        // Fine if it names a sibling exactly, and fine if it
                        // names nothing at all (a dangling link resolves the
                        // same way on both sides). Not fine in between: if the
                        // host would fold it onto a sibling — or onto the guest
                        // image — that PawPrint does not match exactly, one
                        // side has a target and the other does not.
                        let only = hostName prefix only

                        // `foldsOntoHost` below folds this, so it is subject to
                        // the same alphabet: a target of "ss" beside a sibling
                        // named with the sharp s aliases on APFS and not here.
                        requireFoldable $"The symlink %s{prefix}/%s{name}'s target" only

                        // An exact match on one of the *seed's* names is the
                        // good case. Anything else the host would nonetheless
                        // resolve is not: the reserved files exist only on the
                        // host, and a folded match resolves there while
                        // PawPrint's exact-bytes lookup misses.
                        if not (List.contains only names) then
                            match foldsOntoHost only with
                            | Some existing ->
                                refuse
                                    $"names nothing in that directory that PawPrint would find, but a case-insensitive host would resolve it to \"%s{existing}\""
                            | None -> ()
                    // Everything else, including "." and "..": a rooted target
                    // was refused above, and an empty one is unrepresentable,
                    // so no case here is unreachable.
                    | _ -> refuse "is not a single path component"

        go "" 0 seed

    /// Give every directory under `root` (and `root` itself) owner rwx, so that
    /// the tree can be enumerated and deleted.
    ///
    /// Symlinks are not followed — `Directory.GetDirectories`
    /// reports them, but chmod through one would change the mode of whatever
    /// it points at, which may be outside the scratch tree entirely.
    ///
    /// A whole-body no-op on Windows, which has no Unix modes to restore and
    /// where `File.SetUnixFileMode` throws `PlatformNotSupportedException`.
    /// `deleteScratchTree` runs in the `finally` of *every* oracle run, seeded
    /// or not, and the caller catches only
    /// `IOException`/`UnauthorizedAccessException` — so an unguarded call here
    /// would turn every successful differential test on Windows into a cleanup
    /// failure.
    ///
    /// Not private: the seed for `FileModeSeeded.cs` really does contain a
    /// directory its owner cannot write, so this runs on every differential run
    /// and its failure mode — a silently leaked scratch tree, since `Delete`'s
    /// exception is swallowed — is invisible. `TestRealRuntimeCleanup` fires it
    /// directly.
    let rec makeTreeDeletable (root : string) : unit =
        if not (RuntimeInformation.IsOSPlatform OSPlatform.Windows) then
            // Top-down: a directory must be made searchable before its own children can be listed.
            File.SetUnixFileMode (root, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)

            for child in Directory.GetDirectories root do
                if not (File.GetAttributes(child).HasFlag FileAttributes.ReparsePoint) then
                    makeTreeDeletable child

    /// Remove a scratch tree, including one a seed left with directories their
    /// owner cannot write.
    let deleteScratchTree (root : string) : unit =
        // The chmod lives *inside* this function rather than beside its call site
        // deliberately: the caller swallows the failure (a leaked temp directory
        // must not fail a test), so a call site that forgot to restore the modes
        // first would be silent. Here, `TestRealRuntimeCleanup` covers both halves
        // as one unit.
        makeTreeDeletable root
        Directory.Delete (root, true)

    /// Whether a real directory on *this* host can stand in for `seed` at all.
    ///
    /// False only on Windows, and only for a seed naming a mode that
    /// `SeedEntry.file`/`SeedEntry.directory` would not have produced: Windows
    /// has no Unix permission bits to give a real file, so the host tree cannot
    /// be made to match.
    ///
    /// Distinct from `validateSeedForOracle`, which *refuses* such a seed
    /// loudly, and deliberately so: a seed that reaches the oracle with modes
    /// it cannot honour is a bug worth a failure, but a *test case* that simply
    /// cannot run here wants to be skipped. One predicate, so the two answers
    /// cannot drift apart.
    ///
    /// True for a seed whose names or targets are not valid UTF-8: no host can
    /// take one through System.IO, so skipping would retire the case everywhere
    /// without a word. `validateSeedForOracle` refuses it instead.
    let rec canMaterialise (seed : Map<DirectoryEntryName, SeedEntry>) : bool =
        if not (RuntimeInformation.IsOSPlatform OSPlatform.Windows) then
            true
        else

        seed
        |> Map.forall (fun _ entry ->
            match entry with
            | SeedEntry.Symlink (_, _) -> true
            // No host can stand one in, so skipping would retire the case
            // everywhere; `validateSeedForOracle` refuses it instead.
            | SeedEntry.CharacterDevice _ -> true
            | SeedEntry.File (_, permissions, _) -> permissions = SeedEntry.defaultPermsForRegularFile
            | SeedEntry.Directory (children, permissions, _) ->
                permissions = SeedEntry.defaultPermsForDirectory && canMaterialise children
        )

    /// The seed's permission bits, as the mode `chmod(2)` takes. `PermissionBits`
    /// is exactly `st_mode & 0o7777`, which is exactly `UnixFileMode`'s domain,
    /// so this is a re-encoding rather than a translation.
    let private toUnixFileMode (permissions : PermissionBits) : UnixFileMode =
        enum<UnixFileMode> (PermissionBits.toInt permissions)

    /// Apply a seeded mode to a real path, and check it took.
    ///
    /// No test here can fire the failure path: every filesystem the suite runs
    /// on stores Unix modes, and there is no way to fake one that does not.
    ///
    /// The read-back guards against the *filesystem* underneath `TMPDIR`, not
    /// `chmod(2)`: a mount whose modes are synthesised from mount options
    /// rather than stored — vfat, some CIFS configurations — accepts the call
    /// and reports something else afterwards. The oracle would then be
    /// comparing PawPrint's stored bits against the mount's invented ones and
    /// calling the difference a runtime bug.
    let private applyMode (path : string) (permissions : PermissionBits) : unit =
        let desired = toUnixFileMode permissions
        File.SetUnixFileMode (path, desired)
        let actual = File.GetUnixFileMode path

        if actual <> desired then
            failwith
                $"The oracle set the mode of \"%s{path}\" to %o{PermissionBits.toInt permissions}, and the filesystem reported %o{int actual} back. Some mounts synthesise modes from mount options rather than storing them (vfat, some CIFS); the differential comparison would be about that mount rather than about the two runtimes. Point TMPDIR at a filesystem that stores Unix modes."

    /// Write a filesystem seed into a real directory, so that the guest running
    /// on the real runtime sees the same tree PawPrint realises into its
    /// `VirtualFileSystem`.
    ///
    /// One description, two interpreters: the differential claim is only worth
    /// anything if both sides are configured from the *same value*, rather than
    /// from a host tree and a seed that someone kept in step by hand.
    let rec private materialiseSeed (directory : string) (entries : Map<DirectoryEntryName, SeedEntry>) : unit =
        for KeyValue (name, entry) in entries do
            let path = Path.Combine (directory, hostName directory name)

            match entry with
            | SeedEntry.File (contents, permissions, _) ->
                File.WriteAllBytes (path, Seq.toArray contents)
                // After writing, not before: `File.WriteAllBytes` creates the
                // file under the host's umask, so the mode it lands with is a
                // property of the machine rather than of the seed.
                if not (RuntimeInformation.IsOSPlatform OSPlatform.Windows) then
                    applyMode path permissions
            | SeedEntry.Directory (children, permissions, _) ->
                Directory.CreateDirectory path |> ignore<DirectoryInfo>
                // Children first, *then* the mode: a directory seeded without
                // owner-write or owner-search could not have its own children
                // created through it once the mode was in place.
                materialiseSeed path children

                if not (RuntimeInformation.IsOSPlatform OSPlatform.Windows) then
                    applyMode path permissions
            // Verbatim, and deliberately not checked for existence: a seeded
            // symlink may dangle, and `File.CreateSymbolicLink` is happy to
            // create one that does.
            | SeedEntry.Symlink (target, _) ->
                File.CreateSymbolicLink (path, hostTarget path target) |> ignore<FileSystemInfo>
            | SeedEntry.CharacterDevice (number, _, _) ->
                failwith
                    $"The oracle was asked to materialise \"%s{path}\" as the character device %O{number}, which `validateSeedForOracle` refuses before anything is written (this is a bug in the oracle)."

    let private executeInScratch
        (timeout : TimeSpan)
        (seed : Map<DirectoryEntryName, SeedEntry>)
        (environment : string list)
        (standardStreams : StandardStreamsConfig)
        (inheritedIgnores : int list)
        (args : string[])
        (assemblyBytes : byte array)
        : RealRuntimeResult
        =
        let tempDir =
            Path.Combine (Path.GetTempPath (), "pawprint-oracle-" + Path.GetRandomFileName ())

        Directory.CreateDirectory tempDir |> ignore

        try
            let assemblyName = assemblyNameOf assemblyBytes
            let dllPath = Path.Combine (tempDir, assemblyName + ".dll")

            validateSeedForOracle [ assemblyName + ".dll" ; assemblyName + ".runtimeconfig.json" ] seed

            File.WriteAllBytes (dllPath, assemblyBytes)
            File.WriteAllText (Path.Combine (tempDir, assemblyName + ".runtimeconfig.json"), runtimeConfig)
            // The scratch directory *is* the guest's "/" on this side of the
            // comparison, and `VirtualFileSystem.empty` gives PawPrint's root
            // `SeedEntry.defaultPermsForDirectory`. `Directory.CreateDirectory`
            // creates 0777 less the umask, so the two agree only while the
            // umask is 022 — and the seed, being a map of *entries*, has no way
            // to name the root and fix it.
            //
            // Measured: `nix develop` pins the umask to 0022, so no run through
            // the devshell (CI included) can diverge here, and
            // `FileModeSeeded.cs`'s check on "." cannot fail without this line.
            // The guard is kept anyway, because the suite is runnable outside
            // the devshell and one chmod is cheaper than the confusing failure
            // it would otherwise produce there.
            if not (RuntimeInformation.IsOSPlatform OSPlatform.Windows) then
                applyMode tempDir SeedEntry.defaultPermsForDirectory

            materialiseSeed tempDir seed

            let environment = oracleEnvironment environment

            runToCompletion
                timeout
                inheritedIgnores
                (dllPath :: List.ofArray args)
                tempDir
                environment
                standardStreams
                assemblyName
        finally
            try
                // A seed may deliberately have left a directory unreadable or
                // unsearchable, which is a mode `Directory.Delete` cannot
                // recurse through — and the `with` below would swallow the
                // failure, leaking the scratch tree rather than reporting it.
                // Restore owner rwx from the top down first; each directory is
                // made traversable before it is enumerated.
                deleteScratchTree tempDir
            with
            | :? IOException
            | :? UnauthorizedAccessException -> ()

    /// Run a single-file guest image as its own process on the real .NET
    /// runtime, with `seed` materialised into its working directory, and report
    /// how it terminated. The image must be self-contained in the sense of
    /// referencing nothing but the shared framework, which is what
    /// `Roslyn.compile` produces; an assembly with its own dependencies needs
    /// them laid out beside it, so use `executeAssemblyInPlace` instead.
    ///
    /// The guest's working directory is the scratch directory this owns, so a
    /// guest should probe **relative** paths: PawPrint's side of the comparison
    /// puts the same seed at the root of an otherwise-empty filesystem with `/`
    /// as the current directory, and the two agree on relative names but not on
    /// what the absolute ones are.
    ///
    /// The scratch directory necessarily also holds the guest image and
    /// its `runtimeconfig.json`, which PawPrint's filesystem does not contain.
    /// A guest that enumerated its working directory would therefore diverge
    /// for a reason that has nothing to do with the code under test; probe named
    /// paths only. A seed that collides with either name is refused outright.
    ///
    /// `environment` is `KernelConfig.Environment`: the guest's environment is
    /// those entries and the kernel's defaults they do not displace, as
    /// PawPrint's is, whatever the test host was started with. The guest also
    /// has `DOTNET_HOST_TRACE`, `DOTNET_HOST_TRACE_VERBOSITY` and
    /// `DOTNET_HOST_TRACEFILE`, by which the oracle learns its exit code, and
    /// on macOS CoreFoundation adds `__CF_USER_TEXT_ENCODING` within its process.
    /// PawPrint's has none of these, and its order is not the oracle's, so a
    /// guest may not assert anything about either. Entries the oracle cannot give a process, and those
    /// under which it would answer for a different launch, are refused; see
    /// `oracleEnvironment`.
    ///
    /// `standardStreams` is `KernelConfig.StandardStreams`: the guest's
    /// standard input is a pipe into which the oracle writes `Input` before
    /// closing it, and each output stream is read, or has no reader, as it
    /// says (see `runToCompletion` for the limits of the latter).
    let executeWithTimeoutAndSeed
        (timeout : TimeSpan)
        (seed : Map<DirectoryEntryName, SeedEntry>)
        (environment : string list)
        (standardStreams : StandardStreamsConfig)
        (args : string[])
        (assemblyBytes : byte array)
        : RealRuntimeResult
        =
        executeInScratch timeout seed environment standardStreams [] args assemblyBytes

    /// As `executeWithTimeoutAndSeed` with an empty seed and no environment
    /// entries, the standard time limit, and the guest started with the
    /// signals `ignoredSignos` (raw numbers on the host) left ignored, as a
    /// launcher such as `nohup` leaves them. The guest is started through
    /// `/bin/sh`'s `trap ''` and `exec`; `dash`, which is `/bin/sh` on Debian
    /// and Ubuntu, does not pass on an ignored SIGCHLD that way.
    let executeWithInheritedIgnores
        (ignoredSignos : int list)
        (args : string[])
        (assemblyBytes : byte array)
        : RealRuntimeResult
        =
        if List.isEmpty ignoredSignos then
            failwith "RealRuntime.executeWithInheritedIgnores: no signals to ignore; use executeWithRealRuntime."

        executeInScratch
            guestTimeout
            FileSystemSeed.empty
            []
            StandardStreamsConfig.piped
            ignoredSignos
            args
            assemblyBytes

    /// As `executeWithTimeoutAndSeed`, with an empty filesystem seed, no
    /// environment entries, and its standard streams `StandardStreamsConfig.piped`.
    let executeWithTimeout (timeout : TimeSpan) (args : string[]) (assemblyBytes : byte array) : RealRuntimeResult =
        executeWithTimeoutAndSeed timeout FileSystemSeed.empty [] StandardStreamsConfig.piped args assemblyBytes

    /// As `executeWithTimeoutAndSeed`, with the standard guest time limit.
    let executeWithSeed
        (seed : Map<DirectoryEntryName, SeedEntry>)
        (environment : string list)
        (standardStreams : StandardStreamsConfig)
        (args : string[])
        (assemblyBytes : byte array)
        : RealRuntimeResult
        =
        executeWithTimeoutAndSeed guestTimeout seed environment standardStreams args assemblyBytes

    /// As `executeWithTimeout`, with the standard guest time limit.
    let executeWithRealRuntime (args : string[]) (assemblyBytes : byte array) : RealRuntimeResult =
        executeWithTimeout guestTimeout args assemblyBytes

    /// Run a managed assembly that already sits on disk beside the assemblies it depends on, with
    /// the AppContext properties `configProperties`, and report how it terminated and what it
    /// wrote.
    ///
    /// `executeWithTimeout` owns a scratch directory holding exactly one image, so it cannot run a
    /// guest that references anything but the shared framework. This instead runs the assembly
    /// where it lies, which is what makes its siblings resolve: an app with no `deps.json` gets
    /// every `.dll` in its own directory placed on the trusted platform assemblies list, so a
    /// directory of co-compiled assemblies binds by simple name with no probing logic of ours. A
    /// framework-dependent publish's `deps.json` names its dependencies in that same directory.
    ///
    /// The guest runs on the framework under test, with `configProperties` and no others, whatever
    /// `<name>.runtimeconfig.json` sits beside the assembly: the oracle hands the host a
    /// runtimeconfig of its own, from a scratch directory of the call's own, and reads and writes
    /// nothing in the assembly's directory. So callers may run one assembly concurrently, each
    /// with different properties. The guest's working directory is the assembly's directory. A
    /// relative `dllPath` is relative to the test host's working directory; a `dllPath` or temp
    /// directory with `..` in it is refused. An assembly in the temp directory, or in a
    /// directory above it, is refused, since the scratch directories go there; and so is one in
    /// `/tmp` or above it, where the guest's runtime creates files of its own.
    ///
    /// `environment` is `KernelConfig.Environment`, from which the guest's environment is made as for
    /// `executeWithTimeoutAndSeed`; an entry the oracle refuses fails before any process starts. The
    /// kernel's defaults include `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT`, which CoreLib reads in
    /// preference to the `System.Globalization.Invariant` property.
    ///
    /// `Stdout` and `Stderr` are what the guest wrote, rebuilt as lines (see `CapturedRun`), so a
    /// caller comparing them claims the same lines, not the same bytes.
    let captureAssemblyInPlace
        (configProperties : AppContextProperties)
        (environment : string list)
        (args : string[])
        (dllPath : string)
        : CapturedRun
        =
        let environment = oracleEnvironment environment

        // `Path.GetFullPath`, and so `File.Exists`, collapse `..` by its spelling, while the
        // operating system, after a symbolic link, climbs from the link's target; so a path with
        // `..` in it is refused rather than read two ways. Without it, `Path.GetFullPath` only
        // joins the path to the working directory and drops any `.`, which both readings agree on.
        let absoluteWithoutParent (what : string) (path : string) : string =
            let components =
                path.Split (
                    [| Path.DirectorySeparatorChar ; Path.AltDirectorySeparatorChar |],
                    StringSplitOptions.RemoveEmptyEntries
                )

            if Array.contains ".." components then
                failwith
                    $"Cannot run an assembly under the real runtime in place with %s{what} %s{path}, which has '..' in it: the operating system and System.IO read it differently after a symbolic link. Pass the path without it."

            Path.GetFullPath path

        // Both readings agree on a `.` inside a path, but a final one, as in `Guest.dll/.`, names a
        // directory to the operating system, and `Path.GetFullPath` would drop it.
        if
            dllPath.Split (
                [| Path.DirectorySeparatorChar ; Path.AltDirectorySeparatorChar |],
                StringSplitOptions.RemoveEmptyEntries
            )
            |> Array.tryLast = Some "."
        then
            failwith
                $"Cannot run an assembly under the real runtime in place with the assembly path %s{dllPath}, which ends in '.', so names a directory. Pass the path to the file."

        // Absolute, because the host would resolve a relative path against the guest's working
        // directory, which is the assembly's directory.
        let dllPath = absoluteWithoutParent "the assembly path" dllPath

        if not (File.Exists dllPath) then
            failwith $"Cannot run %s{dllPath} under the real runtime: the assembly does not exist."

        // The host runs a link's target, from the target's directory, which the checks below,
        // asking only about the assembly's own directory, would not see.
        if not (isNull (FileInfo(dllPath).LinkTarget)) then
            failwith
                $"Cannot run %s{dllPath} under the real runtime in place: it is a symbolic link, and the host would run its target from the target's directory. Pass the target itself."

        let directory = Path.GetDirectoryName dllPath
        let name = Path.GetFileNameWithoutExtension dllPath

        // Absolute, for the reason the assembly path is: `TMPDIR` may be relative.
        let temp = absoluteWithoutParent "the temp directory" (Path.GetTempPath ())

        // Some platforms' `CreateTempSubdirectory` creates a missing temp directory, which could
        // lie in the assembly's tree.
        if not (Directory.Exists temp) then
            failwith
                $"Cannot run %s{dllPath} under the real runtime in place: the temp directory %s{temp} does not exist."

        // Under a name no other directory has, so that cleaning up removes only what this call made.
        let scratch =
            Path.Combine (
                temp,
                Path.GetFileName (
                    Path.TrimEndingDirectorySeparator (Directory.CreateTempSubdirectory "pawprint-oracle-").FullName
                )
            )

        // A directory of this call's own in the guest's temp directory, by which to recognise it.
        let guestTempMarker =
            Path.Combine (guestTempDirectory, "pawprint-oracle-marker-" + Guid.NewGuid().ToString "N")

        try
            Directory.CreateDirectory guestTempMarker |> ignore<DirectoryInfo>

            // Whether the guest could reach `target` by walking down from `candidate`, decided by
            // asking the filesystem rather than by comparing spellings, which links, case folding
            // and Unicode normalisation can each defeat: for each directory above `target`, the
            // path down from it to `target` is tried from `candidate`. The target's name must be
            // random, so that path exists from `candidate` only if it reaches `target`.
            // The paths down are taken from `target` as spelled and with its links resolved,
            // whose directories above it can differ.
            let reaches (target : string) (candidate : string) : bool =
                let rec downFrom (above : string) (suffix : string) : bool =
                    match Path.GetDirectoryName above with
                    | null -> false
                    | parent ->
                        let suffix = Path.Combine (Path.GetFileName above, suffix)
                        Directory.Exists (Path.Combine (candidate, suffix)) || downFrom parent suffix

                [ target ; FrameworkUnderTest.resolveLinks target ]
                |> List.exists (fun target ->
                    Directory.Exists (Path.Combine (candidate, Path.GetFileName target))
                    || downFrom (Path.GetDirectoryName target) (Path.GetFileName target)
                )

            // The guest's working directory, which is also the directory of the file the host runs,
            // since a linked assembly file is refused above.
            if reaches scratch directory then
                failwith
                    $"Cannot run %s{dllPath} under the real runtime in place: its directory is the temp directory (%s{Path.GetDirectoryName scratch}) or above it, and the oracle makes its scratch directories there, so the guest would see them in its own directory tree. Move the assembly into a directory of its own."

            if reaches guestTempMarker directory then
                failwith
                    $"Cannot run %s{dllPath} under the real runtime in place: its directory is the guest's temp directory (%s{guestTempDirectory}) or above it, and the guest's runtime creates files of its own there, so the guest would see them in its own directory tree. Move the assembly into a directory of its own."

            // The host looks for the dev runtimeconfig beside the runtimeconfig it is given, under a
            // name derived from it (`get_runtime_config_paths_from_arg` in hostfxr's fx_muxer.cpp),
            // so a `<name>.runtimeconfig.dev.json` beside the assembly is not read either. The name
            // is fixed rather than the assembly's because that derivation takes a backslash, which
            // a Unix file name may hold, for a separator.
            let configPath = Path.Combine (scratch, "guest.runtimeconfig.json")
            File.WriteAllText (configPath, runtimeConfigFor OracleFrameworks.NetCoreApp configProperties)

            runCapturing
                guestTimeout
                []
                ("exec" :: "--runtimeconfig" :: configPath :: dllPath :: List.ofArray args)
                directory
                environment
                StandardStreamsConfig.piped
                name
        finally
            if Directory.Exists guestTempMarker then
                Directory.Delete guestTempMarker

            try
                deleteScratchTree scratch
            with
            | :? IOException
            | :? UnauthorizedAccessException -> ()

    /// `captureAssemblyInPlace` with no AppContext properties and no environment entries, echoing
    /// what the guest wrote on the calling thread.
    let executeAssemblyInPlace (args : string[]) (dllPath : string) : RealRuntimeResult =
        let run = captureAssemblyInPlace AppContextProperties.empty [] args dllPath
        echo run
        run.Result

    /// Run `guests` on the real runtime at the same time, each as its own process, and report how
    /// each terminated and what it wrote, in the order of `guests`. This is the oracle for
    /// several programs that talk to one another, which must run concurrently to do so.
    ///
    /// Every guest's working directory is one scratch directory this owns. So the guests can hand
    /// each other files under **relative** names, as they can on PawPrint's side, where the
    /// programs share one filesystem and run with `/` as their current directory. Each guest's
    /// image and runtimeconfig sit in a subdirectory of its own, named by its position, so that
    /// no two guests' files can alias, whatever their assembly names and however the host's
    /// filesystem folds them.
    ///
    /// Each guest's runtimeconfig names `frameworks` and holds `configProperties`; `environment`
    /// is `KernelConfig.Environment`, from which every guest's environment is made as for
    /// `executeWithSeed`. Each guest gets the standard guest time limit, and a guest that
    /// outlives it fails the run once every guest has ended.
    ///
    /// What the guests wrote is echoed on the calling thread, each under a line naming it by its
    /// position and assembly, after all of them have ended.
    let executeConcurrently
        (frameworks : OracleFrameworks)
        (configProperties : AppContextProperties)
        (environment : string list)
        (guests : ConcurrentGuest list)
        : CapturedRun list
        =
        let environment = oracleEnvironment environment
        let runtimeConfig = runtimeConfigFor frameworks configProperties

        let tempDir =
            Path.Combine (Path.GetTempPath (), "pawprint-oracle-" + Path.GetRandomFileName ())

        Directory.CreateDirectory tempDir |> ignore

        try
            let launches =
                guests
                |> List.mapi (fun index guest ->
                    let assemblyName = assemblyNameOf guest.Image
                    let guestDir = Path.Combine (tempDir, string<int> index)
                    Directory.CreateDirectory guestDir |> ignore
                    let dllPath = Path.Combine (guestDir, assemblyName + ".dll")
                    File.WriteAllBytes (dllPath, guest.Image)
                    File.WriteAllText (Path.Combine (guestDir, assemblyName + ".runtimeconfig.json"), runtimeConfig)
                    $"%d{index} (%s{assemblyName})", dllPath :: guest.Args
                )

            // Dedicated threads rather than pool ones, as `DifferentialOracle.alongsideInterpreted`
            // explains: each spends its life blocked on a child process.
            let runs =
                launches
                |> List.map (fun (description, arguments) ->
                    description,
                    Tasks.Task.Factory.StartNew (
                        (fun () ->
                            runCapturing
                                guestTimeout
                                []
                                arguments
                                tempDir
                                environment
                                StandardStreamsConfig.piped
                                description
                        ),
                        Tasks.TaskCreationOptions.LongRunning
                    )
                )

            // Every run is awaited before any failure is reported, so that no child process
            // outlives this call or the scratch directory it runs in.
            (try
                runs
                |> List.map snd
                |> Seq.cast<Tasks.Task>
                |> Seq.toArray
                |> Tasks.Task.WaitAll
             with _ ->
                 ())

            runs
            |> List.map (fun (description, run) ->
                // Not `.Result`, which would wrap a failure in an AggregateException and bury the
                // oracle's own message.
                let run = run.GetAwaiter().GetResult ()
                Console.Out.WriteLine $"--- guest %s{description} under the real runtime ---"
                echo run
                run
            )
        finally
            try
                deleteScratchTree tempDir
            with
            | :? IOException
            | :? UnauthorizedAccessException -> ()
