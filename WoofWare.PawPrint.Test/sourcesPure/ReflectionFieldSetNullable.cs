using System;
using System.Reflection;

// `FieldInfo.SetValue` on fields of type `Nullable<T>`. `FieldAccessor` passes the value through
// `RuntimeType.CheckValue`, so the `RuntimeFieldHandle_SetValue` QCall receives an object whose type
// really is `Nullable<T>`, and never null.
//
// Returns 0 on success, or the number of the first check that failed.
public struct Named
{
    public string Name;
    public int Number;
}

public sealed class Holder
{
    public int? Instance;
    public Named? WithReference;
    public static long? Static;
}

public class Program
{
    public static int Main (string[] args)
    {
        Holder holder = new Holder ();

        FieldInfo instance = typeof (Holder).GetField ("Instance");
        instance.SetValue (holder, 5);
        if (holder.Instance != 5) return 1;
        if (!(instance.GetValue (holder) is int read) || read != 5) return 2;
        instance.SetValue (holder, null);
        if (holder.Instance != null) return 3;
        if (instance.GetValue (holder) != null) return 4;

        FieldInfo @static = typeof (Holder).GetField ("Static");
        @static.SetValue (null, 6L);
        if (Holder.Static != 6) return 5;
        @static.SetValue (null, null);
        if (Holder.Static != null) return 6;

        typeof (Holder).GetField ("WithReference").SetValue (holder, new Named { Name = "n", Number = 3 });
        if (!holder.WithReference.HasValue) return 7;
        if (holder.WithReference.Value.Name != "n" || holder.WithReference.Value.Number != 3) return 8;

        try
        {
            instance.SetValue (holder, 5L);
            return 9;
        }
        catch (ArgumentException)
        {
        }

        return 0;
    }
}
