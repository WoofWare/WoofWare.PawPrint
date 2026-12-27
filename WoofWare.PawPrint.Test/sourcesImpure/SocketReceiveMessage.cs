using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;

// Receives through `SystemNative_ReceiveMessage`: from CoreLib, which reaches it
// for every synchronous receive on a blocking socket and for every receive that
// reports its source, and from hand-rolled P/Invokes, which reach the shim's own
// screens and see what it writes back to the caller's `MessageHeader`.
//
// The exit code is the index of the first check that failed; 0 means all
// passed.
class Program
{
    [StructLayout(LayoutKind.Sequential)]
    unsafe struct IOVector
    {
        public byte* Base;
        public nuint Count;
    }

    // `MessageHeader`, as `pal_networking.h` lays it out.
    [StructLayout(LayoutKind.Sequential)]
    unsafe struct MessageHeader
    {
        public byte* SocketAddress;
        public IOVector* IOVectors;
        public byte* ControlBuffer;
        public int SocketAddressLen;
        public int IOVectorCount;
        public int ControlBufferLen;
        public int Flags;
    }

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_ReceiveMessage")]
    static extern unsafe int ReceiveMessage(IntPtr socket, MessageHeader* messageHeader, int flags, long* received);

    // Interop.Error, as `pal_error_common.h` numbers it.
    const int PalSuccess = 0;
    const int PalEAGAIN = 0x10006;
    const int PalEBADF = 0x10008;
    const int PalEFAULT = 0x10015;
    const int PalEMSGSIZE = 0x10023;
    const int PalENOTSUP = 0x1003D;

    // SocketFlags.
    const int Peek = 0x2;
    const int Truncated = 0x100;
    const int DontWait = 0x1000;

    // Whether the kernel is Darwin's, which the harness says by the presence of a
    // file: `OperatingSystem.IsMacOS()` answers for the CoreLib in use.
    static readonly bool Darwin = File.Exists("darwin");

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

    static int Stream(Socket client, Socket server)
    {
        // Bytes already queued.
        client.Send(new byte[] { 1, 2, 3, 4, 5 });
        var buffer = new byte[8];
        if (server.Receive(buffer, 1, 3, SocketFlags.None) != 3) return 1;
        if (buffer[0] != 0 || buffer[1] != 1 || buffer[2] != 2 || buffer[3] != 3 || buffer[4] != 0) return 2;

        // A peek leaves them queued.
        if (server.Receive(buffer, 0, 8, SocketFlags.Peek) != 2) return 3;
        if (buffer[0] != 4 || buffer[1] != 5) return 4;
        if (server.Receive(buffer) != 2) return 5;
        if (buffer[0] != 4 || buffer[1] != 5) return 6;

        // Nothing queued: the receive sleeps until the peer sends.
        var sender = Soon(() => client.Send(new byte[] { 6, 7 }));
        if (server.Receive(buffer) != 2) return 7;
        if (buffer[0] != 6 || buffer[1] != 7) return 8;
        sender.Join();

        // A receive of no bytes sleeps as well, and takes none of them: CoreLib
        // peeks at one byte.
        sender = Soon(() => client.Send(new byte[] { 8 }));
        if (server.Receive(Array.Empty<byte>()) != 0) return 9;
        sender.Join();
        if (server.Available != 1) return 10;
        if (server.Receive(buffer) != 1 || buffer[0] != 8) return 11;

        // Several buffers, an empty one among them, filled in order: with bytes
        // queued, and asleep.
        for (int round = 0; round < 2; round++)
        {
            var first = new byte[3];
            var second = new byte[6];
            var segments = new List<ArraySegment<byte>>
            {
                new ArraySegment<byte>(first, 1, 2),
                new ArraySegment<byte>(second, 0, 0),
                new ArraySegment<byte>(second, 1, 4),
            };

            var bytes = new byte[] { 10, 11, 12, 13, 14 };
            sender = null;
            if (round == 0) client.Send(bytes);
            else sender = Soon(() => client.Send(bytes));

            if (server.Receive(segments) != 5) return 12 + 3 * round;
            if (first[0] != 0 || first[1] != 10 || first[2] != 11) return 13 + 3 * round;
            if (second[0] != 0 || second[1] != 12 || second[2] != 13 || second[3] != 14 || second[4] != 0) return 14 + 3 * round;
            sender?.Join();
        }

        return 0;
    }

