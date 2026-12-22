using System;
using System.Collections.Generic;

public static class Program
{
    // Closed types that hold one argument in two positions, many levels deep. Making such a type and
    // finding it again are each one step per level.
    //
    // Exit code is the index of the first failing check, so a failure names itself.
    public static int Main()
    {
        const int depth = 20;

        Type[] built = new Type[depth + 1];
        built[0] = typeof(string);
        for (int i = 0; i < depth; i++)
        {
            built[i + 1] = typeof(KeyValuePair<,>).MakeGenericType(built[i], built[i]);
        }

        // The same constructions asked for again are the same `Type` objects.
        Type again = typeof(string);
        for (int i = 0; i < depth; i++)
        {
            again = typeof(KeyValuePair<,>).MakeGenericType(again, again);
            if (!ReferenceEquals(again, built[i + 1])) return 1;
        }

        if (built[2] != typeof(KeyValuePair<KeyValuePair<string, string>, KeyValuePair<string, string>>)) return 2;

        // Each level is read back through its arguments.
        Type current = built[depth];
        for (int i = depth; i > 0; i--)
        {
            Type[] arguments = current.GetGenericArguments();
            if (arguments.Length != 2) return 3;
            if (!ReferenceEquals(arguments[0], arguments[1])) return 4;
            if (!ReferenceEquals(arguments[0], built[i - 1])) return 5;
            current = arguments[0];
        }

        if (current != typeof(string)) return 6;
        if (built[depth].ContainsGenericParameters) return 7;

        return 0;
    }
}
