using System;
using System.Runtime.InteropServices;
using System.Threading;

// A signal interrupts the main thread's SystemNative_ReadFromNonblocking of the
// empty, non-blocking end of a pipe.
//
// The kernel delivers a signal sent to the process to its main thread, which
// here is asleep in the `poll` that .NET 11's shim makes when the read finds
// nothing. No kernel restarts a `poll`, so it fails with EINTR, and
// `Common_Poll` polls again before anything else reads. So the call returns the
// byte that ends the wait, and errno holds the EINTR, not the EAGAIN of the read
// before it.
//
// The byte comes from the signal handler itself: a thread sends SIGTERM every
// 100 ms, and the third handler run writes to the pipe. So by the time there
// is a byte, the main thread has been signalled while waiting, however late it
// started.
//
// The exit code is the index of the first check that failed; 0 means all
// passed.
class Program
{
    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    static extern int Kill(int pid, int sig);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_Pipe", SetLastError = true)]
    static extern unsafe int Pipe(int* pipeFds, int flags);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_ReadFromNonblocking", SetLastError = true)]
    static extern unsafe int ReadFromNonblocking(IntPtr fd, byte* buffer, int bufferSize);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_Write", SetLastError = true)]
    static extern unsafe int Write(IntPtr fd, byte* buffer, int bufferSize);

    const int SIGTERM = 15;

    // The same number on Linux and macOS.
    const int EINTR = 4;

    // Interop.Sys.PipeFlags.
    const int PalNonBlockRead = 0x0400;

    static IntPtr WriteEnd;
    static int Handled;

    // Run by the runtime's signal-handling thread, for each SIGTERM.
    static unsafe void OnSigTerm(PosixSignalContext context)
    {
        context.Cancel = true;
        if (Interlocked.Increment(ref Handled) == 3)
        {
            byte x = (byte)'x';
            Write(WriteEnd, &x, 1);
        }
    }

    static void SendUntilHandled()
    {
        int pid = Environment.ProcessId;
        for (int i = 0; i < 50 && Volatile.Read(ref Handled) < 3; i++)
        {
            Thread.Sleep(100);
            if (Volatile.Read(ref Handled) >= 3) break;
            Kill(pid, SIGTERM);
        }
    }

    static unsafe int Main()
    {
        int* fds = stackalloc int[2];
        if (Pipe(fds, PalNonBlockRead) != 0) return 1;
        IntPtr readEnd = (IntPtr)fds[0];
        WriteEnd = (IntPtr)fds[1];

        // Kept for the life of the process, so that a signal the sender sends
        // after the read has ended is handled too, rather than taking SIGTERM's
        // default.
        var registration = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSigTerm);

        Thread sender = new Thread(SendUntilHandled);
        sender.Start();

        byte* buffer = stackalloc byte[8];
        int rv = ReadFromNonblocking(readEnd, buffer, 8);
        int lastError = Marshal.GetLastPInvokeError();

        sender.Join();
        GC.KeepAlive(registration);

        if (rv != 1) return 2;
        if (buffer[0] != (byte)'x') return 3;
        if (lastError != EINTR) return 4;
        return 0;
    }
}
