using System;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;

// `SystemNative_Read` and `SystemNative_Receive` of a UDP socket that has
// nothing to read yet: the call sleeps until a datagram comes, and takes as much
// of it as it asked for. What it did not ask for is lost.
//
// The exit code names the first check that failed; 0 means all passed.
unsafe class Program
{
    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_Read(IntPtr fd, byte* buffer, int bufferSize);

    [DllImport("libSystem.Native")]
    static extern int SystemNative_Receive(IntPtr socket, byte* buffer, int bufferLen, int flags, int* received);

    // The count that `SystemNative_Read` answers, or that `SystemNative_Receive`
    // stores, or -1 for an error.
    static int Take(bool receive, IntPtr socket, byte* buffer, int size)
    {
        if (!receive) return SystemNative_Read(socket, buffer, size);
        int received;
        return SystemNative_Receive(socket, buffer, size, 0, &received) == 0 ? received : -1;
    }

    static int Main(string[] args)
    {
        using var receiver = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        receiver.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        byte* buffer = stackalloc byte[8];

        for (int round = 0; round < 4; round++)
        {
            byte first = (byte)(10 * round);
            var other = new Thread(() =>
            {
                Thread.Sleep(20);
                sender.SendTo(new byte[] { first, 1, 2 }, receiver.LocalEndPoint);
            });
            other.Start();

            int size = round % 2 == 0 ? 8 : 2;
            if (Take(round >= 2, receiver.Handle, buffer, size) != Math.Min(size, 3)) return 10 * round + 1;
            if (buffer[0] != first || buffer[1] != 1) return 10 * round + 2;
            other.Join();
        }

        if (receiver.Available != 0) return 40;
        return 0;
    }
}
