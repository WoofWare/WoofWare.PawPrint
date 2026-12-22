# How to run a program under PawPrint

PawPrint is intended to be used in tests, so is primarily a library.

Use whatever `dotnet build` command you'd usually use to compile an executable DLL, say `/tmp/MyCoolDll.dll`.
Keep the files it puts beside the DLL: `MyCoolDll.runtimeconfig.json` says which .NET to run it on.
For the most predictable results, I'd probably `dotnet publish --self-contained` this; otherwise you may find [WoofWare.DotnetRuntimeLocator](https://github.com/WoofWare/WoofWare.DotnetRuntimeLocator) fails to locate the correct .NET runtime (although it *should* work).

Besides `WoofWare.PawPrint` itself, the example below needs `WoofWare.DotnetRuntimeLocator` (to find the runtime directories to load the BCL from) and `Microsoft.Extensions.Logging.Console`:

```bash
dotnet add package WoofWare.PawPrint
dotnet add package WoofWare.DotnetRuntimeLocator
dotnet add package Microsoft.Extensions.Logging.Console
```

PawPrint's API still changes often, and the example matches the source code this page is stored beside.
If you are using a released package, read this page at that release's tag, `WoofWare.PawPrint.<version>`.

```fsharp
open System.Collections.Immutable
open System.IO
open Microsoft.Extensions.Logging
open WoofWare.DotnetRuntimeLocator
open WoofWare.PawPrint

/// What `System.AppContext` holds before the guest program at `dllPath` runs any code, which is how
/// BCL feature switches are set. As a real host does, this takes it from the `runtimeconfig.json`
/// that `dotnet build` wrote beside the DLL, and from the `runtimeconfig.dev.json` if there is one.
let appContext (dllPath : string) : AppContextProperties =
    let read (path : string) : AppContextProperties =
        if File.Exists path then
            RuntimeConfig.parse (File.ReadAllBytes path)
            |> Result.defaultWith (fun error -> failwith error.Message)
        else
            AppContextProperties.empty

    let runtimeConfig = DotnetRuntime.RuntimeConfigPathForDll dllPath
    let dev = read (Path.ChangeExtension (runtimeConfig, ".dev.json"))

    RuntimeConfig.combine dev (read runtimeConfig)
    |> Result.defaultWith (fun error -> failwith error.Message)

/// The simulated process that runs the guest program at `dllPath` with the arguments `args`.
let guestConfig (loggerFactory : ILoggerFactory) (dllPath : string) (args : string list) : GuestConfig =
    // Where to load assemblies from: the directories that `dotnet` would use for this DLL.
    let dotnetRuntimes =
        DotnetRuntime.SelectForDll dllPath |> ImmutableArray.CreateRange

    // .NET's core library is compiled for one operating system and processor architecture, so
    // simulate a machine of the kind that the one in those directories was compiled for.
    let platform =
        NativeRuntimePlatform.ofRuntimeDirs loggerFactory dotnetRuntimes
        |> NativeRuntimePlatform.platform
        |> Result.defaultWith failwith

    // The defaults are for a host with no preferences; override only what you care about.
    { GuestConfig.Default dotnetRuntimes with
        Argv = args
        // Use `AppContextProperties.ofMap` to set your own, e.g.
        // `"System.Diagnostics.Tracing.EventSource.IsSupported", "false"`.
        AppContext = appContext dllPath
        Kernel =
            { KernelConfig.Default with
                UnixPlatform = platform
                // The guest's environment, as `NAME=VALUE` entries. Pass the host's own if you
                // want the guest to see it. Whatever you give, the guest also gets
                // DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 unless you set that name yourself:
                // invariant globalization is the only mode PawPrint implements.
                Environment = []
            }
    }

/// How a guest ended: the exit code it asked for, or a description of whatever else ended it.
let ending (outcome : RunOutcome) : Result<int, string> =
    match outcome with
    | RunOutcome.NormalExit (state, _, _)
    | RunOutcome.ProcessExit (state, _, _) ->
        // An `int Main`'s return value, else the guest's last `Environment.ExitCode` write,
        // else 0.
        Ok state.LatchedExitCode
    | RunOutcome.GuestUnhandledException (state, _, exn, _) ->
        Error $"unhandled exception: %s{UnhandledExceptionReport.describe state exn}"
    | RunOutcome.Aborted (_, _, fatal, _) ->
        let message = fatal.Message |> Option.defaultValue "<no message>"
        Error $"aborted with %O{fatal.Code}: %s{message}"
    | RunOutcome.SignalTerminated (_, signal, _) -> Error $"terminated by POSIX signal %O{signal}"

/// Runs the guest program at `dllPath` with the arguments `args`. Returns how it ended, and
/// everything it wrote to stdout and stderr.
let runGuest (dllPath : string) (args : string list) : Result<int, string> * ImmutableArray<OutputLogEntry> =
    use loggerFactory =
        LoggerFactory.Create (fun builder -> builder.AddConsole () |> ignore<ILoggingBuilder>)

    use peImage = new FileStream (dllPath, FileMode.Open, FileAccess.Read)

    let hostConfig =
        {
            Guest = guestConfig loggerFactory dllPath args
            // `None` uses the default round-robin thread scheduler; `Some yourChoiceOfSeed`
            // explores thread scheduling intelligently. See ./fuzz-over-thread-scheduler.md.
            PctSeed = None
        }

    match Program.run loggerFactory (Some dllPath) peImage hostConfig with
    | RunEnd.Ended outcome ->
        // The guest's own writes to stdout and stderr never reach the host's streams during
        // execution: they accumulate in the kernel's output log, in the order the guest made
        // them, so that a run stays deterministic and replayable. (PawPrint's *own* logging is
        // a separate matter: it goes to `loggerFactory`, and `AddConsole` with its default
        // settings will indeed write to the host console during the run.)
        ending outcome, (RunOutcome.state outcome).Kernel.OutputLog
```

`RunOutcome.ProcessExit` is the guest having called `System.Environment.Exit`; like `RunOutcome.NormalExit`, its exit code is the state's `LatchedExitCode`, which is why both cases are handled the same way above.

PawPrint's own tests run exactly this code: see [TestUserGuide.fs](../../WoofWare.PawPrint.Test/TestUserGuide.fs), which also shows how to pick stdout out of the output log.
We also have [WoofWare.PawPrint.App](../../WoofWare.PawPrint.App/Program.fs), which is a console app that executes a program under PawPrint; it shows how to pass the guest's output on to the host's real standard streams while the guest is still running, and how to map each `RunOutcome` onto the exit code a real .NET process would have produced.