    static unsafe int Screens(Socket client, Socket server)
    {
        client.Send(new byte[] { 20, 21, 22, 23 });

        long received = -7;
        var buffer = stackalloc byte[8];
        var name = stackalloc byte[32];
        var control = stackalloc byte[64];
        for (int i = 0; i < 32; i++) name[i] = 0xEE;
        for (int i = 0; i < 64; i++) control[i] = 0xEE;

        var vector = new IOVector { Base = buffer, Count = 1 };
        var header = new MessageHeader { IOVectors = &vector, IOVectorCount = 1, Flags = 0x7777 };
        IntPtr socket = server.Handle;

        // The shim's own screens, ahead of the descriptor and the kernel, store
        // nothing.
        if (ReceiveMessage(socket, null, 0, &received) != PalEFAULT) return 20;
        if (ReceiveMessage(socket, &header, 0, null) != PalEFAULT) return 21;
        header.SocketAddressLen = -1;
        if (ReceiveMessage(socket, &header, 0, &received) != PalEFAULT) return 22;
        header.SocketAddressLen = 0;
        header.ControlBufferLen = -1;
        if (ReceiveMessage(socket, &header, 0, &received) != PalEFAULT) return 23;
        header.ControlBufferLen = 0;
        header.IOVectorCount = -1;
        if (ReceiveMessage(socket, &header, 0, &received) != PalEFAULT) return 24;
        header.IOVectorCount = 1;
        // 0x8 is no SocketFlags the shim converts.
        if (ReceiveMessage(socket, &header, 0x8, &received) != PalENOTSUP) return 25;
        if (received != -7 || header.Flags != 0x7777) return 26;

        // A kernel error: 0 stored through `received`, the lengths as they
        // were, and the flags cleared.
        header.SocketAddress = name;
        header.SocketAddressLen = 32;
        header.ControlBuffer = control;
        header.ControlBufferLen = 64;
        if (ReceiveMessage((IntPtr)9999, &header, 0, &received) != PalEBADF) return 27;
        if (received != 0) return 28;
        if (header.SocketAddressLen != 32 || header.ControlBufferLen != 64 || header.Flags != 0) return 29;

        // A connection reports no name and no control data, by their lengths
        // alone.
        header.Flags = 0x7777;
        if (ReceiveMessage(socket, &header, 0, &received) != PalSuccess) return 30;
        if (received != 1 || buffer[0] != 20) return 31;
        if (header.SocketAddressLen != 0 || header.ControlBufferLen != 0 || header.Flags != 0) return 32;
        for (int i = 0; i < 32; i++) if (name[i] != 0xEE) return 33;
        for (int i = 0; i < 64; i++) if (control[i] != 0xEE) return 34;
        if (header.SocketAddress != name || header.IOVectors != &vector || header.ControlBuffer != control) return 35;
        if (header.IOVectorCount != 1) return 36;

        // A length beside a NULL name is left, and so is one beside a NULL
        // control buffer on Darwin, where Linux clears it.
        header.SocketAddress = null;
        header.SocketAddressLen = 5;
        header.ControlBuffer = null;
        header.ControlBufferLen = 6;
        if (ReceiveMessage(socket, &header, 0, &received) != PalSuccess) return 37;
        if (received != 1 || buffer[0] != 21) return 38;
        if (header.SocketAddressLen != 5) return 39;
        if (header.ControlBufferLen != (Darwin ? 6 : 0)) return 40;
        header.SocketAddressLen = 0;
        header.ControlBufferLen = 0;

        // Two iovecs of one buffer, out of order.
        var vectors = stackalloc IOVector[2];
        vectors[0] = new IOVector { Base = buffer + 4, Count = 1 };
        vectors[1] = new IOVector { Base = buffer + 2, Count = 1 };
        header.IOVectors = vectors;
        header.IOVectorCount = 2;
        if (ReceiveMessage(socket, &header, 0, &received) != PalSuccess) return 41;
        if (received != 2 || buffer[4] != 22 || buffer[2] != 23) return 42;

        // Nothing left, and a call told not to wait.
        received = -7;
        if (ReceiveMessage(socket, &header, DontWait, &received) != PalEAGAIN) return 43;
        if (received != 0) return 44;

        // No iovecs at all: Linux waits for something to receive, and takes
        // nothing; Darwin refuses an empty iovec array with EMSGSIZE.
        client.Send(new byte[] { 24 });
        received = -7;
        header.IOVectorCount = 0;
        if (ReceiveMessage(socket, &header, 0, &received) != (Darwin ? PalEMSGSIZE : PalSuccess)) return 45;
        if (received != 0) return 46;

        header.IOVectorCount = 2;
        if (ReceiveMessage(socket, &header, 0, &received) != PalSuccess) return 47;
        if (received != 1 || buffer[4] != 24) return 48;

        return 0;
    }

