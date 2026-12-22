# Fuzzing over the scheduler

PawPrint is a single-threaded deterministic IL emulator.
It advances one thread at a time, one IL instruction at a time.

The default thread scheduler (leaving `HostConfig.PctSeed` at its default of `None`) is a simple round-robin scheduler.
Alternatively, by setting `PctSeed = Some 3uL` on the `HostConfig` you hand to `Program.run`, you get a [Probabilistic Concurrency Testing](https://www.microsoft.com/en-us/research/wp-content/uploads/2016/02/asplos277-pct.pdf) (PCT) scheduler.
We'll discuss PCT only, because that's how you fuzz.

## How to do it

See [How to run a program](./run-a-program.md) for instructions on running a program.
The important thing you need to change to perform fuzzing is simply to set `PctSeed = Some myFavouriteNumber` on the `HostConfig`; for example, `Some 0uL`.

By calling `Program.run` many times with different seeds, you can observe different thread execution orders.
Replaying a given seed is always deterministic, as long as the rest of the `HostConfig` is the same.

A seed can only find a bug if your program shows that something went wrong: by exiting with a nonzero code, say, or throwing an exception which nothing catches, or deadlocking.

PawPrint's own tests do this, in [TestRaces.fs](../../WoofWare.PawPrint.Test/TestRaces.fs) and [TestConcurrencyBugs.fs](../../WoofWare.PawPrint.Test/TestConcurrencyBugs.fs).

[WoofWare.PawPrint.App](../../WoofWare.PawPrint.App/Program.fs) takes the seed on its command line, as `--seed 0`.

All a seed does is choose between threads which are ready to run at the same moment, so there are bugs which a seed alone will rarely or never find.
The next two sections say what else to change, and the one after says how to get through many seeds quickly.
The F# in them continues the example in [How to run a program](./run-a-program.md).

## Give the guest several processors

By default the guest sees a machine with one processor, and .NET behaves differently on one:

* The thread pool aims to have as many threads as there are processors. With one, the bodies of two `Task.Run`s tend to run one after the other on the same thread, where they cannot race.
* Locks and other synchronisation primitives do not spin before they block.

So give the guest several, unless you know that it will only ever run on one.
(This does not work yet for guests on .NET 11: see the end of this section.)

```fsharp
/// `guest`, on a machine with `count` processors.
let withProcessors (count : int) (guest : GuestConfig) : GuestConfig =
    { guest with
        Kernel =
            { guest.Kernel with
                ProcessorCount = count
            }
    }
```

For example, this program loses an increment if its two tasks interleave in the wrong way:

```csharp
static int counter;

static void Work()
{
    for (int i = 0; i < 400; i++) { counter++; }
}

static int Main()
{
    Task.WaitAll(Task.Run(Work), Task.Run(Work));
    return counter == 800 ? 0 : 1;
}
```

On .NET 10, none of the 60 seeds from 0 to 59 made it return 1 with one processor, and 13 of them did with four.

PawPrint still runs only one thread at a time, however many processors the guest sees.
Threads which the guest starts with `new Thread` can race on one processor too.

To set the count from the command line, set `DOTNET_PROCESSOR_COUNT` in the environment of `WoofWare.PawPrint.App`, which passes its environment on to the guest.
That changes the count which .NET goes by, but not the machine: every thread still runs on the same processor, as a guest which asks can tell.

As of December 2026, PawPrint throws an exception saying `invalid mul operation` when a .NET 11 guest has more than one processor and its threads compete for a lock.
The thread pool's own threads do that, so nearly every run of the program above stops.
Until that is fixed, build the guest for .NET 10 if you want to fuzz it with several processors.

## Jitter the clock

The guest's clock advances by 100 nanoseconds for each instruction it executes.
Otherwise it stands still, until every thread is waiting; then it jumps to the end of the earliest wait.
So a timeout rarely fires while another thread has work to do, whatever the seed: `thread.Join(200)` would need the guest to execute two million instructions first.
If your program goes wrong when that happens, seeds alone are unlikely to show it.

`KernelConfig.ClockJitter` makes the clock jump, as though the machine had been busy with something else:

```fsharp
/// `guest`, on a machine whose clock sometimes jumps to the end of a wait, or up to 100 ms past it.
let withClockJitter (jitterSeed : uint64) (guest : GuestConfig) : GuestConfig =
    let maxOvershoot = System.TimeSpan.FromMilliseconds 100.0

    { guest with
        Kernel =
            { guest.Kernel with
                ClockJitter = ClockJitterStrategy.EagerDeadlines (jitterSeed, 0.01, maxOvershoot.Ticks)
            }
    }
```

* The seed is separate from `PctSeed`, so you can vary either while keeping the other fixed.
* The second argument is the probability of a jump before each instruction, while some thread is waiting with a timeout. Keep it small: a jump takes away the time in which the other threads would have run.
* Each jump goes to the end of one of the waits in progress, picked at random. The third argument is how far past it the clock may land, in ticks of 100 nanoseconds. With 0, a wait which is the only one in progress never lasts longer than it asked to, which hides bugs in code which relies on that. A few times your program's own timeouts is a useful size.

[TestClockJitterFindsBugs.fs](../../WoofWare.PawPrint.Test/TestClockJitterFindsBugs.fs) has a program which goes wrong if a timeout fires at all, and one which goes wrong only if it fires late.
Without jitter, none of 512 seeds finds either bug.

## Try many seeds quickly

Until two threads are first ready to run at the same moment, there is nothing for a seed to choose, so every seed starts in the same way.
`Program.runToFirstFork` runs the guest up to that point, and `Program.resumeFork` continues it from there with a seed of your choice.
The result is exactly what `Program.run` would have given you with that seed, but starting .NET, which is most of the work in a small program, is done only once.

```fsharp
/// Runs `prepared` until it ends or deadlocks, and says how it did.
let rec finish
    (loggerFactory : ILoggerFactory)
    (logger : ILogger)
    (prepared : Program.PreparedProgram)
    : Result<int, string>
    =
    match Program.stepPrepared loggerFactory logger prepared with
    | Program.ProgramStepOutcome.InstructionStepped (prepared, _, _, _)
    | Program.ProgramStepOutcome.WorkerTerminated (prepared, _) -> finish loggerFactory logger prepared
    | Program.ProgramStepOutcome.Completed outcome -> ending outcome
    | Program.ProgramStepOutcome.Deadlocked (_, stuckThreads) -> Error $"deadlocked: %s{stuckThreads}"

/// How the guest program at `dllPath` ends with each of `seeds`.
let sweep
    (loggerFactory : ILoggerFactory)
    (dllPath : string)
    (guest : GuestConfig)
    (seeds : uint64 list)
    : (uint64 * Result<int, string>) list
    =
    let logger = loggerFactory.CreateLogger "Sweep"
    use peImage = new FileStream (dllPath, FileMode.Open, FileAccess.Read)

    match Program.runToFirstFork loggerFactory (Some dllPath) peImage guest with
    | Program.PrefixOutcome.ForkedAt snapshot ->
        // The snapshot is immutable, so any number of seeds can continue from it at once.
        seeds
        |> Array.ofList
        |> Array.Parallel.map (fun seed ->
            let prepared = Program.resumeFork loggerFactory (Some seed) snapshot
            seed, finish loggerFactory logger prepared
        )
        |> List.ofArray
    // Two threads were never ready to run at once, so the seed makes no difference.
    | Program.PrefixOutcome.NeverForked (RunEnd.Ended outcome) ->
        let result = ending outcome
        seeds |> List.map (fun seed -> seed, result)
    | Program.PrefixOutcome.DeadlockedBeforeFork stuckThreads ->
        seeds |> List.map (fun seed -> seed, Error $"deadlocked: %s{stuckThreads}")
```

`sweep` takes a `GuestConfig`, which is everything in a `HostConfig` but the seed.
The clock jitter is part of it, so sweep again for each jitter seed you want to try.
For example, this runs the guest with 100 seeds on four processors:

```fsharp
let hundredSeeds (loggerFactory : ILoggerFactory) (dllPath : string) : (uint64 * Result<int, string>) list =
    let guest = guestConfig loggerFactory dllPath [] |> withProcessors 4
    sweep loggerFactory dllPath guest [ 0uL .. 99uL ]
```

To look at one of the runs more closely, give its seed and the same `GuestConfig` to `Program.run`.

PawPrint throws an exception if the guest does something which it has not implemented, and that stops the sweep.

## Effectiveness

Weirdly effective!

When I first tested this, over the seeds 0-49, [ReadWriteRace.cs](../../WoofWare.PawPrint.Test/sources/ReadWriteRace.cs) observed an exit code 0 with count 32, and exit code 1 with count 18.
That is much closer than I was expecting to 50/50 at exhibiting the two possible outcomes of that program.

## Description of the scheduling algorithm

The PCT scheduling algorithm as implemented in PawPrint is roughly as follows.

Every running thread has a "priority", drawn randomly from `[0,1)`.

Some IL ops are known to be uninteresting (like `Pop`, which has no observable side-effects on any other thread); some are extremely interesting (like `Stfld`, which mutates program-global state and is therefore very visible to other threads).

Repeatedly:

* Find the highest-priority thread, and observe its pending IL op.
* With a probability of 1% if the op is extremely interesting, less if it is less interesting, and 0 if it is known to be uninteresting, do the following:
  * assign the current thread a new priority, drawn at random from `[0, 1)`.
* Select the highest-priority thread and execute its next IL op.

The overall effect is that if we're currently choosing to execute a thread, and its operation is uninteresting, we usually won't reassign its priority and so we will continue to execute it, until it hits an interesting op.
On the other hand, if its operation is interesting, then we're more likely to reassign the current thread's priority, and that gives it a higher chance of being demoted in priority.
