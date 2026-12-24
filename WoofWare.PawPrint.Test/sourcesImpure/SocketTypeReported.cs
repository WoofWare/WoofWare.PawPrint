using System;
using System.Runtime.InteropServices;

// `SystemNative_GetSocketType`: what a socket says it is, which `new Socket(SafeSocketHandle)` asks.
//
// The shim is two different functions. Linux's makes four `getsockopt` calls and succeeds whatever
// they answer, saying -1 for what it could not learn; macOS's makes one `proc_pidfdinfo`, and answers
// EFAULT if that fails.
//
// Exits with 0 for Linux's answers and 100 for macOS's, or with the index of the first check that
// failed. Which of the two it is held to is decided by the answer about a bad descriptor.
unsafe class Program
{
    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_GetSocketType(IntPtr socket, int* addressFamily, int* socketType, int* protocolType, int* isListening);

    [DllImport("libSystem.Native")]
    static extern int SystemNative_Socket(int addressFamily, int socketType, int protocolType, IntPtr* created);

    [DllImport("libSystem.Native")]
    static extern int SystemNative_Bind(IntPtr socket, int protocolType, byte* address, int length);

    [DllImport("libSystem.Native")]
    static extern int SystemNative_Listen(IntPtr socket, int backlog);

    [DllImport("libSystem.Native")]
    static extern int SystemNative_SetAddressFamily(byte* address, int length, int addressFamily);

    [DllImport("libSystem.Native")]
    static extern int SystemNative_SetIPv4Address(byte* address, int length, uint ip);

    [DllImport("libSystem.Native")]
    static extern int SystemNative_Pipe(int* fds, int flags);

    [DllImport("libSystem.Native")]
    static extern int SystemNative_Close(IntPtr fd);

    const int EFAULT = 0x10015;
    const int EBADF = 9;

    const int Unix = 1, Inet = 2, Inet6 = 23;
    const int Stream = 1, Dgram = 2;
    const int Tcp = 6, Udp = 17;

    const int Untouched = 12345;

    static (int Result, int Family, int Type, int Protocol, int Listening) Ask(IntPtr fd)
    {
        int family = Untouched, type = Untouched, protocol = Untouched, listening = Untouched;
        int result = SystemNative_GetSocketType(fd, &family, &type, &protocol, &listening);
        return (result, family, type, protocol, listening);
    }

    static IntPtr Make(int family, int type, int protocol)
    {
        IntPtr fd;
        return SystemNative_Socket(family, type, protocol, &fd) == 0 ? fd : new IntPtr(-1);
    }

    static int Main(string[] args)
    {
        var unknown = (0, -1, -1, -1, 0);
        var failed = (EFAULT, Untouched, Untouched, Untouched, Untouched);

        var bad = Ask(new IntPtr(-1));
        if (Marshal.GetLastPInvokeError() != EBADF) return 1;
        bool macOs = bad == failed;
        if (!macOs && bad != unknown) return 2;

        int* pipe = stackalloc int[2];
        if (SystemNative_Pipe(pipe, 0) != 0) return 3;
        if (Ask(new IntPtr(pipe[0])) != (macOs ? failed : unknown)) return 4;

        // Both fill in the protocol which `socket` was left to choose.
        foreach (var (family, type, asked, protocol) in new[]
        {
            (Inet, Stream, 0, Tcp), (Inet, Stream, Tcp, Tcp), (Inet, Dgram, 0, Udp), (Inet, Dgram, Udp, Udp),
            (Inet6, Stream, 0, Tcp), (Inet6, Dgram, Udp, Udp), (Unix, Stream, 0, 0), (Unix, Dgram, 0, 0),
        })
        {
            IntPtr fd = Make(family, type, asked);
            if (Ask(fd) != (0, family, type, protocol, 0)) return 5;
            if (SystemNative_Close(fd) != 0) return 6;
        }

        IntPtr listener = Make(Inet, Stream, Tcp);
        byte* address = stackalloc byte[16];
        new Span<byte>(address, 16).Clear();
        if (SystemNative_SetAddressFamily(address, 16, Inet) != 0) return 7;
        if (SystemNative_SetIPv4Address(address, 16, 0x0100007F) != 0) return 8;
        if (SystemNative_Bind(listener, Tcp, address, 16) != 0) return 9;
        if (Ask(listener) != (0, Inet, Stream, Tcp, 0)) return 10;
        if (SystemNative_Listen(listener, 1) != 0) return 11;
        if (Ask(listener) != (0, Inet, Stream, Tcp, 1)) return 12;

        // Each out-pointer is screened before anything else, and nothing is stored.
        int cell = Untouched;
        if (SystemNative_GetSocketType(listener, null, &cell, &cell, &cell) != EFAULT) return 13;
        if (SystemNative_GetSocketType(listener, &cell, null, &cell, &cell) != EFAULT) return 14;
        if (SystemNative_GetSocketType(listener, &cell, &cell, null, &cell) != EFAULT) return 15;
        if (SystemNative_GetSocketType(listener, &cell, &cell, &cell, null) != EFAULT) return 16;
        if (cell != Untouched) return 17;

        // The protocol is converted in the family the caller's own cell then holds, which here is the
        // socket type: 2, which is also AF_INET's number, and 1, which is AF_UNIX's.
        int shared, reported, listening;
        IntPtr datagram = Make(Inet6, Dgram, Udp);
        if (SystemNative_GetSocketType(datagram, &shared, &shared, &reported, &listening) != 0) return 18;
        if (shared != Dgram || reported != Udp) return 19;
        if (SystemNative_GetSocketType(listener, &shared, &shared, &reported, &listening) != 0) return 20;
        if (shared != Stream || reported != -1 || listening != 1) return 21;

        return macOs ? 100 : 0;
    }
}
