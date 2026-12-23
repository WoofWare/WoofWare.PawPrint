namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// A guest whose `SynchronizationContext` has asked to do its thread's waits
/// (`SetWaitNotificationRequired`), and which then has to wait in a `Monitor` call. Real .NET calls the
/// context's `Wait` override. .NET 11's `Monitor` is managed code, which does so under PawPrint too;
/// PawPrint's own implementation of .NET 10's cannot, and refuses to wait.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestMonitorWaitNotification =

    /// Exits with 0 if the context was told of a wait during `call`, for which another thread keeps
    /// the lock on `Gate` until then.
    let private source (call : string) : string =
        $$"""
using System;
using System.Threading;

public class NotifiedContext : SynchronizationContext
{
    public static int Waits;

    public NotifiedContext()
    {
        SetWaitNotificationRequired();
    }

    public override int Wait(IntPtr[] waitHandles, bool waitAll, int millisecondsTimeout)
    {
        Interlocked.Increment(ref Waits);
        return WaitHelper(waitHandles, waitAll, millisecondsTimeout);
    }
}

public class Program
{
    static readonly object Gate = new object();
    static bool held;

    // Gives up after 10 s, so that a context which nothing calls ends the guest rather than hanging it.
    static void KeepGateUntilToldOfAWait()
    {
        lock (Gate)
        {
            Volatile.Write(ref held, true);
            for (int i = 0; i < 1000 && Volatile.Read(ref NotifiedContext.Waits) == 0; i++)
                Thread.Sleep(10);
        }
    }

    static void Contend()
    {
        Thread owner = new Thread(KeepGateUntilToldOfAWait);
        owner.Start();
        while (!Volatile.Read(ref held))
            Thread.Yield();
        SynchronizationContext.SetSynchronizationContext(new NotifiedContext());
    }

    public static int Main()
    {
        {{call}}
        return Volatile.Read(ref NotifiedContext.Waits) > 0 ? 0 : 1;
    }
}
"""

    /// Each call which may wait, with the native which would do the waiting on .NET 10.
    let private calls : Map<string, string * string> =
        [
            "Enter", ("Contend(); Monitor.Enter(Gate); Monitor.Exit(Gate);", "Monitor_Enter_Slowpath")
            "TryEnter",
            ("Contend(); if (Monitor.TryEnter(Gate, 20000)) Monitor.Exit(Gate);", "Monitor_TryEnter_Slowpath")
            "Wait",
            ("SynchronizationContext.SetSynchronizationContext(new NotifiedContext()); lock (Gate) Monitor.Wait(Gate, 10);",
             "Monitor_Wait")
        ]
        |> Map.ofList

    [<TestCase "Enter">]
    [<TestCase "TryEnter">]
    [<TestCase "Wait">]
    let ``a context which asked to do the waiting is called, or the guest is refused`` (call : string) : unit =
        let code, native = calls.[call]
        let name = $"Monitor%s{call}UnderANotifiedContext.cs"
        let image = Roslyn.compile [ source code ]

        match RealRuntime.executeWithRealRuntime [||] image with
        | RealRuntimeResult.NormalExit exitCode -> exitCode |> shouldEqual 0
        | other -> failwith $"%s{name} did not exit normally under the real runtime: %O{other}"

        let _messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", name ]

        use _loggerFactoryResource = loggerFactory
        use peImage = new MemoryStream (image)

        let run () : RunOutcome =
            BoundedRun.runWith
                loggerFactory
                BoundedRun.defaultMaxSteps
                name
                (Some name)
                peImage
                (HostConfig.Default (
                    FrameworkUnderTest.assembliesFor
                        (GuestFramework.PinnedPackOf KernelConfig.Default.UnixPlatform)
                        GuestApplication.InMemory
                ))
            |> ExpectRun.ended

        match FrameworkUnderTest.runtime () with
        | EmulatedRuntime.Net10 ->
            let exn =
                Assert.Throws<GuestFailureException> (fun () -> run () |> ignore<RunOutcome>)

            exn.Message |> shouldContainText native
            exn.Message |> shouldContainText "SetWaitNotificationRequired"
        | EmulatedRuntime.Net11 ->
            match run () with
            | RunOutcome.NormalExit (state, _, _) -> state.LatchedExitCode |> shouldEqual 0
            | other -> failwith $"%s{name} did not exit normally: %O{other}"
