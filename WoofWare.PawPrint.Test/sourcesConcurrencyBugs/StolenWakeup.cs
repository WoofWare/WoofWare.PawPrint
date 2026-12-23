using System.Collections.Generic;
using System.Threading;

// A consumer waits for an item and, once pulsed, takes it for granted that there is one: it has
// `if` where it needs `while`. The producer releases the lock as it pulses, and the woken consumer
// must take the lock again before `Monitor.Wait` returns. Another thread can take it first and
// empty the queue, and here the producer itself does.
//
// Exits with 1 if the consumer woke to an empty queue.
class StolenWakeup
{
    static readonly object Gate = new object();
    static readonly Queue<int> Items = new Queue<int>();
    static bool waiting;
    static int result;

    static void Consume()
    {
        lock (Gate)
        {
            waiting = true;

            if (Items.Count == 0)
                Monitor.Wait(Gate);

            result = Items.Count == 0 ? 1 : 0;
        }
    }

    static int Main()
    {
        Thread consumer = new Thread(Consume);
        consumer.Start();

        while (true)
        {
            lock (Gate)
            {
                if (waiting)
                    break;
            }

            Thread.Yield();
        }

        lock (Gate)
        {
            Items.Enqueue(1);
            Monitor.Pulse(Gate);
        }

        lock (Gate)
        {
            if (Items.Count > 0)
                Items.Dequeue();
        }

        consumer.Join();
        return result;
    }
}
