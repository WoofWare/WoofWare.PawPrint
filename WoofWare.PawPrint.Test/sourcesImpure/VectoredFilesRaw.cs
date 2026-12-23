using System;
using System.IO;
using System.Runtime.InteropServices;

// `SystemNative_PReadV` and `SystemNative_PWriteV`, called directly, for what CoreLib never passes
// and for what the two kernels answer differently.
//
// Linux takes no iovecs at all, and answers 0 for iovecs of no bytes even of a directory; Darwin
// needs one, and its shim also drops the iovecs past a total of INT_MAX bytes. The first check
// decides which kernel this is, and the rest must agree with it.
//
// Exits with 0 if every check passed with Linux's answers, with 100 if every check passed with
// Darwin's, and otherwise with the index of the first that failed.
//
// Seed (see VectoredFilesRaw.fs): f holding "hello", and a directory d.
unsafe class Program
{
    struct IOVector
    {
        public byte* Base;
        public UIntPtr Count;
    }

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern long SystemNative_PReadV(IntPtr fd, IOVector* vectors, int vectorCount, long fileOffset);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern long SystemNative_PWriteV(IntPtr fd, IOVector* vectors, int vectorCount, long fileOffset);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern IntPtr SystemNative_Open(byte* path, int flags, int mode);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_Pipe(int* fds, int flags);

    // Each has the same number on Linux and macOS.
    const int EBADF = 9;
    const int EFAULT = 14;
    const int EISDIR = 21;
    const int EINVAL = 22;
    const int ESPIPE = 29;

    const int O_RDONLY = 0;
    const int O_WRONLY = 1;
    const int O_RDWR = 2;

    static IntPtr Open(ReadOnlySpan<byte> path, int flags)
    {
        fixed (byte* p = path) return SystemNative_Open(p, flags, 0);
    }

    // The count, or the errno negated.
    static long Outcome(long returned)
    {
        int errno = Marshal.GetLastPInvokeError();
        return returned == -1 && errno > 0 ? -errno : returned;
    }

    static long Read(IntPtr fd, IOVector* vectors, int count, long offset) =>
        Outcome(SystemNative_PReadV(fd, vectors, count, offset));

    static long Write(IntPtr fd, IOVector* vectors, int count, long offset) =>
        Outcome(SystemNative_PWriteV(fd, vectors, count, offset));

    static int Main(string[] args)
    {
        // From the C heap rather than the stack: Linux answers EFAULT for a length that takes an
        // address past the end of user space, which the stack can be within 2 GB of.
        byte* storage = (byte*)NativeMemory.Alloc(16);
        IOVector* vectors = stackalloc IOVector[2];
        IntPtr file = Open("f\0"u8, O_RDWR);
        IntPtr readOnly = Open("f\0"u8, O_RDONLY);
        IntPtr writeOnly = Open("f\0"u8, O_WRONLY);
        IntPtr directory = Open("d\0"u8, O_RDONLY);
        int* pipe = stackalloc int[2];

        int check = 1;
        if ((long)file < 0 || (long)readOnly < 0 || (long)writeOnly < 0 || (long)directory < 0) return check;
        if (SystemNative_Pipe(pipe, 0) != 0) return check;

        void Fill(long first, long second)
        {
            new Span<byte>(storage, 16).Fill((byte)'.');
            vectors[0] = new IOVector { Base = storage, Count = (UIntPtr)first };
            vectors[1] = new IOVector { Base = storage + 8, Count = (UIntPtr)second };
        }

        bool Stored(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second) =>
            new ReadOnlySpan<byte>(storage, 8).SequenceEqual(first)
            && new ReadOnlySpan<byte>(storage + 8, 8).SequenceEqual(second);

        // No iovecs.
        check = 2;
        Fill(3, 4);
        long none = Read(file, vectors, 0, 0);
        if (none != 0 && none != -EINVAL) return check;
        bool linux = none == 0;
        check = 3;
        if (Read(file, null, 0, 0) != none || Write(file, null, 0, 0) != none) return check;
        check = 4;
        if (Read(file, vectors, -1, 0) != -EINVAL || Write(file, vectors, -1, 0) != -EINVAL) return check;

        check = 5;
        if (Read(file, vectors, 2, 0) != 5 || !Stored("hel....."u8, "lo......"u8)) return check;

        // Iovecs of no bytes.
        check = 6;
        Fill(0, 0);
        if (Read(file, vectors, 2, 0) != 0 || Write(file, vectors, 2, 0) != 0) return check;
        check = 7;
        if (Read(directory, vectors, 2, 0) != (linux ? 0 : -EISDIR)) return check;
        check = 8;
        Fill(3, 4);
        if (Read(directory, vectors, 2, 0) != -EISDIR) return check;

        // Lengths no buffer has, of which the read fills only the file's bytes.
        // Darwin's shim drops the iovec that takes the total past INT_MAX.
        check = 9;
        Fill(3, int.MaxValue);
        if (Read(file, vectors, 2, 0) != (linux ? 5 : 3)) return check;
        check = 10;
        if (!Stored("hel....."u8, linux ? "lo......"u8 : "........"u8)) return check;
        check = 11;
        Fill(1L + int.MaxValue, 0);
        if (Read(file, vectors, 1, 0) != (linux ? 5 : -EINVAL)) return check;

        // The descriptor and the offset.
        Fill(1, 1);
        check = 20;
        if (Read(writeOnly, vectors, 2, 0) != -EBADF || Write(readOnly, vectors, 2, 0) != -EBADF) return check;
        check = 21;
        if (Read(new IntPtr(9999), vectors, 2, 0) != -EBADF || Write(new IntPtr(9999), vectors, 2, 0) != -EBADF) return check;
        check = 22;
        if (Read(new IntPtr(pipe[0]), vectors, 2, 0) != -ESPIPE || Write(new IntPtr(pipe[1]), vectors, 2, 0) != -ESPIPE) return check;
        check = 23;
        if (Read(file, vectors, 2, -1) != -EINVAL || Write(file, vectors, 2, -1) != -EINVAL) return check;
        // A negative offset beside a bad descriptor.
        check = 24;
        if (Read(new IntPtr(9999), vectors, 2, -1) != (linux ? -EINVAL : -EBADF)) return check;
        check = 25;
        if (Write(new IntPtr(9999), vectors, 2, -1) != -EINVAL) return check;

        // A null buffer, which the read reaches only if there are bytes for it.
        check = 26;
        vectors[0] = new IOVector { Base = null, Count = (UIntPtr)2 };
        if (Read(file, vectors, 1, 0) != -EFAULT || Read(file, vectors, 1, 5) != 0) return check;
        // A null array: on macOS the shim itself reads it, and faults.
        check = 27;
        if (linux && (Read(file, null, 1, 0) != -EFAULT || Write(file, null, 1, 0) != -EFAULT)) return check;

        check = 30;
        Fill(2, 3);
        "AB"u8.CopyTo(new Span<byte>(storage, 8));
        "CDE"u8.CopyTo(new Span<byte>(storage + 8, 8));
        if (Write(writeOnly, vectors, 2, 4) != 5) return check;
        check = 31;
        if (File.ReadAllText("f") != "hellABCDE") return check;

        return linux ? 0 : 100;
    }
}
