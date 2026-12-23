using System;
using System.Runtime.InteropServices;

namespace HelloWorldApp
{
    // Calls libobjc itself rather than through Environment.OSVersion, with a
    // declaration that is not CoreLib's, chosen by argv[0]. The first three ask
    // NSProcessInfo for the OS version in a struct that is not CoreLib's
    // NSOperatingSystemVersion:
    //   (none)      three `long` fields. The layout is the same; on real
    //               macOS 27 the subtraction below gives 25.
    //   auto        three `nint` fields with LayoutKind.Auto, which real .NET
    //               refuses to marshal (MarshalDirectiveException).
    //   marshal-as  three `nint` fields, one marshalled as I4, which real .NET
    //               refuses to load (TypeLoadException).
    // The others declare objc_getClass so that real .NET would marshal its
    // result:
    //   return-marshal-as  the IntPtr it returns is marshalled as I4.
    //   no-preserve-sig    PreserveSig = false, so the native result is an
    //                      HRESULT and the IntPtr an out parameter.
    unsafe class Program
    {
        [StructLayout(LayoutKind.Sequential)]
        struct LongVersion
        {
            public long Major;
            public long Minor;
            public long Patch;
        }

        [StructLayout(LayoutKind.Auto)]
        struct AutoVersion
        {
            public nint Major;
            public nint Minor;
            public nint Patch;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MarshalAsVersion
        {
            [MarshalAs(UnmanagedType.I4)]
            public nint Major;
            public nint Minor;
            public nint Patch;
        }

        [DllImport("/usr/lib/libobjc.dylib")]
        static extern IntPtr objc_getClass(byte* name);

        [DllImport("/usr/lib/libobjc.dylib", EntryPoint = "objc_getClass")]
        [return: MarshalAs(UnmanagedType.I4)]
        static extern IntPtr GetClassMarshalled(byte* name);

        [DllImport("/usr/lib/libobjc.dylib", EntryPoint = "objc_getClass", PreserveSig = false)]
        static extern IntPtr GetClassNoPreserveSig(byte* name);

        [DllImport("/usr/lib/libobjc.dylib")]
        static extern IntPtr sel_getUid(byte* name);

        [DllImport("/usr/lib/libobjc.dylib", EntryPoint = "objc_msgSend")]
        static extern IntPtr SendReturningId(IntPtr self, IntPtr op);

        [DllImport("/usr/lib/libobjc.dylib", EntryPoint = "objc_msgSend")]
        static extern LongVersion SendReturningLongVersion(IntPtr self, IntPtr op);

        [DllImport("/usr/lib/libobjc.dylib", EntryPoint = "objc_msgSend")]
        static extern AutoVersion SendReturningAutoVersion(IntPtr self, IntPtr op);

        [DllImport("/usr/lib/libobjc.dylib", EntryPoint = "objc_msgSend")]
        static extern MarshalAsVersion SendReturningMarshalAsVersion(IntPtr self, IntPtr op);

        static int Main(string[] argv)
        {
            byte* className = stackalloc byte[] { (byte)'N', (byte)'S', (byte)'P', (byte)'r', (byte)'o', (byte)'c', (byte)'e', (byte)'s', (byte)'s', (byte)'I', (byte)'n', (byte)'f', (byte)'o', 0 };
            string declaration = argv.Length == 0 ? "" : argv[0];

            IntPtr cls;
            switch (declaration)
            {
                case "return-marshal-as":
                    cls = GetClassMarshalled(className);
                    break;
                case "no-preserve-sig":
                    cls = GetClassNoPreserveSig(className);
                    break;
                default:
                    cls = objc_getClass(className);
                    break;
            }

            if (cls == IntPtr.Zero)
            {
                return 1;
            }

            byte* processInfoName = stackalloc byte[] { (byte)'p', (byte)'r', (byte)'o', (byte)'c', (byte)'e', (byte)'s', (byte)'s', (byte)'I', (byte)'n', (byte)'f', (byte)'o', 0 };
            IntPtr processInfo = SendReturningId(cls, sel_getUid(processInfoName));
            if (processInfo == IntPtr.Zero)
            {
                return 2;
            }

            byte* versionName = stackalloc byte[] { (byte)'o', (byte)'p', (byte)'e', (byte)'r', (byte)'a', (byte)'t', (byte)'i', (byte)'n', (byte)'g', (byte)'S', (byte)'y', (byte)'s', (byte)'t', (byte)'e', (byte)'m', (byte)'V', (byte)'e', (byte)'r', (byte)'s', (byte)'i', (byte)'o', (byte)'n', 0 };
            IntPtr versionSelector = sel_getUid(versionName);

            switch (declaration)
            {
                case "auto":
                    return (int)SendReturningAutoVersion(processInfo, versionSelector).Major;
                case "marshal-as":
                    return (int)SendReturningMarshalAsVersion(processInfo, versionSelector).Major;
                default:
                    return (int)(SendReturningLongVersion(processInfo, versionSelector).Major - 2L);
            }
        }
    }
}
