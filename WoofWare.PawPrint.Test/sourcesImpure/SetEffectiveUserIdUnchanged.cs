using System.Runtime.InteropServices;

// The calls of `SystemNative_SetEUid` which change nothing: on Linux whoever makes them, and on
// macOS for an ordinary user, who alone runs them there.
//
// Exits with 0 for Linux's answers and 100 for macOS's, or with the index of the first check that
// failed. Which of the two it is held to is decided by what each calls -1.
class Program
{
    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_SetEUid(uint euid);

    [DllImport("libSystem.Native")]
    static extern uint SystemNative_GetEUid();

    const int EPERM = 1;
    const int EINVAL = 22;

    static int Main(string[] args)
    {
        uint self = SystemNative_GetEUid();
        if (SystemNative_SetEUid(self) != 0 || SystemNative_GetEUid() != self) return 1;

        // `setresuid` would take this as "leave it alone", so glibc refuses it. To macOS it is an ID
        // like any other, and not this user's.
        if (SystemNative_SetEUid(uint.MaxValue) != -1) return 2;
        int refused = Marshal.GetLastPInvokeError();
        if (refused != EPERM && refused != EINVAL) return 3;
        bool macOs = refused == EPERM;

        // Linux's containers often run as root, who may do these.
        if (macOs)
        {
            if (SystemNative_SetEUid(0) != -1 || Marshal.GetLastPInvokeError() != EPERM) return 4;
            if (SystemNative_SetEUid(self + 1) != -1 || Marshal.GetLastPInvokeError() != EPERM) return 5;
        }

        if (SystemNative_GetEUid() != self) return 6;
        return macOs ? 100 : 0;
    }
}
