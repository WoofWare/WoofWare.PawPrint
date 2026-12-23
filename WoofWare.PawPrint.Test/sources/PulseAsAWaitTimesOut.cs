using System.Diagnostics;
using System.Threading;

// Two threads wait on a lock, and a third pulses once as soon as the first one's timeout has expired.
// On .NET 10 the pulse can be lost: it goes to the first thread, whose `Monitor.Wait` has timed out
// and returns `false`, and the second thread waits on. On .NET 11 that `Monitor.Wait` returns `true`
// instead.
//
// Exits with 1 if the pulse is lost, and 0 if either thread learns of it. An exit with 3 says nothing
// about pulses: the machine was too slow to send this one before the second timeout.
class PulseAsAWaitTimesOut
{
    const int FirstTimeoutMs = 60;

    // How long a run lasts if the pulse is lost.
    const int SecondTimeoutMs = 10_000;

    static readonly object Gate = new object();
    static long firstStarted, secondStarted;
    static bool firstWaiting, secondWaiting;
    static bool firstPulsed, secondPulsed;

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
                firstStarted = Stopwatch.GetTimestamp();
                firstPulsed = Monitor.Wait(Gate, FirstTimeoutMs);
            }
        });

        Thread second = new Thread(() =>
        {
            lock (Gate)
            {
                secondWaiting = true;
                secondStarted = Stopwatch.GetTimestamp();
                secondPulsed = Monitor.Wait(Gate, SecondTimeoutMs);
            }
        });

        first.Start();
        AwaitWaiting(ref firstWaiting);
        second.Start();
        AwaitWaiting(ref secondWaiting);

        // Unless the machine is busy, that has taken 40 ms.
        Thread.Sleep(FirstTimeoutMs - 40 - 1);
        while (Stopwatch.GetElapsedTime(firstStarted).TotalMilliseconds < FirstTimeoutMs)
        {
        }

        lock (Gate)
            Monitor.Pulse(Gate);
        bool inTime = Stopwatch.GetElapsedTime(secondStarted).TotalMilliseconds < SecondTimeoutMs;

        first.Join();
        second.Join();

        if (!inTime)
            return 3;
        return firstPulsed || secondPulsed ? 0 : 1;
    }
}
