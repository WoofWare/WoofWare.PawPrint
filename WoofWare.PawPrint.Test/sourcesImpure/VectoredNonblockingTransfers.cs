using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

// .NET 11's `SystemNative_ReadV` and `SystemNative_WriteV`: `readv` and `writev`
// which, if a non-blocking descriptor is not ready, wait in `poll` and are made
// again. `RandomAccess` makes them to move several buffers through a file that
// cannot seek, such as a pipe.
//
// The guest is compiled against .NET 10's reference pack, so it reaches
// `CreateAnonymousPipe` by reflection.
//
// A thread which sleeps lets another reach its wait. Where the answer would
// differ if it did not, the sleep is long.
//
// The exit code names the first check that failed; 0 means all passed.
unsafe class Program
{
    delegate void AnonymousPipeMaker(out SafeFileHandle readHandle, out SafeFileHandle writeHandle, bool asyncRead, bool asyncWrite);

    struct IOVector
    {
        public byte* Base;
        public UIntPtr Count;
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    static extern int Kill(int pid, int sig);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern long SystemNative_ReadV(IntPtr fd, IOVector* vectors, int vectorCount);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern long SystemNative_WriteV(IntPtr fd, IOVector* vectors, int vectorCount);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_Pipe(int* pipeFds, int flags);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_Read(IntPtr fd, byte* buffer, int bufferSize);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_Write(IntPtr fd, byte* buffer, int bufferSize);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_Close(IntPtr fd);

    [DllImport("libSystem.Native")]
    static extern int SystemNative_ConvertErrorPlatformToPal(int platformErrno);

    // Whether the kernel is Darwin's, which the harness says by the presence of a
    // file. `OperatingSystem.IsMacOS` answers for the CoreLib the guest runs on.
    static readonly bool Darwin = File.Exists("darwin");

    // Interop.Sys.PipeFlags.
    const int NonBlockRead = 0x0400;
    const int NonBlockWrite = 0x0800;

    // Interop.Error.
    const int EAGAIN = 0x10006;
    const int EBADF = 0x10008;
    const int EPIPE = 0x10043;

    const int SIGTERM = 15;

    // The same number on Linux and macOS.
    const int PlatformEINTR = 4;

    static int LastError() => SystemNative_ConvertErrorPlatformToPal(Marshal.GetLastPInvokeError());

    static byte* Memory;

    // Two iovecs, at `Memory` and 100 bytes on from there.
    static void Describe(IOVector* vectors, int first, int second)
    {
        vectors[0] = new IOVector { Base = Memory, Count = (UIntPtr)first };
        vectors[1] = new IOVector { Base = Memory + 100, Count = (UIntPtr)second };
    }

    // What the call answered, or the PAL's error negated.
    static long Read(IntPtr fd, int first, int second)
    {
        IOVector* vectors = stackalloc IOVector[2];
        Describe(vectors, first, second);
        long answer = SystemNative_ReadV(fd, vectors, 2);
        return answer == -1 ? -LastError() : answer;
    }

    static long Write(IntPtr fd, int first, int second)
    {
        IOVector* vectors = stackalloc IOVector[2];
        Describe(vectors, first, second);
        long answer = SystemNative_WriteV(fd, vectors, 2);
        return answer == -1 ? -LastError() : answer;
    }

    static bool WriteBytes(IntPtr fd, params byte[] bytes)
    {
        fixed (byte* p = bytes) return SystemNative_Write(fd, p, bytes.Length) == bytes.Length;
    }

    static (IntPtr Reader, IntPtr Writer) MakePipe(int flags)
    {
        int* fds = stackalloc int[2];
        if (SystemNative_Pipe(fds, flags) != 0) throw new InvalidOperationException();
        return (fds[0], fds[1]);
    }

    // Writes until the pipe takes no more. Its write end is non-blocking.
    static int Fill(IntPtr writer)
    {
        byte[] bytes = new byte[4096];
        int total = 0;
        fixed (byte* p = bytes)
        {
            int answer;
            while ((answer = SystemNative_Write(writer, p, bytes.Length)) > 0) total += answer;
        }

        return LastError() == EAGAIN ? total : -1;
    }

    // A background thread, so that a check which fails while it waits still ends the
    // process.
    static Thread Later(int milliseconds, Action action)
    {
        var thread = new Thread(() =>
        {
            Thread.Sleep(milliseconds);
            action();
        });
        thread.IsBackground = true;
        thread.Start();
        return thread;
    }

