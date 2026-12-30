using System;
using System.Runtime.CompilerServices;

// `RuntimeHelpers.RunClassConstructor` on a type containing a generic variable does
// nothing: such a type has no statics to initialise.
public static class Log
{
    public static int Runs;
}

public class Base<T>
{
    static Base()
    {
        Log.Runs++;
    }

    public static int Value;
}

public class OverVariable<U> : Base<U>
{
}

public class OverArray<U> : Base<U[]>
{
}

class Program
{
    static void Run(Type t) => RuntimeHelpers.RunClassConstructor(t.TypeHandle);

    static int Main(string[] args)
    {
        Run(typeof(Base<>));
        Run(typeof(OverVariable<>).BaseType);
        Run(typeof(OverArray<>).BaseType);
        Run(typeof(Base<>).GetGenericArguments()[0]);
        Run(typeof(OverArray<>).BaseType.GetGenericArguments()[0]);
        if (Log.Runs != 0) return 1;

        // The control: a closed instantiation's does run, and once.
        Run(typeof(Base<string>));
        Run(typeof(Base<string>));
        if (Log.Runs != 1) return 2;

        return 0;
    }
}
