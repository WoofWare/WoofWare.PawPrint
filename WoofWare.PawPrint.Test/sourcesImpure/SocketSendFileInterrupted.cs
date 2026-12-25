using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

// A signal interrupts the main thread's blocking SystemNative_SendFile once it
// has sent some of a file and filled the connection.
//
// Linux's sendfile returns the count it had sent. macOS's fails or, as
// System.Native installs its handler with SA_RESTART, is restarted by the
// kernel, which reads the count it is to send from where the call had just
// stored how many bytes it had sent, and the offset it was first given: so it
// sends those same bytes a second time, and answers their count once.
//
// The signal is sent once the peer has stopped receiving more, so that the main
// thread is asleep in the call; and the peer reads nothing until the handler has
// run, by when the call has been interrupted.
//
// Exits 0 for Linux's answers, and 100 for macOS's, where the peer read twice what
// the call said it sent; any other code is the index of the check that failed.
unsafe class Program
{
    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    static extern int Kill(int pid, int sig);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_SendFile", SetLastError = true)]
    static extern int SendFile(IntPtr outFd, IntPtr inFd, long offset, long count, long* sent);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_Read", SetLastError = true)]
    static extern int Read(IntPtr fd, byte* buffer, int bufferSize);

    const int SIGTERM = 15;

    // Interop.Error.EPERM, as `pal_error_common.h` numbers it.
    const int PalEPERM = 0x10042;

    // `HostSendFile.incomparable`: a sandbox denies sendfile, or the socket buffers
    // are so large that a connection nobody reads took the whole of `large`.
    const int Incomparable = 77;

    // Whether the kernel is Darwin's, which the harness says by the presence of a
    // file. `OperatingSystem.IsMacOS` answers for the CoreLib the guest runs on.
    static readonly bool Darwin = File.Exists("darwin");

    // The length of `large`, which is more than a connection nobody reads takes.
    // Its harness puts a byte in each `Stride` that says where in the file it is,
    // and zeros between.
    static int Large;
    const int Stride = 65521;

    static byte Mark(long index) => (byte)(index / Stride % 251 + 1);

    static int Handled;
    static bool Returned;

    // Whether the call had returned before the peer read anything.
    static bool ReturnedUnread;
    static long Received;
    static int Failed;

    // What the peer read: on Linux, where the call returns as soon as it is
    // interrupted, only the start of it, as PawPrint copies each byte into the
    // guest one at a time.
    static byte[] Bytes;

    // Socket.Receive of a blocking socket reaches SystemNative_ReceiveMessage,
    // which PawPrint does not implement.
    static int Receive(Socket socket, byte[] into, int offset, int count)
    {
        fixed (byte* p = into) return Read(socket.Handle, p + offset, count);
    }

    static void SignalThenRead(Socket server)
    {
        // Until the connection is full.
        int held = -1;
        while ((held <= 0 || server.Available != held) && !Volatile.Read(ref Returned))
        {
            held = server.Available;
            Thread.Sleep(100);
        }

        if (Kill(Environment.ProcessId, SIGTERM) != 0) Failed = 1;
        for (int i = 0; i < 100 && Volatile.Read(ref Handled) == 0; i++) Thread.Sleep(20);
        if (Volatile.Read(ref Handled) != 1) Failed = 2;

        ReturnedUnread = Volatile.Read(ref Returned);
        int total = 0;
        while (total < Bytes.Length)
        {
            int n = Receive(server, Bytes, total, Math.Min(1 << 18, Bytes.Length - total));
            if (n <= 0) break;
            total += n;
        }

        Received = total;

        // On Linux the signal has ended the call; if it has not, this does.
        for (int i = 0; i < 500 && !Volatile.Read(ref Returned); i++) Thread.Sleep(20);
        if (!Volatile.Read(ref Returned))
        {
            Failed = 11;
            server.Dispose();
        }
    }

    static bool IsStart(long from, long count)
    {
        for (long i = 0; i < count; i += Stride)
        {
            if (Bytes[from + i] != Mark(i)) return false;
        }

        return true;
    }

    static int Main()
    {
        using SafeFileHandle file = File.OpenHandle("large");
        Large = (int)RandomAccess.GetLength(file);
        Bytes = new byte[Darwin ? 2 * Large : 200_000];

        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect((IPEndPoint)listener.LocalEndPoint!);
        using var server = listener.Accept();

        using var registration = PosixSignalRegistration.Create(
            PosixSignal.SIGTERM,
            context =>
            {
                context.Cancel = true;
                Interlocked.Increment(ref Handled);
            });

        var reader = new Thread(() => SignalThenRead(server));
        reader.Start();

        long sent = -7;
        int answer = SendFile(client.Handle, file.DangerousGetHandle(), 0, Large, &sent);
        int error = Marshal.GetLastPInvokeError();
        Volatile.Write(ref Returned, true);

        // Either way the peer reads to the end.
        if (answer == 0) client.Shutdown(SocketShutdown.Send);
        else client.Dispose();
        reader.Join();

        if (answer == PalEPERM || (sent == Large && ReturnedUnread)) return Incomparable;
        if (Failed != 0) return Failed;
        if (answer != 0) return 3;
        if (error != 0) return 4;
        if (sent <= 0 || sent >= Large) return 5;
        if (!IsStart(0, Math.Min(sent, Received))) return 6;
        if (!Darwin) return Received == Math.Min(sent, Bytes.Length) ? 0 : 9;
        if (Received == sent) return 10;
        if (Received != 2 * sent) return 7;
        return IsStart(sent, sent) ? 100 : 8;
    }
}
