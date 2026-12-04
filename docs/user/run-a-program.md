# How to run a program under PawPrint

PawPrint is intended to be used in tests, so is primarily a library.

Use whatever `dotnet build` command you'd usually use to compile an executable DLL, say `/tmp/MyCoolDll.dll`.
Publishing it (`dotnet publish`, framework-dependent or `--self-contained`) gives you the directory the host would run it from, with its `deps.json` and `runtimeconfig.json`.

PawPrint binds an assembly reference as CoreCLR does: by simple name, to the file the *trusted platform assemblies* name, a map from simple name to file which the host computes from the `deps.json` files of the application and its frameworks.
`HostPolicy.resolveTpa` (in `WoofWare.PawPrint.Loader`, which `WoofWare.PawPrint` depends on) computes that map from what the host would read; you read the files and pass their contents in, so that a run never depends on the machine that produced it.
A name the map does not hold does not bind, and neither does one whose file is missing, exactly as on real .NET.

[WoofWare.PawPrint.App](../../WoofWare.PawPrint.App/HostAssemblies.fs)'s `HostAssemblies.forDll` gathers those inputs as the host would, and is the reference for doing so: it follows links, reads the frameworks' runtimeconfigs, and refuses the host settings the function does not model (additional probing paths, shared stores, a servicing directory, `DOTNET_ADDITIONAL_DEPS`, `DOTNET_RUNTIME_ID`).
The example below is the short form, for a framework-dependent application on an osx-arm64 host with none of those settings.
Besides `WoofWare.PawPrint` itself, it needs `WoofWare.DotnetRuntimeLocator` (to resolve the application's frameworks as `hostfxr` does), `Microsoft.Extensions.Logging`, and `Microsoft.Extensions.Logging.Console`:

```xml
<PackageReference Include="WoofWare.DotnetRuntimeLocator" Version="0.6.1" />
<PackageReference Include="Microsoft.Extensions.Logging" Version="9.0.2" />
<PackageReference Include="Microsoft.Extensions.Logging.Console" Version="9.0.2" />
```

```fsharp
open System.Collections.Immutable
open System.IO
open Microsoft.Extensions.Logging
open WoofWare.DotnetRuntimeLocator
open WoofWare.PawPrint

/// The trusted platform assemblies the host would give CoreCLR to run the framework-dependent
/// application at `dllPath`, whose entry assembly is named `entryName`.
let assembliesFor (dllPath : string) (entryName : string) : TrustedPlatformAssemblies =
    let readFramework (framework : ResolvedFramework) : HostPolicyFramework =
        let deps = Path.Combine (framework.Directory, framework.Name + ".deps.json")

        {
            Name = framework.Name
            Directory = framework.Directory
            DepsJson = if File.Exists deps then Some (File.ReadAllBytes deps) else None
        }

    // In hostfxr's order: the highest-level framework first, Microsoft.NETCore.App last.
    let frameworks =
        DotnetRuntime.ResolveFrameworksForDll (dllPath, null) |> Seq.map readFramework |> List.ofSeq

    let directory = Path.GetDirectoryName (Path.GetFullPath dllPath)
    let deps = Path.ChangeExtension (Path.GetFullPath dllPath, ".deps.json")

    let input : HostPolicyInput =
        {
            Runtime = EmulatedRuntime.Net10
            Platform = HostPolicyPlatform.MacOS
            Launch =
                HostPolicyLaunch.FrameworkDependent (
                    HostPolicyApplication.OnDisk
                        {
                            Directory = directory
                            // With no deps.json, pass the directory's listing instead
                            // (`HostPolicyAppManifest.Listing`).
                            Manifest = HostPolicyAppManifest.DepsJson (File.ReadAllBytes deps)
                            EntryFileName = Path.GetFileName dllPath
                        },
                    [ "osx-arm64" ; "osx" ; "unix-arm64" ; "unix" ; "any" ],
                    List.take (frameworks.Length - 1) frameworks,
                    List.last frameworks
                )
            Entry =
                Some
                    {
                        Name = entryName
                        Culture = None
                    }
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
    // Either the host would refuse to launch the application, or PawPrint cannot reproduce
    // what it would do; the refusal says which, and why.
    | Error refusal -> failwith $"%A{refusal}"

/// Runs the guest program at `dllPath`, returning the exit code it asked for
/// and everything it wrote to stdout/stderr.
let runGuest (dllPath : string) (entryName : string) : int * ImmutableArray<OutputLogEntry> =
    use loggerFactory =
        LoggerFactory.Create (fun builder -> builder.AddConsole () |> ignore<ILoggingBuilder>)

    use peImage = new FileStream (dllPath, FileMode.Open, FileAccess.Read)

    // Everything the host supplies to configure the run. `HostConfig.Default` gives
    // you the default kernel state, the round-robin scheduler, no guest argv, and no
    // AppContext properties; override only what you care about.
    let hostConfig =
        { HostConfig.Default (assembliesFor dllPath entryName) with
            Kernel =
                { KernelConfig.Default with
                    // The guest's environment entries, in order, conventionally
                    // `NAME=VALUE` (`EnvironmentPal.nameValueEntry` builds one). They
                    // follow whichever `EmulatedKernel.defaultEnvironment` entries they
                    // do not name, so even `[]` gets you
                    // DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 (invariant globalization is
                    // the only mode PawPrint implements), and an entry of your own for
                    // that name replaces it. Pass the host's own environment if you want
                    // the guest to see it.
                    Environment = []
                }
            // `None` uses the default round-robin thread scheduler; `Some yourChoiceOfSeed`
            // explores thread scheduling intelligently. See ./fuzz-over-thread-scheduler.md.
            PctSeed = None
            // argv passed to the emulated program
            Argv = []
            // Properties to seed `System.AppContext` with before any guest code runs,
            // exactly as a real host does from `runtimeOptions.configProperties` in the
            // app's `runtimeconfig.json`. This is how you set BCL feature switches, e.g.
            // `"System.Diagnostics.Tracing.EventSource.IsSupported", "false"`.
            //
            // To take them from the guest's own runtimeconfig.json, as the CLI does, parse
            // the file and then run the result through `combine`:
            //     RuntimeConfig.parse (File.ReadAllBytes (RuntimeConfig.pathForAssembly dllPath))
            //     |> Result.bind (RuntimeConfig.combine AppContextProperties.empty)
            // Do not skip the second step. `parse` answers only what one file can answer;
            // `combine` merges the dev sidecar (empty, above, if you are not reading one) and
            // applies the checks that need the merged set — chiefly that the config has not
            // claimed a property name the hosting layer owns, which a real host refuses to
            // launch at all. Seeding an unvalidated set would hand the guest a forged
            // `TRUSTED_PLATFORM_ASSEMBLIES` in a configuration CoreCLR would not start.
            //
            // `RuntimeConfig.parse` is pure — reading the file is the host's job, so that a
            // replay never depends on the machine that produced it. It takes the raw bytes
            // because the encoding rules are part of what it reproduces: a real host parses
            // UTF-8 and skips only a UTF-8 BOM, so a UTF-16 config is one it refuses to run.
            AppContext = AppContextProperties.empty
        }

    let terminalState =
        match Program.run loggerFactory (Some dllPath) peImage hostConfig with
        | RunOutcome.GuestUnhandledException (_, _, exn) ->
            failwith $"Guest threw unhandled exception: %O{exn.ExceptionObject}"
        | RunOutcome.FailFast (_, _, message) ->
            let m = message |> Option.defaultValue "<no message>"
            failwith $"Guest called Environment.FailFast: %s{m}"
        | RunOutcome.SignalTerminated (_, signal) -> failwith $"Guest was terminated by POSIX signal %O{signal}"
        | RunOutcome.NormalExit (state, _) -> state
        | RunOutcome.ProcessExit (state, _) -> state

    // CoreCLR's latched exit code: an `int Main`'s return value, else the guest's last
    // `Environment.ExitCode` write, else 0.
    let exitCode = terminalState.LatchedExitCode

    // The guest's own writes to stdout/stderr never reach the host's streams during
    // execution: they're accumulated in the kernel's output log, in the order the guest
    // made them, so that a run stays deterministic and replayable. Drain the log at the
    // end if you want to see the output. (PawPrint's *own* logging is a separate matter:
    // the `loggerFactory` above sends it wherever you configured, and `AddConsole` with
    // its default settings will indeed write to the host console during the run.)
    exitCode, terminalState.Kernel.OutputLog
```

`RunOutcome.ProcessExit` is the guest having called `System.Environment.Exit`; like `RunOutcome.NormalExit`, its exit code is the state's `LatchedExitCode`, which is why both cases are handled the same way above.

PawPrint's own tests do this, e.g. in [TestImpureCases.fs](../../WoofWare.PawPrint.Test/TestImpureCases.fs) and [TestPureCases.fs](../../WoofWare.PawPrint.Test/TestPureCases.fs).
We also have [WoofWare.PawPrint.App](../../WoofWare.PawPrint.App/Program.fs), which is a console app that executes a program under PawPrint; it shows how to drain the output log to the host's real standard streams, and how to map each `RunOutcome` onto the exit code a real .NET process would have produced.
