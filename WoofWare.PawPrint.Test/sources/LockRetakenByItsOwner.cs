using System.Threading;

// A thread that owns a lock, for which another is queued, releases it and asks for it again at once.
// Either thread may get it first.
//
// Exits with 1 if the first owner does, and 2 if the queued thread does.
class LockRetakenByItsOwner
{
    static readonly object Gate = new object();
    static int first;

    static void Arrive(int who)
    {
        lock (Gate)
        {
            if (first == 0)
                first = who;
        }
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
        Thread queued = new Thread(() => Arrive(2));

        lock (Gate)
        {
            StartAndAwaitSleep(queued);
        }

        Arrive(1);
        queued.Join();
        return first;
    }
}
