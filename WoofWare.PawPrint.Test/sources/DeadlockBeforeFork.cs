using System.Threading;

// A guest that wedges while still single-threaded: it never reaches a scheduling choice, so it
// never reaches a fork point either, and `Program.runToFirstFork` must report `NeverForked`, with
// the deadlock, rather than a snapshot.
//
// That answer is seed-independent — no policy had a choice anywhere, so every seed wedges in
// exactly the same place — which is why a sweep can stop after one run.
public class DeadlockBeforeFork
{
    private static int Main(string[] args)
    {
        // No deadline, so the driver's jump-to-deadline fallback has nothing to jump to and no
        // thread ever becomes Runnable again.
        Thread.Sleep(Timeout.Infinite);
        return 0;
    }
}
