using System;
using System.Reflection;

// Instantiates attributes whose named arguments' types are more than one primitive tag: an enum,
// named in the blob by its reflection name in front of the member's; a `System.Type`, whose value
// is a reflection name; and arrays, whose element type follows the array's tag.
//
// `CustomAttribute_CreatePropertyOrFieldData` also tells its managed caller which type the
// property has, for some of these and not for others: the caller looks the property up by name
// and that type if it was told one, by the value's own type if there is a value, and by name
// alone otherwise. `Hiding` hides a property of `Hidden` of the same name and another type for
// each kind, so that only the right answer finds the right property.

public enum Small : sbyte { Minus = -3, Zero = 0 }
public enum Bytes : byte { Zero = 0, Big = 200 }
public enum Plain { Zero, One, Two }
public enum Wide : ulong { Zero = 0, Huge = 0xFEDCBA9876543210UL }

public class Outer
{
    public enum Nested : short { Zero, Seven = 7 }
}

public class Gen<T>
{
    public enum Inner : long { Zero, Far = 0x123456789AL }
}

[AttributeUsage(AttributeTargets.Class)]
public class EnumsAttribute : Attribute
{
    public Small S { get; set; }
    public Bytes B;
    public Plain P { get; set; }
    public Wide W;
    public Outer.Nested N { get; set; }
    public DayOfWeek D;
    public Gen<int>.Inner G { get; set; }
    // Set after every enum, so that a value read at the wrong width corrupts it.
    public int Tail;
}

[AttributeUsage(AttributeTargets.Class)]
public class TypesAttribute : Attribute
{
    public Type Prop { get; set; }
    public Type Field;
    public Type Foreign;
    public Type Open;
    public Type Null;
    public int Tail;

    public TypesAttribute()
    {
        Null = typeof(int);
    }
}

[AttributeUsage(AttributeTargets.Class)]
public class ArraysAttribute : Attribute
{
    public int[] Ints { get; set; }
    public string[] Strings;
    public Bytes[] Enums { get; set; }
    public Type[] Types;
    public object[] Objects { get; set; }
    public int[] Empty;
    public int[] Null = new int[1];
    public Bytes[] NullEnums = new Bytes[1];
    public int Tail;
}

public class Hidden : Attribute
{
    public object E { get; set; }
    public string T { get; set; }
    public int O { get; set; }
    public string NullO { get; set; }
    public object Ints { get; set; }
    public object NullInts { get; set; }
    public object NullStrings { get; set; }
    public object NullTypes { get; set; }
    public string NullObjects { get; set; }
    public object NullEnums { get; set; }
}

[AttributeUsage(AttributeTargets.Class)]
public class HidingAttribute : Hidden
{
    public new Bytes E { get; set; }
    public new Type T { get; set; }
    public new object O { get; set; }
    public new object NullO { get; set; }
    public new int[] Ints { get; set; }
    public new int[] NullInts { get; set; }
    public new string[] NullStrings { get; set; }
    public new Type[] NullTypes { get; set; }
    public new object[] NullObjects { get; set; }
    public new Bytes[] NullEnums { get; set; }

    public HidingAttribute()
    {
        T = typeof(int);
        NullO = 1;
        NullInts = new int[1];
        NullStrings = new string[1];
        NullTypes = new Type[1];
        NullObjects = new object[1];
        NullEnums = new Bytes[1];
        base.T = "base";
        base.NullO = "base";
        base.NullInts = "base";
        base.NullStrings = "base";
        base.NullTypes = "base";
        base.NullObjects = "base";
    }

    public bool BaseUntouched()
    {
        return base.E == null
            && base.T == "base"
            && base.O == 0
            && base.NullO == "base"
            && base.Ints == null
            && (string)base.NullInts == "base"
            && (string)base.NullStrings == "base"
            && (string)base.NullTypes == "base"
            && base.NullObjects == "base";
    }
}

[Enums(
    S = Small.Minus,
    B = Bytes.Big,
    P = Plain.Two,
    W = Wide.Huge,
    N = Outer.Nested.Seven,
    D = DayOfWeek.Friday,
    G = Gen<int>.Inner.Far,
    Tail = 123456)]
public class WithEnums { }

[Types(
    Prop = typeof(WithEnums),
    Field = typeof(Gen<string>),
    Foreign = typeof(Version),
    Open = typeof(Gen<>),
    Null = null,
    Tail = 123457)]
