using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

// .NET 11's `SystemNative_ReadFromNonblocking` and
// `SystemNative_WriteToNonblocking`: a transfer which, if a non-blocking
// descriptor is not ready for it, waits in `poll` and is made again.
// `RandomAccess` makes them for a handle opened for asynchronous use, such as
// an end of `SafeFileHandle.CreateAnonymousPipe`.
//
// The guest is compiled against .NET 10's reference pack, so it reaches
// `CreateAnonymousPipe` by reflection.
//
// Nothing here depends on which thread gets where first, except that a thread
// which sleeps lets another reach its wait: if it does not, the answer is the
// same, and only errno's trace of the wait is not checked.
//
// The exit code names the first check that failed; 0 means all passed.
unsafe class Program
{
    delegate void AnonymousPipeMaker(out SafeFileHandle readHandle, out SafeFileHandle writeHandle, bool asyncRead, bool asyncWrite);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_ReadFromNonblocking(IntPtr fd, byte* buffer, int bufferSize);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_WriteToNonblocking(IntPtr fd, byte* buffer, int bufferSize);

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

    // Interop.Sys.PipeFlags.
    const int NonBlockRead = 0x0400;
    const int NonBlockWrite = 0x0800;

    // Interop.Error.
    const int EAGAIN = 0x10006;
    const int EBADF = 0x10008;
    const int EINVAL = 0x1001C;
    const int EPIPE = 0x10043;
    const int ERANGE = 0x10047;

    static int LastError() => SystemNative_ConvertErrorPlatformToPal(Marshal.GetLastPInvokeError());

    // What the call answered, or the PAL's error negated.
    static int Read(IntPtr fd, Span<byte> into)
    {
        fixed (byte* p = into)
        {
            int answer = SystemNative_ReadFromNonblocking(fd, p, into.Length);
            return answer == -1 ? -LastError() : answer;
        }
    }

    static int Write(IntPtr fd, ReadOnlySpan<byte> from)
    {
        fixed (byte* p = from)
        {
            int answer = SystemNative_WriteToNonblocking(fd, p, from.Length);
            return answer == -1 ? -LastError() : answer;
        }
    }

    static bool WriteByte(IntPtr fd, byte value) => SystemNative_Write(fd, &value, 1) == 1;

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

    static Thread Later(Action action)
    {
        var thread = new Thread(() =>
        {
            Thread.Sleep(20);
            action();
        });
        thread.Start();
        return thread;
    }

