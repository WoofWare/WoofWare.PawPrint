using System;
using System.Collections.Generic;

// `Array.CreateInstance` and `Array.CreateInstanceFromArrayType` on element types that
// contain a generic variable. The runtime makes no array of one, and says which rule
// refused it.
public class Base<T>
{
}

public class Derived<U> : Base<U[]>
{
}

class Program
{
    const string OpenType = "Cannot create arrays of open type.";
    const string ByRefLike = "Cannot create arrays of ByRef-like values.";
    const string NeverAllowed = "Type is not supported.";

    static bool Refused(Func<Array> create, string message)
    {
        try
        {
            create();
            return false;
        }
        catch (NotSupportedException e)
        {
            return e.Message == message;
        }
    }

    static int Main(string[] args)
    {
        Type variable = typeof(Base<>).GetGenericArguments()[0];
        Type constructed = typeof(Derived<>).BaseType;
        Type arrayOverVariable = constructed.GetGenericArguments()[0];

        if (!Refused(() => Array.CreateInstance(typeof(Base<>), 1), OpenType)) return 1;
        if (!Refused(() => Array.CreateInstance(constructed, 1), OpenType)) return 2;
        if (!Refused(() => Array.CreateInstance(constructed, 1, 1), OpenType)) return 3;
        if (!Refused(() => Array.CreateInstance(arrayOverVariable, 1), OpenType)) return 4;
        if (!Refused(() => Array.CreateInstance(typeof(KeyValuePair<,>), 1), OpenType)) return 5;

        // Checked first, so an open ref struct is refused for being one.
        if (!Refused(() => Array.CreateInstance(typeof(Span<>), 1), ByRefLike)) return 6;

        if (!Refused(() => Array.CreateInstance(variable, 1), NeverAllowed)) return 7;
        if (!Refused(() => Array.CreateInstance(variable.MakeByRefType(), 1), NeverAllowed)) return 8;

        if (!Refused(() => Array.CreateInstanceFromArrayType(arrayOverVariable, 1), OpenType)) return 9;
        if (!Refused(() => Array.CreateInstanceFromArrayType(constructed.MakeArrayType(), 1), OpenType)) return 10;
        if (!Refused(() => Array.CreateInstanceFromArrayType(variable.MakePointerType().MakeArrayType(), 1), OpenType)) return 11;

        // The refusal is of the element, whatever the length.
        if (!Refused(() => Array.CreateInstance(constructed, 0), OpenType)) return 12;

        if (Array.CreateInstance(typeof(Base<int>), 2).Length != 2) return 13;

        return 0;
    }
}
