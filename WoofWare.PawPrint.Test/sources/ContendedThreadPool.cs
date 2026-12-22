using System.Threading;
using System.Threading.Tasks;

// Correct code on the thread pool: each task adds its number once, under a lock, so every schedule
// exits 0. The pool's workers contend for its own queue and semaphore as well as for the lock.
class ContendedThreadPool
{
    static readonly object Gate = new object();
    static int sum;

    static void Add(int amount)
    {
        lock (Gate)
            sum += amount;
    }

    static int Main()
    {
        Task[] tasks = new Task[4];

        for (int i = 0; i < tasks.Length; i++)
        {
            int amount = i + 1;
            tasks[i] = Task.Run(() => Add(amount));
        }

        Task.WaitAll(tasks);
        return sum == 10 ? 0 : 1;
    }
}
