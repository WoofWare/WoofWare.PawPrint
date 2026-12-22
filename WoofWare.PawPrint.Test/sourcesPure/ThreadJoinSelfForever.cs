using System;
using System.Threading;

// A thread that joins itself with no timeout waits for its own end, so the join never returns.
// Only that thread hangs. The worker runs on, past the two things that bring a thread back from
// other joins (a thread ending, and time passing), and then ends the process.
class ThreadJoinSelfForever
{
    static volatile bool joinReturned;

    static int Main()
    {
        Thread main = Thread.CurrentThread;

        Thread worker = new Thread(() =>
        {
            // `Main` waits for nothing before its join, so once it is waiting it is in the join.
            while ((main.ThreadState & ThreadState.WaitSleepJoin) == 0)
            {
                Thread.Yield();
            }

            Thread other = new Thread(() => { });
            other.Start();
            other.Join();

            // Twice, so that a join which the first brought back has time to say so.
            Thread.Sleep(20);
            Thread.Sleep(20);

            Environment.Exit(joinReturned ? 2 : 0);
        });

        // Background, so that the process would end with `Main`'s 1 if the join did return.
        worker.IsBackground = true;
        worker.Start();

        main.Join();
        joinReturned = true;
        return 1;
    }
}
