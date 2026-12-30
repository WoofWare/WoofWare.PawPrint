using System;
using System.Collections.Generic;
using System.Reflection;

// The fields of open constructed types: a generic definition applied to arguments that
// mention another definition's type variables, as a base class or an interface of a
// generic definition is. Reflection reaches such a type without the guest naming it,
// because a definition's inherited and interface fields are looked up on it.
public class Base<T>
{
    public T Item;
    public static T Shared;
    public int Number;
    public const int Literal = 5;
    public List<T> Items;
    private T hidden;

    public enum Kind
    {
        First = 1,
        Second = 2,
    }
}

public class OverVariable<U> : Base<U>
{
}

public class OverArray<U> : Base<U[]>
{
}

public class OverPair<A, B> : Base<KeyValuePair<A, B>>
{
}

public class NamesKind<U>
{
    public Base<U>.Kind Kind;
}

public interface IWithFields<T>
{
    static T Shared;
    static int Count;
    const int Literal = 9;
}

public interface IDerived<T> : IWithFields<T[]>
{
}

// Thread-static fields come after the other statics, whatever order they are declared in.
public class Ordered<T>
{
    [ThreadStatic] public static T FirstLocal;
    public static T FirstShared;
    [ThreadStatic] public static int SecondLocal;
    public static int SecondShared;
    public int Instance;
}

public class OverOrdered<U> : Ordered<U>
{
}

// Two constructions of one interface that share a canonical form, and one that does not.
public interface ITwoShared<T> : IWithFields<T[]>, IWithFields<List<T>>
{
}

public interface ISharedAndNot<T> : IWithFields<T[]>, IWithFields<T>
{
}

class Program
{
    const BindingFlags Declared =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static
        | BindingFlags.DeclaredOnly;

    static FieldInfo Get(Type t, string name) => t.GetField(name, Declared);

    static int CheckBase(Type open, Type argument)
    {
        if (open.IsGenericTypeDefinition || !open.ContainsGenericParameters) return 1;
        if (open.GetFields(Declared).Length != 6) return 2;

        foreach (FieldInfo f in open.GetFields(Declared))
        {
            if (!ReferenceEquals(f.DeclaringType, open)) return 3;
            if (!ReferenceEquals(f.ReflectedType, open)) return 4;
        }

        if (!ReferenceEquals(Get(open, "Item").FieldType, argument)) return 5;
        if (!ReferenceEquals(Get(open, "Shared").FieldType, argument)) return 6;
        if (!ReferenceEquals(Get(open, "hidden").FieldType, argument)) return 7;
        if (Get(open, "Number").FieldType != typeof(int)) return 8;
        if (Get(open, "Literal").FieldType != typeof(int)) return 9;
        if ((int)Get(open, "Literal").GetRawConstantValue() != 5) return 10;

        Type items = Get(open, "Items").FieldType;
        if (items.GetGenericTypeDefinition() != typeof(List<>)) return 11;
        if (!ReferenceEquals(items.GetGenericArguments()[0], argument)) return 12;

        // The metadata row is the definition's; the field and its handle are not.
        FieldInfo item = Get(open, "Item");
        FieldInfo definitionItem = Get(typeof(Base<>), "Item");
        if (item.MetadataToken != definitionItem.MetadataToken) return 13;
        if (item.Equals(definitionItem)) return 14;
        if (item.FieldHandle.Equals(definitionItem.FieldHandle)) return 15;
        if (item.GetRequiredCustomModifiers().Length != 0) return 16;

        if (!ReferenceEquals(FieldInfo.GetFieldFromHandle(item.FieldHandle, open.TypeHandle), item)) return 17;

        try
        {
            FieldInfo.GetFieldFromHandle(item.FieldHandle, typeof(Base<>).TypeHandle);
            return 18;
        }
        catch (ArgumentException)
        {
        }

        try
        {
            Get(open, "Shared").GetValue(null);
            return 19;
        }
        catch (InvalidOperationException)
        {
        }

        return 0;
    }

    static int CheckMerged(Type definition, bool merged)
    {
        const BindingFlags Flags = BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy;
        definition.GetFields(Flags);

        MemberInfo[] found = definition.GetMember("Shared", MemberTypes.Field, Flags);
        if (found.Length != 2) return 1;
        if (ReferenceEquals(found[0], found[1]) != merged) return 2;
        if (((FieldInfo)found[0]).FieldHandle.Equals(((FieldInfo)found[1]).FieldHandle) != merged) return 3;

        return 0;
    }

