// Multiplying the low 32 bits of a stack address is how .NET 11's `System.Threading.Backoff`
// gets a number that differs from thread to thread. The address differs from one run to the next,
// so this checks only what holds whatever it is:
//
//   * a slot keeps its address for as long as its method runs;
//   * multiplication distributes over addition, whichever side the address is on;
//   * an `int` or a `long` is at least 4-byte aligned;
//   * two locals, or a local and an argument, have different addresses. An odd multiplier keeps
//     them different, since multiplying by one can be undone in 32-bit arithmetic;
//   * locals in use at the same time do not overlap, whether or not one method holds both.
unsafe class StackAddressMultiplied
{
    const uint GoldenRatio = 2654435769u;

    // Not constants, so that the compiler leaves every multiplication in place.
    static uint one = 1;
    static uint two = 2;
    static uint three = 3;

    static int TestLocal()
    {
        int local = 0;

        if ((uint)&local * GoldenRatio != (uint)&local * GoldenRatio)
            return 1;
        if ((uint)&local * three != (uint)&local * one + (uint)&local * two)
            return 2;
        if (three * (uint)&local != (uint)&local * three)
            return 3;
        if (((uint)&local * one) % 4 != 0)
            return 4;

        // `conv.i4` rather than `conv.u4`: the same 32 bits.
        if ((uint)((int)&local * 3) != (uint)&local * three)
            return 5;

        return local;
    }

    static int TestArgument(long argument)
    {
        if ((uint)&argument * GoldenRatio != (uint)&argument * GoldenRatio)
            return 1;
        if (((uint)&argument * one) % 4 != 0)
            return 2;

        return (int)argument;
    }

    static int TestDistinct(int argument)
    {
        int first = 0;
        long second = 0;

        uint a = (uint)&first * GoldenRatio;
        uint b = (uint)&second * GoldenRatio;
        uint c = (uint)&argument * GoldenRatio;

        if (a == b || a == c || b == c)
            return 1;

        // The product of two addresses, either way round.
        if ((uint)&first * (uint)&second != (uint)&second * (uint)&first)
            return 2;

        return first + (int)second + argument;
    }

    struct Big
    {
        public long A, B, C;
    }

    // How far apart two addresses are, whichever is the higher.
    static uint Distance(uint a, uint b)
    {
        uint up = a - b;
        uint down = b - a;
        return up < down ? up : down;
    }

    static int TestExtents()
    {
        Big first = default;
        Big second = default;

        if (Distance((uint)&first * one, (uint)&second * one) < sizeof(Big))
            return 1;

        return TestCalleeExtent((uint)&first * one, (uint)&second * one) + (int)(first.A + second.A);
    }

    static int TestCalleeExtent(uint callersFirst, uint callersSecond)
    {
        Big mine = default;
        uint address = (uint)&mine * one;

        if (Distance(address, callersFirst) < sizeof(Big) || Distance(address, callersSecond) < sizeof(Big))
            return 2;

        return (int)mine.A;
    }

    // `System.Threading.Backoff.Exponential`: the result has exactly `attempt` bits.
    static uint Spins(uint attempt)
    {
        uint rand = (uint)&attempt * GoldenRatio;
        rand |= 1u << 31;
        return rand >> (byte)(32 - attempt);
    }

    static int TestBackoff()
    {
        for (uint attempt = 1; attempt <= 7; attempt++)
        {
            uint spins = Spins(attempt);

            if (spins < 1u << (int)(attempt - 1) || spins >= 1u << (int)attempt)
                return (int)attempt;
        }

        return 0;
    }

    static int Main()
    {
        int result = TestLocal();
        if (result != 0)
            return 10 + result;

        result = TestArgument(0);
        if (result != 0)
            return 20 + result;

        result = TestDistinct(0);
        if (result != 0)
            return 30 + result;

        result = TestExtents();
        if (result != 0)
            return 40 + result;

        result = TestBackoff();
        if (result != 0)
            return 50 + result;

        return 0;
    }
}
