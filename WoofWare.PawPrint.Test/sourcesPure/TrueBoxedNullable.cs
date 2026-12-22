using System;
using System.Reflection;

// An object whose type is `Nullable<T>` itself, which no `box` makes. A guest can still get one, by
// invoking CoreLib's internal `RuntimeMethodHandle.ReboxToNullable` through reflection.
//
// Unboxing it as `Nullable<T>` copies it through (`CastHelpers.Unbox_Nullable`), it is not a boxed
// `T`, and its virtual methods are `Nullable<T>`'s. `TrueBoxedNullableIsinst.cs` covers `isinst`
// against `Nullable<T>`, whose answer is not the one its exact type suggests.
//
// Returns 0 on success, or the number of the first check that failed.
public class Program
{
    private static object Rebox (object value, Type nullable)
    {
        MethodInfo rebox = typeof (RuntimeMethodHandle).GetMethod (
            "ReboxToNullable",
            BindingFlags.Static | BindingFlags.NonPublic);

        if (rebox == null)
            throw new Exception ("could not find ReboxToNullable");

        return rebox.Invoke (null, new object[] { value, nullable });
    }

    private static bool IsInt (object o)
    {
        return o is int;
    }

    private static bool UnboxesAsInt (object o)
    {
        try
        {
            int ignored = (int) o;
            return true;
        }
        catch (InvalidCastException)
        {
            return false;
        }
    }

    private static bool UnboxesAsNullableLong (object o)
    {
        try
        {
            long? ignored = (long?) o;
            return true;
        }
        catch (InvalidCastException)
        {
            return false;
        }
    }

    public static int Main (string[] args)
    {
        object some = Rebox (42, typeof (int?));
        object none = Rebox (null, typeof (int?));

        if (some == null || none == null) return 1;
        if (some.GetType () != typeof (int?) || none.GetType () != typeof (int?)) return 2;

        int? unboxedSome = (int?) some;
        if (!unboxedSome.HasValue || unboxedSome.Value != 42) return 3;

        int? unboxedNone = (int?) none;
        if (unboxedNone.HasValue) return 4;

        if (IsInt (some)) return 5;
        if (UnboxesAsInt (some)) return 6;
        if (UnboxesAsNullableLong (some)) return 7;
        if (!typeof (int?).IsInstanceOfType (some)) return 13;

        if (some.ToString () != "42" || none.ToString () != "") return 8;
        if (some.GetHashCode () != 42 || none.GetHashCode () != 0) return 9;
        if (!some.Equals (42) || none.Equals (42)) return 10;

        // The unboxed value is a copy, and reboxing it follows the ordinary rule.
        unboxedSome = 5;
        if (((int?) some).Value != 42) return 11;
        object reboxed = (int?) some;
        if (reboxed.GetType () != typeof (int)) return 12;

        return 0;
    }
}
