using System;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;

// `SystemNative_WriteToNonblocking` to a UDP socket that has no port and no
// peer, while every port it could be given is taken.
//
// Linux gives the socket a port before it looks for the peer, and answers EAGAIN
// if there is none to give; yet it calls the socket ready to write to. So the
// shim's loop goes round until another thread closes the socket that has the
// one port, and the write then answers EDESTADDRREQ.
//
// The exit code names the first check that failed; 0 means all passed.
//
// Its kernel has one ephemeral port (see NonblockingWriteAwaitsPort.fs).
unsafe class Program
{
    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_WriteToNonblocking(IntPtr fd, byte* buffer, int bufferSize);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_Write(IntPtr fd, byte* buffer, int bufferSize);

    const int EAGAIN = 11;
    const int EDESTADDRREQ = 89;

    static int Main(string[] args)
    {
        var holder = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        holder.Bind(new IPEndPoint(IPAddress.Any, 0));

        byte value = 1;
        if (SystemNative_Write(socket.Handle, &value, 1) != -1 || Marshal.GetLastPInvokeError() != EAGAIN) return 1;

        var other = new Thread(() =>
        {
            Thread.Sleep(20);
            holder.Dispose();
        });
        other.Start();
        if (SystemNative_WriteToNonblocking(socket.Handle, &value, 1) != -1) return 2;
        if (Marshal.GetLastPInvokeError() != EDESTADDRREQ) return 3;
        other.Join();
        return 0;
    }
}
