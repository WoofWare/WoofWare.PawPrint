// `Monitor.Wait`, `Pulse` and `PulseAll` by a thread that does not own the monitor raise
// `SynchronizationLockException`, whether the monitor is free or held by another thread, and leave the
// monitor, and the queue of threads waiting on it, as they were.
//
// Nothing here depends on scheduling order: the worker runs entirely between the main thread's Start
// and Join, and the waiter is known to be waiting before the main thread goes on.
using System.Threading;

public static class MonitorWaitPulseNotOwned
{
    // COR_E_SYNCHRONIZATIONLOCK
    const int ExpectedHResult = unchecked((int)0x80131518);

    static readonly object held = new object ();
    static readonly object waitedOn = new object ();

    static int workerResult = -1;
    static bool pulsed;
    static bool wokeToThePulse;

    // 0 if every call raises the right exception on `o`, which the calling thread does not own.
    static int CallWithoutOwning (object o)
    {
        for (int call = 1; call <= 4; call++)
        {
            try
            {
                switch (call)
                {
                    case 1:
                        Monitor.Wait (o);
                        break;
                    case 2:
                        Monitor.Wait (o, 0);
                        break;
                    case 3:
                        Monitor.Pulse (o);
                        break;
                    case 4:
                        Monitor.PulseAll (o);
                        break;
                }

                return call;
            }
            catch (SynchronizationLockException e)
            {
                if (e.HResult != ExpectedHResult)
                {
                    return 4 + call;
                }
            }
        }

        return 0;
    }

    static void Worker ()
    {
        workerResult = CallWithoutOwning (held);
    }

    static void Waiter ()
    {
        lock (waitedOn)
        {
            lock (held)
            {
                Monitor.Pulse (held);
            }

            Monitor.Wait (waitedOn);
            wokeToThePulse = pulsed;
        }
    }

    public static int Main (string[] args)
    {
        lock (held)
        {
            lock (held)
            {
                Thread worker = new Thread (Worker);
                worker.Start ();
                worker.Join ();

                if (workerResult != 0)
                {
                    return 10 + workerResult;
                }
            }

            // The worker's failed calls released neither of the main thread's two holds.
            if (!Monitor.IsEntered (held))
            {
                return 1;
            }
        }

        if (Monitor.IsEntered (held))
        {
            return 2;
        }

        int failed = CallWithoutOwning (waitedOn);

        if (failed != 0)
        {
            return 20 + failed;
        }

        Thread waiter = new Thread (Waiter);

        // Had the worker's failed waits left it in the queue, the waiter's pulse would go to it, and this
        // wait would never end.
        lock (held)
        {
            waiter.Start ();
            Monitor.Wait (held);
        }

        // The waiter keeps this monitor until it waits.
        lock (waitedOn)
        {
        }

        failed = CallWithoutOwning (waitedOn);

        if (failed != 0)
        {
            return 30 + failed;
        }

        // The failed pulses did not wake the waiter.
        if (waiter.Join (20))
        {
            return 3;
        }

        // Had the main thread's own failed waits left it in the queue, this pulse would go to it, and the
        // waiter would never end.
        lock (waitedOn)
        {
            pulsed = true;
            Monitor.Pulse (waitedOn);
        }

        waiter.Join ();

        return wokeToThePulse ? 0 : 4;
    }
}
