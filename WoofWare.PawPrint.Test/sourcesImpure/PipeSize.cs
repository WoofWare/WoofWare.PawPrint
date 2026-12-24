using System;
using System.Runtime.InteropServices;

// `SystemNative_FcntlGetPipeSz` and `SystemNative_FcntlSetPipeSz`: Linux's
// `F_GETPIPE_SZ` and `F_SETPIPE_SZ`. Darwin has neither, and its shim refuses
// both whatever the descriptor.
//
// Exits with 0 if every check passed with Linux's answers, with 100 if every
// check passed with Darwin's, and otherwise with the index of the first that
// failed.
unsafe class Program
{
    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_FcntlGetPipeSz(IntPtr fd);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_FcntlSetPipeSz(IntPtr fd, int size);

    [DllImport("libSystem.Native")]
    static extern int SystemNative_FcntlCanGetSetPipeSz();

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_Pipe(int* pipeFds, int flags);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_Write(IntPtr fd, byte* buffer, int bufferSize);

    const int EBADF = 9;
    const int EBUSY = 16;
    const int EINVAL = 22;
    const int DarwinENOTSUP = 45;

    // What the call answered, or the errno negated.
    static int Answer(int answer)
    {
        int errno = Marshal.GetLastPInvokeError();
        return answer >= 0 ? answer : answer == -1 && errno > 0 ? -errno : int.MinValue;
    }

    static int Get(IntPtr fd) => Answer(SystemNative_FcntlGetPipeSz(fd));
    static int Set(IntPtr fd, int size) => Answer(SystemNative_FcntlSetPipeSz(fd, size));

    static int Main(string[] args)
    {
        bool linux = SystemNative_FcntlCanGetSetPipeSz() != 0;

        int* pipe = stackalloc int[2];
        int check = 1;
        if (SystemNative_Pipe(pipe, 0) != 0) return check;
        IntPtr reader = pipe[0], writer = pipe[1];

        if (!linux)
        {
            check = 2;
            if (Get(reader) != -DarwinENOTSUP) return check;
            check = 3;
            if (Set(writer, 4096) != -DarwinENOTSUP) return check;
            check = 4;
            if (Get(-1) != -DarwinENOTSUP) return check;
            check = 5;
            if (Set(-1, -1) != -DarwinENOTSUP) return check;
            // No descriptor at all, which the shim does not look at.
            check = 6;
            if (Get(typeof(int).TypeHandle.Value) != -DarwinENOTSUP) return check;
            check = 7;
            if (Set(typeof(int).TypeHandle.Value, 4096) != -DarwinENOTSUP) return check;
            return 100;
        }

        check = 10;
        if (Get(reader) != 65536 || Get(writer) != 65536) return check;

        // Rounded up to a power of two pages, and the pipe's rather than the end's.
        check = 11;
        if (Set(reader, 1) != 4096 || Get(writer) != 4096) return check;
        check = 12;
        if (Set(writer, 8193) != 16384 || Get(reader) != 16384) return check;

        // Not below what it holds.
        check = 13;
        byte* bytes = stackalloc byte[5000];
        if (SystemNative_Write(writer, bytes, 5000) != 5000) return check;
        check = 14;
        if (Set(writer, 4096) != -EBUSY || Get(writer) != 16384) return check;
        check = 15;
        if (Set(writer, 8192) != 8192) return check;

        check = 16;
        if (Set(writer, 0) != -EBUSY || Get(writer) != 8192) return check;
        check = 17;
        if (Set(writer, -1) != -EINVAL) return check;
        check = 18;
        if (Get(-1) != -EBADF || Set(-1, 4096) != -EBADF) return check;

        return 0;
    }
}
