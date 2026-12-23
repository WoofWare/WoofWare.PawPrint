namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// A guest whose thread has to wait in a `Monitor` call under a `SynchronizationContext`. If the
/// context has asked to do its thread's waits (`SetWaitNotificationRequired`), real .NET calls its
/// `Wait` override. .NET 11's `Monitor` is managed code, which does so under PawPrint too; PawPrint's
/// own implementation of .NET 10's cannot, and refuses to wait.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestMonitorWaitNotification =

    /// Exits with 0 if the context, which asked to do its thread's waits if `asks`, was called to do one
    /// during `call`, and with 1 if not.
    let private source (asks : bool) (call : string) : string =
        let ask = if asks then "SetWaitNotificationRequired();" else ""

        $$"""
using System;
using System.Threading;

public class CountingContext : SynchronizationContext
{
    public static int Waits;

    public CountingContext()
    {
        {{ask}}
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
            for (int i = 0; i < 1000 && Volatile.Read(ref CountingContext.Waits) == 0; i++)
                Thread.Sleep(10);
        }
    }

    static void Contend()
    {
        Thread owner = new Thread(KeepGateUntilToldOfAWait);
        owner.Start();
        while (!Volatile.Read(ref held))
            Thread.Yield();
        SynchronizationContext.SetSynchronizationContext(new CountingContext());
    }

    public static int Main()
    {
        {{call}}
        return Volatile.Read(ref CountingContext.Waits) > 0 ? 0 : 1;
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
            ("SynchronizationContext.SetSynchronizationContext(new CountingContext()); lock (Gate) Monitor.Wait(Gate, 10);",
             "Monitor_Wait")
        ]
        |> Map.ofList

    let private realExitCode (name : string) (image : byte[]) : int =
        match RealRuntime.executeWithRealRuntime [||] image with
        | RealRuntimeResult.NormalExit exitCode -> exitCode
        | other -> failwith $"%s{name} did not exit normally under the real runtime: %O{other}"

    let private exitCode (name : string) (image : byte[]) : int =
        let _messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", name ]

        use _loggerFactoryResource = loggerFactory
        use peImage = new MemoryStream (image)

        let outcome =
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

        match outcome with
        | RunOutcome.NormalExit (state, _, _) -> state.LatchedExitCode
        | other -> failwith $"%s{name} did not exit normally: %O{other}"

    [<TestCase "Enter">]
    [<TestCase "TryEnter">]
    [<TestCase "Wait">]
    let ``a context which asked to do the waiting is called, or the guest is refused`` (call : string) : unit =
        let code, native = calls.[call]
        let name = $"Monitor%s{call}UnderAContextThatAsked.cs"
        let image = Roslyn.compile [ source true code ]
        realExitCode name image |> shouldEqual 0

        match FrameworkUnderTest.runtime () with
        | EmulatedRuntime.Net10 ->
            let exn =
                Assert.Throws<GuestFailureException> (fun () -> exitCode name image |> ignore<int>)

            exn.Message |> shouldContainText native
            exn.Message |> shouldContainText "SetWaitNotificationRequired"
        | EmulatedRuntime.Net11 -> exitCode name image |> shouldEqual 0

    [<Test>]
    let ``a context which did not ask to do the waiting is not called`` () : unit =
        let code, _ = calls.["Wait"]
        let name = "MonitorWaitUnderAContextThatDidNotAsk.cs"
        let image = Roslyn.compile [ source false code ]
        realExitCode name image |> shouldEqual 1
        exitCode name image |> shouldEqual 1

    [<Test>]
    let ``a context which asked to do the waiting is not called for a Wait that throws`` () : unit =
        let code =
            "SynchronizationContext.SetSynchronizationContext(new CountingContext()); try { Monitor.Wait(Gate); return 2; } catch (SynchronizationLockException) { }"

        let name = "MonitorWaitNotOwnedUnderAContextThatAsked.cs"
        let image = Roslyn.compile [ source true code ]
        realExitCode name image |> shouldEqual 1
        exitCode name image |> shouldEqual 1
