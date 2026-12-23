using System;
using System.IO;

// utimensat(2) through the BCL: `File.SetLastWriteTimeUtc`,
// `File.SetLastAccessTimeUtc`, and their `Directory` and `FileSystemInfo`
// counterparts, each given a path (SystemNative_UTimensat), with both times
// read back after every change.
//
// Creation times are not asked about: what the BCL reports for one differs
// between Linux, which cannot set it, and Darwin, which can.
//
// The exit code is the index of the first check that failed; 0 means all
// passed. Kept below 128, since an exit code is eight bits.
class Program
{
    static readonly DateTime A = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc).AddTicks(1234567);
    static readonly DateTime B = new DateTime(2011, 12, 13, 14, 15, 16, DateTimeKind.Utc).AddTicks(7654321);
    static readonly DateTime C = new DateTime(2031, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    // Before the epoch, and not on a whole second: the seconds round down and
    // the nanoseconds are positive.
    static readonly DateTime BeforeEpoch = DateTime.UnixEpoch.AddTicks(-15_000_001);

    static bool Holds(string path, DateTime access, DateTime write) =>
        File.GetLastAccessTimeUtc(path) == access && File.GetLastWriteTimeUtc(path) == write;

    static int Main(string[] args)
    {
        int check = 0;

        // Each time in turn: setting one keeps the other.
        check = 1;
        File.SetLastWriteTimeUtc("f", A);
        if (File.GetLastWriteTimeUtc("f") != A) return check;
        check = 2;
        File.SetLastAccessTimeUtc("f", B);
        if (!Holds("f", B, A)) return check;
        check = 3;
        File.SetLastWriteTimeUtc("f", C);
        if (!Holds("f", B, C)) return check;

        // A time before the epoch, and the epoch itself.
        check = 4;
        File.SetLastWriteTimeUtc("f", BeforeEpoch);
        if (!Holds("f", B, BeforeEpoch)) return check;
        check = 5;
        File.SetLastAccessTimeUtc("f", DateTime.UnixEpoch);
        if (!Holds("f", DateTime.UnixEpoch, BeforeEpoch)) return check;

        // The contents are untouched.
        check = 6;
        if (new FileInfo("f").Length != 5) return check;

        // A directory, whose entries keep their own times.
        check = 7;
        File.SetLastWriteTimeUtc("d/g", B);
        Directory.SetLastWriteTimeUtc("d", A);
        if (Directory.GetLastWriteTimeUtc("d") != A) return check;
        check = 8;
        Directory.SetLastAccessTimeUtc("d", C);
        if (!Holds("d", C, A)) return check;
        check = 9;
        if (File.GetLastWriteTimeUtc("d/g") != B) return check;

        // A symbolic link's own times, not its target's, and so a dangling
        // link's too.
        check = 10;
        File.SetLastAccessTimeUtc("t", A);
        File.SetLastWriteTimeUtc("t", A);
        File.SetLastWriteTimeUtc("lt", B);
        if (File.GetLastWriteTimeUtc("lt") != B) return check;
        check = 11;
        if (!Holds("t", A, A)) return check;
        check = 12;
        File.SetLastWriteTimeUtc("dang", C);
        if (File.GetLastWriteTimeUtc("dang") != C) return check;
        check = 13;
        if (File.Exists("nx")) return check;

        // The setters on FileSystemInfo, which drop what they had cached.
        check = 14;
        FileInfo info = new FileInfo("h");
        DateTime before = info.LastWriteTimeUtc;
        info.LastWriteTimeUtc = A;
        if (before == A || info.LastWriteTimeUtc != A) return check;
        check = 15;
        info.LastAccessTimeUtc = B;
        if (!Holds("h", B, A)) return check;

        // Nothing there to change.
        check = 16;
        try
        {
            File.SetLastWriteTimeUtc("absent", A);
            return check;
        }
        catch (FileNotFoundException)
        {
        }
        check = 17;
        if (File.Exists("absent")) return check;

        return 0;
    }
}
