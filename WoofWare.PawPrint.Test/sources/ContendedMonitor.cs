using System.Collections.Generic;
using System.Threading;

// A correct bounded buffer: every schedule hands each item to exactly one consumer, so the exit
// code is 0 whichever thread wins the lock. Four threads spend the run contending for it.
class ContendedMonitor
{
    const int ItemsEach = 5;
    const int Capacity = 2;

    static readonly object Gate = new object();
    static readonly Queue<int> Items = new Queue<int>();
    static int sum;

    static void Produce()
    {
        for (int i = 1; i <= ItemsEach; i++)
        {
            lock (Gate)
            {
                while (Items.Count >= Capacity)
                    Monitor.Wait(Gate);

                Items.Enqueue(i);
                Monitor.PulseAll(Gate);
            }
        }
    }

    static void Consume()
    {
        for (int i = 1; i <= ItemsEach; i++)
        {
            lock (Gate)
            {
                while (Items.Count == 0)
                    Monitor.Wait(Gate);

                sum += Items.Dequeue();
                Monitor.PulseAll(Gate);
            }
        }
    }

    static int Main()
    {
        Thread[] threads =
        {
            new Thread(Produce), new Thread(Produce), new Thread(Consume), new Thread(Consume),
        };

        foreach (Thread thread in threads)
            thread.Start();
        foreach (Thread thread in threads)
            thread.Join();

        // Each producer adds 1 + 2 + 3 + 4 + 5.
        return sum == 30 ? 0 : 1;
    }
}
