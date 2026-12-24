using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

// `SystemNative_FSync` and `SystemNative_Sync`, called directly and through the
// managed calls that flush a file to its disk.
//
// Darwin's shim asks for `F_FULLFSYNC` first, and calls `fsync` if that fails.
// Nothing here has a different answer on the two, so the guest asks the runtime
// which it is on.
//
// Exits with 0 if every check passed with Linux's answers, with 100 if every
// check passed with Darwin's, and otherwise with the index of the first that
// failed.
unsafe class Program
{
    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_FSync(IntPtr fd);

    [DllImport("libSystem.Native")]
    static extern void SystemNative_Sync();

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_Pipe(int* pipeFds, int flags);

    // Each has the same number on Linux and macOS.
    const int EBADF = 9;
    const int EINVAL = 22;

    // 0, or the errno negated.
    static int FSync(IntPtr fd)
    {
        int answer = SystemNative_FSync(fd);
        int errno = Marshal.GetLastPInvokeError();
        return answer == 0 ? (errno == 0 ? 0 : int.MaxValue) : answer == -1 && errno > 0 ? -errno : int.MinValue;
    }

    static int Main(string[] args)
    {
        bool linux = OperatingSystem.IsLinux();
        byte[] bytes = { 1, 2, 3, 4, 5 };

        int check = 1;
        using (var stream = new FileStream("f", FileMode.CreateNew, FileAccess.ReadWrite))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
            check = 2;
            if (stream.Position != 5 || new FileInfo("f").Length != 5) return check;
            check = 3;
            if (FSync(stream.SafeFileHandle.DangerousGetHandle()) != 0) return check;
        }

        // One that may not write.
        check = 4;
        using (SafeFileHandle handle = File.OpenHandle("f"))
        {
            RandomAccess.FlushToDisk(handle);
            check = 5;
            if (FSync(handle.DangerousGetHandle()) != 0) return check;
        }

        check = 6;
        SystemNative_Sync();
        if (!File.ReadAllBytes("f").AsSpan().SequenceEqual(bytes)) return check;

        // What has nothing to save.
        int* pipe = stackalloc int[2];
        check = 7;
        if (SystemNative_Pipe(pipe, 0) != 0) return check;
        check = 8;
        if (FSync(pipe[0]) != -EINVAL) return check;
        check = 9;
        if (FSync(pipe[1]) != -EINVAL) return check;
        check = 10;
        if (FSync(-1) != -EBADF) return check;
        check = 11;
        if (FSync(1000) != -EBADF) return check;

        return linux ? 0 : 100;
    }
}
