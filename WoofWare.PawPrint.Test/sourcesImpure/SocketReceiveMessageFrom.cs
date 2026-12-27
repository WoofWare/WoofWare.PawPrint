using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;

// `Socket.ReceiveMessageFrom`, which turns on `IP_PKTINFO` and reads a datagram's
// destination and interface out of its control message.
//
// The exit code is the index of the first check that failed; 0 means all passed.
class Program
{
    // Whether the kernel is Darwin's, which the harness says by the presence of a
    // file: `OperatingSystem.IsMacOS()` answers for the CoreLib in use.
    static readonly bool Darwin = File.Exists("darwin");

    static Socket Udp(IPAddress address)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(address, 0));
        return socket;
    }

    static int Port(Socket socket) => ((IPEndPoint)socket.LocalEndPoint!).Port;

    static bool Loopback(IPPacketInformation information) =>
        information.Address.Equals(IPAddress.Loopback) && information.Interface == 1;

    static int Main()
    {
        using Socket receiver = Udp(IPAddress.Any);
        using Socket sender = Udp(IPAddress.Loopback);
        var to = new IPEndPoint(IPAddress.Loopback, Port(receiver));

        // Queued before the first call turns the option on: Darwin has no message for
        // it, and Linux one that knows the address alone. A send can return before its
        // datagram arrives, so wait for it.
        sender.SendTo(new byte[] { 1, 2 }, to);
        var buffer = new byte[8];
        if (receiver.Receive(buffer, SocketFlags.Peek) != 2) return 20;

        var flags = SocketFlags.None;
        EndPoint from = new IPEndPoint(IPAddress.Any, 0);
        if (receiver.ReceiveMessageFrom(buffer, 0, 8, ref flags, ref from, out IPPacketInformation information) != 2) return 1;
        if (buffer[1] != 2 || flags != SocketFlags.None) return 2;
        if (!from.Equals(sender.LocalEndPoint)) return 3;
        if (Darwin ? information.Address != null : !information.Address.Equals(IPAddress.Loopback)) return 4;
        if (information.Interface != 0) return 5;

        // Every one after.
        sender.SendTo(new byte[] { 3 }, to);
        flags = SocketFlags.None;
        if (receiver.ReceiveMessageFrom(buffer, 0, 8, ref flags, ref from, out information) != 1) return 6;
        if (buffer[0] != 3 || !Loopback(information)) return 7;

        // Peeked at, with a buffer it does not fit, and then taken.
        sender.SendTo(new byte[] { 4, 5, 6 }, to);
        flags = SocketFlags.Peek;
        try
        {
            int peeked = receiver.ReceiveMessageFrom(buffer, 0, 2, ref flags, ref from, out information);
            if (peeked != 2 || (flags & SocketFlags.Truncated) == 0) return 8;
        }
        catch (SocketException e)
        {
            if (e.SocketErrorCode != SocketError.MessageSize) return 9;
        }
        flags = SocketFlags.None;
        if (receiver.ReceiveMessageFrom(buffer, 0, 8, ref flags, ref from, out information) != 3) return 10;
        if (buffer[2] != 6 || !Loopback(information)) return 11;

        // A call that sleeps until the datagram comes.
        var late = new Thread(() =>
        {
            Thread.Sleep(20);
            sender.SendTo(new byte[] { 7 }, to);
        });
        late.Start();
        flags = SocketFlags.None;
        if (receiver.ReceiveMessageFrom(buffer, 0, 8, ref flags, ref from, out information) != 1) return 12;
        if (buffer[0] != 7 || !Loopback(information)) return 13;
        late.Join();

        // The option, as CoreLib set it.
        if ((int)receiver.GetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation)! != 1) return 14;
        if ((int)sender.GetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation)! != 0) return 15;

        // Turned off, it costs an ordinary receive nothing.
        receiver.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, false);
        if ((int)receiver.GetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation)! != 0) return 16;
        sender.SendTo(new byte[] { 8 }, to);
        if (receiver.ReceiveFrom(buffer, ref from) != 1 || buffer[0] != 8) return 17;

        // Asynchronously, on a socket of its own: on Linux, since the emulated kernel does
        // not watch a UDP socket with a kqueue.
        if (Darwin) return 0;
        using Socket other = Udp(IPAddress.Loopback);
        var pending = other.ReceiveMessageFromAsync(new byte[4], SocketFlags.None, new IPEndPoint(IPAddress.Any, 0));
        sender.SendTo(new byte[] { 9 }, other.LocalEndPoint!);
        SocketReceiveMessageFromResult result = pending.GetAwaiter().GetResult();
        if (result.ReceivedBytes != 1 || !Loopback(result.PacketInformation)) return 18;
        if (!result.RemoteEndPoint.Equals(sender.LocalEndPoint)) return 19;
        return 0;
    }
}
