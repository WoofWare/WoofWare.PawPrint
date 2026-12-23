using System;
using System.Reflection;

// `MethodBase.Invoke` with a null argument for a `Nullable<T>` parameter whose `T` holds a reference.
// `ReflectionInvokeNullableParameter.cs` covers reference-free payloads.
//
// Returns 0 on success, or the number of the first check that failed.
public struct Named
{
    public string Name;
    public int Number;
}

public class Program
{
    private static string Describe (Named? value)
    {
        return value.HasValue ? value.Value.Name + value.Value.Number : "none";
    }

    public static int Main (string[] args)
    {
        MethodInfo describe = typeof (Program).GetMethod ("Describe", BindingFlags.Static | BindingFlags.NonPublic);
        object[] arguments = new object[] { null };

        if ((string) describe.Invoke (null, arguments) != "none") return 1;
        if (arguments[0] != null) return 2;

        return 0;
    }
}
