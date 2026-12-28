using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;

// `Socket.Select`, which CoreLib makes of `SystemNative_Select` on macOS and of
// `SystemNative_Poll` on Linux; and `SystemNative_Select` itself, from hand-rolled
// P/Invokes, which on Linux answers ENOTSUP.
//
// The exit code is the index of the first check that failed; 0 means all passed.
unsafe class Program
{
    [DllImport("libSystem.Native", EntryPoint = "SystemNative_Select", SetLastError = true)]
    static extern int Select(int* readFds, int readFdsCount, int* writeFds, int writeFdsCount, int* errorFds, int errorFdsCount, int microseconds, int maxFd, int* triggered);

    // Interop.Error, as `pal_error_common.h` numbers it.
    const int PalSuccess = 0;
    const int PalEBADF = 0x10008;
    const int PalEINVAL = 0x1001C;
    const int PalENOTSUP = 0x1003D;

    // Whether the kernel is Darwin's, which the harness says by the presence of a
    // file: `OperatingSystem.IsMacOS()` answers for the CoreLib in use.
    static readonly bool Darwin = File.Exists("darwin");

    static Socket Tcp() => new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

    static int Fd(Socket socket) => (int)socket.Handle;

    static int Managed(Socket listener, Socket client, Socket server, Socket udp)
    {
        // Nothing to read, and room to write.
        var read = new List<Socket> { listener, client, server, udp };
        var write = new List<Socket> { client, udp };
        var error = new List<Socket> { client, server };
        Socket.Select(read, write, error, 0);
        if (read.Count != 0 || error.Count != 0) return 1;
        if (write.Count != 2 || write[0] != client || write[1] != udp) return 2;

        // One of three to read, and a listener never ready for writing.
        client.Send(new byte[] { 1 });
        read = new List<Socket> { listener, client, server };
        write = new List<Socket> { listener };
        Socket.Select(read, write, null, -1);
        if (read.Count != 1 || read[0] != server || write.Count != 0) return 3;
        if (server.Receive(new byte[4]) != 1) return 4;

        // Asleep until something comes.
        var sender = new Thread(() =>
        {
            Thread.Sleep(20);
            server.Send(new byte[] { 2 });
        });
        sender.Start();
        read = new List<Socket> { listener, client, server };
        Socket.Select(read, null, null, -1);
        if (read.Count != 1 || read[0] != client) return 5;
        sender.Join();
        if (client.Receive(new byte[4]) != 1) return 6;

        // And until the time is up.
        long start = Stopwatch.GetTimestamp();
        read = new List<Socket> { listener, client };
        error = new List<Socket> { server };
        Socket.Select(read, null, error, 60_000);
        if (read.Count != 0 || error.Count != 0) return 7;
        if (Stopwatch.GetElapsedTime(start).TotalMilliseconds < 50) return 8;

        // A connection waiting, and one refused.
        using Socket second = Tcp();
        second.Connect(listener.LocalEndPoint!);
        read = new List<Socket> { listener };
        Socket.Select(read, null, null, 1_000_000);
        if (read.Count != 1) return 9;
        using Socket accepted = listener.Accept();

        // The peer's end of the connection gone.
        second.Shutdown(SocketShutdown.Both);
        second.Dispose();
        read = new List<Socket> { accepted, client };
        Socket.Select(read, null, null, -1);
        if (read.Count != 1 || read[0] != accepted) return 10;
        if (accepted.Receive(new byte[4]) != 0) return 11;
        return 0;
    }

    // `select` leaves a descriptor's own bit in its entry, or 0.
    static int Bit(int fd) => 1 << (fd % 32);

    static int Raw(Socket client, Socket server, Socket listener)
    {
        int triggered = 9;
        if (!Darwin)
        {
            int one = Fd(client);
            if (Select(&one, 1, null, 0, null, 0, 0, one, &triggered) != PalENOTSUP) return 20;
            if (triggered != 9 || one != Fd(client)) return 21;
            return 0;
        }

        // Enough sockets that some lie past the first 32 descriptors.
        var many = new List<Socket>();
        while (many.Count == 0 || Fd(many[^1]) < 70)
        {
            many.Add(new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp));
        }
        int high = Fd(many[^1]);

        // The call below finds something ready at once, so the byte must have come.
        client.Send(new byte[] { 3 });
        if (server.Receive(new byte[4], SocketFlags.Peek) != 1) return 37;
        int* read = stackalloc int[] { Fd(client), Fd(server), Fd(server), high };
        int* write = stackalloc int[] { high, Fd(listener), Fd(client) };
        int* error = stackalloc int[] { Fd(client) };

        // The server's descriptor counts once, though it is listed twice.
        if (Select(read, 4, write, 3, error, 1, -1, high, &triggered) != PalSuccess) return 22;
        if (triggered != 3) return 23;
        if (read[0] != 0 || read[1] != Bit(Fd(server)) || read[2] != Bit(Fd(server)) || read[3] != 0) return 24;
        if (write[0] != Bit(high) || write[1] != 0 || write[2] != Bit(Fd(client))) return 25;
        if (error[0] != 0) return 26;
        if (server.Receive(new byte[4]) != 1) return 27;

        // A timeout, which leaves no bit.
        read[0] = Fd(client);
        if (Select(read, 1, null, 0, null, 0, 30_000, Fd(client), &triggered) != PalSuccess) return 28;
        if (triggered != 0 || read[0] != 0) return 29;

        // Nothing to watch, for a while.
        if (Select(null, 0, null, 0, null, 0, 10_000, -1, &triggered) != PalSuccess || triggered != 0) return 30;

        // A closed descriptor, beside one that is ready: the entries stay as they were.
        int closed = high;
        many[^1].Dispose();
        write[0] = Fd(client);
        write[1] = closed;
        int highest = Fd(many[^2]);
        if (closed != highest + 1) return 31;
        using (Socket above = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
        using (Socket next = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
        {
            // `above` has the number the closed one had, and `next` the one after.
            if (Fd(above) != closed) return 32;
            above.Dispose();
            if (Select(null, 0, write, 2, null, 0, 0, closed, &triggered) != PalEBADF) return 33;
            if (Marshal.GetLastPInvokeError() != 9 || triggered != -1) return 34;
            if (write[0] != Fd(client) || write[1] != closed) return 35;
        }

        if (Select(null, 0, null, 0, null, 0, 0, int.MaxValue, &triggered) != PalEINVAL) return 36;
        foreach (Socket socket in many) socket.Dispose();
        return 0;
    }

    static int Main()
    {
        using Socket listener = Tcp();
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(4);
        using Socket client = Tcp();
        client.Connect(listener.LocalEndPoint!);
        using Socket server = listener.Accept();
        using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        int managed = Managed(listener, client, server, udp);
        return managed != 0 ? managed : Raw(client, server, listener);
    }
}
