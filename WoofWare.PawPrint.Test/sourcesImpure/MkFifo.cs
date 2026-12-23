using System;
using System.IO;
using System.Runtime.InteropServices;

// `SystemNative_MkFifo`, called directly: CoreLib's own caller is
// `System.Formats.Tar`, which gives it only permission bits.
//
// The C passes the mode to `mkfifo(3)` unscreened. glibc's adds `S_IFIFO` to it
// and calls `mknod(2)`, so a mode with any other file-type bit is EINVAL there,
// and Linux reads the type before the path. Darwin's `mkfifo(2)` ignores every
// bit above the permissions. The first check with such a mode decides which
// kernel this is, and the rest must agree with it.
//
// Exits with 0 if every check passed with Linux's answers, with 100 if every
// check passed with Darwin's, and otherwise with the index of the first that
// failed.
//
// Seed (see TestImpureCases): g, a file, and dang, a link to nothing.
unsafe class Program
{
    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_MkFifo(byte* path, uint mode);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern IntPtr SystemNative_Open(byte* path, int flags, int mode);

    [DllImport("libSystem.Native")]
    static extern int SystemNative_Close(IntPtr fd);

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
    const int ENOENT = 2;
    const int EFAULT = 14;
    const int EEXIST = 17;
    const int ENOTDIR = 20;
    const int EINVAL = 22;

    const int S_IFIFO = 0x1000;
    const int S_IFREG = 0x8000;

    const int O_WRONLY = 0x0001;
    const int O_CREAT = 0x0020;
    const int O_EXCL = 0x0040;

    const uint OwnerOnly = 0x180; // 0600

    // 0, or the errno negated.
    static int MkFifo(ReadOnlySpan<byte> path, uint mode)
    {
        fixed (byte* p = path)
        {
            int answer = SystemNative_MkFifo(p, mode);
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
        if (MkFifo("fifo\0"u8, OwnerOnly) != 0) return check;
        check = 2;
        if (Mode("fifo\0"u8) != (S_IFIFO | (int)OwnerOnly)) return check;
        check = 3;
        if (File.GetUnixFileMode("fifo") != (UnixFileMode.UserRead | UnixFileMode.UserWrite)) return check;

        // A name that is taken, by anything.
        check = 4;
        if (MkFifo("fifo\0"u8, OwnerOnly) != -EEXIST) return check;
        check = 5;
        if (MkFifo("g\0"u8, OwnerOnly) != -EEXIST) return check;
        check = 6;
        if (MkFifo("dang\0"u8, OwnerOnly) != -EEXIST) return check;

        check = 7;
        if (MkFifo("missing/n\0"u8, OwnerOnly) != -ENOENT) return check;
        check = 8;
        if (MkFifo("g/n\0"u8, OwnerOnly) != -ENOTDIR) return check;
        check = 9;
        if (MkFifo("\0"u8, OwnerOnly) != -ENOENT) return check;
        check = 10;
        if (MkFifo(default, OwnerOnly) != -EFAULT) return check;

        // The umask narrows the mode as it does a new file's.
        check = 11;
        if (MkFifo("open\0"u8, 0x1B6 /* 0666 */) != 0) return check;
        check = 12;
        fixed (byte* p = "file\0"u8)
        {
            IntPtr fd = SystemNative_Open(p, O_WRONLY | O_CREAT | O_EXCL, 0x1B6);
            if ((long)fd < 0 || SystemNative_Close(fd) != 0) return check;
        }
        check = 13;
        if (Mode("open\0"u8) != (Mode("file\0"u8) ^ S_IFREG ^ S_IFIFO)) return check;

        check = 14;
        int typed = MkFifo("n\0"u8, S_IFREG | OwnerOnly);
        if (typed != 0 && typed != -EINVAL) return check;
        bool linux = typed == -EINVAL;
        if (!linux) File.Delete("n");

        // Every file type.
        for (uint type = 0; type < 16; type++)
        {
            check = 20 + (int)type;
            bool made = !linux || type <= 1;
            if (MkFifo("n\0"u8, (type << 12) | OwnerOnly) != (made ? 0 : -EINVAL)) return check;
            if (Mode("n\0"u8) != (made ? S_IFIFO | (int)OwnerOnly : -1)) return check;
            if (made) File.Delete("n");
            if (Mode("n\0"u8) != -1) return check;
        }

        // Neither kernel reads the bits above the type.
        check = 40;
        if (MkFifo("n\0"u8, 0xFFFF0000 | OwnerOnly) != 0) return check;
        check = 41;
        if (Mode("n\0"u8) != (S_IFIFO | (int)OwnerOnly)) return check;

        // Whether the type is read before the path.
        check = 42;
        if (MkFifo("missing/n\0"u8, S_IFREG | OwnerOnly) != (linux ? -EINVAL : -ENOENT)) return check;
        check = 43;
        if (MkFifo(default, S_IFREG | OwnerOnly) != (linux ? -EINVAL : -EFAULT)) return check;

        return linux ? 0 : 100;
    }
}
