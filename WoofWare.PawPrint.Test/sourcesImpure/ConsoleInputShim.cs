using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

// What the shim's console functions make of a standard input that is a pipe, from
// hand-rolled P/Invokes: CoreLib calls them only with a terminal there.
//
// The exit code is the index of the first check that failed; 0 means all passed.
unsafe class Program
{
    [DllImport("libSystem.Native", SetLastError = true)] static extern int SystemNative_ReadStdin(byte* buffer, int size);
    [DllImport("libSystem.Native")] static extern int SystemNative_StdinReady();
    [DllImport("libSystem.Native")] static extern void SystemNative_InitializeConsoleBeforeRead(byte minChars, byte decisecondsTimeout);
    [DllImport("libSystem.Native")] static extern void SystemNative_UninitializeConsoleAfterRead();
    [DllImport("libSystem.Native")] static extern void SystemNative_ConfigureTerminalForChildProcess(int childUsesTerminal);
    [DllImport("libSystem.Native")] static extern int SystemNative_InitializeTerminalAndSignalHandling();
    [DllImport("libSystem.Native")] static extern int SystemNative_Pipe(int* fds, int flags);
    [DllImport("libSystem.Native")] static extern IntPtr SystemNative_Dup(IntPtr fd);
    [DllImport("libSystem.Native")] static extern int SystemNative_Close(IntPtr fd);
    [DllImport("libSystem.Native")] static extern int SystemNative_Write(IntPtr fd, byte* buffer, int count);

    const int EBADF = 9;
    const int EINVAL = 22;
    const int ENOTTY = 25;

    // Whether standard input is ready, having looked for a terminal first and found none.
    static int Ready()
    {
        Marshal.SetLastSystemError(1);
        int ready = SystemNative_StdinReady();
        return Marshal.GetLastSystemError() == ENOTTY ? ready : -1;
    }

    static int Configures()
    {
        Marshal.SetLastSystemError(1);
        SystemNative_InitializeConsoleBeforeRead(1, 0);
        if (Marshal.GetLastSystemError() != ENOTTY) return 1;

        // Each does nothing, during a read of the console and after it.
        Marshal.SetLastSystemError(1);
        SystemNative_ConfigureTerminalForChildProcess(1);
        SystemNative_ConfigureTerminalForChildProcess(0);
        SystemNative_UninitializeConsoleAfterRead();
        SystemNative_ConfigureTerminalForChildProcess(1);
        SystemNative_ConfigureTerminalForChildProcess(0);
        return Marshal.GetLastSystemError() == 1 ? 0 : 2;
    }

    static int Main()
    {
        int* pipe = stackalloc int[2];
        if (SystemNative_Pipe(pipe, 0) != 0) return 100;

        // Standard input becomes the pipe: 0 is then the lowest number free.
        if (SystemNative_Close(0) != 0 || SystemNative_Dup(pipe[0]) != 0 || SystemNative_Close(pipe[0]) != 0) return 101;
        IntPtr writer = pipe[1];

        int failed = Configures();
        if (failed != 0) return failed;
        if (SystemNative_InitializeTerminalAndSignalHandling() != 1) return 102;
        failed = Configures();
        if (failed != 0) return 10 + failed;

        byte* sent = stackalloc byte[3] { 1, 2, 3 };
        byte* read = stackalloc byte[4] { 9, 9, 9, 9 };
        if (Ready() != 0) return 20;
        if (SystemNative_Write(writer, sent, 3) != 3) return 21;
        if (Ready() != 1) return 22;

        // Up to the size asked for, and then what is left.
        if (SystemNative_ReadStdin(read, 2) != 2 || read[0] != 1 || read[1] != 2 || read[2] != 9) return 23;
        if (SystemNative_ReadStdin(null, 0) != 0) return 24;
        if (SystemNative_ReadStdin(read, 4) != 1 || read[0] != 3 || read[1] != 2) return 25;
        if (SystemNative_ReadStdin(read, -1) != -1 || Marshal.GetLastPInvokeError() != EINVAL) return 26;
        if (Ready() != 0) return 27;

        // With nothing to read, it waits.
        var late = new Thread(() =>
        {
            Thread.Sleep(20);
            byte one = 7;
            SystemNative_Write(writer, &one, 1);
        });
        late.Start();
        if (SystemNative_ReadStdin(read, 4) != 1 || read[0] != 7) return 28;
        late.Join();

        // The end of the file is something to read, and so is an error.
        if (SystemNative_Close(writer) != 0) return 29;
        if (Ready() != 1 || SystemNative_ReadStdin(read, 4) != 0) return 30;
        if (SystemNative_Close(0) != 0) return 31;
        if (Ready() != 1) return 32;
        if (SystemNative_ReadStdin(read, 4) != -1 || Marshal.GetLastPInvokeError() != EBADF) return 33;
        if (SystemNative_ReadStdin(read, -1) != -1 || Marshal.GetLastPInvokeError() != EINVAL) return 34;
        return 0;
    }
}
