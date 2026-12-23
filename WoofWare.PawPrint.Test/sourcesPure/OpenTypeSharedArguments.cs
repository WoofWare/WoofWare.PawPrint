using System;
using System.Collections.Generic;

public class Pair<A, B> { }

// Each level passes `Pair<T, T>` on, so the base chain of `C16<>` holds each level's argument twice in
// the next one's, and the argument at the root denotes a tree of 2^16 leaves.
public class C0<T> { }
public class C1<T> : C0<Pair<T, T>> { }
public class C2<T> : C1<Pair<T, T>> { }
public class C3<T> : C2<Pair<T, T>> { }
public class C4<T> : C3<Pair<T, T>> { }
public class C5<T> : C4<Pair<T, T>> { }
public class C6<T> : C5<Pair<T, T>> { }
public class C7<T> : C6<Pair<T, T>> { }
public class C8<T> : C7<Pair<T, T>> { }
public class C9<T> : C8<Pair<T, T>> { }
public class C10<T> : C9<Pair<T, T>> { }
public class C11<T> : C10<Pair<T, T>> { }
public class C12<T> : C11<Pair<T, T>> { }
public class C13<T> : C12<Pair<T, T>> { }
public class C14<T> : C13<Pair<T, T>> { }
public class C15<T> : C14<Pair<T, T>> { }
public class C16<T> : C15<Pair<T, T>> { }

public static class Program
{
    // Open types that hold one argument in two positions, many levels deep. Building such a type,
    // finding it again, and comparing it with one reached another way are each one step per level.
    //
    // Exit code is the index of the first failing check, so a failure names itself.
    public static int Main()
    {
        const int depth = 16;

        Type u = typeof(C16<>).GetGenericArguments()[0];

        Type[] built = new Type[depth + 1];
        built[0] = u;
        for (int i = 0; i < depth; i++)
        {
            built[i + 1] = typeof(Pair<,>).MakeGenericType(built[i], built[i]);
        }

        // The same constructions asked for again are the same `Type` objects.
        Type again = u;
        for (int i = 0; i < depth; i++)
        {
            again = typeof(Pair<,>).MakeGenericType(again, again);
            if (!ReferenceEquals(again, built[i + 1])) return 1;
        }

        // The base chain reaches each of them by substitution.
        Type current = typeof(C16<>);
        for (int i = 1; i <= depth; i++)
        {
            current = current.BaseType!;
            Type argument = current.GetGenericArguments()[0];
            if (!ReferenceEquals(argument, built[i])) return 2;
        }

        if (!ReferenceEquals(current.GetGenericTypeDefinition(), typeof(C0<>))) return 3;
        if (current.BaseType != typeof(object)) return 4;
        if (!built[depth].IsVisible) return 5;
        if (!built[depth].ContainsGenericParameters) return 6;

        return 0;
    }
}
