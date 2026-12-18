---
name: profiling
description: How to find out where the interpreter's time or allocation goes, and what a slow guest is doing, without misreading the result. Covers which entry point to profile, why dotnet-trace does not start in the devshell, its profile names on macOS, how to read the speedscope file it writes (a wrong parser looks like an empty collection), and sampling guest frames per interpreter step. Use when a guest is slow under PawPrint, before optimising the interpreter, or when a dotnet-trace collection comes back empty or says everything is in one frame.
---

# Profiling PawPrint

A slow guest raises two different questions, and each needs its own tool.

* **What is the guest doing?** Which guest methods the interpreter is spending its steps in. `dotnet-trace` cannot say: it sees the interpreter's frames, and every guest method looks the same from there. Sample guest frames per step (last section).
* **Why does each step cost what it does?** Which interpreter code the host's time and allocation go to. That is `dotnet-trace`.

Neither answers the other's question, and a slow guest usually needs both: the first names the guest loop, the second names what the interpreter does for each turn of it.

## What to run under the profiler

Profile the `--profile` entry point of `WoofWare.PawPrint.Performance` (its docstring, on `profile` in `WoofWare.PawPrint.Performance/Program.fs`, says what the arguments are), not a BenchmarkDotNet run. BenchmarkDotNet starts a child process for each benchmark, so a profiler attached to the process you launched watches a host that does none of the work.

Build it in Release first. Varying the guest iteration count separates startup (loading CoreLib, running its static constructors, reaching `Main`) from steady-state interpretation: a change to the instruction loop is diluted by whatever share startup has at the count you measured.

## Starting dotnet-trace in the devshell

`dotnet-trace` is not in the devshell; it is a global tool (`dotnet tool install --global dotnet-trace`), found under `~/.dotnet/tools`. Launched from inside `nix develop` it fails with "You must install .NET to run this application" and ".NET location: Not found", because the devshell's `dotnet` is not where the tool's launcher looks. Point it there:

```bash
export DOTNET_ROOT="$(dirname "$(readlink -f "$(which dotnet)")")"
~/.dotnet/tools/dotnet-trace collect --profile dotnet-sampled-thread-time --format speedscope -o cpu.nettrace -- \
    dotnet WoofWare.PawPrint.Performance/bin/Release/net10.0/WoofWare.PawPrint.Performance.dll --profile stack 4096 20
```

The profile names are not the ones older documentation gives, and `dotnet-trace list-profiles` is the authority. With version 9.0.661903 on macOS:

* `dotnet-sampled-thread-time` samples thread stacks, for where time goes.
* `gc-verbose` samples allocations, for where allocation comes from.
* `cpu-sampling` and `thread-time` belong to `collect-linux` and are not available to `collect`.

## Reading the speedscope file

`--format speedscope` writes a speedscope JSON file beside the trace. Four things about a `dotnet-sampled-thread-time` file each make a correct collection look wrong.

1. **Every profile is `"type": "evented"`, not `"sampled"`.** It is a list of open and close events (`"O"` and `"C"`, each with a frame index and an `at` time), with no `samples` or `weights` arrays. An analyser written for the sampled shape finds nothing, reports a total of zero, and looks exactly like a collection that failed.
2. **There is one profile per thread, and only one of them is the interpreter.** In the runs measured it was the first and had far more events than any other; the rest were thread-pool workers parked in `LowLevelLifoSemaphore`. Summing all of them buries the interpreter under idle waiting.
3. **The leaf of every stack is a pseudo-frame**, `CPU_TIME` or `UNMANAGED_CODE_TIME`, never a method. Self time has to be attributed to the deepest real frame beneath it, or the whole profile reads as two frames. <!-- external: CPU_TIME UNMANAGED_CODE_TIME -->
4. **The deepest real frame is then mostly `Thread.PollGCWorker`** (73% of the interpreter thread in one run). That frame runs when the runtime has asked the thread to stop, which is what the sampler does in order to take a sample, so its share describes the sampler. Read the frames beneath it for where the thread was. <!-- external: Thread.PollGCWorker -->

**A `gc-verbose` speedscope file cannot rank allocation sites.** Its events are allocation samples, but the converter gives each one the time until the next, and merges consecutive samples whose stacks are identical into a single leaf. So neither time nor a count of leaves measures allocation: 200 MB allocated from one call site came out as 7 leaves, and the same amount split between two alternating call sites as 219. Use the file to learn which stacks allocate at all. To compare them, measure allocation directly, as below, or count the allocation events in the trace itself.

A sampled breakdown that contradicts what you expected is worth checking a second way before acting on it: `Stopwatch` timers and `GC.GetAllocatedBytesForCurrentThread` around the phases in question, behind a temporary switch, measure time and allocation without the sampler or the converter in the way.

## What the guest is doing: sample guest frames by step

There is no built-in guest profiler. The technique is a temporary patch, not something to commit:

* The step loop of the command-line app is `pump` in `WoofWare.PawPrint.App/Program.fs`. Each `Program.ProgramStepOutcome.InstructionStepped` it receives carries the new state and the thread that ran.
* Count those, and on every N-th record that thread's frames. In the state's `ThreadState` map, `ThreadState.liveFrames` gives the thread's frames by `FrameId`; `ActiveMethodState` names the innermost; each frame's `ReturnState` gives `JumpTo`, its caller's frame; and a frame's `ExecutingMethod` prints as assembly, type and method.
* Make N a prime such as 997, so that a guest loop whose length divides N is not sampled at the same instruction every time.
* Histogram the leaf method, and separately the innermost frame from the assembly you care about, since the leaf is usually deep in CoreLib.

Because it counts steps and not time, the histogram is the same on a loaded machine as on an idle one, which a wall-clock sample is not.
