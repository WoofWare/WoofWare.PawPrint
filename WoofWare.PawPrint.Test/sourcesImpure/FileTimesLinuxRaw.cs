using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

// SystemNative_UTimensat and SystemNative_FUTimens called directly, for the
// arguments CoreLib never passes, and `File.SetLast*TimeUtc` given a
// SafeFileHandle, which is how CoreLib reaches FUTimens. Linux only: the
// numbering of UTIME_NOW and UTIME_OMIT, and what is screened before what,
// are Linux's and glibc's. A null path is not among them, because what glibc
// answers for one depends on its version.
//
// The exit code is the index of the first check that failed; 0 means all
// passed.
unsafe class Program
{
    const long UTIME_NOW = 0x3FFFFFFF;
    const long UTIME_OMIT = 0x3FFFFFFE;

    const int ENOENT = 2;
    const int EBADF = 9;
    const int EFAULT = 14;
    const int EINVAL = 22;

    struct TimeSpec
    {
        public long TvSec;
        public long TvNsec;
    }

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_UTimensat(byte* path, TimeSpec* times);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_FUTimens(IntPtr fd, TimeSpec* times);

    static readonly DateTime A = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc).AddTicks(1234567);
    static readonly DateTime B = new DateTime(2011, 12, 13, 14, 15, 16, DateTimeKind.Utc).AddTicks(7654321);

    // Zero for success, and otherwise the errno. A call that answers neither 0,
    // nor -1 with an errno, is an answer no check expects.
    static int Outcome(int returned)
    {
        int errno = Marshal.GetLastPInvokeError();
        return returned == 0 ? 0 : returned == -1 && errno > 0 ? errno : -1;
    }

    static int ByPath(ReadOnlySpan<byte> path, long s0, long n0, long s1, long n1)
    {
        fixed (byte* p = path)
        {
            return ByPointer(p, s0, n0, s1, n1);
        }
    }

    static int ByPointer(byte* path, long s0, long n0, long s1, long n1)
    {
        TimeSpec* times = stackalloc TimeSpec[2];
        times[0] = new TimeSpec { TvSec = s0, TvNsec = n0 };
        times[1] = new TimeSpec { TvSec = s1, TvNsec = n1 };
        return Outcome(SystemNative_UTimensat(path, times));
    }

    static int ByDescriptor(IntPtr fd, long s0, long n0, long s1, long n1)
    {
        TimeSpec* times = stackalloc TimeSpec[2];
        times[0] = new TimeSpec { TvSec = s0, TvNsec = n0 };
        times[1] = new TimeSpec { TvSec = s1, TvNsec = n1 };
        return Outcome(SystemNative_FUTimens(fd, times));
    }

    static bool Holds(string path, DateTime access, DateTime write) =>
        File.GetLastAccessTimeUtc(path) == access && File.GetLastWriteTimeUtc(path) == write;

    static int Main(string[] args)
    {
        int check = 0;

        // The access time is the first of the two, and the nanoseconds are
        // the second field of each.
        check = 1;
        if (ByPath("f\0"u8, 5, 600, 7, 800) != 0) return check;
        if (!Holds("f", DateTime.UnixEpoch.AddSeconds(5).AddTicks(6), DateTime.UnixEpoch.AddSeconds(7).AddTicks(8))) return check;

        // UTIME_OMIT leaves a time alone, and its seconds are not read.
        check = 2;
        if (ByPath("f\0"u8, 99, UTIME_OMIT, 9, 0) != 0) return check;
        if (!Holds("f", DateTime.UnixEpoch.AddSeconds(5).AddTicks(6), DateTime.UnixEpoch.AddSeconds(9))) return check;

        // UTIME_NOW is the clock's time, give or take the clock's coarseness
        // and how long the guest takes to ask.
        check = 3;
        if (ByPath("f\0"u8, 0, UTIME_OMIT, 1_000_000_000, 0) != 0) return check;
        if (ByPath("f\0"u8, 0, UTIME_OMIT, 0, UTIME_NOW) != 0) return check;
        if ((File.GetLastWriteTimeUtc("f") - DateTime.UtcNow).Duration() > TimeSpan.FromHours(1)) return check;
        if (File.GetLastAccessTimeUtc("f") != DateTime.UnixEpoch.AddSeconds(5).AddTicks(6)) return check;

        // Both times omitted succeeds before the path is looked at.
        check = 4;
        if (ByPath("absent\0"u8, 0, UTIME_OMIT, 0, UTIME_OMIT) != 0) return check;
        check = 5;
        if (ByPointer((byte*)123, 0, UTIME_OMIT, 0, UTIME_OMIT) != 0) return check;

        // Otherwise the path is looked at before the nanoseconds are checked.
        check = 6;
        if (ByPath("absent\0"u8, 1, 0, 2, 0) != ENOENT) return check;
        check = 7;
        if (ByPath("absent\0"u8, 1, 1_000_000_000, 2, 0) != ENOENT) return check;
        check = 8;
        if (ByPath("f\0"u8, 1, 1_000_000_000, 2, 0) != EINVAL) return check;
        check = 9;
        if (ByPath("f\0"u8, 1, 0, 2, -1) != EINVAL) return check;
        check = 10;
        if (ByPath("\0"u8, 1, 0, 2, 0) != ENOENT) return check;
        check = 11;
        if (ByPointer((byte*)123, 1, 0, 2, 0) != EFAULT) return check;

        // By descriptor, through the BCL: one opened only for reading will do.
        using (SafeFileHandle handle = File.OpenHandle("g", FileMode.Open, FileAccess.Read))
        {
            check = 20;
            File.SetLastWriteTimeUtc(handle, A);
            File.SetLastAccessTimeUtc(handle, B);
            if (!Holds("g", B, A)) return check;
            check = 21;
            if (File.GetLastWriteTimeUtc(handle) != A || File.GetLastAccessTimeUtc(handle) != B) return check;

            IntPtr fd = handle.DangerousGetHandle();

            check = 22;
            if (ByDescriptor(fd, 5, 600, 7, 800) != 0) return check;
            if (!Holds("g", DateTime.UnixEpoch.AddSeconds(5).AddTicks(6), DateTime.UnixEpoch.AddSeconds(7).AddTicks(8))) return check;
            check = 23;
            if (ByDescriptor(fd, 5, 1_000_000_000, 7, 0) != EINVAL) return check;
            check = 24;
            if (ByDescriptor(fd, 0, UTIME_OMIT, 0, UTIME_OMIT) != 0) return check;
            if (!Holds("g", DateTime.UnixEpoch.AddSeconds(5).AddTicks(6), DateTime.UnixEpoch.AddSeconds(7).AddTicks(8))) return check;
        }

        // A descriptor the process does not hold: only a negative one is
        // screened before the omitted times succeed. -100 is AT_FDCWD.
        check = 30;
        if (ByDescriptor(9999, 1, 0, 2, 0) != EBADF) return check;
        check = 31;
        if (ByDescriptor(9999, 0, UTIME_OMIT, 0, UTIME_OMIT) != 0) return check;
        check = 32;
        if (ByDescriptor(-1, 1, 0, 2, 0) != EBADF) return check;
        check = 33;
        if (ByDescriptor(-1, 0, UTIME_OMIT, 0, UTIME_OMIT) != EBADF) return check;
        check = 34;
        if (ByDescriptor(-100, 1, 0, 2, 0) != EBADF) return check;
        check = 35;
        if (ByDescriptor(-100, 0, UTIME_OMIT, 0, UTIME_OMIT) != EBADF) return check;

        // A failed call changes nothing.
        check = 36;
        if (!Holds("g", DateTime.UnixEpoch.AddSeconds(5).AddTicks(6), DateTime.UnixEpoch.AddSeconds(7).AddTicks(8))) return check;

        return 0;
    }
}
