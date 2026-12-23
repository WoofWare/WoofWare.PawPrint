using System;
using System.Runtime.InteropServices;

// `SystemNative_LChflags` and `SystemNative_FChflags` in a Linux shim, which is
// built without `lchflags(2)`: each answers -1 with ENOTSUP and makes no system
// call, so nothing about its arguments matters. Run against the Linux flavour
// alone (ChflagsLinuxRaw.fs), and compared with real .NET on a Linux host.
//
// The exit code is the index of the first check that failed; 0 means all
// passed.
unsafe class Program
{
    const int ENOTSUP = 95;

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_LChflags(byte* path, uint flags);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_FChflags(IntPtr fd, uint flags);

    static void Nothing() { }

    static bool Unsupported(int returned) =>
        Marshal.GetLastPInvokeError() == ENOTSUP && returned == -1;

    static int Main(string[] args)
    {
        // The root exists, and "nx" does not.
        fixed (byte* root = "/\0"u8, missing = "nx\0"u8)
        {
            if (!Unsupported(SystemNative_LChflags(root, 0))) return 1;
            if (!Unsupported(SystemNative_LChflags(missing, 0x8000))) return 2;
        }

        if (!Unsupported(SystemNative_LChflags(null, uint.MaxValue))) return 3;
        if (!Unsupported(SystemNative_LChflags((byte*)(delegate*<void>)&Nothing, 0))) return 4;

        if (!Unsupported(SystemNative_FChflags((IntPtr)0, 0))) return 5;
        if (!Unsupported(SystemNative_FChflags((IntPtr)4242, 0x8000))) return 6;
        if (!Unsupported(SystemNative_FChflags((IntPtr)(-1), uint.MaxValue))) return 7;
        if (!Unsupported(SystemNative_FChflags((IntPtr)(delegate*<void>)&Nothing, 0))) return 8;

        return 0;
    }
}
