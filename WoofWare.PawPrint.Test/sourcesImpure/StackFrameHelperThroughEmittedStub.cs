using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;

public class Holder<T>
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int Capture(IntPtr expected, bool expectStub) => Program.CheckFrames(expected, expectStub);
}

public class Program
{
    // `StackTrace.GetStackFramesInternal`, invoked several times through one `MethodInfo` with
    // dynamic code supported.
    //
    // CoreLib runs a method's first reflective invocation through the runtime's own invoker, and
    // every later one through a `DynamicMethod` it emits, `InvokeStub_StackTrace.GetStackFramesInternal`.
    // So from the second capture on, the wrapper around the QCall is called by a method that has
    // CoreLib for its assembly and no declaring type.
    //
    // The test harness registers this case with the dynamic-code switch set to "true", which is
    // also real .NET's default.
    //
    // Returns 0 on success, or the number of the first check that failed.

    const BindingFlags NonPublicStatic = BindingFlags.NonPublic | BindingFlags.Static;
    const BindingFlags NonPublicInstance = BindingFlags.NonPublic | BindingFlags.Instance;

    static readonly Type HelperType =
        typeof(object).Assembly.GetType("System.Diagnostics.StackFrameHelper", true);

    static readonly MethodInfo CaptureFrames = typeof(StackTrace).GetMethod(
        "GetStackFramesInternal", NonPublicStatic, null, new[] { HelperType, typeof(bool), typeof(Exception) }, null);

    // 0 if a frame has the method handle `expected`, and a frame of the emitted stub is present
    // exactly when `expectStub`.
    internal static int CheckFrames(IntPtr expected, bool expectStub)
    {
        object helper = Activator.CreateInstance(HelperType, nonPublic: true);
        CaptureFrames.Invoke(null, new object[] { helper, false, null });

        IntPtr[] handles = (IntPtr[]) HelperType.GetField("rgMethodHandle", NonPublicInstance).GetValue(helper);

        bool sawExpected = false;

        foreach (IntPtr handle in handles)
        {
            sawExpected |= handle == expected;
        }

        if (!sawExpected)
        {
            return 1;
        }

        MethodInfo getMethodBase = HelperType.GetMethod("GetMethodBase", BindingFlags.Public | NonPublicInstance);
        int count = (int) HelperType.GetField("iFrameCount", NonPublicInstance).GetValue(helper);
        bool sawStub = false;

        for (int i = 0; i < count; i++)
        {
            MethodBase method = (MethodBase) getMethodBase.Invoke(helper, new object[] { i });
            sawStub |= method != null && method.Name == "InvokeStub_StackTrace.GetStackFramesInternal";
        }

        return sawStub == expectStub ? 0 : 2;
    }

    public static int Main(string[] args)
    {
        // `Holder<int>` runs code compiled for it alone, so the handle CoreCLR reports for its frame
        // is the one reflection hands out for its method.
        IntPtr expected = typeof(Holder<int>).GetMethod("Capture", NonPublicStatic).MethodHandle.Value;

        for (int i = 0; i < 3; i++)
        {
            int failure = Holder<int>.Capture(expected, expectStub: i > 0);

            if (failure != 0)
            {
                return failure + 10 * i;
            }
        }

        return 0;
    }
}
