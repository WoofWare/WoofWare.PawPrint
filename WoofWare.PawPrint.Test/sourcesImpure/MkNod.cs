using System;
using System.IO;
using System.Runtime.InteropServices;

// `SystemNative_MkNod`, called directly: CoreLib's own caller is
// `System.Formats.Tar`, which asks for devices alone.
//
// The process has no privilege. Linux makes it a FIFO or a regular file, and
// Darwin a FIFO alone. glibc refuses a device number that needs more than the 32
// bits the system call takes, before it looks at anything else, and Darwin's
// `makedev` always gives 32. The first check with such a number decides which
// kernel this is, and the rest must agree with it.
//
// Exits with 0 if every check passed with Linux's answers, with 100 if every
// check passed with Darwin's, and otherwise with the index of the first that
// failed.
//
// Seed (see MkNod.fs): g, a file.
unsafe class Program
{
    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_MkNod(byte* path, uint mode, uint major, uint minor);

    [StructLayout(LayoutKind.Sequential)]
    struct FileStatus
    {
        public int Flags;
        public int Mode;
        public uint Uid;
        public uint Gid;
        public long Size;
        public long ATime;
        public long ATimeNsec;
        public long MTime;
        public long MTimeNsec;
        public long CTime;
        public long CTimeNsec;
        public long BirthTime;
        public long BirthTimeNsec;
        public long Dev;
        public long RDev;
        public long Ino;
        public uint UserFlags;
    }

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_LStat(byte* path, FileStatus* output);

    // Each has the same number on Linux and macOS.
    const int EPERM = 1;
    const int ENOENT = 2;
    const int EFAULT = 14;
    const int EEXIST = 17;
    const int EINVAL = 22;

    const uint S_IFIFO = 0x1000;
    const uint S_IFCHR = 0x2000;
    const uint S_IFDIR = 0x4000;
    const uint S_IFBLK = 0x6000;
    const uint S_IFREG = 0x8000;
    const uint S_IFMT = 0xF000;

    const uint OwnerOnly = 0x180; // 0600

    // 0, or the errno negated.
    static int MkNod(ReadOnlySpan<byte> path, uint mode, uint major, uint minor)
    {
        fixed (byte* p = path)
        {
            int answer = SystemNative_MkNod(p, mode, major, minor);
            int errno = Marshal.GetLastPInvokeError();
            return answer == 0 ? 0 : answer == -1 && errno > 0 ? -errno : int.MinValue;
        }
    }

    // The whole mode of what `path` names, or -1 if it names nothing.
    static int Mode(ReadOnlySpan<byte> path)
    {
        FileStatus status;
        fixed (byte* p = path) return SystemNative_LStat(p, &status) == 0 ? status.Mode : -1;
    }

    static int Main(string[] args)
    {
        int check = 1;
        if (MkNod("fifo\0"u8, S_IFIFO | OwnerOnly, 0, 0) != 0) return check;
        check = 2;
        if (Mode("fifo\0"u8) != (int)(S_IFIFO | OwnerOnly)) return check;
        check = 3;
        if (MkNod("fifo\0"u8, S_IFIFO | OwnerOnly, 0, 0) != -EEXIST) return check;
        check = 4;
        if (MkNod("g\0"u8, S_IFIFO | OwnerOnly, 0, 0) != -EEXIST) return check;
        check = 5;
        if (MkNod("missing/n\0"u8, S_IFIFO | OwnerOnly, 0, 0) != -ENOENT) return check;
        check = 6;
        if (MkNod(default, S_IFIFO | OwnerOnly, 0, 0) != -EFAULT) return check;

        // The largest number whose parts Linux's system call has room for. A
        // FIFO has no use for it.
        check = 7;
        if (MkNod("n\0"u8, S_IFIFO | OwnerOnly, 0xFFF, 0xFFFFF) != 0) return check;
        check = 8;
        if (Mode("n\0"u8) != (int)(S_IFIFO | OwnerOnly)) return check;
        File.Delete("n");

        check = 9;
        int wide = MkNod("n\0"u8, S_IFIFO | OwnerOnly, 0x1000, 0);
        if (wide != 0 && wide != -EINVAL) return check;
        bool linux = wide == -EINVAL;
        if (!linux) File.Delete("n");
        check = 10;
        if (Mode("n\0"u8) != -1) return check;

        check = 11;
        if (MkNod("n\0"u8, S_IFIFO | OwnerOnly, 0, 0x100000) != (linux ? -EINVAL : 0)) return check;
        if (!linux) File.Delete("n");
        check = 12;
        if (MkNod("n\0"u8, S_IFIFO | OwnerOnly, uint.MaxValue, uint.MaxValue) != (linux ? -EINVAL : 0)) return check;
        if (!linux) File.Delete("n");

        // Whether the number is looked at before the path and the type.
        check = 13;
        if (MkNod("missing/n\0"u8, S_IFIFO | OwnerOnly, 0x1000, 0) != (linux ? -EINVAL : -ENOENT)) return check;
        check = 14;
        if (MkNod(default, S_IFIFO | OwnerOnly, 0x1000, 0) != (linux ? -EINVAL : -EFAULT)) return check;
        check = 15;
        if (MkNod("n\0"u8, S_IFDIR | OwnerOnly, 0x1000, 0) != (linux ? -EINVAL : -EPERM)) return check;

        // What takes privilege to make.
        check = 20;
        if (MkNod("n\0"u8, S_IFCHR | OwnerOnly, 1, 3) != -EPERM) return check;
        check = 21;
        if (MkNod("n\0"u8, S_IFBLK | OwnerOnly, 1, 3) != -EPERM) return check;
        check = 22;
        if (MkNod("n\0"u8, S_IFDIR | OwnerOnly, 0, 0) != -EPERM) return check;
        check = 23;
        if (MkNod("n\0"u8, S_IFMT | OwnerOnly, 0, 0) != (linux ? -EINVAL : -EPERM)) return check;
        // Darwin asks for the privilege before it reads the path.
        check = 24;
        if (MkNod("missing/n\0"u8, S_IFCHR | OwnerOnly, 1, 3) != (linux ? -ENOENT : -EPERM)) return check;
        check = 25;
        if (Mode("n\0"u8) != -1) return check;

        // A regular file, named by its type or by none.
        for (uint type = 0; type <= S_IFREG; type += S_IFREG)
        {
            check = 30 + (int)(type >> 15);
            if (MkNod("n\0"u8, type | OwnerOnly, 1, 3) != (linux ? 0 : -EPERM)) return check;
            check = 32 + (int)(type >> 15);
            if (Mode("n\0"u8) != (linux ? (int)(S_IFREG | OwnerOnly) : -1)) return check;
            if (linux) File.Delete("n");
        }

        return linux ? 0 : 100;
    }
}
