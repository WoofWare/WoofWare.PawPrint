namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open Microsoft.Extensions.Logging.Abstractions
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// The settings and the seed sweep which `docs/user/fuzz-over-thread-scheduler.md` shows, each used on
/// a guest which shows its effect.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
// Runs guests with many seeds. `Explicit` keeps that out of a bare `dotnet test`, and CI selects the
// fixture by its category. See AGENTS.md.
[<Category("Guest")>]
[<Explicit>]
module TestUserGuideSweeps =

    /// The guest configuration which the documents would make for a Linux machine.
    let private linux () : GuestConfig =
        UserGuide.guestConfig NullLoggerFactory.Instance (UserGuideGuest.runtimeDirs SimulatedUnixPlatform.linuxX64) []

    /// How the guest `source` ends with each of `seeds`, on the machine that `configure` makes.
    let private sweep
        (configure : GuestConfig -> GuestConfig)
        (seeds : uint64 list)
        (source : string)
        : (uint64 * Result<int, string>) list
        =
        UserGuideGuest.withDll
            source
            (fun dll -> UserGuide.sweep NullLoggerFactory.Instance dll (linux () |> configure) seeds)

    [<Test>]
    let ``sweep finds a race, and Program.run repeats what it found`` () : unit =
        let source =
            """
using System.Threading;

class Guest
{
    static int counter;

    static void Work()
    {
        for (int i = 0; i < 60; i++) { counter++; }
    }

    static int Main()
    {
        var threads = new[] { new Thread(Work), new Thread(Work) };
        foreach (var thread in threads) { thread.Start(); }
        foreach (var thread in threads) { thread.Join(); }
        return counter == 120 ? 0 : 1;
    }
}
"""

        UserGuideGuest.withDll
            source
            (fun dll ->
                let guest = linux ()
                let seeds = [ 0UL .. 63UL ]
                let endings = UserGuide.sweep NullLoggerFactory.Instance dll guest seeds

                endings |> List.map fst |> shouldEqual seeds

                endings
                |> List.map snd
                |> List.distinct
                |> List.sort
                |> shouldEqual [ Ok 0 ; Ok 1 ]

                let racing = endings |> List.find (fun (_, ending) -> ending = Ok 1) |> fst
                use peImage = File.OpenRead dll

                let hostConfig =
                    {
                        Guest = guest
                        PctSeed = Some racing
                    }

                Program.run NullLoggerFactory.Instance (Some dll) peImage hostConfig
                |> UserGuide.ending
                |> shouldEqual (Ok 1)
            )

    /// The guest has one thread, so this is also the case in which a seed has nothing to choose.
    [<Test>]
    let ``withProcessors sets the number of processors the guest sees`` () : unit =
        "class Guest { static int Main() { return System.Environment.ProcessorCount; } }"
        |> sweep (UserGuide.withProcessors 4) [ 0UL ; 1UL ]
        |> shouldEqual [ 0UL, Ok 4 ; 1UL, Ok 4 ]

    [<Test>]
    let ``withClockJitter reaches a timeout which no seed reaches without it`` () : unit =
        let source =
            """
using System.Threading;

class Guest
{
    static int done;

    static int Main()
    {
        var worker = new Thread(() => { for (int i = 0; i < 1000; i++) { done++; } });
        worker.Start();
        // Ignores whether the worker finished or the time ran out.
        worker.Join(200);
        return done == 1000 ? 0 : 1;
    }
}
"""

        source
        |> sweep id [ 0UL .. 3UL ]
        |> List.map snd
        |> List.distinct
        |> shouldEqual [ Ok 0 ]

        [ 0UL .. 2UL ]
        |> List.collect (fun jitterSeed -> source |> sweep (UserGuide.withClockJitter jitterSeed) [ 0UL ])
        |> List.map snd
        |> shouldContain (Ok 1)

    /// The first deadlocks before two threads were ever ready to run at once, and the second after.
    [<TestCase("new ManualResetEvent(false).WaitOne();")>]
    [<TestCase("var worker = new Thread(() => new ManualResetEvent(false).WaitOne()); worker.Start(); worker.Join();")>]
    let ``sweep reports a deadlock`` (body : string) : unit =
        let source =
            $"using System.Threading; class Guest {{ static void Main() {{ %s{body} }} }}"

        let endings = source |> sweep id [ 0UL ; 1UL ]
        endings |> List.map fst |> shouldEqual [ 0UL ; 1UL ]

        for seed, ending in endings do
            match ending with
            | Error description -> description |> shouldContainText "deadlocked"
            | Ok exitCode -> failwith $"with seed %d{seed} the guest should have deadlocked, but exited %d{exitCode}"
