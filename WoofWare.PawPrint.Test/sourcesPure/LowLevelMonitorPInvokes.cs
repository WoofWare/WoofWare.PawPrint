using System;
using System.Runtime.InteropServices;
using System.Threading;

// Every `SystemNative_LowLevelMonitor_*` entry point, called through the guest's
// own P/Invokes rather than CoreLib's, on one monitor:
//
//   * `TimedWait` with a zero timeout, the monitor held, times out: it answers 0
//     and returns holding the monitor again;
//   * `TimedWait` with a long timeout is woken by a thread that acquires the
//     monitor and calls `Signal_Release`: it answers non-zero;
//   * `Wait` is woken the same way;
//   * `Release` then `Destroy` free the monitor.
//
// Each signalling thread can acquire the monitor only once the waiter has
// released it by waiting, and each wait is in a loop on a flag the signaller
// sets, so a spurious wakeup cannot change the outcome. The real runtime is the
// oracle.
//
// The exit code names the first check that failed; 0 means all passed.
class Program
{
    [DllImport("libSystem.Native", EntryPoint = "SystemNative_LowLevelMonitor_Create")]
    static extern IntPtr Create();

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_LowLevelMonitor_Destroy")]
    static extern void Destroy(IntPtr monitor);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_LowLevelMonitor_Acquire")]
    static extern void Acquire(IntPtr monitor);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_LowLevelMonitor_Release")]
    static extern void Release(IntPtr monitor);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_LowLevelMonitor_Wait")]
    static extern void Wait(IntPtr monitor);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_LowLevelMonitor_TimedWait")]
    static extern int TimedWait(IntPtr monitor, int timeoutMilliseconds);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_LowLevelMonitor_Signal_Release")]
    static extern void SignalRelease(IntPtr monitor);

    static int Main()
    {
        IntPtr monitor = Create();
        if (monitor == IntPtr.Zero) return 1;

        Acquire(monitor);

        if (TimedWait(monitor, 0) != 0) return 2;

        bool timedSignalled = false;
        Thread timedSignaller = new Thread(() =>
        {
            Acquire(monitor);
            timedSignalled = true;
            SignalRelease(monitor);
        });
        timedSignaller.Start();

        while (!timedSignalled)
        {
            if (TimedWait(monitor, 60000) == 0) return 3;
        }

        bool signalled = false;
        Thread signaller = new Thread(() =>
        {
            Acquire(monitor);
            signalled = true;
            SignalRelease(monitor);
        });
        signaller.Start();

        while (!signalled)
        {
            Wait(monitor);
        }

        Release(monitor);
        timedSignaller.Join();
        signaller.Join();
        Destroy(monitor);
        return 0;
    }
}