public class WithTypes { }

[Arrays(
    Ints = new[] { 4, 5, 6 },
    Strings = new[] { "a", null, "" },
    Enums = new[] { Bytes.Big, Bytes.Zero },
    Types = new[] { typeof(WithTypes), null },
    Objects = new object[] { 1.5, "s", Bytes.Big, typeof(int), null },
    Empty = new int[0],
    Null = null,
    NullEnums = null,
    Tail = 123458)]
public class WithArrays { }

[Hiding(
    E = Bytes.Big,
    T = null,
    O = 5,
    NullO = null,
    Ints = new[] { 9 },
    NullInts = null,
    NullStrings = null,
    NullTypes = null,
    NullObjects = null)]
public class WithHiding { }

// CoreCLR reports no type for a null array of enums, so the lookup is by name alone, and two
// properties have the name.
[Hiding(NullEnums = null)]
public class WithAmbiguousNull { }

class Program
{
    static T Only<T>(Type decorated) where T : Attribute
    {
        object[] all = decorated.GetCustomAttributes(typeof(T), false);
        return all.Length == 1 ? (T)all[0] : null;
    }

    static int Main()
    {
        var e = Only<EnumsAttribute>(typeof(WithEnums));
        if (e == null) return 1;
        if (e.S != Small.Minus) return 2;
        if (e.B != Bytes.Big) return 3;
        if (e.P != Plain.Two) return 4;
        if (e.W != Wide.Huge) return 5;
        if (e.N != Outer.Nested.Seven) return 6;
        if (e.D != DayOfWeek.Friday) return 7;
        if (e.G != Gen<int>.Inner.Far) return 8;
        if (e.Tail != 123456) return 9;

        var t = Only<TypesAttribute>(typeof(WithTypes));
        if (t == null) return 10;
        if (t.Prop != typeof(WithEnums)) return 11;
        if (t.Field != typeof(Gen<string>)) return 12;
        if (t.Foreign != typeof(Version)) return 13;
        if (t.Open != typeof(Gen<>)) return 14;
        if (t.Null != null) return 15;
        if (t.Tail != 123457) return 16;

        var a = Only<ArraysAttribute>(typeof(WithArrays));
        if (a == null) return 20;
        if (a.Ints.Length != 3 || a.Ints[0] != 4 || a.Ints[1] != 5 || a.Ints[2] != 6) return 21;
        if (a.Strings.Length != 3 || a.Strings[0] != "a" || a.Strings[1] != null || a.Strings[2] != "") return 22;
        if (a.Enums.GetType() != typeof(Bytes[])) return 23;
        if (a.Enums.Length != 2 || a.Enums[0] != Bytes.Big || a.Enums[1] != Bytes.Zero) return 24;
        if (a.Types.Length != 2 || a.Types[0] != typeof(WithTypes) || a.Types[1] != null) return 25;
        if (a.Objects.Length != 5) return 26;
        if (!(a.Objects[0] is double) || (double)a.Objects[0] != 1.5) return 27;
        if ((string)a.Objects[1] != "s") return 28;
        if (!(a.Objects[2] is Bytes) || (Bytes)a.Objects[2] != Bytes.Big) return 29;
        if ((Type)a.Objects[3] != typeof(int)) return 30;
        if (a.Objects[4] != null) return 31;
        if (a.Empty == null || a.Empty.Length != 0) return 32;
        if (a.Null != null) return 33;
        if (a.NullEnums != null) return 34;
        if (a.Tail != 123458) return 35;

        var h = Only<HidingAttribute>(typeof(WithHiding));
        if (h == null) return 40;
        if (h.E != Bytes.Big) return 41;
        if (h.T != null) return 42;
        if (!(h.O is int) || (int)h.O != 5) return 43;
        if (h.NullO != null) return 44;
        if (h.Ints == null || h.Ints.Length != 1 || h.Ints[0] != 9) return 45;
        if (h.NullInts != null) return 46;
        if (h.NullStrings != null) return 47;
        if (h.NullTypes != null) return 48;
        if (h.NullObjects != null) return 49;
        if (!h.BaseUntouched()) return 50;

        try
        {
            Only<HidingAttribute>(typeof(WithAmbiguousNull));
            return 60;
        }
        catch (CustomAttributeFormatException ex)
        {
            if (!(ex.InnerException is AmbiguousMatchException)) return 61;
        }

        return 0;
    }
}