    // More iovecs than IOV_MAX (1024 on both kernels), one byte each. The shim
    // cuts them to IOV_MAX for a stream socket, and passes them on for any
    // other, whose kernel refuses them with EMSGSIZE.
    static unsafe int ManyVectors(Socket client, Socket server, Socket datagrams)
    {
        const int Many = 1025;
        var bytes = new byte[Many];
        for (int i = 0; i < Many; i++) bytes[i] = (byte)(i % 253 + 1);
        client.Send(bytes);

        var into = new byte[Many];
        var vectors = new IOVector[Many];
        fixed (byte* p = into)
        fixed (IOVector* v = vectors)
        {
            for (int i = 0; i < Many; i++) v[i] = new IOVector { Base = p + i, Count = 1 };
            var header = new MessageHeader { IOVectors = v, IOVectorCount = Many };
            long received = -7;
            if (ReceiveMessage(datagrams.Handle, &header, DontWait, &received) != PalEMSGSIZE) return 50;
            if (received != 0) return 51;

            if (ReceiveMessage(server.Handle, &header, 0, &received) != PalSuccess) return 52;
            if (received != 1024) return 53;
            if (header.IOVectorCount != Many) return 54;
        }

        for (int i = 0; i < 1024; i++) if (into[i] != bytes[i]) return 55;
        if (into[1024] != 0) return 56;
        if (server.Receive(into) != 1 || into[0] != bytes[1024]) return 57;
        return 0;
    }

