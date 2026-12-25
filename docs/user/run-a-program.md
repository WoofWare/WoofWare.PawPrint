# How to run a program under PawPrint

PawPrint is intended to be used in tests, so is primarily a library.

Use whatever `dotnet build` command you'd usually use to compile an executable DLL, say `/tmp/MyCoolDll.dll`.
Keep the files it puts beside the DLL: `MyCoolDll.runtimeconfig.json` says which .NET to run it on.
For the most predictable results, I'd probably `dotnet publish --self-contained` this; otherwise you may find [WoofWare.DotnetRuntimeLocator](https://github.com/WoofWare/WoofWare.DotnetRuntimeLocator) fails to locate the correct .NET runtime (although it *should* work).
If it does fail, build the assemblies for `runGuest` below from the right directories yourself, instead of using what `findAssemblies` returns: your DLL's own directory, then the runtime's.

Besides `WoofWare.PawPrint` itself, the example below needs `Microsoft.Extensions.Logging.Console`:

```bash
dotnet add package WoofWare.PawPrint
dotnet add package Microsoft.Extensions.Logging.Console
```

It also uses `WoofWare.DotnetRuntimeLocator`, to find the .NET runtime to load the BCL from.
`WoofWare.PawPrint` depends on that package, so you get a suitable version of it without asking.

PawPrint's API still changes often, and the example matches the source code this page is stored beside.
So read this page at the tag of the release you are using, `WoofWare.PawPrint.<version>`.

This example does not compile against 0.11.572 or earlier releases.
Until there is a later one, clone this repository, and refer to its source instead of to the package:

```bash
dotnet add reference path/to/clone/WoofWare.PawPrint/WoofWare.PawPrint.fsproj
```

```fsharp
open System.Collections.Immutable
open System.IO
open Microsoft.Extensions.Logging
open WoofWare.DotnetRuntimeLocator
open WoofWare.PawPrint

/// The assemblies that the program at `dllPath` can load: each DLL in its own directory, then each
/// other one of the .NET runtime that `dotnet` would run it on.
let findAssemblies (dllPath : string) : TrustedPlatformAssemblies =
    let assemblies =
        DotnetRuntime.SelectForDll dllPath
        |> Seq.collect (fun dir -> Directory.EnumerateFiles (Path.GetFullPath dir, "*.dll"))
        |> Seq.map (fun file -> Path.GetFileNameWithoutExtension file, file)
        |> Seq.distinctBy fst
        |> Map.ofSeq

    match TrustedPlatformAssemblies.tryCreate assemblies with
    | Ok assemblies -> assemblies
    | Error refusal -> failwith $"%A{refusal}"

/// The simulated process that runs a guest program with the arguments `args`, which can load
/// `assemblies`.
let guestConfig
    (loggerFactory : ILoggerFactory)
    (assemblies : TrustedPlatformAssemblies)
    (args : string list)
    : GuestConfig
    =
    // .NET's core library is compiled for one operating system and processor architecture, so
    // simulate a machine of the kind that the one in `assemblies` was compiled for.
    let platform =
        NativeRuntimePlatform.ofAssemblies loggerFactory assemblies
        |> NativeRuntimePlatform.platform
        |> Result.defaultWith failwith

    // The defaults are for a host with no preferences; override only what you care about.
    { GuestConfig.Default assemblies with
        Argv = args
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

/// How a run ended: the exit code the guest asked for, or a description of whatever else ended it.
let ending (runEnd : RunEnd) : Result<int, string> =
    match runEnd with
    | RunEnd.Ended (RunOutcome.NormalExit (state, _, _))
    | RunEnd.Ended (RunOutcome.ProcessExit (state, _, _)) ->
        // An `int Main`'s return value, else the guest's last `Environment.ExitCode` write,
        // else 0.
        Ok state.LatchedExitCode
    | RunEnd.Ended (RunOutcome.GuestUnhandledException (state, _, exn, _)) ->
        Error $"unhandled exception: %s{UnhandledExceptionReport.describe state exn}"
    | RunEnd.Ended (RunOutcome.Aborted (_, _, fatal, _)) ->
        let message = fatal.Message |> Option.defaultValue "<no message>"
        Error $"aborted with %O{fatal.Code}: %s{message}"
    | RunEnd.Ended (RunOutcome.SignalTerminated (_, signal, _)) -> Error $"terminated by POSIX signal %O{signal}"
    | RunEnd.Deadlocked (_, stuck) ->
        // None of the guest's threads can ever run again. A real .NET process would hang here.
        Error $"deadlocked: %s{GuestLocation.renderThreads stuck}"

/// Runs the guest program at `dllPath` with the arguments `args`, which can load
/// `assemblies`, usually `findAssemblies dllPath`. Returns how it ended, and everything it wrote to
/// stdout and stderr.
let runGuest
    (assemblies : TrustedPlatformAssemblies)
    (dllPath : string)
    (args : string list)
    : Result<int, string> * ImmutableArray<OutputLogEntry>
    =
    use loggerFactory =
        LoggerFactory.Create (fun builder -> builder.AddConsole () |> ignore<ILoggingBuilder>)

    use peImage = new FileStream (dllPath, FileMode.Open, FileAccess.Read)

    let hostConfig =
        {
            Guest = guestConfig loggerFactory assemblies args
            // `None` uses the default round-robin thread scheduler; `Some yourChoiceOfSeed`
            // explores thread scheduling intelligently. See ./fuzz-over-thread-scheduler.md.
            PctSeed = None
        }

    let runEnd = Program.run loggerFactory (Some dllPath) peImage hostConfig

    // The guest's own writes to stdout and stderr never reach the host's streams during
    // execution: they accumulate in the kernel's output log, in the order the guest made them, so
    // that a run stays deterministic and replayable. (PawPrint's *own* logging is a separate
    // matter: it goes to `loggerFactory`, and `AddConsole` with its default settings will indeed
    // write to the host console during the run.)
    ending runEnd, (RunEnd.state runEnd).Kernel.OutputLog
```