    static int Reads()
    {
        byte[] buffer = new byte[8];

        // Bytes that are there already.
        (IntPtr reader, IntPtr writer) = MakePipe(NonBlockRead);
        if (!WriteByte(writer, 1) || !WriteByte(writer, 2)) return 1;
        if (Read(reader, buffer) != 2 || buffer[0] != 1 || buffer[1] != 2) return 2;

        // Bytes that come later.
        Thread other = Later(() => WriteByte(writer, 3));
        if (Read(reader, buffer) != 1 || buffer[0] != 3) return 3;
        other.Join();

        // No bytes, asked for with no room for any.
        if (Read(reader, default) != 0) return 4;

        // The writer going while the reader waits, and once it has gone.
        other = Later(() => SystemNative_Close(writer));
        if (Read(reader, buffer) != 0) return 5;
        other.Join();
        if (Read(reader, buffer) != 0) return 6;
        if (SystemNative_Close(reader) != 0) return 7;

        // A blocking end, whose read does the waiting.
        (reader, writer) = MakePipe(0);
        IntPtr blockingWriter = writer;
        other = Later(() => WriteByte(blockingWriter, 4));
        if (Read(reader, buffer) != 1 || buffer[0] != 4) return 8;
        other.Join();
        if (SystemNative_Close(reader) != 0 || SystemNative_Close(writer) != 0) return 9;

        using (var receiver = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
        using (var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
        {
            receiver.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            other = Later(() => sender.SendTo(new byte[] { 6, 7 }, receiver.LocalEndPoint));
            if (Read(receiver.Handle, buffer) != 2 || buffer[0] != 6 || buffer[1] != 7) return 12;
            other.Join();
        }

        // The shims' own check of the size, ahead of the descriptor's.
        if (SystemNative_ReadFromNonblocking(-1, null, -1) != -1 || LastError() != EINVAL) return 10;
        if (Read(-1, buffer) != -EBADF) return 11;
        return 0;
    }

    // Two threads wait for one pipe, and each byte wakes them both.
    static int Rivals()
    {
        (IntPtr reader, IntPtr writer) = MakePipe(NonBlockRead);
        int sum = 0;
        int failures = 0;

        ThreadStart readOne = () =>
        {
            byte[] one = new byte[1];
            if (Read(reader, one) != 1) Interlocked.Increment(ref failures);
            Interlocked.Add(ref sum, one[0]);
        };

        var first = new Thread(readOne);
        var second = new Thread(readOne);
        first.Start();
        second.Start();
        Thread.Sleep(20);
        if (!WriteByte(writer, 5)) return 1;
        Thread.Sleep(20);
        if (!WriteByte(writer, 7)) return 2;
        first.Join();
        second.Join();
        if (failures != 0 || sum != 12) return 3;
        if (SystemNative_Close(reader) != 0 || SystemNative_Close(writer) != 0) return 4;
        return 0;
    }

    static int Writes()
    {
        (IntPtr reader, IntPtr writer) = MakePipe(NonBlockRead | NonBlockWrite);
        byte[] buffer = new byte[8];
        if (Write(writer, new byte[] { 1, 2, 3 }) != 3) return 1;
        if (Read(reader, buffer) != 3 || buffer[2] != 3) return 2;

        // A full pipe that is emptied later.
        int full = Fill(writer);
        if (full <= 0) return 3;
        int drained = 0;
        Thread other = Later(() =>
        {
            byte[] into = new byte[full];
            while (drained < full) drained += Read(reader, into);
        });
        if (Write(writer, new byte[] { 9 }) != 1) return 4;
        other.Join();
        // The byte may have been drained with the rest.
        if (drained == full && (Read(reader, buffer) != 1 || buffer[0] != 9)) return 5;

        // The reader going while the writer waits, and once it has gone.
        if (Fill(writer) <= 0) return 6;
        other = Later(() => SystemNative_Close(reader));
        if (Write(writer, new byte[] { 9 }) != -EPIPE) return 7;
        other.Join();
        if (Write(writer, new byte[] { 9 }) != -EPIPE) return 8;
        if (SystemNative_Close(writer) != 0) return 9;

        if (SystemNative_WriteToNonblocking(-1, null, -1) != -1 || LastError() != ERANGE) return 10;
        if (Write(-1, new byte[] { 9 }) != -EBADF) return 11;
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
            byte[] buffer = new byte[8];
            using (writer)
            {
                RandomAccess.Write(writer, new byte[] { 1, 2 }, 0);
                if (RandomAccess.Read(reader, buffer, 0) != 2 || buffer[1] != 2) return 1;

                ValueTask<int> pending = RandomAccess.ReadAsync(reader, buffer, 0);
                Thread.Sleep(20);
                if (pending.IsCompleted) return 2;
                RandomAccess.WriteAsync(writer, new byte[] { 6 }, 0).AsTask().GetAwaiter().GetResult();
                if (pending.AsTask().GetAwaiter().GetResult() != 1 || buffer[0] != 6) return 3;
            }

            if (RandomAccess.Read(reader, buffer, 0) != 0) return 4;
        }

        return 0;
    }

    static int Main(string[] args)
    {
        int code = Reads();
        if (code != 0) return 10 + code;
        code = Rivals();
        if (code != 0) return 30 + code;
        code = Writes();
        if (code != 0) return 40 + code;
        code = Managed();
        if (code != 0) return 60 + code;
        return 0;
    }
}