    static unsafe int Datagrams(Socket receiver, Socket sender)
    {
        EndPoint to = receiver.LocalEndPoint!;
        var from = (IPEndPoint)sender.LocalEndPoint!;
        var buffer = new byte[8];

        // CoreLib's `ReceiveFrom`, with a datagram queued, and asleep.
        for (int round = 0; round < 2; round++)
        {
            var bytes = new byte[] { 30, 31, 32 };
            Thread other = null;
            if (round == 0) sender.SendTo(bytes, to);
            else other = Soon(() => sender.SendTo(bytes, to));

            EndPoint source = new IPEndPoint(IPAddress.Any, 0);
            if (receiver.ReceiveFrom(buffer, ref source) != 3) return 60 + 3 * round;
            if (buffer[0] != 30 || buffer[1] != 31 || buffer[2] != 32) return 61 + 3 * round;
            if (!source.Equals(from)) return 62 + 3 * round;
            other?.Join();
        }

        // A receive that does not ask for the source.
        sender.SendTo(new byte[] { 33 }, to);
        if (receiver.Receive(buffer) != 1 || buffer[0] != 33) return 66;

        var into = stackalloc byte[8];
        var name = stackalloc byte[32];
        for (int i = 0; i < 32; i++) name[i] = 0xEE;
        var vector = new IOVector { Base = into, Count = 2 };
        var header = new MessageHeader
        {
            SocketAddress = name,
            SocketAddressLen = 32,
            IOVectors = &vector,
            IOVectorCount = 1,
        };
        long received = -7;

        // A datagram longer than the iovecs: cut, and the flags say so. The
        // source's length is what the kernel wrote.
        sender.SendTo(new byte[] { 34, 35, 36, 37 }, to);
        if (ReceiveMessage(receiver.Handle, &header, 0, &received) != PalSuccess) return 67;
        if (received != 2 || into[0] != 34 || into[1] != 35) return 68;
        if (header.Flags != Truncated) return 69;
        if (header.SocketAddressLen != 16) return 70;
        if (name[2] != from.Port >> 8 || name[3] != (from.Port & 0xFF)) return 71;
        if (name[4] != 127 || name[5] != 0 || name[6] != 0 || name[7] != 1) return 72;
        if (name[16] != 0xEE) return 73;

        // A name too short for the source: what fits is written, and the length
        // is no more than the caller's.
        for (int i = 0; i < 32; i++) name[i] = 0xEE;
        header.SocketAddressLen = 6;
        sender.SendTo(new byte[] { 38 }, to);
        if (ReceiveMessage(receiver.Handle, &header, 0, &received) != PalSuccess) return 74;
        if (received != 1 || into[0] != 38 || header.Flags != 0) return 75;
        if (header.SocketAddressLen != 6) return 76;
        if (name[4] != 127 || name[5] != 0 || name[6] != 0xEE) return 77;

        // The bytes land before the shim writes the lengths back, and it writes
        // the lesser of what it reads from the caller's header by then and what
        // the kernel reported. Little-endian: 5, then more than the 16 reported.
        for (int round = 0; round < 2; round++)
        {
            int landed = round == 0 ? 5 : 50;
            header.SocketAddressLen = 32;
            vector.Base = (byte*)&header.SocketAddressLen;
            vector.Count = 4;
            sender.SendTo(new byte[] { (byte)landed, 0, 0, 0 }, to);
            if (ReceiveMessage(receiver.Handle, &header, 0, &received) != PalSuccess) return 78 + 2 * round;
            if (header.SocketAddressLen != Math.Min(landed, 16)) return 79 + 2 * round;
        }

        // MSG_TRUNC asked for: Linux answers the datagram's whole length, and
        // Darwin what it copied. The flags say the datagram was cut on both.
        vector.Base = into;
        vector.Count = 2;
        header.SocketAddress = null;
        header.SocketAddressLen = 0;
        sender.SendTo(new byte[] { 39, 40, 41 }, to);
        if (ReceiveMessage(receiver.Handle, &header, Peek | Truncated, &received) != PalSuccess) return 82;
        if (received != (Darwin ? 2 : 3) || into[0] != 39 || into[1] != 40) return 83;
        if (header.Flags != Truncated) return 84;
        if (receiver.Receive(buffer) != 3 || buffer[2] != 41) return 85;

        return 0;
    }

    static int EndOfFile(Socket client, Socket server)
    {
        var buffer = new byte[4];
        var closer = Soon(() => client.Shutdown(SocketShutdown.Send));
        if (server.Receive(buffer) != 0) return 90;
        closer.Join();
        if (server.Receive(buffer) != 0) return 91;
        return 0;
    }

    static int Main(string[] args)
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect((IPEndPoint)listener.LocalEndPoint!);
        using var server = listener.Accept();

        using var receiver = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        receiver.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sender.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        int failed = Stream(client, server);
        if (failed == 0) failed = Screens(client, server);
        if (failed == 0) failed = ManyVectors(client, server, receiver);
        if (failed == 0) failed = Datagrams(receiver, sender);
        if (failed == 0) failed = EndOfFile(client, server);
        return failed;
    }
}
