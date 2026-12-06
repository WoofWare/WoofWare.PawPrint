using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;

// A thrown exception's trace is rendered when `Exception.StackTrace` is read, by CoreLib's
// `new StackTrace(this, fNeedFileInfo: true).ToString(TraceFormat.Normal)` (Exception.cs), and the
// raise leaves `_stackTraceString` null. So each read renders afresh, and the text carries
// `StackTrace.ToString`'s display policy: frames marked `[StackTraceHidden]` are dropped, an async
// state machine's `MoveNext` is named by the method the guest wrote, and the "End of stack trace
// from previous location" boundary is not printed after an async state machine's frame.
//
// Trace text is not compared whole: real .NET appends " in file:line" where it finds a PDB.
// Everything below is a substring, or the absence of one.
//
// Returns 0 on success, or the number of the first check that failed.
class StackTraceRenderedOnRead
{
    const string Boundary = "--- End of stack trace from previous location ---";

    static bool Contains(string haystack, string needle) =>
        haystack.IndexOf(needle, StringComparison.Ordinal) >= 0;

    static void Thrower()
    {
        throw new InvalidOperationException("boom");
    }

    [StackTraceHidden]
    static void Hidden()
    {
        Thrower();
    }

    static void CallsHidden()
    {
        Hidden();
    }

    static async Task Inner()
    {
        await Task.CompletedTask;
        throw new InvalidOperationException("async boom");
    }

    static int Run()
    {
        Exception caught = null;

        try
        {
            CallsHidden();
            return 1;
        }
        catch (InvalidOperationException e)
        {
            caught = e;
        }

        FieldInfo stackTraceString =
            typeof(Exception).GetField("_stackTraceString", BindingFlags.NonPublic | BindingFlags.Instance);
        if (stackTraceString == null) return 2;

        // The raise records frames, not text.
        if (stackTraceString.GetValue(caught) != null) return 3;

        string first = caught.StackTrace;
        if (first == null) return 4;
        if (!Contains(first, "StackTraceRenderedOnRead.Thrower()")) return 5;
        if (!Contains(first, "StackTraceRenderedOnRead.CallsHidden()")) return 6;

        // `[StackTraceHidden]` drops the frame, though it is not the last.
        if (Contains(first.Replace("CallsHidden()", ""), "Hidden()")) return 7;

        // Reading renders afresh, and still leaves nothing behind.
        string second = caught.StackTrace;
        if (ReferenceEquals(first, second)) return 8;
        if (first != second) return 9;
        if (stackTraceString.GetValue(caught) != null) return 10;

        // `ExceptionDispatchInfo.Throw` is `[StackTraceHidden]`, so a rethrow through it shows the
        // boundary and its caller's frame, not its own.
        string rethrown = null;
        try
        {
            ExceptionDispatchInfo.Capture(caught).Throw();
            return 11;
        }
        catch (InvalidOperationException e)
        {
            rethrown = e.StackTrace;
        }

        if (rethrown == null) return 12;
        if (!Contains(rethrown, Boundary)) return 13;
        if (Contains(rethrown, "ExceptionDispatchInfo.Throw")) return 14;

        // An awaited fault: the frame inside the state machine is named by the async method, and
        // the awaiter's frames, which are `[StackTraceHidden]`, are dropped. The boundary after the
        // state machine's frame is recorded but not printed.
        string awaited = null;
        try
        {
            Inner().GetAwaiter().GetResult();
            return 15;
        }
        catch (InvalidOperationException e)
        {
            awaited = e.StackTrace;
        }

        if (awaited == null) return 16;
        if (!Contains(awaited, "StackTraceRenderedOnRead.Inner()")) return 17;
        if (Contains(awaited, "MoveNext")) return 18;
        if (Contains(awaited, "TaskAwaiter")) return 19;
        if (Contains(awaited, Boundary)) return 20;
        if (!Contains(awaited, "StackTraceRenderedOnRead.Run()")) return 21;

        return 0;
    }

    static int Main(string[] args) => Run();
}
