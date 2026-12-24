# WoofWare.PawPrint.Test

The repository root's `AGENTS.md` says how to run the suite and which filters to avoid. This file is about the suite's infrastructure. As there, do not add inventories: name a mechanism and the file that holds it, and let the code list its users.

## Guest test cases

* C# files in `sourcesPure/` become test cases automatically (`TestPureCases.fs` has the mechanism); those in `sourcesImpure/` must be registered, and `TestGuestParking` fails on one that is not. Register a new one in an F# file beside it, named for the guest, or for what a Linux and a Darwin guest that share a file have in common; `ImpureGuestDiscovery.fs` has the mechanism, and no list or project file needs an edit. A guest that a test of its own runs, rather than one of those fixtures, goes in `sourcesOwnTest/`. Each is compiled and run under the interpreter.
* `TestHarness.fs` runs test assemblies through the interpreter.
* A guest that needs third-party packages is a scenario in a consumer guest project, which the `ConsumerGuest` harness in `TestConsumerCases.fs` publishes (through `GuestPublish.fs`) and runs under PawPrint and real .NET, comparing endings and stdout; that file has a fixture per guest project, C# for most libraries and F# for those that serialise F# types. Test dependencies must never become dependencies of a published package, so no project may reference a consumer guest project, and `scripts/check-package-dependencies.py` fails on a published nupkg that gains one. A new package there also needs `nix/deps.json` refreshed (`nix build .#default.fetch-deps && ./result nix/deps.json`), and a new consumer guest project also needs CI's restore step and the flake's `offline-restore` check.
* A known-unimplemented guest is *parked* rather than deleted, so we won't forget it. Parking is per runtime: each guest fixture says which of its cases are parked on a runtime, and why, through its `onRuntime : EmulatedRuntime -> ...`. An impure case carries its own `GuestParking` (`ImpureCase.fs`), which has a field for each runtime. Every other fixture matches exhaustively on the runtime, each arm giving the parked cases and the endings expected there, with the cases parked everywhere (`parkedEverywhere`) folded in. A run evaluates `onRuntime` at `FrameworkUnderTest.runtime ()`, and `TestGuestParking` checks the tables on every runtime without running a guest. A test outside the guest fixtures parks with `ParkedOn.check runtimes reason`.

## Why guest fixtures are `Explicit`

The fixtures that run expensive guests under the interpreter are most of the suite's cost and a minority of its tests, so they are `[<Explicit>]` and a bare `dotnet test` skips them. Each carries exactly one of the categories in the `test-guest` job's matrix in `ci.yaml`, and CI runs each category on its own runner, so which fixture carries which divides the guests' measured CI cost between runners: `Guest` holds most, and a fixture costing about as much as the rest of `Guest` gets a category of its own, as does a fixture whose single tests each run about that long (`GuestSolo`). A new category goes in the root `AGENTS.md`'s filter too. `rg -l 'Category\("Guest' WoofWare.PawPrint.Test` lists them.

* A runner must select its category positively. A negated clause (`TestCategory!=GuestSolo`, `FullyQualifiedName!~...`) is never an explicit match, so it skips every case of an `[<Explicit>]` fixture and the run still passes. `TestCiSelectsEveryExplicitFixture` reads the categories from `ci.yaml` and fails unless every `[<Explicit>]` fixture carries exactly one of them.
* A category match is not an explicit match in NUnit's sense, so the method-level `[<Explicit>]` parked cases stay skipped under one. A filter that names a case directly *is* an explicit match, which is why a bare `FullyQualifiedName~` filter runs parked cases.
* Guests still run in the default suite, in small fixtures without the category: every `TestFabricated*` fixture, for instance, runs a Roslyn-compiled driver over hand-emitted IL under both the interpreter and the real runtime.

## What only a Debug build checks

The interpreter checks some of its own invariants only in a Debug build: whatever is behind `isDebugBuild`, `#if DEBUG` or `Debug.Assert`. CI tests the Release build, which is what the packages hold, and one `test-guest` runner tests a Debug build as well, over `GuestPure` and the `TestFabricated*` fixtures.

* CI runs no other test in Debug. Run a new one in both configurations before you commit it, above all if it executes emitted IL or checks what an intrinsic returns. `dotnet test` builds Debug unless it is given `--configuration Release`.
* A refusal that a test expects must come from a check that Release makes too. If only Debug makes it, the test passes in Debug, while under the package the guest is not refused.

## Which framework a guest runs on

