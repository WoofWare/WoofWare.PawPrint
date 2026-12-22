using System;
using System.Runtime.InteropServices;

// PAL_O_DIRECTORY (0x1000), which .NET 11's shipped libSystem.Native knows and
// .NET 10's refuses. CoreLib passes it only on .NET 11, and the `pal_io.h` at
// the public v11.0.0 tag does not define it, so this comparison with the
// shipped library is what holds PawPrint to it.
//
// The exit code is the index of the first check that failed; 0 means all
// passed.
unsafe class Program
{
    const int O_RDONLY = 0x0000;
    const int O_CLOEXEC = 0x0010;
    const int O_CREAT = 0x0020;
    const int O_DIRECTORY = 0x1000;

    // The same number on Linux and Darwin.
    const int EFAULT = 14;
    const int ENOTDIR = 20;
    const int EINVAL = 22;

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern IntPtr SystemNative_Open(byte* path, int flags, int mode);

    [DllImport("libSystem.Native")]
    static extern int SystemNative_Close(IntPtr fd);

    [DllImport("libSystem.Native")]
    static extern int SystemNative_FcntlGetFD(IntPtr fd);

    [DllImport("libSystem.Native")]
    static extern int SystemNative_FcntlSetFD(IntPtr fd, int flags);

    // The descriptor, or the errno negated.
    static int Open(ReadOnlySpan<byte> path, int flags)
    {
        fixed (byte* p = path)
        {
            int fd = (int)SystemNative_Open(p, flags, 0);
            return fd >= 0 ? fd : -Marshal.GetLastPInvokeError();
        }
    }

    static int Main(string[] args)
    {
        bool known = Environment.Version.Major >= 11;
        int check = 0;

        check = 1;
        int directory = Open("d\0"u8, O_RDONLY | O_DIRECTORY | O_CLOEXEC);
        if (known ? directory < 0 : directory != -EINVAL) return check;
        check = 2;
        if (known && SystemNative_FcntlGetFD((IntPtr)directory) != 1) return check;
        if (known && SystemNative_Close((IntPtr)directory) != 0) return check;

        check = 3;
        if (Open("f\0"u8, O_RDONLY | O_DIRECTORY) != (known ? -ENOTDIR : -EINVAL)) return check;

        // The next bit up is known to neither.
        check = 4;
        if (Open("d\0"u8, O_RDONLY | 0x2000) != -EINVAL) return check;

        // `fcntl(F_SETFD)` is handed the same conversion: a bit it knows
        // leaves FD_CLOEXEC's own bit clear, and one it does not makes the
        // argument -1, which sets it.
        check = 5;
        int file = Open("f\0"u8, O_RDONLY);
        if (file < 0) return check;
        check = 6;
        if (SystemNative_FcntlSetFD((IntPtr)file, O_DIRECTORY) != 0) return check;
        if ((SystemNative_FcntlGetFD((IntPtr)file) & 1) != (known ? 0 : 1)) return check;
        if (SystemNative_Close((IntPtr)file) != 0) return check;

        // The kernel refuses this pair before it reads the path, which
        // otherwise answers EFAULT.
        check = 7;
        if (Open(default, O_RDONLY) != -EFAULT) return check;
        check = 8;
        if (Open(default, O_CREAT | O_DIRECTORY) != -EINVAL) return check;

        return 0;
    }
}
