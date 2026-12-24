using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

// `SystemNative_FAllocate`, called directly and through a file created with a
// preallocation size: Linux's `fallocate(FALLOC_FL_KEEP_SIZE)`, and Darwin's
// `fcntl(F_PREALLOCATE)`. Neither changes the file's length or its bytes.
//
// Linux refuses to allocate nothing, and Darwin does it. The first check of that
// decides which kernel this is, and the rest must agree with it.
//
// Exits with 0 if every check passed with Linux's answers, with 100 if every
// check passed with Darwin's, and otherwise with the index of the first that
// failed.
unsafe class Program
{
    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_FAllocate(IntPtr fd, long offset, long length);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_Pipe(int* pipeFds, int flags);

    // Each has the same number on Linux and macOS.
    const int EBADF = 9;
    const int EINVAL = 22;
    const int ESPIPE = 29;

    // 0, or the errno negated.
    static int FAllocate(IntPtr fd, long length)
    {
        int answer = SystemNative_FAllocate(fd, 0, length);
        int errno = Marshal.GetLastPInvokeError();
        return answer == 0 ? 0 : answer == -1 && errno > 0 ? -errno : int.MinValue;
    }

    static int Main(string[] args)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            PreallocationSize = 100_000,
        };

        bool linux;
        int check = 1;
        using (var stream = new FileStream("f", options))
        {
            if (stream.Length != 0 || new FileInfo("f").Length != 0) return check;
            check = 2;
            stream.Write(new byte[] { 1, 2, 3 });
            stream.Flush();
            if (new FileInfo("f").Length != 3) return check;

            IntPtr fd = stream.SafeFileHandle.DangerousGetHandle();
            check = 3;
            if (FAllocate(fd, 50_000) != 0) return check;
            check = 4;
            if (FAllocate(fd, 200_000) != 0) return check;
            check = 5;
            if (new FileInfo("f").Length != 3) return check;

            check = 6;
            int nothing = FAllocate(fd, 0);
            if (nothing != 0 && nothing != -EINVAL) return check;
            linux = nothing == -EINVAL;
            check = 7;
            if (FAllocate(fd, -1) != -EINVAL) return check;
        }

        check = 8;
        if (!File.ReadAllBytes("f").AsSpan().SequenceEqual(new byte[] { 1, 2, 3 })) return check;

        check = 9;
        using (SafeFileHandle handle = File.OpenHandle("g", FileMode.CreateNew, FileAccess.Write, preallocationSize: 1))
        {
            if (RandomAccess.GetLength(handle) != 0) return check;
        }

        // One that may not write. Linux looks at the length before that.
        check = 10;
        using (SafeFileHandle handle = File.OpenHandle("f"))
        {
            if (FAllocate(handle.DangerousGetHandle(), 4096) != -EBADF) return check;
            check = 11;
            if (FAllocate(handle.DangerousGetHandle(), -1) != (linux ? -EINVAL : -EBADF)) return check;
        }

        int* pipe = stackalloc int[2];
        check = 12;
        if (SystemNative_Pipe(pipe, 0) != 0) return check;
        check = 13;
        if (FAllocate(pipe[1], 4096) != (linux ? -ESPIPE : -EBADF)) return check;
        check = 14;
        if (FAllocate(-1, 4096) != -EBADF) return check;
        check = 15;
        if (FAllocate(-1, -1) != -EBADF) return check;

        return linux ? 0 : 100;
    }
}
