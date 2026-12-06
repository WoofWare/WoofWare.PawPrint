using System;
using System.Reflection;
using System.Reflection.Emit;

public class Program
{
    // `MethodBase.GetCurrentMethod()` invoked through `MethodInfo.Invoke` once the invoker emits.
    //
    // CoreCLR's walk for `GetCurrentMethod` does not skip reflection infrastructure, so it names
    // whichever frame calls the method reflectively. CoreLib's `MethodBaseInvoker` runs a first
    // invocation through the runtime's own invoker unless the `Switch.System.Reflection.ForceEmitInvoke`
    // switch is set, as the test harness sets it here; then every invocation runs through the
    // `DynamicMethod` it emits, `InvokeStub_MethodBase.GetCurrentMethod`, scoped to CoreLib's module.
    // That stub is the caller, so the answer is that `DynamicMethod`, and the same one each time,
    // because the invoker keeps its stub.
    //
    // Returns 0 on success, or the number of the first check that failed.

    public static int Main(string[] args)
    {
        MethodInfo getCurrentMethod = typeof(MethodBase).GetMethod("GetCurrentMethod", Type.EmptyTypes);

        MethodBase first = (MethodBase) getCurrentMethod.Invoke(null, null);
        if (first == null) return 1;
        if (!(first is DynamicMethod)) return 2;
        if (first.Name != "InvokeStub_MethodBase.GetCurrentMethod") return 3;
        if (first.DeclaringType != null) return 4;
        if (first.Module != typeof(object).Module) return 5;

        MethodBase second = (MethodBase) getCurrentMethod.Invoke(null, null);
        if (!ReferenceEquals(first, second)) return 6;

        return 0;
    }
}
