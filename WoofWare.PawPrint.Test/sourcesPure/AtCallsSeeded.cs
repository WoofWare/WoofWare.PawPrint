using System;
using System.Runtime.InteropServices;

// .NET 11's `SystemNative_OpenAt`, `SystemNative_MkDirAt` and
// `SystemNative_UnlinkAt`, called directly. CoreLib's one caller is the
// shared-memory code under its cross-process named mutexes.
//
// The seed holds a `g` at the top and another in `d`, so that a call which
// ignored its directory descriptor would find the wrong one. Every errno
// checked has the same number on Linux and macOS.
//
// .NET 10's libSystem.Native has none of the three, so there the first call
// raises `EntryPointNotFoundException`, and this exits 100.
//
// The exit code is the index of the first check that failed; 0 means all
// passed.
unsafe class Program
{
    const int O_RDONLY = 0x0000;
    const int O_RDWR = 0x0002;
    const int O_CLOEXEC = 0x0010;
    const int O_CREAT = 0x0020;
    const int O_EXCL = 0x0040;
    const int AT_REMOVEDIR = 1;

    const int ENOENT = 2;
    const int EBADF = 9;
    const int EEXIST = 17;
    const int ENOTDIR = 20;
    const int EINVAL = 22;

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern IntPtr SystemNative_Open(byte* path, int flags, int mode);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern IntPtr SystemNative_OpenAt(IntPtr dirfd, byte* path, int flags, int mode);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_MkDirAt(IntPtr dirfd, byte* path, int mode);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_UnlinkAt(IntPtr dirfd, byte* path, int flags);

    [DllImport("libSystem.Native")]
    static extern int SystemNative_Read(IntPtr fd, byte* buffer, int count);

    [DllImport("libSystem.Native")]
    static extern int SystemNative_Close(IntPtr fd);

    [DllImport("libSystem.Native")]
    static extern int SystemNative_FcntlGetFD(IntPtr fd);

    const int Unexpected = int.MinValue;

    // The answer, or the errno negated.
    static int Answer(long returned)
    {
        int errno = Marshal.GetLastPInvokeError();
        return returned >= 0 ? (int)returned : returned == -1 && errno > 0 ? -errno : Unexpected;
    }

    static int Open(ReadOnlySpan<byte> path, int flags)
    {
        fixed (byte* p = path) return Answer((long)SystemNative_Open(p, flags, 0));
    }

    static int OpenAt(long dirfd, ReadOnlySpan<byte> path, int flags, int mode = 0)
    {
        fixed (byte* p = path) return Answer((long)SystemNative_OpenAt((IntPtr)dirfd, p, flags, mode));
    }

    static int MkDirAt(long dirfd, ReadOnlySpan<byte> path, int mode)
    {
        fixed (byte* p = path) return Answer(SystemNative_MkDirAt((IntPtr)dirfd, p, mode));
    }

    static int UnlinkAt(long dirfd, ReadOnlySpan<byte> path, int flags)
    {
        fixed (byte* p = path) return Answer(SystemNative_UnlinkAt((IntPtr)dirfd, p, flags));
    }

    // Closes `fd`, and says whether it was open.
    static bool Opened(int fd) => fd >= 0 && SystemNative_Close((IntPtr)fd) == 0;

    static void Nothing() { }

