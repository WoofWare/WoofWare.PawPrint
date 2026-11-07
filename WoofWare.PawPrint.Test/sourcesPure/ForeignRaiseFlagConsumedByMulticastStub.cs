using System;
using System.Reflection;

// A multicast delegate's invoke stub consumes a pending foreign-raise flag without marking a
// boundary. The stub is one of CoreCLR's IL stubs: the first pass walks its frame and calls
// `StackTraceInfo::AppendElement` for it, which resets the flag (excep.cpp:3016-3017) and then
// declines to record the frame (`IsILStub()`, excep.cpp:3021) before it would mark the last frame
// already present as the end of an earlier trace.
//
// The flag is set in a multicast element and left pending by a `rethrow`, which appends no frame
// of its own; the next frame the raise crosses is the stub's.
//
// Returns 0 on success, or the number of the first check that failed.
class ForeignRaiseFlagConsumedByMulticastStub
{
    const string Boundary = "--- End of stack trace from previous location ---";

    static MethodInfo prepare;

    static void Thrower()
    {
        throw new InvalidOperationException("boom");
    }

    static void SetsFlagAndRethrows()
    {
        try
        {
            Thrower();
        }
        catch (InvalidOperationException)
        {
            prepare.Invoke(null, null);
            throw;
        }
    }

    static void DoesNothing()
    {
    }

    static int Main(string[] args)
    {
        prepare = typeof(Exception).GetMethod(
            "PrepareForForeignExceptionRaise",
            BindingFlags.NonPublic | BindingFlags.Static);

        if (prepare == null) return 1;

        Action multicast = (Action)Delegate.Combine(new Action(DoesNothing), new Action(SetsFlagAndRethrows));

        string trace;
        InvalidOperationException caught;

        try
        {
            multicast();
            return 2;
        }
        catch (InvalidOperationException e)
        {
            caught = e;
            trace = e.StackTrace;
        }

        if (trace == null) return 3;
        if (trace.Contains(Boundary)) return 4;
        if (!trace.Contains("Thrower()")) return 5;
        if (!trace.Contains("SetsFlagAndRethrows()")) return 6;
        if (!trace.Contains("Main(String[] args)")) return 7;

        // The flag is spent. Throwing the same exception again starts its trace afresh; were the
        // flag still pending, this throw would instead keep the earlier trace and mark its last
        // frame as the end of it.
        string fresh;

        try
        {
            throw caught;
        }
        catch (InvalidOperationException e)
        {
            fresh = e.StackTrace;
        }

        if (fresh == null) return 8;
        if (fresh.Contains(Boundary)) return 9;
        if (fresh.Contains("Thrower()")) return 10;

        return 0;
    }
}
