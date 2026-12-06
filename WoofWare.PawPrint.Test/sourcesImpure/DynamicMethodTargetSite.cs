using System;
using System.Reflection;
using System.Reflection.Emit;

public class Program
{
    // `Exception.TargetSite` of an exception thrown in a `Reflection.Emit` method is the
    // `DynamicMethod` object itself. CoreCLR's `ExceptionNative_GetMethodFromStackTrace` hands back
    // a stub naming the trace's first `MethodDesc`, here the method's `DynamicMethodDesc`, and
    // `RuntimeType.GetMethodBase` asks `RuntimeMethodHandle.GetResolver` for the resolver the
    // method was created with, answering that resolver's `GetDynamicMethod()`.
    //
    // `Exception.Source` is read through `TargetSite`, so it names the module the dynamic method
    // was associated with.
    //
    // Returns 0 on success, or the number of the first check that failed.

    public static int Main(string[] args)
    {
        // `ldarg.0; throw`: token-free, so the exception is chosen by the caller (see
        // DynamicMethodStackTrace.cs).
        DynamicMethod thrower =
            new DynamicMethod("Thrower", typeof(int), new Type[] { typeof(object) }, typeof(Program).Module);
        ILGenerator il = thrower.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Throw);

        Func<object, int> f = (Func<object, int>) thrower.CreateDelegate(typeof(Func<object, int>));

        InvalidOperationException caught;

        try
        {
            f(new InvalidOperationException("raised from a dynamic method"));
            return 1;
        }
        catch (InvalidOperationException e)
        {
            caught = e;
        }

        MethodBase site = caught.TargetSite;
        if (site == null) return 2;
        if (!ReferenceEquals(site, thrower)) return 3;
        if (site.DeclaringType != null) return 4;
        if (site.Name != "Thrower") return 5;

        ParameterInfo[] parameters = site.GetParameters();
        if (parameters.Length != 1) return 6;
        if (parameters[0].ParameterType != typeof(object)) return 7;

        // `TargetSite` caches its answer, so a second read is the same object regardless; it is
        // a second exception that asks the runtime again.
        if (!ReferenceEquals(caught.TargetSite, thrower)) return 8;

        InvalidOperationException again;

        try
        {
            f(new InvalidOperationException("again"));
            return 9;
        }
        catch (InvalidOperationException e)
        {
            again = e;
        }

        if (!ReferenceEquals(again.TargetSite, thrower)) return 10;

        if (again.Source != typeof(Program).Assembly.GetName().Name) return 11;

        return 0;
    }
}
