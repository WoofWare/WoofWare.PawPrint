using System;
using System.IO;
using System.Runtime.InteropServices;

// `FileStream.Lock` and `FileStream.Unlock`, and the `SystemNative_LockFileRegion`
// they call: Linux's `fcntl(F_SETLK)`. On Darwin the managed methods throw, and
// the guest calls the shim only with the ranges that it refuses itself.
//
// The locks are the process's, so nothing here is ever in the way of anything
// else here.
//
// Exits with 0 if every check passed with Linux's answers, with 100 if every
// check passed with Darwin's, and otherwise with the index of the first that
// failed.
unsafe class Program
{
    enum LockType : short
    {
        F_RDLCK = 0,
        F_WRLCK = 1,
        F_UNLCK = 2,
    }

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_LockFileRegion(IntPtr fd, long offset, long length, LockType lockType);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_Pipe(int* pipeFds, int flags);

    // Each has the same number on Linux and macOS.
    const int EBADF = 9;
    const int EINVAL = 22;

    // 0, or the errno negated.
    static int Lock(IntPtr fd, long offset, long length, LockType lockType)
    {
        int answer = SystemNative_LockFileRegion(fd, offset, length, lockType);
        int errno = Marshal.GetLastPInvokeError();
        return answer == 0 ? 0 : answer == -1 && errno > 0 ? -errno : int.MinValue;
    }

    static bool Unsupported(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (PlatformNotSupportedException)
        {
            return true;
        }
    }

    static int Main(string[] args)
    {
        bool linux = OperatingSystem.IsLinux();
        int check = 1;

        File.WriteAllBytes("f", new byte[10]);
        using var stream = new FileStream("f", FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        IntPtr fd = stream.SafeFileHandle.DangerousGetHandle();

        // The shim's own check, ahead of the descriptor's.
        if (Lock(fd, -1, 1, LockType.F_WRLCK) != -EINVAL) return check;
        check = 2;
        if (Lock(fd, 0, -1, LockType.F_UNLCK) != -EINVAL) return check;
        check = 3;
        if (Lock(-1, 0, -1, LockType.F_RDLCK) != -EINVAL) return check;
        check = 6;
        // No descriptor at all, which the shim has not looked at.
        if (Lock(typeof(int).TypeHandle.Value, -1, 1, LockType.F_WRLCK) != -EINVAL) return check;
        check = 7;
        // Nor any length, which a negative offset stops it from looking at.
        if (Lock(-1, -1, (long)typeof(int).TypeHandle.Value, LockType.F_WRLCK) != -EINVAL) return check;

        if (!linux)
        {
#pragma warning disable CA1416
            check = 4;
            if (!Unsupported(() => stream.Lock(0, 5))) return check;
            check = 5;
            if (!Unsupported(() => stream.Unlock(0, 5))) return check;
#pragma warning restore CA1416
            return 100;
        }

        check = 10;
        stream.Lock(0, 5);
        check = 11;
        stream.Lock(3, 0);
        check = 12;
        stream.Unlock(0, 4);
        check = 13;
        // Nothing of it is locked.
        stream.Unlock(100, 1);
        check = 14;
        stream.Lock(long.MaxValue, 1);

        check = 15;
        if (Lock(fd, 0, 5, LockType.F_RDLCK) != 0) return check;
        // A type the shim does not know unlocks.
        check = 16;
        if (Lock(fd, 0, 5, (LockType)7) != 0) return check;

        check = 17;
        using (var reader = new FileStream("f", FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            // Read-locks, as the stream cannot write.
            reader.Lock(0, 5);
            check = 18;
            if (Lock(reader.SafeFileHandle.DangerousGetHandle(), 0, 5, LockType.F_WRLCK) != -EBADF) return check;
            check = 19;
            reader.Unlock(0, 5);
        }

        check = 20;
        using (var writer = new FileStream("f", FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            if (Lock(writer.SafeFileHandle.DangerousGetHandle(), 0, 5, LockType.F_RDLCK) != -EBADF) return check;
        }

        int* pipe = stackalloc int[2];
        check = 21;
        if (SystemNative_Pipe(pipe, 0) != 0) return check;
        check = 22;
        if (Lock(pipe[0], 0, 5, LockType.F_RDLCK) != 0) return check;
        check = 23;
        if (Lock(-1, 0, 5, LockType.F_RDLCK) != -EBADF) return check;

        return 0;
    }
}
