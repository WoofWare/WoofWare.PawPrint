using System.Threading;

// A thread is pulsed out of `Monitor.Wait` while another is already queued for the lock. Either may
// get the lock first: a pulse wakes its thread there and then, and the woken thread need not join
// the back of the queue if the lock is free by the time it asks.
//
// Exits with 1 if the pulsed thread gets the lock first, and 2 if the queued thread does.
class PulsedThreadAgainstQueuedThread
{
    static readonly object Gate = new object();
    static int first;

    static void Arrive(int who)
    {
        if (first == 0)
            first = who;
    }

    // Starts a thread and waits until it is asleep, which 20 ms is long enough for unless the machine
    // is busy.
    static void StartAndAwaitSleep(Thread thread)
    {
        thread.Start();
        do
        {
            Thread.Sleep(20);
        } while ((thread.ThreadState & ThreadState.WaitSleepJoin) == 0);
    }

    static int Main()
    {
        Thread pulsed = new Thread(() =>
        {
            lock (Gate)
            {
                Monitor.Wait(Gate);
                Arrive(1);
            }
        });

        Thread queued = new Thread(() =>
        {
            lock (Gate)
                Arrive(2);
        });

        StartAndAwaitSleep(pulsed);

        lock (Gate)
        {
            StartAndAwaitSleep(queued);
            Monitor.Pulse(Gate);
        }

        pulsed.Join();
        queued.Join();
        return first;
    }
}
