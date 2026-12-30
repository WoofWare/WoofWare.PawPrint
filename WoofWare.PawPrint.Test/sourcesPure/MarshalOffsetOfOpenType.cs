using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

// `Marshal.OffsetOf` on open types: the loader gives a type containing a generic variable no
// native layout, so each is an ArgumentException naming the type that declares the field.
//
// An open construction over a reference type, such as `Pair<U[]>`, is left out: the runtime
// answers for its canonical form instead, which contains no variable.
public struct Pair<T>
{
    public int First;
    public int Second;
}

[StructLayout(LayoutKind.Sequential)]
public class Base<T>
{
    public int First;
    public int Second;
}

public class Derived<U> : Base<U>
{
}

public class Holder<U>
{
    public Pair<U> OverVariable;
    public Pair<KeyValuePair<U, int>> OverOpenStruct;
}

class Program
{
    static bool Refused(Type t, string named)
    {
        try
        {
            Marshal.OffsetOf(t, "Second");
            return false;
        }
        catch (ArgumentException e)
        {
            return e.Message.Contains("'" + named + "'");
        }
    }

    static int Main(string[] args)
    {
        if (!Refused(typeof(Pair<>), "Pair`1[T]")) return 1;
        if (!Refused(typeof(Derived<>).BaseType, "Base`1[U]")) return 2;
        if (!Refused(typeof(Holder<>).GetField("OverVariable").FieldType, "Pair`1[U]")) return 3;
        if (!Refused(
            typeof(Holder<>).GetField("OverOpenStruct").FieldType,
            "Pair`1[System.Collections.Generic.KeyValuePair`2[U,System.Int32]]")) return 4;

        // The control: the closed type has a layout.
        if (Marshal.OffsetOf(typeof(Pair<int>), "Second").ToInt32() != 4) return 5;

        return 0;
    }
}
