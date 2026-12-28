using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

// `SystemNative_GetAtOutOfBandMark`, through CoreLib's `Socket.IOControl` and a
// hand-rolled P/Invoke, and `SystemNative_ReceiveSocketError`, which CoreLib keeps
// for `Ping`, through one: it takes a message from Linux's queue of a socket's
// errors, which holds none here, and Darwin's shim makes no call.
//
// The exit code is the index of the first check that failed; 0 means all passed.
unsafe class Program
{
    [DllImport("libSystem.Native", EntryPoint = "SystemNative_GetAtOutOfBandMark", SetLastError = true)]
    static extern int GetAtOutOfBandMark(IntPtr socket, int* atMark);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_Pipe", SetLastError = true)]
    static extern int Pipe(int* pipeFds, int flags);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_ReceiveSocketError", SetLastError = true)]
    static extern int ReceiveSocketError(IntPtr socket, MessageHeader* messageHeader);

    // `struct MessageHeader` in `pal_networking.h`.
    struct MessageHeader
    {
        public byte* SocketAddress;
        public IOVector* IOVectors;
        public byte* ControlBuffer;
        public int SocketAddressLen;
        public int IOVectorCount;
        public int ControlBufferLen;
        public int Flags;
    }

    struct IOVector
    {
        public byte* Base;
        public nuint Count;
    }

    // Interop.Error, as `pal_error_common.h` numbers it.
    const int PalSuccess = 0;
    const int PalEAGAIN = 0x10006;
    const int PalEBADF = 0x10008;
    const int PalEFAULT = 0x10015;
    const int PalENOTSUP = 0x1003D;
    const int PalENOTTY = 0x1003E;

    // SIOCATMARK, as `IOControlCode.OobDataRead` numbers it.
    const int AtMark = 0x40047307;

    // Whether the kernel is Darwin's, which the harness says by the presence of a
    // file: `OperatingSystem.IsMacOS()` answers for the CoreLib in use.
    static readonly bool Darwin = File.Exists("darwin");

    static int Marks(Socket client, Socket listener)
    {
        foreach (Socket socket in new[] { client, listener })
        {
            var mark = new byte[] { 9, 9, 9, 9 };
            if (socket.IOControl(AtMark, null, mark) != 4) return 1;
            if (BitConverter.ToInt32(mark) != 0) return 2;
        }

        int raw = 7;
        if (GetAtOutOfBandMark(client.Handle, &raw) != PalSuccess || raw != 0) return 3;

        // The screen of a null pointer comes before the descriptor.
        if (GetAtOutOfBandMark(client.Handle, null) != PalEFAULT) return 4;
        if (GetAtOutOfBandMark(9999, null) != PalEFAULT) return 5;

        // A failure stores 0.
        raw = 7;
        if (GetAtOutOfBandMark(9999, &raw) != PalEBADF || raw != 0) return 6;
        if (Marshal.GetLastPInvokeError() != 9) return 7;

        // A pipe, since macOS's sandbox can refuse the ioctl on a file.
        int* pipe = stackalloc int[2];
        if (Pipe(pipe, 0) != 0) return 8;
        raw = 7;
        if (GetAtOutOfBandMark(pipe[0], &raw) != PalENOTTY || raw != 0) return 9;
        return 0;
    }

    static int Errors(Socket client, Socket udp)
    {
        int eagain = Darwin ? 35 : 11;
        int enotsup = Darwin ? 45 : 95;
        int expected = Darwin ? PalENOTSUP : PalEAGAIN;
        int errno = Darwin ? enotsup : eagain;

        byte* address = stackalloc byte[128];
        byte* data = stackalloc byte[4];
        byte* control = stackalloc byte[8];
        var vector = new IOVector { Base = data, Count = 4 };

        foreach (Socket socket in new[] { client, udp })
            foreach (bool withVectors in new[] { false, true })
            {
                for (int i = 0; i < 128; i++) address[i] = 9;
                for (int i = 0; i < 4; i++) data[i] = 9;

                var header = new MessageHeader
                {
                    SocketAddress = address,
                    SocketAddressLen = 128,
                    IOVectors = withVectors ? &vector : null,
                    IOVectorCount = withVectors ? 1 : 0,
                    // Null once, so that Linux's must have been stored.
                    ControlBuffer = withVectors ? control : null,
                    ControlBufferLen = 8,
                    Flags = 5,
                };

                if (ReceiveSocketError(socket.Handle, &header) != expected) return 20;
                if (Marshal.GetLastPInvokeError() != errno) return 21;
                if (header.SocketAddressLen != 0) return 22;
                if (header.SocketAddress != address || header.Flags != 5) return 23;
                if (header.IOVectorCount != (withVectors ? 1 : 0)) return 24;

                // Linux's shim points the header at a buffer of its own.
                if (header.ControlBufferLen != (Darwin ? 8 : 144)) return 25;
                if (Darwin ? header.ControlBuffer != (withVectors ? control : null) : header.ControlBuffer == null) return 26;

                for (int i = 0; i < 128; i++) if (address[i] != 9) return 27;
                for (int i = 0; i < 4; i++) if (data[i] != 9) return 28;
            }

        var bad = new MessageHeader();
        if (ReceiveSocketError(9999, &bad) != (Darwin ? PalENOTSUP : PalEBADF)) return 29;
        if (Marshal.GetLastPInvokeError() != (Darwin ? enotsup : 9)) return 30;
        return 0;
    }

    static int Main()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(listener.LocalEndPoint!);
        using Socket server = listener.Accept();
        server.Send(new byte[] { 1, 2, 3 });

        int marks = Marks(client, listener);
        if (marks != 0) return marks;

        // Each socket holds something to receive, which an error queue does not give.
        using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sender.SendTo(new byte[] { 4, 5 }, udp.LocalEndPoint!);

        int errors = Errors(client, udp);
        if (errors != 0) return errors;

        var buffer = new byte[8];
        if (client.Receive(buffer) != 3 || buffer[0] != 1) return 40;
        if (udp.Receive(buffer) != 2 || buffer[0] != 4) return 41;
        return 0;
    }
}