    static int Main(string[] args)
    {
        Type overVariable = typeof(OverVariable<>).BaseType;
        int result = CheckBase(overVariable, typeof(OverVariable<>).GetGenericArguments()[0]);
        if (result != 0) return result;

        Type overArray = typeof(OverArray<>).BaseType;
        result = CheckBase(overArray, overArray.GetGenericArguments()[0]);
        if (result != 0) return 20 + result;

        Type overPair = typeof(OverPair<,>).BaseType;
        result = CheckBase(overPair, overPair.GetGenericArguments()[0]);
        if (result != 0) return 40 + result;

        // `Shared`'s handle under a type variable is that instantiation's own.
        FieldInfo shared = Get(overVariable, "Shared");
        if (!ReferenceEquals(FieldInfo.GetFieldFromHandle(shared.FieldHandle, overVariable.TypeHandle), shared)) return 60;

        // `Shared`'s handle under a reference type is the canonical form's, which is not the
        // type that declares it.
        FieldInfo canonical = Get(overArray, "Shared");
        try
        {
            FieldInfo.GetFieldFromHandle(canonical.FieldHandle, overArray.TypeHandle);
            return 75;
        }
        catch (ArgumentException e)
        {
            if (!e.Message.Contains("'Base`1[U[]]'") || !e.Message.Contains("'Base`1[System.__Canon]'")) return 76;
        }

        // Reflection's cache keeps one field per handle, so once the whole list has been read, a
        // lookup by name that finds both fields hands back the first of them twice.
        result = CheckMerged(typeof(ITwoShared<>), true);
        if (result != 0) return 80 + result;

        result = CheckMerged(typeof(ISharedAndNot<>), false);
        if (result != 0) return 90 + result;

        // Inherited fields, looked up on the definition: public instance fields are seen,
        // the base's private field is not, and each is declared on the open construction.
        FieldInfo[] inherited = typeof(OverArray<>).GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (inherited.Length != 3) return 61;
        foreach (FieldInfo f in inherited)
        {
            if (!ReferenceEquals(f.DeclaringType, overArray)) return 62;
            if (f.ReflectedType != typeof(OverArray<>)) return 63;
        }

        // An interface's static and literal fields, through a deriving interface's definition.
        Type iface = typeof(IDerived<>).GetInterfaces()[0];
        FieldInfo[] onInterface = iface.GetFields(Declared);
        if (onInterface.Length != 3) return 64;
        if (!ReferenceEquals(Get(iface, "Shared").FieldType, iface.GetGenericArguments()[0])) return 65;
        if ((int)Get(iface, "Literal").GetRawConstantValue() != 9) return 66;

        FieldInfo[] throughDeriving = typeof(IDerived<>).GetFields(
            BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
        if (throughDeriving.Length != 3) return 67;
        foreach (FieldInfo f in throughDeriving)
        {
            if (!ReferenceEquals(f.DeclaringType, iface)) return 68;
        }

        foreach (Type ordered in new[] { typeof(OverOrdered<>).BaseType, typeof(Ordered<>), typeof(Ordered<int>) })
        {
            string names = "";
            foreach (FieldInfo f in ordered.GetFields(Declared)) names += f.Name + ";";
            if (names != "Instance;FirstShared;SecondShared;FirstLocal;SecondLocal;") return 77;
        }

        // An enum nested in a generic type is generic itself, and its members have its type.
        Type kind = typeof(NamesKind<>).GetField("Kind").FieldType;
        if (!ReferenceEquals(kind.GetField("First").FieldType, kind)) return 69;
        if ((int)kind.GetField("Second").GetRawConstantValue() != 2) return 70;
        if (kind.GetField("value__").FieldType != typeof(int)) return 71;

        // Lookups that collect a definition's interfaces' fields on the way to something else.
        FieldInfo listItems = typeof(List<>).GetField("_items", BindingFlags.Instance | BindingFlags.NonPublic);
        if (!ReferenceEquals(listItems.FieldType.GetElementType(), typeof(List<>).GetGenericArguments()[0])) return 72;
        if (typeof(List<>).GetMember("Count").Length != 1) return 73;

        // An array over a variable declares no fields, as a closed array does not.
        if (overArray.GetGenericArguments()[0].GetFields(Declared).Length != 0) return 74;

        return 0;
    }
}
