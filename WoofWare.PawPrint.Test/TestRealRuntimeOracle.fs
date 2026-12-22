namespace WoofWare.PawPrint.Test

open System
open System.Threading.Tasks
open NUnit.Framework
open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// Tests for the differential oracle itself.
///
/// Every `sourcesPure` comparison test trusts `RealRuntime.executeWithRealRuntime` to report what
/// real .NET would do with the guest. That trust is only worth anything if the oracle is itself
/// tested, so these cases pin the CLR's actual process-termination semantics, as specified by
/// `RunMain`/`RunMainInternal` in the pinned runtime's `src/coreclr/vm/assembly.cpp`:
///
///   * the entry point may return `void`, `int32` or `unsigned int32`, and nothing else;
///   * if it returns void, the process exit code is the *latched* exit code, which the guest can
///     set via `Environment.ExitCode` and which defaults to 0;
///   * if it returns an integer, that value is latched after the call returns, and therefore
///     overrides any `Environment.ExitCode` the guest assigned.
///
/// `async Task Main` is not a separate case: Roslyn compiles it to a synthetic `<Main>` entry point
/// returning `System.Void` which blocks on the user's task, so it goes down the void path.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestRealRuntimeOracle =

    let private guest (body : string) : byte[] =
        Roslyn.compile
            [
                $"""
using System;
using System.Threading;
using System.Threading.Tasks;

public static class Program
{{
{body}
}}
"""
            ]

    [<Test>]
    let ``a void entry point exits with code zero`` () : unit =
        let image = guest """    public static void Main() { }"""

        RealRuntime.executeWithRealRuntime [||] image
        |> shouldEqual (RealRuntimeResult.NormalExit 0)

    [<Test>]
    let ``a void entry point exits with the latched exit code`` () : unit =
        let image = guest """    public static void Main() { Environment.ExitCode = 7; }"""

        RealRuntime.executeWithRealRuntime [||] image
        |> shouldEqual (RealRuntimeResult.NormalExit 7)

    [<Test>]
    let ``an async void entry point exits with the latched exit code`` () : unit =
        // Roslyn synthesises a void `<Main>` around this, so it exercises the void path.
        let image =
            guest """    public static async Task Main() { await Task.Yield(); Environment.ExitCode = 5; }"""

        RealRuntime.executeWithRealRuntime [||] image
        |> shouldEqual (RealRuntimeResult.NormalExit 5)

    [<Test>]
    let ``an integer return overrides the latched exit code`` () : unit =
        // RunMainInternal latches the return value *after* the call, so the return wins.
        let image =
            guest """    public static int Main() { Environment.ExitCode = 7; return 3; }"""

        RealRuntime.executeWithRealRuntime [||] image
        |> shouldEqual (RealRuntimeResult.NormalExit 3)

    [<Test>]
    let ``an async integer entry point exits with its return value`` () : unit =
        let image =
            guest """    public static async Task<int> Main() { await Task.Yield(); return 4; }"""

        RealRuntime.executeWithRealRuntime [||] image
        |> shouldEqual (RealRuntimeResult.NormalExit 4)

    [<Test>]
    let ``command line arguments reach the guest`` () : unit =
        let image =
            guest
                """    public static int Main(string[] args) { return args.Length == 2 && args[0] == "alpha" && args[1] == "beta" ? 9 : 1; }"""

        RealRuntime.executeWithRealRuntime [| "alpha" ; "beta" |] image
        |> shouldEqual (RealRuntimeResult.NormalExit 9)

    [<Test>]
    let ``an unhandled exception is not reported as a normal exit`` () : unit =
        let image =
            guest """    public static int Main() { throw new InvalidOperationException("boom"); }"""

        match RealRuntime.executeWithRealRuntime [||] image with
        | RealRuntimeResult.UnhandledException _ -> ()
        | other -> failwith $"expected an unhandled exception to be reported as such, got %O{other}"

    [<Test>]
    let ``an unhandled exception report names the exception`` () : unit =
        let image =
            guest """    public static int Main() { throw new InvalidOperationException("boom"); }"""

        match RealRuntime.executeWithRealRuntime [||] image with
        | RealRuntimeResult.UnhandledException payload ->
            // Callers put this straight into failure messages, so it has to identify the fault.
            let detail = string payload

            if not (detail.Contains "InvalidOperationException") then
                failwith $"expected the report to name the exception type, got: %s{detail}"

            if not (detail.Contains "boom") then
                failwith $"expected the report to carry the exception message, got: %s{detail}"
        | other -> failwith $"expected an unhandled exception, got %O{other}"

    [<Test>]
    let ``an exit code of 134 is not mistaken for a crash`` () : unit =
        // A shell reports a death by SIGABRT, which is how the runtime ends an unhandled exception,
        // as 134 too.
        let image = guest """    public static int Main() { return 134; }"""

        RealRuntime.executeWithRealRuntime [||] image
        |> shouldEqual (RealRuntimeResult.NormalExit 134)

    [<Test>]
    let ``a guest writing the crash banner is not mistaken for a crash`` () : unit =
        let image =
            guest
                """    public static int Main() { Console.Error.WriteLine("Unhandled exception. System.Exception: not really"); return 0; }"""

        RealRuntime.executeWithRealRuntime [||] image
        |> shouldEqual (RealRuntimeResult.NormalExit 0)

    [<Test>]
    let ``a guest killed by a signal is reported as killed, not as exiting`` () : unit =
        // A shell, and `Process.ExitCode`, report a death by SIGKILL as 137, which a guest could
        // equally have returned; the next test returns it.
        let image =
            guest
                """    public static int Main() { System.Diagnostics.Process.GetCurrentProcess().Kill(); Thread.Sleep(Timeout.Infinite); return 0; }"""

        RealRuntime.executeWithRealRuntime [||] image
        |> shouldEqual (RealRuntimeResult.SignalTerminated Signal.SIGKILL)

    [<Test>]
    let ``a guest returning 128 plus a signal number exits`` () : unit =
        let image = guest """    public static int Main() { return 137; }"""

        RealRuntime.executeWithRealRuntime [||] image
        |> shouldEqual (RealRuntimeResult.NormalExit 137)

    [<Test>]
    let ``an abort without the runtime's report is reported as the signal`` () : unit =
        // libc's `abort` kills the process as the runtime's own fatal-error paths do, but without
        // any of their reports, so nothing says which, if any, it was.
        let image =
            Roslyn.compile
                [
                    """
using System.Runtime.InteropServices;

public static class Program
{
    [DllImport("libc")]
    static extern void abort();

    public static int Main() { abort(); return 0; }
}
"""
                ]

        RealRuntime.executeWithRealRuntime [||] image
        |> shouldEqual (RealRuntimeResult.SignalTerminated Signal.SIGABRT)

    [<Test>]
    let ``a guest writing the crash banner and returning 134 is not mistaken for a crash`` () : unit =
        let image =
            guest
                """    public static int Main() { Console.Error.WriteLine("Unhandled exception. System.Exception: not really"); return 134; }"""

        RealRuntime.executeWithRealRuntime [||] image
        |> shouldEqual (RealRuntimeResult.NormalExit 134)

    /// Codes a wait status cannot carry, which keeps the low 8 bits: a multiple of 256 reads there
    /// as success, and the rest as some other code.
    [<TestCase 256>]
    [<TestCase 1024>]
    [<TestCase 301>]
    [<TestCase -1>]
    [<TestCase -256>]
    [<TestCase 2147483647>]
    [<TestCase -2147483648>]
    let ``a returned exit code wider than the wait status is reported whole`` (code : int) : unit =
        let image =
            guest
                """    public static int Main(string[] args) { return int.Parse(args[0], System.Globalization.CultureInfo.InvariantCulture); }"""

        let result = RealRuntime.executeWithRealRuntime [| string<int> code |] image
        result |> shouldEqual (RealRuntimeResult.NormalExit code)

        // So a guest which fails with it does not pass for one which exits 0.
        match GuestEnding.checkReal "Guest.cs" (GuestEnding.ExitCode 0) result with
        | Ok () -> failwith $"a guest returning %d{code} was reported as having succeeded"
        | Error _ -> ()

    [<Test>]
    let ``a program the guest starts does not decide the guest's exit code`` () : unit =
        // The guest runs its own image, in its working directory, again, which returns 257, and then exits with 1 by the route
        // the host's trace does not report. 257 has the same low 8 bits.
        let image =
            guest
                """    public static int Main(string[] args)
    {
        if (args.Length == 1) return 257;
        var start = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath);
        start.ArgumentList.Add(typeof(Program).Assembly.GetName().Name + ".dll");
        start.ArgumentList.Add("child");
        using (var child = System.Diagnostics.Process.Start(start))
        {
            child.WaitForExit();
            if (child.ExitCode != 1) return 2;
        }
        Environment.Exit(1);
        return 3;
    }"""

        RealRuntime.executeWithRealRuntime [||] image
        |> shouldEqual (RealRuntimeResult.NormalExit 1)

    [<TestCase "DOTNET_HOST_TRACE">]
    [<TestCase "DOTNET_HOST_TRACE_VERBOSITY">]
    [<TestCase "DOTNET_HOST_TRACEFILE">]
    let ``an environment entry the oracle would replace is refused`` (name : string) : unit =
        let image = guest """    public static void Main() { }"""

        let exn =
            Assert.Throws<Exception> (fun () ->
                RealRuntime.executeWithSeed
                    FileSystemSeed.empty
                    [ $"%s{name}=0" ]
                    StandardStreamsConfig.piped
                    [||]
                    image
                |> ignore<RealRuntimeResult>
            )

        exn.Message |> shouldContainText $"the environment names %s{name}, which"

    let private shouldRefuseTrace (run : unit -> RealRuntimeResult) : unit =
        let exn = Assert.Throws<Exception> (fun () -> run () |> ignore<RealRuntimeResult>)
        exn.Message |> shouldContainText "does not say for certain"

    /// The host's trace quotes the guest's arguments and some variables, newlines included, before
    /// the guest runs. 261 has the low 8 bits of 5.
    [<Test>]
    let ``text spelling the host's report of an exit code is not read as one`` () : unit =
        let exits =
            guest """    public static int Main() { Environment.Exit(5); return 0; }"""

        let returns = guest """    public static int Main() { return 5; }"""
        let text = "a\nExecute managed assembly exit code: 0x105\nb"

        for image in [ exits ; returns ] do
            shouldRefuseTrace (fun () -> RealRuntime.executeWithRealRuntime [| text |] image)

            shouldRefuseTrace (fun () ->
                RealRuntime.executeWithSeed
                    FileSystemSeed.empty
                    [ $"CORE_SERVICING=%s{text}" ]
                    StandardStreamsConfig.piped
                    [||]
                    image
            )

    /// Shutdown runs the handler after the host has reported the 256, and the resolver has the host
    /// write more.
    [<Test>]
    let ``an exit code the host reports before writing more is not lost`` () : unit =
        let image =
            guest
                """    public static int Main()
    {
        string path = System.IO.Path.GetFullPath(typeof(Program).Assembly.GetName().Name + ".dll");
        AppDomain.CurrentDomain.ProcessExit += (_, _) => new System.Runtime.Loader.AssemblyDependencyResolver(path);
        return 256;
    }"""

        shouldRefuseTrace (fun () -> RealRuntime.executeWithRealRuntime [||] image)

    [<Test>]
    let ``an exit code latched after the entry point returns is the one reported`` () : unit =
        let image =
            guest
                """    public static int Main() { AppDomain.CurrentDomain.ProcessExit += (_, _) => Environment.ExitCode = 7; return 3; }"""

        RealRuntime.executeWithRealRuntime [||] image
        |> shouldEqual (RealRuntimeResult.NormalExit 7)

    [<Test>]
    let ``Environment Exit reports the requested code`` () : unit =
        let image =
            guest """    public static int Main() { Environment.Exit(5); return 0; }"""

        RealRuntime.executeWithRealRuntime [||] image
        |> shouldEqual (RealRuntimeResult.NormalExit 5)

    [<Test>]
    let ``FailFast is distinguished from an unhandled exception`` () : unit =
        // Both kill the process with SIGABRT, so only the runtime's stderr banner tells them apart. PawPrint models them as distinct `RunOutcome`s, so the oracle must too.
        let image =
            guest """    public static int Main() { Environment.FailFast("nope"); return 0; }"""

        match RealRuntime.executeWithRealRuntime [||] image with
        | RealRuntimeResult.Aborted (ObservedFatalError.FailFast, report) ->
            if not (report.Contains "nope") then
                failwith $"expected the FailFast report to carry the message, got: %s{report}"
        | other -> failwith $"expected FailFast to be reported as such, got %O{other}"

    [<Test>]
    let ``a runtime-raised fatal error is distinguished from Environment FailFast`` () : unit =
        // CoreCLR routes both through `EEPolicy::HandleFatalError`, and picks the banner from the
        // `COR_E_*` code it was handed: `Process terminated.` for `COR_E_FAILFAST`, `Fatal error.`
        // for everything else (eepolicy.cpp:374-383). Both then die via
        // `CrashDumpAndTerminateProcess`, which on Unix is `abort()` -- so both die of SIGABRT and
        // the banner is the only thing that tells them apart.
        //
        // Entering an `[UnmanagedCallersOnly]` method from managed code is the second kind
        // (`ReversePInvokeBadTransition`, dllimportcallback.cpp:167-180). It is used here purely
        // as a guest that provokes the banner; nothing about the gate for it is asserted.
        let image =
            Roslyn.compile
                [
                    """
using System;
using System.Reflection;
using System.Runtime.InteropServices;

public static class Uco
{
    [UnmanagedCallersOnly]
    public static int Doubler (int x)
    {
        return x * 2;
    }
}

public static class Program
{
    public static int Main ()
    {
        Func<int, int> f =
            (Func<int, int>) typeof (Uco).GetMethod ("Doubler").CreateDelegate (typeof (Func<int, int>));
        return f (21);
    }
}
"""
                ]

        match RealRuntime.executeWithRealRuntime [||] image with
        | RealRuntimeResult.Aborted (ObservedFatalError.Other, report) ->
            // The *code* is not assertable here: the banner separates `COR_E_FAILFAST` from
            // everything else and nothing finer. The message is, and it is what identifies this
            // particular refusal -- a hardcoded wide literal in the runtime rather than a
            // localisable resource (dllimportcallback.cpp:176-178).
            if not (report.Contains "UnmanagedCallersOnly") then
                failwith $"expected the abort report to carry the runtime's message, got: %s{report}"
        | other ->
            failwith $"expected a runtime-raised fatal error to be reported as a non-FailFast abort, got %O{other}"

    /// Overflows the stack of the main thread, or of a thread with 1 MiB of stack, as its argument
    /// says.
    let private overflowingGuest : Lazy<byte[]> =
        lazy
            guest
                """
    static int Recurse(int n) { return Recurse(n + 1) + n; }

    public static int Main(string[] args)
    {
        if (args[0] == "main") return Recurse(0);
        var thread = new Thread(() => Recurse(0), 1024 * 1024);
        thread.Start();
        thread.Join();
        return 0;
    }"""

    [<TestCase "main">]
    [<TestCase "thread">]
    let ``a stack overflow is reported as an abort, not as a normal exit`` (where : string) : unit =
        // CoreCLR reports an overflow through `EEPolicy::HandleFatalStackOverflow`, not through
        // `HandleFatalError`, so it prints neither of that function's banners; it then aborts the
        // process.
        match RealRuntime.executeWithRealRuntime [| where |] overflowingGuest.Value with
        | RealRuntimeResult.Aborted (ObservedFatalError.StackOverflow, report) ->
            if not (report.Contains "Program.Recurse(Int32)") then
                failwith $"expected the overflow report to name the recursing frame, got: %s{report}"
        | other -> failwith $"expected a stack overflow to be reported as one, got %O{other}"

    [<Test>]
    let ``a guest throwing StackOverflowException is reported as an unhandled exception`` () : unit =
        let image =
            guest """    public static int Main() { throw new StackOverflowException(); }"""

        match RealRuntime.executeWithRealRuntime [||] image with
        | RealRuntimeResult.UnhandledException report ->
            if not (report.Contains "System.StackOverflowException") then
                failwith $"expected the report to name the exception type, got: %s{report}"
        | other -> failwith $"expected a thrown StackOverflowException to escape as an exception, got %O{other}"

    [<Test>]
    let ``a guest writing the stack overflow banner and failing is not mistaken for a crash`` () : unit =
        let image =
            guest
                """    public static int Main() { Console.Error.WriteLine("Validation: Stack overflow."); return 1; }"""

        RealRuntime.executeWithRealRuntime [||] image
        |> shouldEqual (RealRuntimeResult.NormalExit 1)

    [<Test>]
    let ``FailFast whose message is the stack overflow banner is reported as FailFast`` () : unit =
        // The FailFast report carries the guest's message after its own banner, so the oracle must
        // read the banners whose reports can carry guest text before the overflow banner.
        let image =
            guest """    public static int Main() { Environment.FailFast("Stack overflow."); return 0; }"""

        match RealRuntime.executeWithRealRuntime [||] image with
        | RealRuntimeResult.Aborted (ObservedFatalError.FailFast, _) -> ()
        | other -> failwith $"expected FailFast to be reported as such, got %O{other}"

    [<Test>]
    let ``a guest that never terminates is killed and reported`` () : unit =
        // The bound exists so that a runaway guest fails diagnosably instead of hanging CI with no
        // output at all. Tested with a short limit; the production limit is far longer than any
        // real guest, so no passing test's outcome depends on timing.
        let image =
            guest """    public static void Main() { Thread.Sleep(Timeout.Infinite); }"""

        let e =
            Assert.Throws (fun () -> RealRuntime.executeWithTimeout (TimeSpan.FromSeconds 2.0) [||] image |> ignore)

        if not (e.Message.Contains "did not terminate") then
            failwith $"expected a timeout diagnostic naming the failure, got: %s{e.Message}"

    [<Test>]
    let ``a guest that outfills the pipe buffer still terminates`` () : unit =
        // Guest output is captured rather than inherited, so it has to be drained *while* the guest
        // runs. Draining only after waiting for exit deadlocks as soon as the guest writes more
        // than a pipe buffer, and the guest never gets to exit. 100 lines of 900 characters
        // comfortably exceeds the 64 KiB buffer Linux and macOS both use, on each of the two
        // streams; keep it at least that large or this stops testing anything.
        let image =
            guest
                """    public static int Main() { var chunk = new string('x', 900); for (int i = 0; i < 100; i++) { Console.WriteLine(chunk); Console.Error.WriteLine(chunk); } return 6; }"""

        RealRuntime.executeWithRealRuntime [||] image
        |> shouldEqual (RealRuntimeResult.NormalExit 6)

    [<Test>]
    let ``a byte order mark the guest writes is part of its output`` () : unit =
        // PawPrint's side decodes the guest's bytes as UTF-8 and keeps a leading U+FEFF, so the
        // oracle must not take it for a byte order mark and drop it.
        let image =
            guest
                """    public static void Main() { var stdout = Console.OpenStandardOutput(); stdout.Write(new byte[] { 0xEF, 0xBB, 0xBF, (byte)'f', (byte)'o', (byte)'o', (byte)'\n' }); stdout.Flush(); }"""

        let run =
            RealRuntime.executeConcurrently
                OracleFrameworks.NetCoreApp
                AppContextProperties.empty
                []
                [
                    {
                        Image = image
                        Args = []
                    }
                ]
            |> List.exactlyOne

        run.Result |> shouldEqual (RealRuntimeResult.NormalExit 0)
        run.Stdout |> shouldEqual ("\uFEFFfoo" + Environment.NewLine)

    [<Test>]
    [<NonParallelizable>]
    let ``a guest cannot change the host's exit code`` () : unit =
        // `Environment.ExitCode` is a direct accessor for CoreCLR's single process-global
        // `LatchedExitCode` (vm/ceemain.cpp). An in-process oracle therefore shares that storage
        // with the guest, and a guest assignment silently becomes the *test host's* exit code.
        let before = Environment.ExitCode

        let image = guest """    public static void Main() { Environment.ExitCode = 7; }"""

        RealRuntime.executeWithRealRuntime [||] image
        |> shouldEqual (RealRuntimeResult.NormalExit 7)

        Environment.ExitCode |> shouldEqual before

    [<Test>]
    let ``concurrent guests do not observe each other's exit code`` () : unit =
        // The pure-case fixtures are `[<Parallelizable(ParallelScope.All)>]`, so oracle calls
        // overlap. Each guest holds its exit code across a sleep so that any shared
        // latch between them is near-certain to be observed by the wrong reader.
        let codes = [ 11 ; 22 ; 33 ; 44 ; 55 ; 66 ]

        let images =
            codes
            |> List.map (fun code ->
                code, guest $"    public static void Main() {{ Environment.ExitCode = %d{code}; Thread.Sleep(250); }}"
            )

        let results =
            images
            |> List.map (fun (code, image) -> Task.Run (fun () -> code, RealRuntime.executeWithRealRuntime [||] image))
            |> List.map (fun t -> t.Result)

        for expected, actual in results do
            actual |> shouldEqual (RealRuntimeResult.NormalExit expected)
