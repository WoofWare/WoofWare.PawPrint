using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

public class Program
{
    // An exception raised beneath a struct-marshalling stub has a readable trace, and the stub is
    // not in it. On .NET 10 `PtrToStructure` of a non-blittable struct runs CoreCLR's
    // struct-marshalling IL stub, and CoreCLR records no IL stub's frame in an exception's trace
    // (`StackTraceInfo::AppendElement` returns early for `IsILStub()`). On .NET 11 the same
    // conversion runs through `StructureMarshaler<T>`, an ordinary CoreLib method, which is in the
    // trace; that is a method with a declaring type, so the checks below hold on both.
    //
    // The exact frames are deliberately not pinned: real .NET 10 inlines
    // `DateMarshaler.ConvertToManaged` into the stub and so reports no frame for it, which an
    // interpreter has no reason to reproduce.
    //
    // Returns 0 on success, or the number of the first check that failed.

    [StructLayout(LayoutKind.Sequential)]
    struct WithDateTime
    {
        public int Id;
        public DateTime When;
    }

    public static int Main(string[] args)
    {
        IntPtr ptr = Marshal.AllocHGlobal(32);
        ArgumentException caught = null;

        try
        {
            // The native form of a DateTime field is an OLE Automation date, and NaN is outside
            // its range, so unmarshalling throws.
            Marshal.WriteInt32(ptr, 0, 4);
            Marshal.WriteInt64(ptr, 8, BitConverter.DoubleToInt64Bits(double.NaN));
            Marshal.PtrToStructure<WithDateTime>(ptr);
            return 1;
        }
        catch (ArgumentException e)
        {
            caught = e;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }

        string rendered = caught.StackTrace;
        if (rendered == null) return 2;
        if (!rendered.Contains("DateTime.DoubleDateToTicks(Double value)")) return 3;
        if (!rendered.Contains("Marshal.PtrToStructure[T](IntPtr ptr)")) return 4;
        if (!rendered.Contains("Program.Main(String[] args)")) return 5;

        StackTrace trace = new StackTrace(caught);
        if (trace.FrameCount < 3) return 6;

        for (int i = 0; i < trace.FrameCount; i++)
        {
            MethodBase method = trace.GetFrame(i).GetMethod();
            if (method == null) return 10 + i;
            // A stub has no declaring type; every method that real .NET reports here does.
            if (method.DeclaringType == null) return 40 + i;
        }

        if (trace.GetFrame(0).GetMethod().Name != "DoubleDateToTicks") return 7;
        if (trace.GetFrame(trace.FrameCount - 1).GetMethod().Name != "Main") return 8;

        return 0;
    }
}