* `FrameworkUnderTest.fs` decides which framework guests run on, under PawPrint and under the real-runtime oracle alike. `PAWPRINT_TEST_RUNTIME` names an `EmulatedRuntime` case; unset selects the test host's own. An unrecognised value, or a framework whose CoreLib is not the selected runtime's, fails the run rather than falling back to the host. Give a guest the assemblies `FrameworkUnderTest.assembliesFor framework application` names (below), which are those a real host would launch it with: `framework` is the pinned pack of a platform's flavour or the framework as located, and `application` says where the guest's own assemblies are (in memory, a directory with no `deps.json`, or a publish). A test whose binding is not a host's, such as one that binds nothing, builds its assemblies with `TpaFixtures.fs`. Read the pinned runtime source through `FrameworkUnderTest` too. `TestFrameworkLocatorRatchet` fails if test code locates a framework, or reads the list of the framework's directories, any other way. Guests are still *compiled* against the test host's framework, which is the oldest supported runtime.
* `HostImage.fs` is the test host's own CoreLib and framework directory, as fixtures for PawPrint's reader. A test that parses CoreLib without starting a guest reads that image, and a same-image oracle (PawPrint's reading of an image checked against host reflection over the same types) must. A test that asserts a *shape* of the runtime's CoreLib is a claim about the runtime under test, so it reads `FrameworkUnderTest.coreLibPath ()` instead; one that checks every supported runtime's own image reads each through `FrameworkUnderTest.requireCoreLibPathOf`, over `FrameworkUnderTest.everyRuntime`. The ratchet also fails on an assembly's `.Location` (or a module's `.FullyQualifiedName`) outside `HostImage.fs`, except where an allowance names the assembly it locates.

## The CoreLib flavour

CoreLib is compiled per target, so a process on a Linux kernel runs Linux's CoreLib and one on Darwin's runs Darwin's; .NET 11's Linux `LowLevelLock`, for one, waits on a futex, which a Darwin kernel does not have. `flake.nix` pins each runtime's managed linux-x64 and osx-arm64 runtime packs, and the devshell exposes them as `$DOTNET_LINUX_FRAMEWORK_DIR_NET10` and `$DOTNET_OSX_FRAMEWORK_DIR_NET10` (and `$DOTNET_LINUX_FRAMEWORK_DIR_NET11`, `$DOTNET_OSX_FRAMEWORK_DIR_NET11`).

**A guest runs on the pack of its emulated kernel's flavour, on every host.** Run it on `FrameworkUnderTest.assembliesFor (GuestFramework.PinnedPackOf platform)`, with the `SimulatedUnixPlatform` its `KernelConfig` names: that takes the runtime under test's pack of the platform's flavour for `Microsoft.NETCore.App`, and no other framework, as the oracle's guests have no other. A guest whose oracle runs it on ASP.NET Core takes `assembliesWithAspNetCoreFor` instead. Where the guest's own directory holds an assembly the pack has too, the one a real host would choose binds. `BoundedRun` refuses a run whose CoreLib is not that pack (`FrameworkUnderTest.assertFlavourServes`), but a test that calls `Program.run` or `Program.prepare` itself is not checked, so `TestFrameworkLocatorRatchet` fails on `GuestFramework.Located` outside the fixtures that run no guest on it, or run one only to check that it is refused. Outside the Nix devshell, which alone names the packs, that framework is the host's and nothing is checked, so a non-Nix checkout runs its guests on the host's flavour of CoreLib, as it always could. `TestLinuxCoreLibFlavour.fs` shows what the flavours change.

The real-runtime oracle runs on a framework installed on the host, so it cannot be the oracle for a foreign flavour: a linux-flavour test compares PawPrint-on-Linux-CoreLib against the host runtime, which is a claim about facts that hold across flavours (an exit code), not a same-image comparison.

## The real-runtime oracle

`RealRuntime.fs` runs a guest on real .NET **as its own process**, on the framework under test through a generated runtimeconfig, and classifies how it terminated. It must stay out of process. In-process, the guest shares every process-global with the test host — including CoreCLR's single latched exit code, which is what a `void` entry point's exit code *is*, so concurrent guests read each other's exit codes — and `Environment.Exit` or `FailFast` in a guest kills the test runner outright. `WoofWare.PawPrint.Performance` keeps a deliberately in-process copy for benchmarking; it is not an oracle and must not become one.

A macOS host may have a socket content filter attached to its kernel (the built-in firewall is one), which changes the errnos of some failing connects. The guests that observe one, which `HostSocketFilter.fs` names, are then reported as skipped, after PawPrint's own run of them has passed; so they are where a sandbox forbids asking. `sysctl net.cfil.active_count` says whether one is attached; measure it beside any socket errno recorded from a Darwin host.

A Unix wait status keeps only the low 8 bits of an exit code, so a guest that fails with 256 would look there like one that succeeded. The oracle therefore reads the whole code from the host's own trace, and a guest may fail by returning any non-zero integer from `Main`. The trace does not carry a code given to `Environment.Exit` or `Environment.ExitCode`, so keep those within 1 to 255.

## Reading the repository

A test that reads a file from the repository at run time must name it in a `FootprintInput` item in `WoofWare.PawPrint.Test.fsproj`, so that it is in the test footprint (`scripts/footprint.py`). CI runs the suite in a checkout holding only that footprint, so an undeclared read fails there. Fail on a missing file rather than skipping it: a read that tolerates absence, such as listing a directory and checking each file in it, passes vacuously in that checkout instead.

## Memory

The test host runs with its GC heap capped at 8 GiB (`System.GC.HeapHardLimit` in both test `.fsproj`s, asserted by each project's `TestGcHeapHardLimit.fs`). Unbounded, the suite's peak RSS exceeds what a 16 GB CI runner has, and the OOM killer reaps the test host mid-run, which reports only "Test host process crashed" with no stderr. The cap is absolute rather than a fraction of the machine so that several concurrent test runs on one machine stay bounded too.

What fills that heap is mostly parsed images. `Assembly.readFile` keeps every parse it makes until the test host exits, and a parse is many times the size of its image: one of CoreLib takes over a hundred megabytes. So read an image through it only if other fixtures read the same one:

* A test that sweeps many images reads each with `Assembly.read` and disposes it before the next.
* A test that needs an image nobody else reads makes a small one. `StubCoreLib` is for a test that needs a CoreLib only for its name and version.
* A test that needs just any real image, or any F# one, takes one that is small and already read, such as `WoofWare.PawPrint.Domain`. The test assembly itself is far larger than any assembly of the framework.
