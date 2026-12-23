using System.Threading;

// Three threads queue for a lock one after another, and nobody else asks for it. They get it in the
// order in which they queued.
//
// Exits with 0 if they do.
class QueueForALock
{
    static readonly object Gate = new object();
    static int order;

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
        Thread[] threads = new Thread[3];

        lock (Gate)
        {
            for (int i = 0; i < threads.Length; i++)
            {
                int number = i + 1;
                threads[i] = new Thread(() =>
                {
                    lock (Gate)
                        order = order * 10 + number;
                });
                StartAndAwaitSleep(threads[i]);
            }
        }

        foreach (Thread thread in threads)
            thread.Join();
        return order == 123 ? 0 : 1;
    }
}