    static int Reads()
    {
        // Bytes that are there already, over both iovecs and into an empty one.
        (IntPtr reader, IntPtr writer) = MakePipe(NonBlockRead);
        if (!WriteBytes(writer, 1, 2, 3)) return 1;
        if (Read(reader, 2, 4) != 3 || Memory[0] != 1 || Memory[1] != 2 || Memory[100] != 3) return 2;
        if (!WriteBytes(writer, 4)) return 3;
        if (Read(reader, 0, 4) != 1 || Memory[100] != 4) return 4;

        // Bytes that come later.
        Thread other = Later(20, () => WriteBytes(writer, 5, 6, 7));
        if (Read(reader, 1, 4) != 3 || Memory[0] != 5 || Memory[100] != 6 || Memory[101] != 7) return 5;
        other.Join();

        // No iovecs, and no room in any.
        if (SystemNative_ReadV(reader, (IOVector*)Memory, 0) != (Darwin ? -1 : 0)) return 6;
        if (Read(reader, 0, 0) != 0) return 7;

        // The writer going while the reader waits, and once it has gone.
        other = Later(20, () => SystemNative_Close(writer));
        if (Read(reader, 2, 2) != 0) return 8;
        other.Join();
        if (Read(reader, 2, 2) != 0) return 9;
        if (SystemNative_Close(reader) != 0) return 10;
        if (Read(-1, 2, 2) != -EBADF) return 11;

        using var receiver = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        receiver.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        other = Later(20, () => sender.SendTo(new byte[] { 8, 9, 10 }, receiver.LocalEndPoint));
        if (Read(receiver.Handle, 1, 4) != 3 || Memory[0] != 8 || Memory[100] != 9 || Memory[101] != 10) return 12;
        other.Join();
        return 0;
    }

    // Another thread points the iovecs elsewhere while the call waits. A blocking
    // descriptor's `readv` read the array before it slept; a non-blocking one's
    // is made again after the `poll`, and reads it again.
    static int Repointed(bool blocking)
    {
        (IntPtr reader, IntPtr writer) = MakePipe(blocking ? 0 : NonBlockRead);
        IOVector* vectors = stackalloc IOVector[2];
        Describe(vectors, 1, 2);
        new Span<byte>(Memory, 400).Clear();
        Thread other = Later(500, () =>
        {
            vectors[0].Base = Memory + 200;
            vectors[1].Base = Memory + 300;
            WriteBytes(writer, 1, 2, 3);
        });
        long answer = SystemNative_ReadV(reader, vectors, 2);
        other.Join(); // It writes to this frame's `vectors`.
        if (answer != 3) return 1;
        int start = blocking ? 0 : 200;
        int untouched = blocking ? 200 : 0;
        if (Memory[start] != 1 || Memory[start + 100] != 2 || Memory[start + 101] != 3) return 2;
        if (Memory[untouched] != 0 || Memory[untouched + 100] != 0) return 3;
        if (SystemNative_Close(reader) != 0 || SystemNative_Close(writer) != 0) return 4;
        return 0;
    }

    static int Writes()
    {
        (IntPtr reader, IntPtr writer) = MakePipe(NonBlockRead | NonBlockWrite);
        for (byte i = 0; i < 3; i++) Memory[i] = (byte)(i + 1);
        for (byte i = 0; i < 3; i++) Memory[100 + i] = (byte)(i + 11);
        if (Write(writer, 2, 3) != 5) return 1;
        if (Read(reader, 8, 0) != 5) return 2;
        if (!new Span<byte>(Memory, 5).SequenceEqual(new byte[] { 1, 2, 11, 12, 13 })) return 3;

        // A full pipe that is emptied later.
        int full = Fill(writer);
        if (full <= 0) return 4;
        Thread other = Later(20, () =>
        {
            byte[] into = new byte[full];
            int drained = 0;
            fixed (byte* p = into) while (drained < full) drained += SystemNative_Read(reader, p, full - drained);
        });
        Memory[0] = 21;
        Memory[100] = 22;
        if (Write(writer, 1, 1) != 2) return 5;
        other.Join();
        if (Read(reader, 8, 0) != 2 || Memory[0] != 21 || Memory[1] != 22) return 6;

        // The reader going while the writer waits, and once it has gone.
        if (Fill(writer) <= 0) return 7;
        other = Later(20, () => SystemNative_Close(reader));
        if (Write(writer, 1, 1) != -EPIPE) return 8;
        other.Join();
        if (Write(writer, 1, 1) != -EPIPE) return 9;
        if (SystemNative_Close(writer) != 0) return 10;
        if (Write(-1, 1, 1) != -EBADF) return 11;
        return 0;
    }