    static int Main(string[] args)
    {
        int check = 1;
        int d = Open("d\0"u8, O_RDONLY);
        if (d < 0) return check;

        check = 2;
        int nested;
        try
        {
            nested = OpenAt(d, "g\0"u8, O_RDONLY | O_CLOEXEC);
        }
        catch (EntryPointNotFoundException)
        {
            return 100;
        }
        if (nested < 0) return check;
        check = 3;
        byte* buffer = stackalloc byte[16];
        if (SystemNative_Read((IntPtr)nested, buffer, 16) != 6 || buffer[0] != (byte)'n') return check;
        check = 4;
        if (SystemNative_FcntlGetFD((IntPtr)nested) != 1) return check;

        // A relative path needs `dirfd` to be a directory.
        check = 5;
        if (OpenAt(nested, "g\0"u8, O_RDONLY) != -ENOTDIR) return check;
        check = 6;
        if (MkDirAt(nested, "sub\0"u8, 0x1C0) != -ENOTDIR) return check;
        check = 7;
        if (UnlinkAt(nested, "g\0"u8, 0) != -ENOTDIR) return check;
        check = 8;
        if (!Opened(nested)) return check;

        // And to be open.
        check = 9;
        if (OpenAt(4242, "g\0"u8, O_RDONLY) != -EBADF) return check;
        check = 10;
        if (MkDirAt(4242, "sub\0"u8, 0x1C0) != -EBADF) return check;
        check = 11;
        if (UnlinkAt(4242, "g\0"u8, 0) != -EBADF) return check;

        // An absolute path does not look at it.
        check = 12;
        if (!Opened(OpenAt(4242, "/\0"u8, O_RDONLY))) return check;
        check = 13;
        int root = MkDirAt(4242, "/\0"u8, 0x1C0);
        if (root >= 0 || root == -EBADF) return check;

        // Only the low 32 bits of `dirfd` reach the kernel.
        check = 14;
        if (!Opened(OpenAt(d + (1L << 32), "g\0"u8, O_RDONLY))) return check;

        // A flag word the shim does not know is refused ahead of `dirfd`.
        check = 15;
        if (OpenAt(4242, "g\0"u8, 0x2000) != -EINVAL) return check;
        fixed (byte* p = "g\0"u8)
        {
            // So a `dirfd` that is no number at all is never looked at.
            IntPtr code = (IntPtr)(delegate*<void>)&Nothing;
            if (Answer((long)SystemNative_OpenAt(code, p, 0x2000, 0)) != -EINVAL) return check;
        }
        check = 16;
        if (UnlinkAt(4242, "g\0"u8, 2) != -EINVAL) return check;
        check = 17;
        if (UnlinkAt(d, "g\0"u8, AT_REMOVEDIR | 2) != -EINVAL) return check;

        // Creation, with a mode that lets the owner open the result again.
        check = 18;
        if (OpenAt(d, "new\0"u8, O_RDWR) != -ENOENT) return check;
        check = 19;
        if (!Opened(OpenAt(d, "new\0"u8, O_RDWR | O_CREAT | O_EXCL, 0x180))) return check;
        check = 20;
        if (OpenAt(d, "new\0"u8, O_RDWR | O_CREAT | O_EXCL, 0x180) != -EEXIST) return check;
        check = 21;
        if (!Opened(Open("d/new\0"u8, O_RDWR))) return check;
        check = 22;
        if (MkDirAt(d, "sub\0"u8, 0x1C0) != 0) return check;
        check = 23;
        if (MkDirAt(d, "sub\0"u8, 0x1C0) != -EEXIST) return check;
        check = 24;
        if (!Opened(Open("d/sub\0"u8, O_RDONLY))) return check;

        // Removal: each flag word removes only its own kind of object.
        check = 25;
        if (UnlinkAt(d, "new\0"u8, AT_REMOVEDIR) != -ENOTDIR) return check;
        check = 26;
        if (UnlinkAt(d, "sub\0"u8, 0) >= 0 || !Opened(Open("d/sub\0"u8, O_RDONLY))) return check;
        check = 27;
        if (UnlinkAt(d, "new\0"u8, 0) != 0 || Open("d/new\0"u8, O_RDONLY) != -ENOENT) return check;
        check = 28;
        if (UnlinkAt(d, "sub\0"u8, AT_REMOVEDIR) != 0 || Open("d/sub\0"u8, O_RDONLY) != -ENOENT) return check;
        check = 29;
        if (UnlinkAt(d, "g\0"u8, 0) != 0 || !Opened(Open("g\0"u8, O_RDONLY))) return check;
        check = 30;
        if (UnlinkAt(d, "g\0"u8, 0) != -ENOENT) return check;

        return Opened(d) ? 0 : 31;
    }
}
