using System;
using System.Collections.Generic;
using System.Reflection;

// The types of properties, and of their index parameters, of a generic type definition and
// of open constructed types. Each is read in the context of the declaring type: the
// definition's own variables, or the arguments of the open construction.
public class Base<T>
{
    public T Value => default;
    public List<T> Values => null;
    public ref readonly T Reference => ref values[0];
    public int Number => 0;
    public static T[] Shared => null;
    public T this[Dictionary<T, int> key, int index] => default;

    private T[] values = new T[1];
}

public class Derived<U> : Base<U[]>
{
}

public interface IHasItem<T>
{
    T Item { get; }
}

public interface IDerived<T> : IHasItem<List<T>>
{
}

class Program
{
    static int Check(Type declaring, Type argument)
    {
        if (!ReferenceEquals(declaring.GetProperty("Value").PropertyType, argument)) return 1;
        if (!ReferenceEquals(declaring.GetProperty("Value").DeclaringType, declaring)) return 2;

        Type values = declaring.GetProperty("Values").PropertyType;
        if (values.GetGenericTypeDefinition() != typeof(List<>)) return 3;
        if (!ReferenceEquals(values.GetGenericArguments()[0], argument)) return 4;

        Type reference = declaring.GetProperty("Reference").PropertyType;
        if (!reference.IsByRef || !ReferenceEquals(reference.GetElementType(), argument)) return 5;

        if (declaring.GetProperty("Number").PropertyType != typeof(int)) return 6;

        Type shared = declaring.GetProperty("Shared").PropertyType;
        if (!shared.IsSZArray || !ReferenceEquals(shared.GetElementType(), argument)) return 7;

        PropertyInfo indexer = declaring.GetProperty("Item");
        if (!ReferenceEquals(indexer.PropertyType, argument)) return 8;

        ParameterInfo[] parameters = indexer.GetIndexParameters();
        if (parameters.Length != 2) return 9;
        if (parameters[1].ParameterType != typeof(int)) return 10;

        Type[] key = parameters[0].ParameterType.GetGenericArguments();
        if (!ReferenceEquals(key[0], argument) || key[1] != typeof(int)) return 11;

        return 0;
    }

    static int Main(string[] args)
    {
        int result = Check(typeof(Base<>), typeof(Base<>).GetGenericArguments()[0]);
        if (result != 0) return result;

        Type open = typeof(Derived<>).BaseType;
        result = Check(open, open.GetGenericArguments()[0]);
        if (result != 0) return 20 + result;

        result = Check(typeof(Base<string>), typeof(string));
        if (result != 0) return 40 + result;

        Type iface = typeof(IDerived<>).GetInterfaces()[0];
        if (!ReferenceEquals(iface.GetProperty("Item").PropertyType, iface.GetGenericArguments()[0])) return 60;

        // The inherited property, found from the definition.
        PropertyInfo inherited = typeof(Derived<>).GetProperty("Value");
        if (!ReferenceEquals(inherited.DeclaringType, open)) return 61;
        if (!ReferenceEquals(inherited.PropertyType, open.GetGenericArguments()[0])) return 62;

        return 0;
    }
}
