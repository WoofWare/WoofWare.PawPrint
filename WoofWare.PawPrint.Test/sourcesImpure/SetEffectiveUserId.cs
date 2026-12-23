using System;
using System.IO;
using System.Runtime.InteropServices;

// `SystemNative_SetEUid` on Linux, which System.IO.Pipes calls for `RunAsClient`. An ordinary user
// may only ask for an ID it already has; root may become anyone, and come back.
//
// Exits with 0, or with the index of the first check that failed.
//
// Seed (see TestImpureCases): s, a file only its owner may read.
class Program
{
    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_SetEUid(uint euid);

    [DllImport("libSystem.Native")]
    static extern uint SystemNative_GetEUid();

    const int EPERM = 1;
    const int EINVAL = 22;

    static bool Fails(uint euid, int errno) =>
        SystemNative_SetEUid(euid) == -1 && Marshal.GetLastPInvokeError() == errno;

    static bool Readable()
    {
        try
        {
            return File.ReadAllText("s") == "secret";
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    static int Main(string[] args)
    {
        uint self = SystemNative_GetEUid();

        if (SystemNative_SetEUid(self) != 0 || SystemNative_GetEUid() != self) return 1;
        // `setresuid` would take this as "leave it alone".
        if (!Fails(uint.MaxValue, EINVAL)) return 2;
        if (!Readable()) return 3;

        if (self != 0)
        {
            if (!Fails(self + 1, EPERM) || !Fails(0, EPERM)) return 4;
            return SystemNative_GetEUid() == self ? 0 : 5;
        }

        if (SystemNative_SetEUid(1000) != 0 || SystemNative_GetEUid() != 1000) return 10;
        if (Readable()) return 11;
        if (!Fails(1001, EPERM) || SystemNative_GetEUid() != 1000) return 12;
        // The saved ID is still root's.
        if (SystemNative_SetEUid(0) != 0 || SystemNative_GetEUid() != 0) return 13;
        return Readable() ? 0 : 14;
    }
}
