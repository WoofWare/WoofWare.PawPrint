using System;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;

// `SystemNative_Read` of a UDP socket that has nothing to read yet: the read
// sleeps until a datagram comes, and takes as much of it as it asked for. What
// it did not ask for is lost.
//
// The exit code names the first check that failed; 0 means all passed.
unsafe class Program
{
    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_Read(IntPtr fd, byte* buffer, int bufferSize);

    static int Main(string[] args)
    {
        using var receiver = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        receiver.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        byte* buffer = stackalloc byte[8];

        for (int round = 0; round < 2; round++)
        {
            byte first = (byte)(10 * round);
            var other = new Thread(() =>
            {
                Thread.Sleep(20);
                sender.SendTo(new byte[] { first, 1, 2 }, receiver.LocalEndPoint);
            });
            other.Start();

            int size = round == 0 ? 8 : 2;
            if (SystemNative_Read(receiver.Handle, buffer, size) != Math.Min(size, 3)) return 10 * round + 1;
            if (buffer[0] != first || buffer[1] != 1) return 10 * round + 2;
            other.Join();
        }

        if (receiver.Available != 0) return 30;
        return 0;
    }
}
