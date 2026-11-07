using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

// Rendering an exception's trace instantiates every `StateMachineAttribute` on the methods of an
// async state machine's enclosing type: `StackTrace.TryResolveStateMachineMethod` reads them
// through `GetCustomAttributesSafe` to find which method the state machine implements. One here is
// a subclass with an `object` property set by a named argument, which the blob encodes as a boxed
// value (`ELEMENT_TYPE_OBJECT`, 0x51, followed by the value's own element type).
//
// Returns 0 on success, or the number of the first check that failed.

[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class StateTagAttribute : StateMachineAttribute
{
    public StateTagAttribute(Type stateMachineType) : base(stateMachineType)
    {
    }

    public object Tag { get; set; }
}

public static class P
{
    [StateTag(typeof(object), Tag = 42)]
    static void Tagged()
    {
    }

    static async Task Boom()
    {
        await Task.Yield();
        throw new InvalidOperationException("boom");
    }

    public static int Main()
    {
        Tagged();

        string trace;

        try
        {
            Boom().GetAwaiter().GetResult();
            return 1;
        }
        catch (InvalidOperationException e)
        {
            trace = e.StackTrace;
        }

        if (trace == null) return 2;
        if (!trace.Contains("P.Boom()")) return 3;
        if (trace.Contains("MoveNext")) return 4;

        return 0;
    }
}
