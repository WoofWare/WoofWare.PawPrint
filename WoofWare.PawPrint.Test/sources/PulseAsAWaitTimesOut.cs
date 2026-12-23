using System.Diagnostics;
using System.Threading;

// Two threads wait on a lock, the first of them with a timeout, and a third pulses once as soon as
// the timeout has expired. On .NET 10 the pulse can be lost: it goes to the first thread, whose
// `Monitor.Wait` has timed out and returns `false`, and the second thread waits on. On .NET 11 that
// `Monitor.Wait` returns `true` instead.
//
// Exits with 1 if the pulse is lost, and 0 if either thread learns of it.
class PulseAsAWaitTimesOut
{
    const int TimeoutMs = 60;

    static readonly object Gate = new object();
    static long started;
    static bool firstPulsed;

    static int Main()
    {
        Thread first = new Thread(() =>
        {
            lock (Gate)
            {
                started = Stopwatch.GetTimestamp();
                firstPulsed = Monitor.Wait(Gate, TimeoutMs);
            }
        });

        Thread second = new Thread(() =>
        {
            lock (Gate)
                Monitor.Wait(Gate);
        });

        // The sleeps are long enough for each thread to be waiting before the next thing happens,
        // unless the machine is busy, and end just short of the timeout.
        first.Start();
        Thread.Sleep(20);
        second.Start();
        Thread.Sleep(TimeoutMs - 20 - 1);
        while ((second.ThreadState & System.Threading.ThreadState.WaitSleepJoin) == 0)
            Thread.Sleep(1);
        while (Stopwatch.GetElapsedTime(started).TotalMilliseconds < TimeoutMs)
        {
        }

        lock (Gate)
            Monitor.Pulse(Gate);

        first.Join();
        bool lost = !firstPulsed && !second.Join(1000);

        lock (Gate)
            Monitor.PulseAll(Gate);
        second.Join();
        return lost ? 1 : 0;
    }
}
