---
name: appcontext
description: How PawPrint seeds AppContext feature switches from runtimeconfig.json. Use when touching AppContextSeed.fs, RuntimeConfig.parse, or a BCL feature switch a guest reads through AppContext.GetData/TryGetSwitch.
---

# AppContext and `runtimeconfig.json`
<!-- external: runtimeconfig.json -->

BCL feature switches (`System.Diagnostics.Tracing.EventSource.IsSupported`, `System.Globalization.Invariant`, …) are read through `AppContext.GetData`/`TryGetSwitch`. Nothing in managed code populates that store: on CoreCLR the VM calls `AppContext.Setup(char**, char**, int)` from `CorHost2::CreateAppDomainWithManager`, with arrays `hostpolicy` built from `runtimeOptions.configProperties`.

PawPrint does the same in `AppContextSeed.fs`, called from `Program.prepare`. It finds `Setup` by name and classifies the signature it finds into a `SetupShape`, whose cases are exactly the signatures checked against a real CoreLib; any other signature is refused, naming what was found. A new CoreLib's `Setup` is therefore a new `SetupShape` case, added against that image.
The design has three properties:

- **The library never performs IO to read the files.** `RuntimeConfig.parse` is a pure function of the contents of the `runtimeconfig.json` and `runtimeconfig.dev.json` and the value of `DOTNET_ROLL_FORWARD`; the filesystem reads live in the App (`HostRuntimeConfig.fs`). A library that read the host's disk would make a replay depend on the machine that produced it, and the test harness compiles guests straight to a `MemoryStream` where no sibling file exists. `WoofWare.DotnetRuntimeLocator` does the parsing, always as the host on a Unix does it. The rest of that package reads the machine, so `TestNoHostReads` denies it to the library. <!-- external: runtimeconfig.json --> <!-- external: runtimeconfig.dev.json -->
- **`Setup` runs CoreLib's own IL.** We synthesise only the two `char**` buffers, which is the host's job; the dictionary, the pointer walk and the `new string(char*)` calls are all CoreLib's. Do not be tempted to write `s_dataStore` directly or intercept the accessors.
- **Seeding precedes the entry type's `.cctor` pump**, not merely `Main`, because switches latch into `static readonly` fields on first read. `sourcesImpure/AppContextSeededBeforeCctor.cs` pins this.

What we seed is *only* `configProperties`. A real host also populates `TRUSTED_PLATFORM_ASSEMBLIES`, `APP_CONTEXT_BASE_DIRECTORY` and seven more from deps resolution and its filesystem layout, which PawPrint has neither of; that gap is recorded in [docs/divergences.md](../../../docs/divergences.md). Do not be tempted to close it by synthesising plausible values.

A property named exactly `APP_PATHS` is refused, from a runtimeconfig (`RuntimeConfig.parse`) and from a hand-built `GuestConfig` (at the start of every run). CoreCLR reads it into its binder as application paths, which PawPrint's binder does not model (`AppContextProperties.appPathsRefusal`).

`RuntimeConfig.parse` refuses, rather than approximates, anything whose answer depends on the version of .NET installed or on the environment, such as a property set to two different values, or `STARTUP_HOOKS`. It refuses reals too: the host renders them with rapidjson's `Writer` (Grisu2 plus `dtoa.h`'s `Prettify`, so `1e2` becomes `100.0`), which nothing here reproduces. If a refusal looks wrong, the fix belongs in `WoofWare.DotnetRuntimeLocator`, whose tests compare it with real hosts. `dtoa.h` is in the pinned runtime source under `$DOTNET_RUNTIME_SRC_NET10/src/native/`. <!-- external: dtoa.h -->

