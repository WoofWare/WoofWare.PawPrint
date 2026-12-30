using System;
using System.Reflection;

// Reflection over a field of an open type whose arguments share structure. Each step applies
// `Pair<,>` to the type before it twice over, so the type spelled out in full doubles at every
// level, while the runtime holds one object per level.
public class Pair<A, B>
{
    public A First;
    public B Second;
    public int Number;
    public static B Shared;
}

class Program
{
    static int Main(string[] args)
    {
        Type type = typeof(Pair<,>).GetGenericArguments()[0];

        for (int i = 0; i < 40; i++)
        {
            type = typeof(Pair<,>).MakeGenericType(type, type);
        }

        Type argument = type.GetGenericArguments()[0];

        FieldInfo first = type.GetField("First");
        if (first.GetRequiredCustomModifiers().Length != 0) return 1;
        if (!ReferenceEquals(first.FieldType, argument)) return 2;
        if (!ReferenceEquals(type.GetField("Shared").FieldType, argument)) return 3;
        if (type.GetField("Number").FieldType != typeof(int)) return 4;

        return 0;
    }
}
