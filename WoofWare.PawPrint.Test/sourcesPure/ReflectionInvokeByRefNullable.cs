using System;
using System.Reflection;

// `MethodBase.Invoke` on targets with `ref` and `out` parameters of type `Nullable<T>`.
//
// The callee's byref addresses the payload of a private object whose type really is `Nullable<T>`,
// so the callee can move it between having and lacking a value; `MethodBaseInvoker.CopyBack` then
// puts null or a boxed `T` in the caller's `object[]`, never that private object.
//
// EVERY DISTINCT MethodInfo BELOW IS INVOKED EXACTLY ONCE: after the first invocation the host
// switches to a Reflection.Emit invoker and stops exercising the QCall (see
// `ReflectionInvokeMethod.cs`).
//
// Returns 0 on success, or the number of the first check that failed.
public class Program
{
    private static void Increment (ref int? value)
    {
        value = value + 1;
    }

    private static void Fill (out long? value)
    {
        value = 7;
    }

    private static void SetFromNull (ref int? value)
    {
        value = value.HasValue ? -1 : 9;
    }

    private static void Clear (ref int? value)
    {
        value = null;
    }

    private static int Untouched (in DateTime? value)
    {
        return value.HasValue ? value.Value.Year : -1;
    }

    private static void ThrowAfterWrite (ref int? value)
    {
        value = 99;
        throw new InvalidOperationException ("deliberate");
    }

    private static object Call (string name, object[] args)
    {
        MethodInfo m = typeof (Program).GetMethod (name, BindingFlags.Static | BindingFlags.NonPublic);

        if (m == null)
            throw new Exception ("could not find " + name);

        return m.Invoke (null, args);
    }

    public static int Main (string[] argv)
    {
        object boxed = 41;
        object[] args = new object[] { boxed };
        Call ("Increment", args);
        if (args[0].GetType () != typeof (int) || (int) args[0] != 42) return 1;
        // The caller's own box is not written through.
        if ((int) boxed != 41) return 2;

        args = new object[] { null };
        Call ("Fill", args);
        if (!(args[0] is long filled) || filled != 7) return 3;

        args = new object[] { null };
        Call ("SetFromNull", args);
        if (!(args[0] is int set) || set != 9) return 4;

        args = new object[] { 5 };
        Call ("Clear", args);
        if (args[0] != null) return 5;

        args = new object[] { new DateTime (2026, 12, 22) };
        if ((int) Call ("Untouched", args) != 2026) return 6;
        if (!(args[0] is DateTime date) || date.Day != 22) return 7;

        // Copy-back happens only after a normal return.
        args = new object[] { 5 };
        try
        {
            Call ("ThrowAfterWrite", args);
            return 8;
        }
        catch (TargetInvocationException e) when (e.InnerException is InvalidOperationException)
        {
        }

        if ((int) args[0] != 5) return 9;

        return 0;
    }
}
