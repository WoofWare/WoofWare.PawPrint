using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

// Darwin's hidden flag, UF_HIDDEN: through `SystemNative_LChflags` and
// `SystemNative_FChflags` called directly, and as the BCL's
// `FileAttributes.Hidden`. Run against the Darwin flavour alone
// (ChflagsDarwin.fs), and compared with real .NET on a Darwin host.
//
// The exit code is the index of the first check that failed; 0 means all
// passed.
//
// Seed (see ChflagsDarwin.fs): files f and g, l -> f, and a directory d holding
// files a and b.
unsafe class Program
{
    [DllImport("libSystem.Native")]
    static extern int SystemNative_LChflagsCanSetHiddenFlag();

    [DllImport("libSystem.Native")]
    static extern int SystemNative_CanGetHiddenFlag();

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_LChflags(byte* path, uint flags);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_FChflags(IntPtr fd, uint flags);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_Pipe(int* fds, int flags);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_Close(IntPtr fd);

    const uint UF_HIDDEN = 0x8000;
    // Only a privileged process may set it, and the real runtime's may be one.
    const uint SF_ARCHIVED = 0x10000;

    const int EPERM = 1;
    const int ENOENT = 2;
    const int EBADF = 9;
    const int EFAULT = 14;
    const int ENOTDIR = 20;
    const int EINVAL = 22;

    // Zero for success, and otherwise the errno. A call that answers neither 0,
    // nor -1 with an errno, is an answer no check expects.
    static int Outcome(int returned)
    {
        int errno = Marshal.GetLastPInvokeError();
        return returned == 0 ? 0 : returned == -1 && errno > 0 ? errno : -1;
    }

    static int ByPath(ReadOnlySpan<byte> path, uint flags)
    {
        fixed (byte* p = path) return Outcome(SystemNative_LChflags(p, flags));
    }

    static int ByDescriptor(IntPtr fd, uint flags) => Outcome(SystemNative_FChflags(fd, flags));

    static bool Hidden(string path) => (File.GetAttributes(path) & FileAttributes.Hidden) != 0;

    static string Visible(string directory) =>
        string.Join(",", Directory.GetFiles(directory, "*", new EnumerationOptions { AttributesToSkip = FileAttributes.Hidden })
            .Select(Path.GetFileName).OrderBy(name => name, StringComparer.Ordinal));

    static int Main(string[] args)
    {
        int check = 1;
        if (SystemNative_LChflagsCanSetHiddenFlag() != 1 || SystemNative_CanGetHiddenFlag() != 1) return check;

        check = 2;
        if (Hidden("f")) return check;
        check = 3;
        if (ByPath("f\0"u8, UF_HIDDEN) != 0 || !Hidden("f")) return check;
        // The word replaces the flags rather than adding to them.
        check = 4;
        if (ByPath("f\0"u8, 0) != 0 || Hidden("f")) return check;
        // The top two bits are ignored.
        check = 5;
        if (ByPath("f\0"u8, 0xC0000000 | UF_HIDDEN) != 0 || !Hidden("f")) return check;
        check = 6;
        if (ByPath("f\0"u8, 0xC0000000) != 0 || Hidden("f")) return check;

        // A symbolic link's own flags, not its target's.
        check = 7;
        if (ByPath("l\0"u8, UF_HIDDEN) != 0 || !Hidden("l") || Hidden("f")) return check;

        check = 10;
        if (!Environment.IsPrivilegedProcess
            && (ByPath("f\0"u8, SF_ARCHIVED | UF_HIDDEN) != EPERM || Hidden("f"))) return check;
        check = 11;
        if (ByPath("absent\0"u8, UF_HIDDEN) != ENOENT) return check;
        check = 12;
        if (ByPath("f/x\0"u8, UF_HIDDEN) != ENOTDIR) return check;
        check = 13;
        if (ByPath(default, UF_HIDDEN) != EFAULT) return check;

        using (SafeFileHandle handle = File.OpenHandle("g", FileMode.Open, FileAccess.Read))
        {
            IntPtr fd = handle.DangerousGetHandle();
            check = 20;
            if (ByDescriptor(fd, UF_HIDDEN) != 0 || !Hidden("g")) return check;
            check = 21;
            if (ByDescriptor(fd, 0) != 0 || Hidden("g")) return check;
            check = 22;
            if (!Environment.IsPrivilegedProcess && ByDescriptor(fd, SF_ARCHIVED) != EPERM) return check;

            // The BCL, by handle.
            check = 23;
            File.SetAttributes(handle, FileAttributes.Hidden);
            if (File.GetAttributes(handle) != FileAttributes.Hidden || !Hidden("g")) return check;
            check = 24;
            File.SetAttributes(handle, FileAttributes.Normal);
            if (File.GetAttributes(handle) != FileAttributes.Normal || Hidden("g")) return check;
        }

        check = 25;
        if (ByDescriptor((IntPtr)4242, UF_HIDDEN) != EBADF) return check;
        check = 26;
        if (ByDescriptor((IntPtr)(-1), UF_HIDDEN) != EBADF) return check;
        int* pipe = stackalloc int[2];
        check = 27;
        if (SystemNative_Pipe(pipe, 0) != 0) return check;
        check = 28;
        if (ByDescriptor(pipe[0], UF_HIDDEN) != EINVAL) return check;
        check = 29;
        if (SystemNative_Close(pipe[0]) != 0 || SystemNative_Close(pipe[1]) != 0) return check;

        // The BCL, by path, on a file and on a directory.
        check = 30;
        File.SetAttributes("f", FileAttributes.Hidden | FileAttributes.ReadOnly);
        if (File.GetAttributes("f") != (FileAttributes.Hidden | FileAttributes.ReadOnly)) return check;
        check = 31;
        File.SetAttributes("f", FileAttributes.Normal);
        if (File.GetAttributes("f") != FileAttributes.Normal) return check;
        check = 32;
        new DirectoryInfo("d").Attributes |= FileAttributes.Hidden;
        if (new DirectoryInfo("d").Attributes != (FileAttributes.Hidden | FileAttributes.Directory)) return check;

        // An enumeration that skips what is hidden.
        check = 33;
        if (Visible("d") != "a,b") return check;
        check = 34;
        File.SetAttributes("d/a", FileAttributes.Hidden);
        if (Visible("d") != "b") return check;
        check = 35;
        if (Directory.GetFiles("d").Length != 2) return check;

        return 0;
    }
}
