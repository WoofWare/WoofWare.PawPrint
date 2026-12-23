using System;
using System.Runtime.InteropServices;

// `SystemNative_GetBootTimeTicks`: when the machine booted, as `DateTime.Ticks` counts it, on
// Linux, and -1 on Darwin.
//
// Exits with 0 if every check passed on Linux, with 100 for Darwin's answer, and otherwise with
// the index of the first check that failed.
class Program
{
    [DllImport("libSystem.Native")]
    static extern long SystemNative_GetBootTimeTicks();

    static int Main(string[] args)
    {
        long ticks = SystemNative_GetBootTimeTicks();
        if (ticks == -1) return SystemNative_GetBootTimeTicks() == -1 ? 100 : 1;
        if (ticks < DateTime.UnixEpoch.Ticks) return 2;

        // A machine has been up for at least as long as its monotonic clock, which stops while it
        // sleeps. The allowance is for the coarse clock, which trails the one `UtcNow` reads.
        TimeSpan awake = TimeSpan.FromMilliseconds(Environment.TickCount64);
        TimeSpan up = DateTime.UtcNow - new DateTime(ticks, DateTimeKind.Utc);
        if (up < awake - TimeSpan.FromSeconds(1)) return 3;

        // Asked again, the answer is the same but for how finely the two clocks are read.
        TimeSpan moved = new TimeSpan(SystemNative_GetBootTimeTicks() - ticks);
        return moved.Duration() < TimeSpan.FromSeconds(1) ? 0 : 4;
    }
}
