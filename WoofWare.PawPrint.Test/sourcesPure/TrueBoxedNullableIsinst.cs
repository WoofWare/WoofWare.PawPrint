using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;

// Type tests of an object whose type is `Nullable<T>` itself against `Nullable<T>`. See
// `TrueBoxedNullable.cs` for how a guest comes to hold one.
//
// The JIT reads the type token as `T`, so the test fails, unless the code is shared between
// instantiations; there the runtime helper compares the object's exact type, and it succeeds.
//
// Returns 0 on success, or the number of the first check that failed.
public class Program
{
    private static object Rebox (object value, Type nullable)
    {
        return typeof (RuntimeMethodHandle)
            .GetMethod ("ReboxToNullable", BindingFlags.Static | BindingFlags.NonPublic)
            .Invoke (null, new object[] { value, nullable });
    }

    private static bool IsNullablePair (object o)
    {
        return o is KeyValuePair<string, int>?;
    }

    // Inlined into `Main`, this would be specialised to the exact type, and answer false.
    [MethodImpl (MethodImplOptions.NoInlining)]
    private static bool IsNullablePairShared<T> (object o)
    {
        return o is KeyValuePair<T, int>?;
    }

    public static int Main (string[] args)
    {
        object number = Rebox (42, typeof (int?));
        if (number is int?) return 1;
        if ((number as int?).HasValue) return 2;

        object pair = Rebox (null, typeof (KeyValuePair<string, int>?));
        if (IsNullablePair (pair)) return 3;
        if (!IsNullablePairShared<string> (pair)) return 4;

        return 0;
    }
}
