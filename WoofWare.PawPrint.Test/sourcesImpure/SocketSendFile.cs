using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

// A file sent over a loopback connection to the guest's own listener, through
// Socket.SendFile and through hand-rolled P/Invokes of SystemNative_SendFile.
//
// How many bytes a full connection takes at once is the kernel's business, so
// the checks are of what the call says against what the peer reads. A
// non-blocking call with room for only some answers success and their count
// on Linux, and EAGAIN and their count on macOS.
//
// The exit code is the index of the first check that failed; 0 means all
// passed, and `Incomparable` that this host cannot make them.
unsafe class Program
{
    [DllImport("libSystem.Native", EntryPoint = "SystemNative_SendFile", SetLastError = true)]
    static extern int SendFile(IntPtr outFd, IntPtr inFd, long offset, long count, long* sent);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_Read", SetLastError = true)]
    static extern int Read(IntPtr fd, byte* buffer, int bufferSize);

    // Interop.Error, as `pal_error_common.h` numbers it.
    const int PalSuccess = 0;
    const int PalEAGAIN = 0x10006;
    const int PalEBADF = 0x10008;
    const int PalEPIPE = 0x10043;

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

    // The most of `large` that is read back from a full connection. PawPrint copies
    // each byte into the guest one at a time.
    const int Prefix = 100_000;
    const int Stride = 65521;

    static byte Mark(long index) => (byte)(index / Stride % 251 + 1);

    // Whether `count` bytes of `buffer` are the large file's from `position`.
    static bool IsLarge(byte[] buffer, int count, long position)
    {
        for (long i = (position + Stride - 1) / Stride * Stride; i < position + count; i += Stride)
        {
            if (buffer[i - position] != Mark(i)) return false;
        }

        return true;
    }

    static (Socket Client, Socket Server) Connect()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect((IPEndPoint)listener.LocalEndPoint!);
        return (client, listener.Accept());
    }

    // Socket.Receive of a blocking socket reaches SystemNative_ReceiveMessage,
    // which PawPrint does not implement.
    static int Receive(Socket socket, byte[] into, int offset, int count)
    {
        fixed (byte* p = into) return Read(socket.Handle, p + offset, count);
    }

    static byte[] ReadExactly(Socket socket, int count)
    {
        var bytes = new byte[count];
        int got = 0;
        while (got < count)
        {
            int n = Receive(socket, bytes, got, count - got);
            if (n <= 0) break;
            got += n;
        }

        return bytes;
    }

    // Reads the large file from the socket until `position` reaches `end`, or
    // the peer sends no more.
    static long ReadLarge(Socket socket, long position, long end)
    {
        var buffer = new byte[1 << 16];
        while (position < end)
        {
            int n = Receive(socket, buffer, 0, buffer.Length);
            if (n <= 0) break;
            if (!IsLarge(buffer, n, position)) return -1;
            position += n;
        }

        return position;
    }

    static int Managed()
    {
        (Socket client, Socket server) = Connect();
        using (client)
        using (server)
        {
            client.SendFile("small");
            if (!ReadExactly(server, 10).AsSpan().SequenceEqual("0123456789"u8)) return 1;

            client.SendFile("small", "ab"u8, "cd"u8, TransmitFileOptions.UseDefaultWorkerThread);
            if (!ReadExactly(server, 14).AsSpan().SequenceEqual("ab0123456789cd"u8)) return 2;
        }

        return 0;
    }

    static int Raw()
    {
        using SafeFileHandle file = File.OpenHandle("small");
        IntPtr fd = file.DangerousGetHandle();
        (Socket client, Socket server) = Connect();
        using (client)
        using (server)
        {
            long sent = -7;
            if (SendFile(client.Handle, fd, 3, 4, &sent) != PalSuccess || sent != 4) return 10;
            if (!ReadExactly(server, 4).AsSpan().SequenceEqual("3456"u8)) return 11;

            // More than there is, and from the end and past it.
            if (SendFile(client.Handle, fd, 8, 100, &sent) != PalSuccess || sent != 2) return 12;
            if (!ReadExactly(server, 2).AsSpan().SequenceEqual("89"u8)) return 13;
            sent = -7;
            if (SendFile(client.Handle, fd, 10, 5, &sent) != PalSuccess || sent != 0) return 14;
            sent = -7;
            if (SendFile(client.Handle, fd, 50, 5, &sent) != PalSuccess || sent != 0) return 15;

            // A failure stores 0.
            sent = -7;
            if (SendFile(-1, fd, 0, 5, &sent) != PalEBADF || sent != 0) return 16;
            sent = -7;
            if (SendFile(client.Handle, -1, 0, 5, &sent) != PalEBADF || sent != 0) return 17;

            client.Shutdown(SocketShutdown.Send);
            sent = -7;
            if (SendFile(client.Handle, fd, 0, 5, &sent) != PalEPIPE || sent != 0) return 18;
        }

        return 0;
    }

    static int NonBlocking(IntPtr fd)
    {
        (Socket client, Socket server) = Connect();
        using (client)
        using (server)
        {
            client.Blocking = false;
            long position = 0;
            while (true)
            {
                long sent = -7;
                int answer = SendFile(client.Handle, fd, position, Large - position, &sent);
                if (sent < 0 || sent > Large - position) return 20;
                if (sent == Large - position) return Incomparable;
                if (sent == 0)
                {
                    if (answer != PalEAGAIN) return 21;
                    break;
                }

                if (answer != (Darwin ? PalEAGAIN : PalSuccess)) return 22;
                position += sent;
            }

            if (position == 0) return 23;
            long prefix = Math.Min(position, Prefix);
            if (ReadLarge(server, 0, prefix) < prefix) return 24;
        }

        return 0;
    }

    static int Blocking(IntPtr fd)
    {
        (Socket client, Socket server) = Connect();
        using (client)
        using (server)
        {
            int answer = -1;
            long sent = -7;
            long* cell = &sent;
            int* result = &answer;

            // More than a connection takes on macOS, so that the call sleeps there
            // until the peer reads.
            const int count = 1_500_000;
            var sender = new Thread(() =>
            {
                *result = SendFile(client.Handle, fd, 0, count, cell);
                client.Shutdown(SocketShutdown.Send);
            });
            sender.Start();
            Thread.Sleep(20);
            long read = ReadLarge(server, 0, count);

            // Whatever was read, this ends a call that is still sending.
            server.Dispose();
            sender.Join();
            if (answer != PalSuccess) return 30;
            if (sent != count) return 31;
            if (read != count) return 32;
        }

        return 0;
    }

    static int Main()
    {
        int failed;
        try
        {
            failed = Managed();
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.AccessDenied)
        {
            return Incomparable;
        }

        if (failed == 0) failed = Raw();
        if (failed != 0) return failed;

        using SafeFileHandle file = File.OpenHandle("large");
        Large = (int)RandomAccess.GetLength(file);
        failed = NonBlocking(file.DangerousGetHandle());
        return failed != 0 ? failed : Blocking(file.DangerousGetHandle());
    }
}
