using System;
using System.Diagnostics;
using System.Reflection;

// An exception the runtime raises while a multicast delegate's invoke stub is entering one of its
// elements has a readable trace, and the stub is not in it. The element here is a delegate closed
// over a null receiver whose target is abstract (`DelegateToAbstractMethodOverNull.cs`), so
// invoking it raises `BadImageFormatException`. The multicast stub is one of CoreCLR's IL stubs,
// and `StackTraceInfo::AppendElement` records no IL stub's frame (excep.cpp:3021).
//
// Real .NET also names the abstract target as the top frame, which PawPrint does not
// (docs/divergences.md, "A delegate invocation or `calli` that fails before entering its target
// names no frame for it"), so the frames are not pinned beyond `Main` being the outermost.
//
// Returns 0 on success, or the number of the first check that failed.

public abstract class MulticastAbstractBase
{
    public abstract void Abstract ();
}

public static class Program
{
    static int calls;

    static void Counts ()
    {
        calls++;
    }

    public static int Main ()
    {
        MethodInfo abstractMethod = typeof (MulticastAbstractBase).GetMethod ("Abstract");
        Action overNull = (Action) abstractMethod.CreateDelegate (typeof (Action), null);
        Action multicast = (Action) Delegate.Combine (new Action (Counts), overNull);

        BadImageFormatException caught = null;

        try
        {
            multicast ();
            return 1;
        }
        catch (BadImageFormatException e)
        {
            caught = e;
        }

        // The first element ran before the second failed.
        if (calls != 1) return 2;

        string rendered = caught.StackTrace;
        if (rendered == null) return 3;
        if (!rendered.Contains ("Program.Main()")) return 4;

        StackTrace trace = new StackTrace (caught);
        if (trace.FrameCount < 1) return 5;

        for (int i = 0; i < trace.FrameCount; i++)
        {
            MethodBase method = trace.GetFrame (i).GetMethod ();
            if (method == null) return 10 + i;
            // A stub has no declaring type; every method real .NET reports here does.
            if (method.DeclaringType == null) return 40 + i;
        }

        if (trace.GetFrame (trace.FrameCount - 1).GetMethod ().Name != "Main") return 6;

        return 0;
    }
}
