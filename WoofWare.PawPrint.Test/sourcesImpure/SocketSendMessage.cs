using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;

// Gather-sends through `SystemNative_SendMessage`: from CoreLib, which reaches
// it for a `Socket.Send` of a list of buffers and for a `Socket.SendTo` with a
// destination, and from hand-rolled P/Invokes, which reach the shim's own
// screens and a blocking send that sleeps.
//
// The blocking send gathers more bytes than the connection's buffers hold, so
// it sleeps until a reader drains them, and is finished on waking from the
// iovecs it was made with. The registration shrinks the TCP buffers so that
// this happens with a payload the interpreter moves in reasonable time; the
// real runtime's larger buffers change nothing the guest asserts.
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

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_SendMessage")]
    static extern unsafe int SendMessage(IntPtr socket, MessageHeader* messageHeader, int flags, long* sent);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_Receive")]
    static extern unsafe int Receive(IntPtr socket, byte* buffer, int bufferLen, int flags, int* received);

    // Interop.Error, as `pal_error_common.h` numbers it.
    const int PalSuccess = 0;
    const int PalEBADF = 0x10008;
    const int PalEFAULT = 0x10015;
    const int PalEMSGSIZE = 0x10023;
    const int PalENOTSUP = 0x1003D;

    // The payload of the blocking send is zeros but for a marker every
    // `Stride` bytes, each naming its place, so that interpreting it stays
    // cheap.
    const int Stride = 499;

    static byte Marker(int i) => (byte)(i / Stride % 251 + 1);

    static unsafe bool ReceiveExactly(IntPtr socket, byte[] into, int count)
    {
        int got = 0;
        fixed (byte* p = into)
        {
            while (got < count)
            {
                int n;
                if (Receive(socket, p + got, count - got, 0, &n) != PalSuccess || n <= 0) return false;
                got += n;
            }
        }

        return true;
    }

    static unsafe int Main(string[] args)
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(2);

        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect((IPEndPoint)listener.LocalEndPoint!);
        using var server = listener.Accept();

        // 1. CoreLib's gather-send of a list of buffers, an empty one among
        // them, which the peer reads back gathered in order.
        var first = new byte[] { 1, 2, 3, 4, 5 };
        var second = new byte[] { 99, 10, 11, 12, 13, 14, 15, 16, 17, 99 };
        var segments = new List<ArraySegment<byte>>
        {
            new ArraySegment<byte>(first),
            new ArraySegment<byte>(second, 0, 0),
            new ArraySegment<byte>(second, 1, 8),
        };

        if (client.Send(segments) != 13) return 1;

        var got = new byte[13];
        if (!ReceiveExactly(server.Handle, got, 13)) return 2;
        for (int i = 0; i < 5; i++)
        {
            if (got[i] != i + 1) return 3;
        }

        for (int i = 0; i < 8; i++)
        {
            if (got[5 + i] != 10 + i) return 4;
        }

        // 2. A datagram with a destination: `SendTo` gathers its one buffer
        // through a header that names the receiver.
        using var receiver = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        receiver.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        if (sender.SendTo(new byte[] { 21, 22, 23 }, receiver.LocalEndPoint!) != 3) return 5;

        // The datagram reached the receiver the header named. A blocking
        // receive, since PawPrint's Darwin kernel does not model polling a
        // datagram socket: one the send missed leaves it asleep, which PawPrint
        // reports as a deadlock.
        var datagram = new byte[8];
        fixed (byte* d = datagram)
        {
            int n;
            if (Receive(receiver.Handle, d, datagram.Length, 0, &n) != PalSuccess || n != 3) return 27;
        }

        if (datagram[0] != 21 || datagram[1] != 22 || datagram[2] != 23) return 28;

        // 3. The shim's own screens, ahead of the descriptor and the kernel:
        // `sent` is left as it was.
        var payload = new byte[] { 40, 41, 42, 43 };
        long sent = -7;
        fixed (byte* p = payload)
        {
            var vector = new IOVector { Base = p, Count = 4 };
            var header = new MessageHeader { IOVectors = &vector, IOVectorCount = 1 };

            if (SendMessage(client.Handle, null, 0, &sent) != PalEFAULT) return 6;
            if (SendMessage(client.Handle, &header, 0, null) != PalEFAULT) return 7;

            header.SocketAddressLen = -1;
            if (SendMessage(client.Handle, &header, 0, &sent) != PalEFAULT) return 8;
            header.SocketAddressLen = 0;

            header.ControlBufferLen = -1;
            if (SendMessage(client.Handle, &header, 0, &sent) != PalEFAULT) return 9;
            header.ControlBufferLen = 0;

            header.IOVectorCount = -1;
            if (SendMessage(client.Handle, &header, 0, &sent) != PalEFAULT) return 10;
            header.IOVectorCount = 1;

            // 0x8 is no SocketFlags the shim converts.
            if (SendMessage(client.Handle, &header, 0x8, &sent) != PalENOTSUP) return 11;
            if (sent != -7) return 12;

            // 4. A descriptor nothing has open: the kernel's EBADF, and 0
            // stored through `sent`.
            if (SendMessage((IntPtr)9999, &header, 0, &sent) != PalEBADF) return 13;
            if (sent != 0) return 14;

            // 5. No iovecs at all: Linux sends nothing, and Darwin refuses an
            // empty iovec array with EMSGSIZE. The guest runs on the CoreLib of
            // its kernel's flavour, so CoreLib's platform names the kernel's.
            sent = -7;
            header.IOVectorCount = 0;
            int noVectors = SendMessage(client.Handle, &header, 0, &sent);
            if (noVectors != (OperatingSystem.IsMacOS() ? PalEMSGSIZE : PalSuccess)) return 15;
            if (sent != 0) return 16;

            // 6. Two iovecs of one buffer, out of order.
            var vectors = stackalloc IOVector[2];
            vectors[0] = new IOVector { Base = p + 2, Count = 2 };
            vectors[1] = new IOVector { Base = p, Count = 2 };
            header.IOVectors = vectors;
            header.IOVectorCount = 2;
            if (SendMessage(client.Handle, &header, 0, &sent) != PalSuccess) return 17;
            if (sent != 4) return 18;
        }

        if (!ReceiveExactly(server.Handle, got, 4)) return 19;
        if (got[0] != 42 || got[1] != 43 || got[2] != 40 || got[3] != 41) return 20;

        // 8. More iovecs than IOV_MAX (1024 on both kernels), one byte each.
        // The shim cuts them to IOV_MAX for a stream socket, which then sends
        // only those, and passes them on for any other, whose kernel refuses
        // them with EMSGSIZE. CoreLib's own send of as many buffers sends the
        // rest in a call of its own.
        const int Many = 1025;
        var bytes = new byte[Many];
        for (int i = 0; i < Many; i++) bytes[i] = (byte)(i % 253 + 1);
        var many = new List<ArraySegment<byte>>();
        for (int i = 0; i < Many; i++) many.Add(new ArraySegment<byte>(bytes, i, 1));

        fixed (byte* b = bytes)
        {
            var vectors = new IOVector[Many];
            for (int i = 0; i < Many; i++) vectors[i] = new IOVector { Base = b + i, Count = 1 };

            fixed (IOVector* v = vectors)
            {
                var header = new MessageHeader { IOVectors = v, IOVectorCount = Many };
                if (SendMessage(client.Handle, &header, 0, &sent) != PalSuccess) return 29;
                if (sent != 1024) return 30;

                sent = -7;
                if (SendMessage(sender.Handle, &header, 0, &sent) != PalEMSGSIZE) return 31;
                if (sent != 0) return 32;
            }
        }

        var gatheredMany = new byte[Many];
        if (!ReceiveExactly(server.Handle, gatheredMany, 1024)) return 33;
        for (int i = 0; i < 1024; i++)
        {
            if (gatheredMany[i] != bytes[i]) return 37;
        }

        if (client.Send(many) != Many) return 34;
        if (!ReceiveExactly(server.Handle, gatheredMany, Many)) return 35;
        for (int i = 0; i < Many; i++)
        {
            if (gatheredMany[i] != bytes[i]) return 36;
        }

        // 7. A blocking gather-send of more than the connection holds, on a
        // thread of its own: it sleeps until the main thread drains the
        // connection, and is finished on waking from its own iovecs. A
        // connection of its own, on which CoreLib never sends, so that nothing
        // has made it non-blocking.
        using var bulkClient = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        bulkClient.Connect((IPEndPoint)listener.LocalEndPoint!);
        using var bulkServer = listener.Accept();

        // More than the connection's buffers hold, on either flavour: under the
        // registration's buffers, about 40000 bytes on Linux and 392000 on
        // Darwin, whose loopback buffers cannot be made smaller.
        int total = OperatingSystem.IsMacOS() ? 640_000 : 120_000;
        var head = new byte[total * 2 / 5];
        var tail = new byte[total - head.Length + 1];
        for (int i = 0; i < head.Length; i += Stride) head[i] = Marker(i);
        for (int i = (Stride - head.Length % Stride) % Stride; i < tail.Length - 1; i += Stride)
            tail[i + 1] = Marker(head.Length + i);

        int bigError = -1;
        long bigSent = -1;
        var started = new ManualResetEventSlim();
        var worker = new Thread(() =>
        {
            fixed (byte* h = head)
            fixed (byte* t = tail)
            {
                var vectors = stackalloc IOVector[3];
                vectors[0] = new IOVector { Base = h, Count = (nuint)head.Length };
                vectors[1] = new IOVector { Base = null, Count = 0 };
                vectors[2] = new IOVector { Base = t + 1, Count = (nuint)(tail.Length - 1) };
                var header = new MessageHeader { IOVectors = vectors, IOVectorCount = 3 };
                long n;
                started.Set();
                bigError = SendMessage(bulkClient.Handle, &header, 0, &n);
                bigSent = n;
            }

            // So that a short send ends the reader's loop at end of file,
            // rather than leaving it waiting for bytes nobody sends.
            bulkClient.Shutdown(SocketShutdown.Send);
        });

        worker.Start();
        started.Wait();
        Thread.Sleep(50);

        var drained = new byte[total];
        bool drainedAll = ReceiveExactly(bulkServer.Handle, drained, total);
        worker.Join();

        if (bigError != PalSuccess) return 22;
        if (bigSent != total) return 23;
        if (!drainedAll) return 21;
        // Every byte between the markers is 0, so a gather that misplaced
        // bytes moves a marker off its place.
        for (int i = 0; i < total; i += Stride)
        {
            if (drained[i] != Marker(i)) return 24;
            if (i + 1 < total && drained[i + 1] != 0) return 25;
        }

        return 0;
    }
}
