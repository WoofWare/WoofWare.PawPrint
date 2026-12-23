using System.Threading;

namespace HelloWorldApp
{
    class Program
    {
        static object locker = new object();

        static int Main(string[] args)
        {
            // Monitor.Wait(obj, int) with a non-zero finite timeout against
            // an unpulsed lock must return false after the timeout elapses
            // (rather than parking forever or returning true). The caller
            // holds the lock; nobody else ever calls Pulse, so the only way
            // the guest can observe `false` is if the wait's own deadline
            // woke it.
            //
            // PawPrint's driver jumps its virtual clock to the next
            // outstanding deadline when no thread is Runnable, so the
            // 50 ms timeout resolves deterministically.
            lock (locker)
            {
                if (Monitor.Wait(locker, 50))
                {
                    // Nobody pulsed; if Wait returned true, the timeout was
                    // not honoured.
                    return 1;
                }
                return 0;
            }
        }
    }
}
