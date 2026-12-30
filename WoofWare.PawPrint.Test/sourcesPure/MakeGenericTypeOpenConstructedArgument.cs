using System;
using System.Collections.Generic;

// `MakeGenericType` on a definition whose parameter has constraints, with an argument that is an
// open construction or an array over a type variable. The runtime judges such an argument as it
// would a closed one: by its definition, and by what it casts to.
public interface IA<T>
{
}

public interface ISelfIface<TSelf> : IEquatable<TSelf>, IA<ISelfIface<TSelf>>
    where TSelf : ISelfIface<TSelf>
{
}

public struct SCrtp<T> : ISelfIface<SCrtp<T>>
{
    public bool Equals(SCrtp<T> other) => true;
}

public class Implements<T> : IA<T>
{
}

public class NeedsClass<X> where X : class
{
}

public class NeedsStruct<X> where X : struct
{
}

public class NeedsNew<X> where X : new()
{
}

public class NeedsIA<X, Y> where X : IA<Y>
{
}

class Program
{
    static bool Refused(Type definition, params Type[] arguments)
    {
        try
        {
            definition.MakeGenericType(arguments);
            return false;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    static int Main(string[] args)
    {
        Type k = typeof(Dictionary<,>).GetGenericArguments()[0];
        Type v = typeof(Dictionary<,>).GetGenericArguments()[1];

        Type open = typeof(SCrtp<>).MakeGenericType(k);
        Type made = typeof(ISelfIface<>).MakeGenericType(open);
        if (!ReferenceEquals(made.GetGenericArguments()[0], open)) return 1;
        if (!made.ContainsGenericParameters) return 2;

        Type list = typeof(List<>).MakeGenericType(k);
        if (Refused(typeof(NeedsClass<>), list)) return 3;
        if (!Refused(typeof(NeedsClass<>), open)) return 4;
        if (Refused(typeof(NeedsStruct<>), open)) return 5;
        if (!Refused(typeof(NeedsStruct<>), list)) return 6;
        if (Refused(typeof(NeedsNew<>), list)) return 7;
        if (!Refused(typeof(NeedsNew<>), k.MakeArrayType())) return 8;

        Type implements = typeof(Implements<>).MakeGenericType(k);
        if (Refused(typeof(NeedsIA<,>), implements, k)) return 9;
        if (!Refused(typeof(NeedsIA<,>), implements, v)) return 10;
        if (!Refused(typeof(ISelfIface<>), implements)) return 11;

        return 0;
    }
}
