using System;
using System.Reflection;

// Reflection invocation of targets with `Nullable<T>` value parameters.
//
// `RuntimeType.CheckValue` turns such an argument, which arrives as null or as a boxed `T`, into an
// object whose type really is `Nullable<T>` (`RuntimeMethodHandle.ReboxToNullable`), so that the
// invoker can pass the address of a whole `Nullable<T>` to the `RuntimeMethodHandle_InvokeMethod`
// QCall. The checks cover payloads of different sizes, alignments and kinds, because the has-value
// flag and the payload are written at offsets the runtime computes from the type.
//
// EVERY DISTINCT MethodInfo BELOW IS INVOKED EXACTLY ONCE: after the first invocation the host
// switches to a Reflection.Emit invoker and stops exercising the QCall (see
// `ReflectionInvokeMethod.cs`).
//
// Returns 0 on success, or the number of the first check that failed.
public enum Colour : short
{
    Red = 1,
    Blue = 2,
}

public struct Padded
{
    public byte Small;
    public long Large;
    public byte Trailing;
}

public sealed class Holder
{
    public int? Value { get; set; }
    public int? Cleared { get; set; }

    public Holder ()
    {
        Cleared = 3;
    }

    public Holder (int? value)
    {
        Value = value;
    }

    public Holder (int? value, string ignored)
    {
        Value = value;
    }

    public Holder (long? value)
    {
        Value = value.HasValue ? (int) value.Value : -1;
    }
}

public class Program
{
    private static string Describe<T> (T? value) where T : struct
    {
        return value.HasValue ? "some " + value.Value.Equals (default (T)) : "none";
    }

    private static T? Echo<T> (T? value) where T : struct
    {
        return value;
    }

    private static T? EchoNull<T> (T? value) where T : struct
    {
        return value;
    }

    private static int SumSix (int? a, string b, long? c, int d, int? e, bool? f)
    {
        return a.Value + b.Length + (int) c.Value + d + (e.HasValue ? 0 : 1000) + (f.Value ? 1 : 0);
    }

    private static int SumFive (int? a, int? b, long? c, int d, byte? e)
    {
        return a.Value + (b.HasValue ? 0 : 1000) + (int) c.Value + d + e.Value;
    }

    private static int WrongReference (int? value)
    {
        return 0;
    }

    private static int WrongWidth (int? value)
    {
        return 0;
    }

    private static int ForInvoker (int? value)
    {
        return value.HasValue ? value.Value : -1;
    }

    private static int ForInvokerNull (int? value)
    {
        return value.HasValue ? value.Value : -1;
    }

    private static MethodInfo Get (string name)
    {
        MethodInfo m = typeof (Program).GetMethod (name, BindingFlags.Static | BindingFlags.NonPublic);

        if (m == null)
            throw new Exception ("could not find " + name);

        return m;
    }

    private static bool RoundTrips<T> (T value) where T : struct
    {
        object back = Get ("Echo").MakeGenericMethod (typeof (T)).Invoke (null, new object[] { value });
        object none = Get ("EchoNull").MakeGenericMethod (typeof (T)).Invoke (null, new object[] { null });
        return back is T t && t.Equals (value) && none == null;
    }

    public static int Main (string[] args)
    {
        if (!RoundTrips<int> (42)) return 1;
        if (!RoundTrips<byte> (200)) return 2;
        if (!RoundTrips<bool> (true)) return 3;
        if (!RoundTrips<char> ('x')) return 4;
        if (!RoundTrips<long> (long.MinValue + 1)) return 5;
        if (!RoundTrips<double> (-1.5)) return 6;
        if (!RoundTrips<Colour> (Colour.Blue)) return 7;
        if (!RoundTrips<decimal> (12345.678m)) return 8;
        if (!RoundTrips<DateTime> (new DateTime (2026, 12, 22))) return 9;
        if (!RoundTrips<Guid> (new Guid (1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11))) return 10;

        // Zero is a value, not the absence of one.
        if ((string) Get ("Describe").MakeGenericMethod (typeof (int)).Invoke (null, new object[] { 0 }) != "some True")
            return 11;

        object padded = Get ("Echo").MakeGenericMethod (typeof (Padded)).Invoke (
            null,
            new object[] { new Padded { Small = 1, Large = -2, Trailing = 3 } });

        if (!(padded is Padded p) || p.Small != 1 || p.Large != -2 || p.Trailing != 3) return 12;

        // More than four arguments take a differently shaped byref buffer. The argument array is the
        // caller's, and holds a fresh box of the same value (or null) afterwards.
        object boxedFirst = 1;
        object boxedThird = 3L;
        object[] six = new object[] { boxedFirst, "ab", boxedThird, 4, null, true };
        if ((int) Get ("SumSix").Invoke (null, six) != 1011) return 13;
        if (!(six[0] is int first) || first != 1 || !(six[2] is long third) || third != 3 || six[4] != null) return 14;
        if (ReferenceEquals (six[0], boxedFirst) || ReferenceEquals (six[2], boxedThird)) return 25;

        ConstructorInfo ofInt = typeof (Holder).GetConstructor (new[] { typeof (int?) });
        if (((Holder) ofInt.Invoke (new object[] { 42 })).Value != 42) return 15;

        ConstructorInfo ofIntAndString = typeof (Holder).GetConstructor (new[] { typeof (int?), typeof (string) });
        if (((Holder) ofIntAndString.Invoke (new object[] { null, "x" })).Value != null) return 16;

        Holder holder = new Holder ();
        typeof (Holder).GetProperty ("Value").SetValue (holder, 5);
        if (holder.Value != 5) return 17;
        typeof (Holder).GetProperty ("Cleared").SetValue (holder, null);
        if (holder.Cleared != null) return 18;

        if ((int) MethodInvoker.Create (Get ("ForInvoker")).Invoke (null, 42) != 42) return 19;
        if ((int) MethodInvoker.Create (Get ("ForInvokerNull")).Invoke (null, (object) null) != -1) return 20;

        ConstructorInfo ofLong = typeof (Holder).GetConstructor (new[] { typeof (long?) });
        if (((Holder) ConstructorInvoker.Create (ofLong).Invoke (7L)).Value != 7) return 21;

        object[] five = new object[] { 1, null, 3L, 4, (byte) 5 };
        if ((int) MethodInvoker.Create (Get ("SumFive")).Invoke (null, new Span<object> (five)) != 1013) return 22;

        // The payload's type must match exactly: neither a reference nor a wider integer converts.
        try
        {
            Get ("WrongReference").Invoke (null, new object[] { "no" });
            return 23;
        }
        catch (ArgumentException)
        {
        }

        try
        {
            Get ("WrongWidth").Invoke (null, new object[] { 5L });
            return 24;
        }
        catch (ArgumentException)
        {
        }

        return 0;
    }
}
