using System;
using System.IO;
using System.Runtime.InteropServices;

// SystemNative_UTimensat called directly, for the arguments CoreLib never
// passes. Darwin only: the numbering of UTIME_NOW and UTIME_OMIT, and what is
// screened before what, are Darwin's.
//
// The exit code is the index of the first check that failed; 0 means all
// passed.
unsafe class Program
{
    const long UTIME_NOW = -1;
    const long UTIME_OMIT = -2;

    const int ENOENT = 2;
    const int EFAULT = 14;

    struct TimeSpec
    {
        public long TvSec;
        public long TvNsec;
    }

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_UTimensat(byte* path, TimeSpec* times);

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

    static bool Holds(string path, long accessTicks, long writeTicks) =>
        File.GetLastAccessTimeUtc(path) == DateTime.UnixEpoch.AddTicks(accessTicks)
        && File.GetLastWriteTimeUtc(path) == DateTime.UnixEpoch.AddTicks(writeTicks);

    static int Main(string[] args)
    {
        int check = 0;

        // The access time is the first of the two, and the nanoseconds are
        // the second field of each.
        check = 1;
        if (ByPath("f\0"u8, 5, 600, 7, 800) != 0) return check;
        if (!Holds("f", 50_000_006, 70_000_008)) return check;

        // UTIME_OMIT leaves a time alone, and its seconds are not read.
        check = 2;
        if (ByPath("f\0"u8, 99, UTIME_OMIT, 9, 0) != 0) return check;
        if (!Holds("f", 50_000_006, 90_000_000)) return check;

        // UTIME_NOW is the clock's time, give or take the clock's coarseness
        // and how long the guest takes to ask.
        check = 3;
        if (ByPath("f\0"u8, 0, UTIME_OMIT, 1_000_000_000, 0) != 0) return check;
        if (ByPath("f\0"u8, 0, UTIME_OMIT, 0, UTIME_NOW) != 0) return check;
        if ((File.GetLastWriteTimeUtc("f") - DateTime.UtcNow).Duration() > TimeSpan.FromHours(1)) return check;
        if (File.GetLastAccessTimeUtc("f") != DateTime.UnixEpoch.AddTicks(50_000_006)) return check;

        // The nanoseconds are not screened: a second's worth is carried.
        check = 4;
        if (ByPath("f\0"u8, 5, 1_000_000_000, 7, 0) != 0) return check;
        if (!Holds("f", 60_000_000, 70_000_000)) return check;

        // The path is looked at even when both times are omitted.
        check = 5;
        if (ByPath("absent\0"u8, 0, UTIME_OMIT, 0, UTIME_OMIT) != ENOENT) return check;
        check = 6;
        if (ByPath("absent\0"u8, 1, 0, 2, 0) != ENOENT) return check;
        check = 7;
        if (ByPath("\0"u8, 1, 0, 2, 0) != ENOENT) return check;
        check = 8;
        if (ByPointer(null, 0, UTIME_OMIT, 0, UTIME_OMIT) != EFAULT) return check;
        check = 9;
        if (ByPointer(null, 1, 0, 2, 0) != EFAULT) return check;
        check = 10;
        if (ByPointer((byte*)123, 1, 0, 2, 0) != EFAULT) return check;

        // A symbolic link's own times, not its target's.
        check = 11;
        if (ByPath("l\0"u8, 11, 0, 12, 0) != 0) return check;
        if (!Holds("l", 110_000_000, 120_000_000)) return check;
        check = 12;
        if (!Holds("f", 60_000_000, 70_000_000)) return check;

        return 0;
    }
}
