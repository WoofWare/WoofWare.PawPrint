using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;

// `SystemNative_Connectx`, from a `Socket.ConnectAsync` that has data to send, and
// from hand-rolled P/Invokes. On macOS it is `connectx(2)`, which connects and sends
// in one call; on Linux it only connects, and CoreLib sends afterwards.
//
// The exit code is the index of the first check that failed; 0 means all passed.
unsafe class Program
{
    [DllImport("libSystem.Native", EntryPoint = "SystemNative_Connectx", SetLastError = true)]
    static extern int Connectx(IntPtr socket, byte* socketAddress, int socketAddressLen, byte* data, int dataLen, int tfo, int* sent);

    // Interop.Error, as `pal_error_common.h` numbers it.
    const int PalSuccess = 0;
    const int PalEBADF = 0x10008;
    const int PalECONNREFUSED = 0x1000E;
    const int PalEFAULT = 0x10015;
    const int PalEINPROGRESS = 0x1001A;
    const int PalEISCONN = 0x1001E;

    // Whether the kernel is Darwin's, which the harness says by the presence of a
    // file: `OperatingSystem.IsMacOS()` answers for the CoreLib in use.
    static readonly bool Darwin = File.Exists("darwin");

    static Socket Tcp() => new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

    static byte[] Payload(int length)
    {
        var bytes = new byte[length];
        for (int i = 0; i < length; i++) bytes[i] = (byte)(i % 251);
        return bytes;
    }

    // Whether exactly `Payload(length)` comes from the next connection.
    static bool Arrives(Socket listener, int length)
    {
        using Socket server = listener.Accept();
        byte[] expected = Payload(length);
        var got = new byte[length + 1];
        int total = 0;
        while (total < length)
        {
            int n = server.Receive(got, total, got.Length - total, SocketFlags.None);
            if (n == 0) return false;
            total += n;
        }
        return total == length && got.AsSpan(0, length).SequenceEqual(expected);
    }

    static SocketAsyncEventArgs Connect(Socket socket, EndPoint to, byte[] data)
    {
        using var done = new ManualResetEventSlim();
        var args = new SocketAsyncEventArgs { RemoteEndPoint = to };
        args.SetBuffer(data, 0, data.Length);
        args.Completed += (_, _) => done.Set();
        if (socket.ConnectAsync(args)) done.Wait();
        return args;
    }

    static int Managed(Socket listener, EndPoint nobody)
    {
        int check = 1;
        foreach (int length in new[] { 3, 2048, 5000 })
        {
            using Socket client = Tcp();
            using SocketAsyncEventArgs args = Connect(client, listener.LocalEndPoint!, Payload(length));
            if (args.SocketError != SocketError.Success) return check;
            if (args.BytesTransferred != length) return check + 1;
            if (!client.Connected) return check + 2;
            if (!Arrives(listener, length)) return check + 3;
            check += 4;
        }

        // On Linux, .NET 10 never completes a refused ConnectAsync that has data to send
        // (measured on 10.0; .NET 11 does).
        if (!Darwin) return 0;

        using Socket refused = Tcp();
        using SocketAsyncEventArgs failed = Connect(refused, nobody, Payload(3));
        if (failed.SocketError != SocketError.ConnectionRefused) return 13;
        return 0;
    }

    static int Call(Socket socket, SocketAddress to, int length, int tfo, int* sent)
    {
        byte[] data = Payload(Math.Max(length, 1));
        fixed (byte* address = to.Buffer.Span)
        fixed (byte* bytes = data)
        {
            return Connectx(socket.Handle, address, to.Size, bytes, length, tfo, sent);
        }
    }

    static int Raw(Socket listener, EndPoint nobody)
    {
        SocketAddress there = listener.LocalEndPoint!.Serialize();
        int sent = 9;

        foreach (int tfo in new[] { 0, 1 })
        {
            using Socket client = Tcp();
            sent = 9;
            if (Call(client, there, 3, tfo, &sent) != PalSuccess) return 20;

            // Linux's shim never says.
            if (sent != (Darwin ? 3 : 9)) return 21;
            if (!Darwin) client.Send(Payload(3));
            if (!Arrives(listener, 3)) return 22;

            sent = 9;
            if (Call(client, there, 3, tfo, &sent) != PalEISCONN) return 23;
            if (sent != (Darwin ? 0 : 9)) return 24;
        }

        // No data.
        using (Socket client = Tcp())
        {
            sent = 9;
            if (Call(client, there, 0, 0, &sent) != PalSuccess) return 25;
            if (sent != (Darwin ? 0 : 9)) return 26;
            using Socket server = listener.Accept();
        }

        // Darwin says it took data that a refused connection never sent.
        using (Socket client = Tcp())
        {
            sent = 9;
            if (Call(client, nobody.Serialize(), 3, 0, &sent) != PalECONNREFUSED) return 27;
            if (sent != (Darwin ? 3 : 9)) return 28;
        }

        // A non-blocking one, which on Darwin takes no more than 2048 bytes.
        using (Socket client = Tcp())
        {
            client.Blocking = false;
            sent = 9;
            if (Call(client, there, 5000, 0, &sent) != PalEINPROGRESS) return 29;
            if (sent != (Darwin ? 2048 : 9)) return 30;
            if (!client.Poll(5_000_000, SelectMode.SelectWrite)) return 31;
            if (Darwin && !Arrives(listener, 2048)) return 32;
            if (!Darwin) listener.Accept().Dispose();
        }

        // The shim's own screens.
        using (Socket client = Tcp())
        {
            byte address = 0;
            sent = 9;
            if (Connectx(client.Handle, null, 16, null, 0, 0, &sent) != PalEFAULT || sent != 9) return 33;
            if (Connectx(client.Handle, &address, -1, null, 0, 0, &sent) != PalEFAULT || sent != 9) return 34;
            if (Connectx(client.Handle, &address, 16, null, 0, 0, null) != PalEFAULT) return 35;
            fixed (byte* real = there.Buffer.Span)
            {
                if (Connectx(9999, real, 16, null, 0, 0, &sent) != PalEBADF) return 36;
            }
            if (sent != (Darwin ? 0 : 9) || Marshal.GetLastPInvokeError() != 9) return 37;
        }
        return 0;
    }

    static int Main()
    {
        using Socket listener = Tcp();
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(4);

        // A port that nothing listens at.
        EndPoint nobody;
        using (Socket gone = Tcp())
        {
            gone.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            nobody = gone.LocalEndPoint!;
        }

        int managed = Managed(listener, nobody);
        return managed != 0 ? managed : Raw(listener, nobody);
    }
}
