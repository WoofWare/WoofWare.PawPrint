using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;

// `Socket.ReceiveTimeout` and `Socket.SendTimeout`, which a blocking socket's
// kernel enforces: what CoreLib makes of a call that times out, and, from
// hand-rolled P/Invokes, the shim's own screens.
//
// The exit code is the index of the first check that failed; 0 means all
// passed, and `Incomparable` that this host cannot make them.
class Program
{
    [DllImport("libSystem.Native", EntryPoint = "SystemNative_SetReceiveTimeout")]
    static extern int SetReceiveTimeout(IntPtr socket, int millisecondsTimeout);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_SetSendTimeout")]
    static extern int SetSendTimeout(IntPtr socket, int millisecondsTimeout);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_SetSockOpt")]
    static extern unsafe int SetSockOpt(IntPtr socket, int level, int name, byte* value, int length);

    // Interop.Error, as `pal_error_common.h` numbers it.
    const int PalSuccess = 0;
    const int PalEBADF = 0x10008;
    const int PalEINVAL = 0x1001C;
    const int PalENOTSOCK = 0x1003C;

    // Whether the kernel is Darwin's, which the harness says by the presence of a
    // file: `OperatingSystem.IsMacOS()` answers for the CoreLib in use.
    static readonly bool Darwin = File.Exists("darwin");

    // `HostSocketSend.incomparable`: the socket buffers are so large that a
    // connection nobody reads took all it was sent.
    const int Incomparable = 77;

    const int Timeout = 60;

    // Whether `act` throws a `SocketException` for a timeout, having waited.
    static bool TimesOut(Action act)
    {
        long start = Stopwatch.GetTimestamp();
        try
        {
            act();
            return false;
        }
        catch (SocketException e)
        {
            // Linux counts the timeout in ticks, and so can end it early: one in
            // 27,000 of 60 ms ended after 58.98 ms.
            return e.SocketErrorCode == SocketError.TimedOut
                && Stopwatch.GetElapsedTime(start).TotalMilliseconds >= Timeout / 2;
        }
    }

    // Run `act` on another thread once this one has had time to go to sleep.
    static Thread Soon(Action act)
    {
        var thread = new Thread(() =>
        {
            Thread.Sleep(20);
            act();
        });
        thread.Start();
        return thread;
    }

    static (Socket Client, Socket Server) Pair(Socket listener)
    {
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(listener.LocalEndPoint!);
        return (client, listener.Accept());
    }

    static Socket Listen()
    {
        var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(8);
        return listener;
    }

    static int Receives(Socket client, Socket server)
    {
        if (server.ReceiveTimeout != 0 || server.SendTimeout != 0) return 1;
        server.ReceiveTimeout = Timeout;
        if (server.ReceiveTimeout != Timeout || server.SendTimeout != 0) return 2;

        // Nothing comes.
        var buffer = new byte[8];
        if (!TimesOut(() => server.Receive(buffer))) return 3;

        // The socket is as it was, and what comes in time is received.
        client.Send(new byte[] { 1, 2, 3 });
        if (server.Receive(buffer) != 3 || buffer[2] != 3) return 4;

        server.ReceiveTimeout = 10_000;
        var sender = Soon(() => client.Send(new byte[] { 4 }));
        if (server.Receive(buffer) != 1 || buffer[0] != 4) return 5;
        sender.Join();

        // 0 and -1 are both no timeout.
        foreach (int never in new[] { 0, -1 })
        {
            server.ReceiveTimeout = Timeout;
            server.ReceiveTimeout = never;
            if (server.ReceiveTimeout != 0) return 6;
            sender = Soon(() =>
            {
                Thread.Sleep(2 * Timeout);
                client.Send(new byte[] { 5 });
            });
            if (server.Receive(buffer) != 1 || buffer[0] != 5) return 7;
            sender.Join();
        }

        return 0;
    }

    static int Datagrams()
    {
        using var receiver = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        receiver.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        receiver.ReceiveTimeout = Timeout;

        var buffer = new byte[8];
        EndPoint from = new IPEndPoint(IPAddress.Any, 0);
        if (!TimesOut(() => receiver.ReceiveFrom(buffer, ref from))) return 10;
        if (!TimesOut(() => receiver.Receive(buffer))) return 11;

        using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        receiver.ReceiveTimeout = 10_000;
        var sending = Soon(() => sender.SendTo(new byte[] { 9, 8 }, receiver.LocalEndPoint!));
        if (receiver.ReceiveFrom(buffer, ref from) != 2 || buffer[0] != 9) return 12;
        // CoreLib learns the sender's own address only as its `SendTo` returns.
        sending.Join();
        if (((IPEndPoint)from).Port != ((IPEndPoint)sender.LocalEndPoint!).Port) return 13;
        return 0;
    }

