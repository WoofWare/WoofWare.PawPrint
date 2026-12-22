using System;
using System.Reflection;

// `MethodBase.Invoke` with a `ref` parameter whose element is a struct holding a reference.
// The reference is non-null and is the struct's first field, so the first byte of the boxed
// argument is part of an object's address. `RuntimeHelpers.Box`, with which
// `MethodBaseInvoker.CheckArguments` copies that argument, reads that byte whatever the type.
// `ReflectionInvokeByRefReferenceStruct.cs` is the same with the reference null.
//
// Returns 0 on success, or the number of the first check that failed.
public struct WithRef
{
    public string Name;
    public int N;
}

public class Program
{
    private static void Fill (ref WithRef p)
    {
        p.Name = p.Name + ", filled";
        p.N = p.N + 5;
    }

    public static int Main (string[] args)
    {
        WithRef value = new WithRef
        {
            Name = "before",
            N = 1,
        };
        object box = value;
        object[] fillArgs = new object[] { box };

        typeof (Program)
            .GetMethod ("Fill", BindingFlags.Static | BindingFlags.NonPublic)
            .Invoke (null, fillArgs);

        // 1: both fields reached the callee, and were written through the byref, in the array's
        // (copied) box.
        if (!(fillArgs[0] is WithRef filled) || filled.Name != "before, filled" || filled.N != 6)
            return 1;

        // 2: the caller's own box is untouched.
        if (((WithRef) box).Name != "before" || ((WithRef) box).N != 1)
            return 2;

        return 0;
    }
}