    // A blocking `writev` of more than a pipe holds, which sleeps for the rest,
    // the second iovec's bytes changing before the reader makes room for them.
    static int WritesInParts()
    {
        // Each iovec is as long as another pipe is deep, so the last byte always waits.
        (IntPtr reader, IntPtr writer) = MakePipe(NonBlockWrite);
        int half = Fill(writer);
        if (half <= 0) return 4;
        if (SystemNative_Close(reader) != 0 || SystemNative_Close(writer) != 0) return 5;
        (reader, writer) = MakePipe(0);
        byte* bytes = (byte*)NativeMemory.AllocZeroed((nuint)(2 * half));
        IOVector* vectors = stackalloc IOVector[2];
        vectors[0] = new IOVector { Base = bytes, Count = (UIntPtr)half };
        vectors[1] = new IOVector { Base = bytes + half, Count = (UIntPtr)half };
        byte[] came = new byte[2 * half];
        Thread other = Later(500, () =>
        {
            bytes[2 * half - 1] = 7;
            int got = 0;
            fixed (byte* p = came)
            {
                while (got < came.Length)
                {
                    int n = SystemNative_Read(reader, p + got, came.Length - got);
                    if (n <= 0) break;
                    got += n;
                }
            }
        });
        long written = SystemNative_WriteV(writer, vectors, 2);
        int closed = SystemNative_Close(writer); // So that the reader ends, whatever was written.
        other.Join();
        NativeMemory.Free(bytes);
        if (written != 2 * half) return 1;
        if (came[2 * half - 1] != 7) return 2;
        if (closed != 0 || SystemNative_Close(reader) != 0) return 3;
        return 0;
    }

    static int Managed()
    {
        MethodInfo create =
            typeof(SafeFileHandle).GetMethod("CreateAnonymousPipe", BindingFlags.Public | BindingFlags.Static);
        var make = (AnonymousPipeMaker)Delegate.CreateDelegate(typeof(AnonymousPipeMaker), create);
        make(out SafeFileHandle reader, out SafeFileHandle writer, true, true);

        using (reader)
        {
            byte[] first = new byte[2];
            byte[] second = new byte[8];
            var into = new List<Memory<byte>> { first, second };
            using (writer)
            {
                var from = new List<ReadOnlyMemory<byte>> { new byte[] { 1 }, new byte[] { 2, 3, 4 } };
                RandomAccess.Write(writer, from, 0);
                if (RandomAccess.Read(reader, into, 0) != 4) return 1;
                if (first[0] != 1 || first[1] != 2 || second[0] != 3 || second[1] != 4) return 2;
            }

            if (RandomAccess.Read(reader, into, 0) != 0) return 3;
        }

        return 0;
    }

    static int Handled;

    // A signal interrupts the main thread's call. System.Native installs its
    // handler with SA_RESTART, so the kernel restarts a sleeping `readv`, which
    // leaves no trace; but no kernel restarts a `poll`, which the shim makes
    // again, errno keeping the EINTR. The handler itself writes the bytes, the
    // third time it runs, so the call has been interrupted by then.
    static int Signalled(bool blocking)
    {
        (IntPtr reader, IntPtr writer) = MakePipe(blocking ? 0 : NonBlockRead);
        Handled = 0;
        using var registration = PosixSignalRegistration.Create(
            PosixSignal.SIGTERM,
            context =>
            {
                context.Cancel = true;
                if (Interlocked.Increment(ref Handled) == 3) WriteBytes(writer, 1, 2, 3);
            });

        var sender = new Thread(() =>
        {
            for (int i = 0; i < 50 && Volatile.Read(ref Handled) < 3; i++)
            {
                Thread.Sleep(100);
                if (Volatile.Read(ref Handled) < 3) Kill(Environment.ProcessId, SIGTERM);
            }

            // Any signal sent as the third was handled is handled too.
            Thread.Sleep(100);
        });
        sender.Start();

        IOVector* vectors = stackalloc IOVector[2];
        Describe(vectors, 1, 2);
        long answer = SystemNative_ReadV(reader, vectors, 2);
        int error = Marshal.GetLastPInvokeError();
        sender.Join();
        if (answer != 3) return 1;
        if (Memory[0] != 1 || Memory[100] != 2 || Memory[101] != 3) return 2;
        if (error != (blocking ? 0 : PlatformEINTR)) return 3;
        if (SystemNative_Close(reader) != 0 || SystemNative_Close(writer) != 0) return 4;
        return 0;
    }

    static int Main()
    {
        Memory = (byte*)NativeMemory.AllocZeroed(500);
        int code = Reads();
        if (code != 0) return 10 + code;
        code = Repointed(true);
        if (code != 0) return 30 + code;
        code = Repointed(false);
        if (code != 0) return 40 + code;
        code = Writes();
        if (code != 0) return 50 + code;
        code = WritesInParts();
        if (code != 0) return 70 + code;
        code = Managed();
        if (code != 0) return 80 + code;
        code = Signalled(true);
        if (code != 0) return 90 + code;
        code = Signalled(false);
        if (code != 0) return 100 + code;
        return 0;
    }
}