    static int Accepts()
    {
        using var listener = Listen();
        listener.ReceiveTimeout = Timeout;

        // No accept times out: Darwin's kernel ignores the listener's timeout,
        // and CoreLib answers Linux's by waiting again without one.
        Socket? late = null;
        var connecting = Soon(() =>
        {
            Thread.Sleep(2 * Timeout);
            late = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            late.Connect(listener.LocalEndPoint!);
        });
        using var accepted = listener.Accept();
        connecting.Join();
        if (accepted.ReceiveTimeout != 0) return 20;

        // Linux gives the accepted socket the listener's timeout, which CoreLib
        // does not know of (https://github.com/dotnet/runtime/issues/139926); Darwin
        // gives it none.
        if (Darwin)
        {
            var sender = Soon(() =>
            {
                Thread.Sleep(2 * Timeout);
                late!.Send(new byte[] { 1 });
            });
            if (accepted.Receive(new byte[1]) != 1) return 21;
            sender.Join();
        }
        else if (!TimesOut(() => accepted.Receive(new byte[1]))) return 22;

        late!.Dispose();
        return 0;
    }

    static int Sends(Socket client, Socket server)
    {
        client.SendTimeout = Timeout;
        if (client.SendTimeout != Timeout || client.ReceiveTimeout != 0) return 30;

        // More than the connection holds. CoreLib goes on until its own clock
        // says the timeout has passed.
        var much = new byte[24 * 1024 * 1024];
        int sent = 0;
        if (!TimesOut(() => sent = client.Send(much))) return sent == much.Length ? Incomparable : 31;

        // And again, with the connection full to begin with.
        if (!TimesOut(() => sent = client.Send(much))) return sent == much.Length ? Incomparable : 32;
        return 0;
    }

    static unsafe int Screens(Socket client, Socket server)
    {
        // The shim's own screen comes before the descriptor's.
        IntPtr closed = new IntPtr(1_000_000);
        if (SetReceiveTimeout(closed, -1) != PalEINVAL) return 40;
        if (SetSendTimeout(closed, int.MinValue) != PalEINVAL) return 41;
        if (SetReceiveTimeout(closed, 1) != PalEBADF) return 42;
        if (SetSendTimeout(closed, 0) != PalEBADF) return 43;

        using (var file = File.OpenHandle("not-a-socket", FileMode.Create, FileAccess.ReadWrite))
        {
            IntPtr descriptor = file.DangerousGetHandle();
            if (SetReceiveTimeout(descriptor, 1) != PalENOTSOCK) return 44;
            if (SetSendTimeout(descriptor, 1) != PalENOTSOCK) return 45;
        }

        // Each sets its own option, of a `struct timeval`.
        int level = Darwin ? 0xffff : 1;
        int receiveOption = Darwin ? 0x1006 : 20;
        int sendOption = Darwin ? 0x1005 : 21;
        IntPtr socket = server.Handle;
        if (SetReceiveTimeout(socket, 3_000) != PalSuccess) return 46;
        if (SetSendTimeout(socket, 2_147_483_000) != PalSuccess) return 47;
        Span<byte> value = stackalloc byte[16];
        if (server.GetRawSocketOption(level, receiveOption, value) != 16) return 48;
        if (BinaryPrimitives.ReadInt64LittleEndian(value) != 3) return 49;
        if (BinaryPrimitives.ReadInt64LittleEndian(value.Slice(8)) != 0) return 50;
        if (server.GetRawSocketOption(level, sendOption, value) != 16) return 51;
        if (BinaryPrimitives.ReadInt64LittleEndian(value) != 2_147_483) return 52;

        // `SystemNative_SetSockOpt` passes the options on too, for a value too
        // short to be one.
        int milliseconds = 1;
        foreach (int name in new[] { 0x1005, 0x1006 })
            if (SetSockOpt(socket, 0xffff, name, (byte*)&milliseconds, 4) != PalEINVAL) return 53;

        return 0;
    }

    static int Main()
    {
        using var listener = Listen();
        var (client, server) = Pair(listener);

        int result = Receives(client, server);
        if (result == 0) result = Datagrams();
        if (result == 0) result = Accepts();
        if (result == 0) result = Screens(client, server);
        if (result == 0) result = Sends(client, server);
        client.Dispose();
        server.Dispose();
        return result;
    }
}
