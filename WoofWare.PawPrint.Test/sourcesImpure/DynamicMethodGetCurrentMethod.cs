using System;
using System.Reflection;
using System.Reflection.Emit;

public class Program
{
    // `MethodBase.GetCurrentMethod()` called from a `Reflection.Emit` method is the `DynamicMethod`
    // object itself. CoreCLR's `MethodBase_GetCurrentMethod` answers the caller's
    // `LoadTypicalMethodDefinition()`, which is the method's `DynamicMethodDesc` unchanged, and
    // `RuntimeType.GetMethodBase` asks `RuntimeMethodHandle.GetResolver` for the resolver the method
    // was created with, answering that resolver's `GetDynamicMethod()`.
    //
    // Returns 0 on success, or the number of the first check that failed.

    public static int Main(string[] args)
    {
        MethodInfo getCurrentMethod = typeof(MethodBase).GetMethod("GetCurrentMethod", Type.EmptyTypes);

        // `ldarg.0; ldc.i4.0; call GetCurrentMethod; stelem.ref; ret`: the call is not in tail
        // position, so no JIT can elide this method's frame and have the walk name its caller.
        DynamicMethod here =
            new DynamicMethod("Here", typeof(void), new Type[] { typeof(object[]) }, typeof(Program).Module);
        ILGenerator il = here.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Call, getCurrentMethod);
        il.Emit(OpCodes.Stelem_Ref);
        il.Emit(OpCodes.Ret);

        Action<object[]> f = (Action<object[]>) here.CreateDelegate(typeof(Action<object[]>));

        object[] slot = new object[1];
        f(slot);

        MethodBase m = slot[0] as MethodBase;
        if (m == null) return 1;
        if (!ReferenceEquals(m, here)) return 2;
        if (m.DeclaringType != null) return 3;
        if (m.Name != "Here") return 4;

        ParameterInfo[] parameters = m.GetParameters();
        if (parameters.Length != 1) return 5;
        if (parameters[0].ParameterType != typeof(object[])) return 6;

        // A second call asks the runtime again, and must find the same object.
        slot[0] = null;
        f(slot);
        if (!ReferenceEquals(slot[0], here)) return 7;

        return 0;
    }
}
