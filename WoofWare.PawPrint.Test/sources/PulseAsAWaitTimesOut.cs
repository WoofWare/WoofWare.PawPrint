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
    static bool firstWaiting, secondWaiting, firstPulsed;

    // Waits for a thread to have set `waiting`, which it does under the lock that its `Monitor.Wait`
    // then releases.
    static void AwaitWaiting(ref bool waiting)
    {
        while (true)
        {
            Thread.Sleep(20);
            lock (Gate)
            {
                if (waiting)
                    return;
            }
        }
    }

    static int Main()
    {
        Thread first = new Thread(() =>
        {
            lock (Gate)
            {
                firstWaiting = true;
                started = Stopwatch.GetTimestamp();
                firstPulsed = Monitor.Wait(Gate, TimeoutMs);
            }
        });

        Thread second = new Thread(() =>
        {
            lock (Gate)
            {
                secondWaiting = true;
                Monitor.Wait(Gate);
            }
        });

        first.Start();
        AwaitWaiting(ref firstWaiting);
        second.Start();
        AwaitWaiting(ref secondWaiting);

        // Unless the machine is busy, that has taken 40 ms.
        Thread.Sleep(TimeoutMs - 40 - 1);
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