`findAssemblies` goes by which files are there, where `dotnet` goes by the `deps.json` files of your program and of the runtime.
The two agree on a program which `dotnet publish --self-contained` wrote to an empty directory, if every DLL there is one that its `deps.json` lists.
Otherwise they can differ:

* `findAssemblies` finds a DLL that no `deps.json` lists, such as one copied there by hand or left by an earlier build. `dotnet` does not.
* `findAssemblies` misses a DLL that your program's `deps.json` lists in a subdirectory, such as `runtimes/linux-x64/lib`, where a publish for no particular platform puts them.
* Where your program and the runtime both have an assembly, `findAssemblies` takes your program's. `dotnet` compares the versions that the `deps.json` files give.

`HostPolicy.resolveTpa` decides as `dotnet` does, and [HostAssemblies.fs](../../WoofWare.PawPrint.App/HostAssemblies.fs) shows how to call it.
An assembly that `assemblies` does not name cannot be loaded, even if it is beside your DLL.

The example leaves two fields of `GuestConfig` at their defaults, where `dotnet MyCoolDll.dll` would fill them in:

* `AppContext` is what `System.AppContext` holds before any guest code runs, which is how you set BCL feature switches such as `System.Diagnostics.Tracing.EventSource.IsSupported`. `dotnet` takes it from `MyCoolDll.runtimeconfig.json`. `RuntimeConfig.parse` reads the contents of that file as `dotnet` would, and [HostRuntimeConfig.fs](../../WoofWare.PawPrint.App/HostRuntimeConfig.fs) shows how to call it.
* `AssemblyPath` is where the guest believes its own DLL to be. Without it, `AppContext.BaseDirectory` is empty in the guest. [HostPath.fs](../../WoofWare.PawPrint.App/HostPath.fs) shows how to find the path that `dotnet` would use.

`RunOutcome.ProcessExit` is the guest having called `System.Environment.Exit`; like `RunOutcome.NormalExit`, its exit code is the state's `LatchedExitCode`, which is why both cases are handled the same way above.

PawPrint's own tests run exactly this code: see [TestUserGuide.fs](../../WoofWare.PawPrint.Test/TestUserGuide.fs), which also shows how to pick stdout out of the output log.
We also have [WoofWare.PawPrint.App](../../WoofWare.PawPrint.App/Program.fs), which is a console app that executes a program under PawPrint; it shows how to pass the guest's output on to the host's real standard streams while the guest is still running, and how to map each `RunOutcome` onto the exit code a real .NET process would have produced.
