using System;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;

// What the shim's console functions answer of a terminal in a process whose standard
// input is a pipe, from hand-rolled P/Invokes: CoreLib asks only with a terminal there.
//
// The exit code is the index of the first check that failed; 0 means all passed.
unsafe class Program
{
    struct WinSize { public ushort Row, Col, XPixel, YPixel; }

    [DllImport("libSystem.Native", SetLastError = true)] static extern int SystemNative_GetWindowSize(IntPtr fd, WinSize* size);
    [DllImport("libSystem.Native")] static extern void SystemNative_GetControlCharacters(int* names, byte* values, int length, byte* disabled);
    [DllImport("libSystem.Native")] static extern int SystemNative_GetSignalForBreak();
    [DllImport("libSystem.Native", SetLastError = true)] static extern int SystemNative_SetSignalForBreak(int signalForBreak);
    [DllImport("libSystem.Native")] static extern void SystemNative_UninitializeTerminal();
    [DllImport("libSystem.Native")] static extern int SystemNative_InitializeTerminalAndSignalHandling();
    [DllImport("libSystem.Native")] static extern int SystemNative_Pipe(int* fds, int flags);
    [DllImport("libSystem.Native")] static extern IntPtr SystemNative_Dup(IntPtr fd);
    [DllImport("libSystem.Native")] static extern int SystemNative_Close(IntPtr fd);

    // Whether the kernel is Darwin's, which the harness says by the presence of a
    // file: `OperatingSystem.IsMacOS()` answers for the CoreLib in use.
    static readonly bool Darwin = File.Exists("darwin");

    const int EBADF = 9;
    const int ENOTTY = 25;

    // Whether asking the size of `fd` fails with `errno`, and leaves a size of zeros.
    static bool NoSize(IntPtr fd, int errno)
    {
        var size = new WinSize { Row = 1, Col = 2, XPixel = 3, YPixel = 4 };
        if (SystemNative_GetWindowSize(fd, &size) != -1 || Marshal.GetLastPInvokeError() != errno) return false;
        return size.Row == 0 && size.Col == 0 && size.XPixel == 0 && size.YPixel == 0;
    }

    static int Sizes(int* pipe)
    {
        if (!NoSize(pipe[0], ENOTTY) || !NoSize(pipe[1], ENOTTY)) return 1;
        using (var file = new FileStream("size", FileMode.Create))
        {
            if (!NoSize(file.SafeFileHandle.DangerousGetHandle(), ENOTTY)) return 2;
        }
        if (!NoSize(9999, EBADF) || !NoSize(-1, EBADF)) return 3;

        // Darwin's sockets have their own errors: ENXIO, and EOPNOTSUPP.
        using (var tcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            if (!NoSize(tcp.Handle, Darwin ? 6 : ENOTTY)) return 4;
        }
        using (var unix = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            if (!NoSize(unix.Handle, Darwin ? 102 : ENOTTY)) return 5;
        }
        return 0;
    }

    static int Characters()
    {
        byte none = Darwin ? (byte)255 : (byte)0;
        int* names = stackalloc int[3] { 0, 4, 99 };
        byte* values = stackalloc byte[4] { 7, 7, 7, 7 };
        byte disabled = 7;
        SystemNative_GetControlCharacters(names, values, 3, &disabled);
        if (disabled != none || values[0] != none || values[1] != none || values[2] != none || values[3] != 7) return 20;

        // Whatever the buffer held before, a pointer included, is written over.
        byte** used = stackalloc byte*[2] { values, values };
        int* sixteen = stackalloc int[16];
        SystemNative_GetControlCharacters(sixteen, (byte*)used, 16, &disabled);
        for (int i = 0; i < 16; i++) if (((byte*)used)[i] != none) return 23;

        // With none asked for, only the last is written.
        disabled = 7;
        Marshal.SetLastSystemError(1);
        SystemNative_GetControlCharacters(null, null, 0, &disabled);
        if (disabled != none || Marshal.GetLastSystemError() != 1) return 21;
        SystemNative_GetControlCharacters(names, values, 1, &disabled);
        if (Marshal.GetLastSystemError() != ENOTTY) return 22;
        return 0;
    }

    static int Breaks()
    {
        if (SystemNative_GetSignalForBreak() != 1) return 30;
        foreach (int signal in new[] { 0, 1 })
        {
            if (SystemNative_SetSignalForBreak(signal) != 0 || Marshal.GetLastPInvokeError() != ENOTTY) return 31;
            if (SystemNative_GetSignalForBreak() != 1) return 32;
        }
        return 0;
    }

    static int Main()
    {
        int* pipe = stackalloc int[2];
        if (SystemNative_Pipe(pipe, 0) != 0) return 100;

        // Standard input becomes the pipe: 0 is then the lowest number free.
        if (SystemNative_Close(0) != 0 || SystemNative_Dup(pipe[0]) != 0) return 101;

        // Before the shim looks for a terminal, after it has, and after it is told to stop.
        for (int round = 0; round < 3; round++)
        {
            if (round == 1 && SystemNative_InitializeTerminalAndSignalHandling() != 1) return 102;
            if (round == 2) SystemNative_UninitializeTerminal();
            int failed = Sizes(pipe);
            if (failed == 0) failed = Characters();
            if (failed == 0) failed = Breaks();
            if (failed != 0) return failed;
        }
        return 0;
    }
}
