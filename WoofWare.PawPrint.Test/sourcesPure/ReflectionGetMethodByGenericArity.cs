using System;
using System.Reflection;

// `Type.GetMethod(name, genericParameterCount, types)` filters its candidates on the number of type
// parameters each one declares, so overloads differing only in arity are told apart by it.
class Program
{
    public static int Over(int x) => 0;

    public static int Over<T>(int x) => 1;

    public static int Over<T, U>(int x) => 2;

    public static int Over<T, U, V>(int x) => 3;

    class Container<A, B>
    {
        public int Over(int x) => 0;

        public int Over<T>(int x) => 1;

        public int Over<T, U, V>(int x) => 3;
    }

    // The arity of the overload found, or -1 if there is none.
    static int Find(Type type, int genericParameterCount)
    {
        MethodInfo found = type.GetMethod("Over", genericParameterCount, new[] { typeof(int) });

        if (found == null)
            return -1;

        if (found.Name != "Over" || found.DeclaringType != type)
            return -2;

        return found.GetGenericArguments().Length;
    }

    static int Main(string[] args)
    {
        for (int arity = 0; arity <= 3; arity++)
        {
            if (Find(typeof(Program), arity) != arity)
                return 1 + arity;
        }

        if (Find(typeof(Program), 4) != -1)
            return 5;

        // A declaring type's own two type parameters are not the method's, whether they are bound to
        // value types, bound to reference types, or unbound.
        Type[] containers =
        {
            typeof(Container<int, long>),
            typeof(Container<string, object>),
            typeof(Container<,>),
        };

        for (int i = 0; i < containers.Length; i++)
        {
            if (Find(containers[i], 0) != 0)
                return 10 + 10 * i;
            if (Find(containers[i], 1) != 1)
                return 11 + 10 * i;
            if (Find(containers[i], 2) != -1)
                return 12 + 10 * i;
            if (Find(containers[i], 3) != 3)
                return 13 + 10 * i;
        }

        // The methods an array type synthesises for itself are not generic.
        Type[] indices = { typeof(int), typeof(int) };

        if (typeof(string[,]).GetMethod("Get", 0, indices) == null)
            return 40;
        if (typeof(string[,]).GetMethod("Get", 1, indices) != null)
            return 41;

        // `GetMethod` only ever asks about methods as their type declares them. The property it asks
        // is internal, and answers for an instantiated generic method too: with the same arity as
        // the definition.
        PropertyInfo count = typeof(MethodInfo).GetProperty(
            "GenericParameterCount",
            BindingFlags.Instance | BindingFlags.NonPublic
        );

        if (count == null)
            return 50;

        MethodInfo definition = typeof(Program).GetMethod("Over", 2, new[] { typeof(int) });

        if ((int)count.GetValue(definition) != 2)
            return 51;
        if ((int)count.GetValue(definition.MakeGenericMethod(typeof(int), typeof(string))) != 2)
            return 52;

        MethodInfo onGeneric = typeof(Container<int, long>).GetMethod("Over", 1, new[] { typeof(int) });

        if ((int)count.GetValue(onGeneric.MakeGenericMethod(typeof(string))) != 1)
            return 53;

        return 0;
    }
}
