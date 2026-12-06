using System;
using System.Reflection;

// What a filter writes to an exception's `_stackTraceString` survives until the raise appends
// another frame. CoreCLR nulls that field only when `IL_Throw` clears the trace
// (`ClearStackTracePreservingRemoteStackTrace`) and when `StackTraceInfo::AppendElement` records a
// frame (excep.cpp:3146-3147 on .NET 10), and `Exception.StackTrace` answers a non-null string in
// preference to rendering the trace. A filter runs after the frame it is in has been appended, so a
// handler of that same frame sees what the filter wrote; a handler further out does not.
//
// Returns 0 on success, or the number of the first check that failed.
class FilterWrittenStackTraceStringSurvives
{
    const string Written = "written by a filter";

    static FieldInfo stackTraceString;

    static bool Write(Exception e, bool accept)
    {
        stackTraceString.SetValue(e, Written);
        return accept;
    }

    static string AcceptingFilter()
    {
        try
        {
            throw new InvalidOperationException("accepted");
        }
        catch (InvalidOperationException e) when (Write(e, true))
        {
            return e.StackTrace;
        }
    }

    static string RejectingFilterThenCatchInSameFrame()
    {
        try
        {
            throw new InvalidOperationException("rejected");
        }
        catch (InvalidOperationException e) when (Write(e, false))
        {
            return "unreachable";
        }
        catch (InvalidOperationException e)
        {
            return e.StackTrace;
        }
    }

    static void RejectingFilterInCallee()
    {
        try
        {
            throw new InvalidOperationException("propagated");
        }
        catch (InvalidOperationException e) when (Write(e, false))
        {
        }
    }

    static int Main(string[] args)
    {
        stackTraceString = typeof(Exception).GetField("_stackTraceString", BindingFlags.NonPublic | BindingFlags.Instance);
        if (stackTraceString == null) return 1;

        if (AcceptingFilter() != Written) return 2;
        if (RejectingFilterThenCatchInSameFrame() != Written) return 3;

        string propagated;

        try
        {
            RejectingFilterInCallee();
            return 4;
        }
        catch (InvalidOperationException e)
        {
            propagated = e.StackTrace;
        }

        // Main's frame was appended after the filter ran, so the string is gone and the trace is
        // rendered afresh.
        if (propagated == null) return 5;
        if (propagated == Written) return 6;
        if (!propagated.Contains("RejectingFilterInCallee()")) return 7;
        if (!propagated.Contains("Main(String[] args)")) return 8;

        return 0;
    }
}
