using System.Runtime.InteropServices;

// The calls of `SystemNative_SetEUid` which any user on Linux may make, and which change nothing.
//
// Exits with 0, or with the index of the first check that failed.
class Program
{
    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_SetEUid(uint euid);

    [DllImport("libSystem.Native")]
    static extern uint SystemNative_GetEUid();

    const int EINVAL = 22;

    static int Main(string[] args)
    {
        uint self = SystemNative_GetEUid();
        if (SystemNative_SetEUid(self) != 0 || SystemNative_GetEUid() != self) return 1;

        // `setresuid` would take this as "leave it alone", so glibc refuses it.
        if (SystemNative_SetEUid(uint.MaxValue) != -1 || Marshal.GetLastPInvokeError() != EINVAL) return 2;
        return SystemNative_GetEUid() == self ? 0 : 3;
    }
}
