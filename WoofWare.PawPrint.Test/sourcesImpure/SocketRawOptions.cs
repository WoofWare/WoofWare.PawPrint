using System;
using System.Net.Sockets;
using System.Runtime.InteropServices;

// `Socket.GetRawSocketOption` and `SetRawSocketOption`, which pass the platform's own option
// numbers through `SystemNative_GetRawSockOpt` and `SystemNative_SetRawSockOpt`, and what the shim
// screens before it makes a call.
//
// TCP_NODELAY has the same numbers on both, and reads back as 1 on Linux and as its flag's bit, 4,
// on Darwin. That decides which numbers the rest uses.
//
// Exits with 0 if every check passed on Linux, with 100 if every check passed on Darwin, and
// otherwise with the index of the first that failed.
unsafe class SocketRawOptions
{
    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_GetRawSockOpt(IntPtr socket, int level, int name, byte* value, int* length);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_SetRawSockOpt(IntPtr socket, int level, int name, byte* value, int length);

    const int IPPROTO_TCP = 6;
    const int TCP_NODELAY = 1;

    // `Interop.Error`'s numbers.
    const int PalEBADF = 0x10008;
    const int PalEFAULT = 0x10015;
    const int PalEINVAL = 0x1001C;

    static int Main()
    {
        using var tcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

        byte[] four = new byte[4];
        if (tcp.GetRawSocketOption(IPPROTO_TCP, TCP_NODELAY, four) != 4 || BitConverter.ToInt32(four) != 0) return 1;
        tcp.SetRawSocketOption(IPPROTO_TCP, TCP_NODELAY, BitConverter.GetBytes(1));
        if (!tcp.NoDelay) return 2;
        if (tcp.GetRawSocketOption(IPPROTO_TCP, TCP_NODELAY, four) != 4) return 3;
        int noDelay = BitConverter.ToInt32(four);
        if (noDelay != 1 && noDelay != 4) return 4;
        bool linux = noDelay == 1;

        int solSocket = linux ? 1 : 0xffff;
        int reuseAddress = linux ? 2 : 4;
        int linger = linux ? 13 : 0x80;

        // The kernel fills no more of the buffer than the option has, and says how much that was.
        byte[] eight = new byte[8];
        Array.Fill(eight, (byte)0xAA);
        if (tcp.GetRawSocketOption(IPPROTO_TCP, TCP_NODELAY, eight) != 4) return 5;
        if (BitConverter.ToInt32(eight, 0) != noDelay || eight[4] != 0xAA || eight[7] != 0xAA) return 6;

        // The managed option of this name sets another option as well, and this one alone.
        if (tcp.GetRawSocketOption(solSocket, reuseAddress, four) != 4 || BitConverter.ToInt32(four) != 0) return 10;
        tcp.SetRawSocketOption(solSocket, reuseAddress, BitConverter.GetBytes(1));
        if (tcp.GetRawSocketOption(solSocket, reuseAddress, four) != 4) return 11;
        if (BitConverter.ToInt32(four) != (linux ? 1 : reuseAddress)) return 12;

        // Seconds on Linux, and hundredths of one on Darwin.
        byte[] lingering = new byte[8];
        BitConverter.GetBytes(1).CopyTo(lingering, 0);
        BitConverter.GetBytes(300).CopyTo(lingering, 4);
        tcp.SetRawSocketOption(solSocket, linger, lingering);
        var state = tcp.LingerState!;
        if (!state.Enabled || state.LingerTime != (linux ? 300 : 3)) return 13;
        if (tcp.GetRawSocketOption(solSocket, linger, eight) != 8 || BitConverter.ToInt32(eight, 4) != 300) return 14;

        try
        {
            tcp.SetRawSocketOption(IPPROTO_TCP, TCP_NODELAY, new byte[] { 1, 0 });
            return 15;
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.InvalidArgument)
        {
        }

        // By hand.
        IntPtr fd = tcp.Handle;
        byte* value = stackalloc byte[4];
        int length = 4;
        if (SystemNative_GetRawSockOpt(fd, IPPROTO_TCP, TCP_NODELAY, value, &length) != 0 || length != 4) return 20;
        // The shim's own screens, which come before the descriptor and make no call.
        IntPtr none = new IntPtr(9999);
        if (SystemNative_GetRawSockOpt(none, IPPROTO_TCP, TCP_NODELAY, value, null) != PalEFAULT) return 21;
        length = -1;
        if (SystemNative_GetRawSockOpt(none, IPPROTO_TCP, TCP_NODELAY, value, &length) != PalEFAULT || length != -1) return 22;
        if (SystemNative_SetRawSockOpt(none, IPPROTO_TCP, TCP_NODELAY, null, 4) != PalEFAULT) return 23;
        if (SystemNative_SetRawSockOpt(none, IPPROTO_TCP, TCP_NODELAY, value, -1) != PalEFAULT) return 24;
        if (Marshal.GetLastPInvokeError() != 0) return 25;
        length = 4;
        if (SystemNative_GetRawSockOpt(none, IPPROTO_TCP, TCP_NODELAY, value, &length) != PalEBADF || length != 4) return 26;
        if (Marshal.GetLastPInvokeError() != 9) return 27;
        if (SystemNative_SetRawSockOpt(none, IPPROTO_TCP, TCP_NODELAY, value, 4) != PalEBADF) return 28;
        if (SystemNative_SetRawSockOpt(fd, IPPROTO_TCP, TCP_NODELAY, value, 0) != PalEINVAL) return 29;

        return linux ? 0 : 100;
    }
}
