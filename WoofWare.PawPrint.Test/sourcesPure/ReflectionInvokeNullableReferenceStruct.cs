using System;
using System.Reflection;

// `MethodBase.Invoke` with a `Nullable<T>` argument that has a value, where `T` holds a non-null
// reference. `ReflectionInvokeNullableParameter.cs` covers reference-free payloads.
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
        object[] arguments = new object[] { new Named { Name = "x", Number = 4 } };

        if ((string) describe.Invoke (null, arguments) != "x4") return 1;
        if (!(arguments[0] is Named after) || after.Name != "x" || after.Number != 4) return 2;

        return 0;
    }
}
