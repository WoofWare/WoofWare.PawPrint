using System;
using System.Runtime.InteropServices;

// The Brotli decoder's entry points in libSystem.IO.Compression.Native, called directly: what each leaves behind, for
// every way a call can end, and for calls that CoreLib never makes.
public static unsafe class Program
{
    private const string Lib = "libSystem.IO.Compression.Native";

    [DllImport(Lib, EntryPoint = "BrotliDecoderCreateInstance")]
    private static extern IntPtr Create(IntPtr alloc, IntPtr free, IntPtr opaque);

    [DllImport(Lib, EntryPoint = "BrotliDecoderDecompressStream")]
    private static extern int Decompress(IntPtr state, nuint* availableIn, byte** nextIn, nuint* availableOut, byte** nextOut, nuint* totalOut);

    [DllImport(Lib, EntryPoint = "BrotliDecoderDecompress")]
    private static extern int DecompressWhole(nuint size, byte* input, nuint* decodedSize, byte* output);

    [DllImport(Lib, EntryPoint = "BrotliDecoderIsFinished")]
    private static extern int IsFinished(IntPtr state);

    [DllImport(Lib, EntryPoint = "BrotliDecoderDestroyInstance")]
    private static extern void Destroy(IntPtr state);

    // Brotli's own compression of "hello hello hello hello\n".
    private static readonly byte[] Compressed =
        { 0x1b, 0x17, 0x00, 0xf8, 0x8d, 0x94, 0x6e, 0xde, 0x44, 0x55, 0x86, 0xd6, 0x0a, 0x20, 0x6c, 0x6f, 0x4a, 0x11, 0x79, 0xe2, 0x80, 0xae, 0x16 };

    private const string Plain = "hello hello hello hello\n";

    private static bool IsPlain(byte* output, int length)
    {
        for (int i = 0; i < length; i++)
        {
            if (output[i] != Plain[i]) return false;
        }

        return true;
    }

    // Decompresses `Compressed`, with at most `inChunk` bytes of input and `outChunk` of room at each call.
    private static int InChunks(int inChunk, int outChunk)
    {
        IntPtr state = Create(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (state == IntPtr.Zero) return 1;
        if (IsFinished(state) != 0) return 2;

        byte* output = stackalloc byte[Plain.Length + 1];

        fixed (byte* input = Compressed)
        {
            byte* nextIn = input;
            byte* nextOut = output;

            for (int calls = 0; calls < 200; calls++)
            {
                nuint offeredIn = (nuint)Math.Min(inChunk, input + Compressed.Length - nextIn);
                nuint offeredOut = (nuint)Math.Min(outChunk, output + Plain.Length + 1 - nextOut);
                nuint availableIn = offeredIn;
                nuint availableOut = offeredOut;
                nuint total = 12345;
                byte* beforeIn = nextIn;
                byte* beforeOut = nextOut;

                int result = Decompress(state, &availableIn, &nextIn, &availableOut, &nextOut, &total);

                // Both pointers and both sizes moved by as much.
                if ((nuint)(nextIn - beforeIn) != offeredIn - availableIn) return 3;
                if ((nuint)(nextOut - beforeOut) != offeredOut - availableOut) return 4;
                if (total != (nuint)(nextOut - output)) return 5;
                if ((IsFinished(state) != 0) != (result == 1)) return 6;

                if (result == 1)
                {
                    if (nextIn != input + Compressed.Length || nextOut != output + Plain.Length) return 7;
                    if (!IsPlain(output, Plain.Length)) return 8;

                    // Finished, it answers the same again, and does nothing. With no room asked for it needs no
                    // output, nor anywhere to say how much there was.
                    availableIn = 0;
                    availableOut = 0;
                    if (Decompress(state, &availableIn, &nextIn, &availableOut, null, null) != 1) return 9;
                    Destroy(state);
                    return 0;
                }

                if (result == 0) return 10;
                // All the input was consumed if more is needed.
                if (result == 2 && availableIn != 0) return 11;
                if (result == 3 && availableOut != 0) return 12;
            }
        }

        return 13;
    }

    private static int Errors()
    {
        byte* output = stackalloc byte[64];
        byte* corrupt = stackalloc byte[Compressed.Length];
        for (int i = 0; i < Compressed.Length; i++) corrupt[i] = 0xFF;

        IntPtr state = Create(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        nuint availableIn = (nuint)Compressed.Length;
        nuint availableOut = 64;
        nuint total = 12345;
        byte* nextIn = corrupt;
        byte* nextOut = output;
        if (Decompress(state, &availableIn, &nextIn, &availableOut, &nextOut, &total) != 0) return 1;
        if (total != 0 || availableOut != 64 || nextOut != output) return 2;
        if (nextIn == corrupt || (nuint)(nextIn - corrupt) != (nuint)Compressed.Length - availableIn) return 3;

        // An error is final, whatever comes after it.
        fixed (byte* input = Compressed)
        {
            nextIn = input;
            availableIn = (nuint)Compressed.Length;
            if (Decompress(state, &availableIn, &nextIn, &availableOut, &nextOut, &total) != 0) return 4;
            if (nextIn != input || availableIn != (nuint)Compressed.Length) return 5;
            Destroy(state);

            // Room for output, but no output.
            state = Create(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            byte* nowhere = null;
            if (Decompress(state, &availableIn, &nextIn, &availableOut, &nowhere, &total) != 0) return 6;
            if (Decompress(state, &availableIn, &nextIn, &availableOut, &nextOut, &total) != 0) return 7;
            if (nextIn != input || availableIn != (nuint)Compressed.Length || total != 0) return 8;
            Destroy(state);

            state = Create(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (Decompress(state, &availableIn, &nextIn, &availableOut, null, &total) != 0) return 9;

            // Having failed, it looks at nothing but the first size, and says only the total.
            total = 12345;
            if (Decompress(state, &availableIn, null, null, (byte**)1, &total) != 0 || total != 0) return 10;
            Destroy(state);

            // With no room for output, where to put it is not looked at.
            state = Create(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            availableOut = 0;
            if (Decompress(state, &availableIn, &nextIn, &availableOut, (byte**)1, &total) != 3) return 11;
            if (nextIn == input || total != 0) return 12;
            if (Decompress(state, &availableIn, &nextIn, &availableOut, &nextIn, null) != 3) return 13;
            Destroy(state);
        }

        return 0;
    }

    // Room for output, but no output, once a call has decoded all of the stream or all but its last byte, and has output all it
    // can or three bytes. From then on every call is an error, and moves nothing. The decoder has finished if it had read the
    // whole stream, though it may still have had output to give.
    private static int BadArguments(bool isWhole, int room)
    {
        byte* output = stackalloc byte[64];

        fixed (byte* input = Compressed)
        {
            IntPtr state = Create(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            nuint availableIn = (nuint)(Compressed.Length - (isWhole ? 0 : 1));
            nuint availableOut = (nuint)room;
            nuint total = 0;
            byte* nextIn = input;
            byte* nextOut = output;
            int first = Decompress(state, &availableIn, &nextIn, &availableOut, &nextOut, &total);
            if (first != (!isWhole ? 2 : room == 3 ? 3 : 1)) return 1;
            if ((IsFinished(state) != 0) != (first == 1)) return 2;

            nuint before = total;
            if (before != (nuint)(nextOut - output)) return 3;

            byte* nowhere = null;
            availableOut = 5;
            total = 12345;
            if (Decompress(state, &availableIn, &nextIn, &availableOut, &nowhere, &total) != 0) return 4;
            if (availableOut != 5 || total != before) return 5;
            if ((IsFinished(state) != 0) != isWhole) return 6;

            total = 12345;
            byte* sofar = nextOut;
            if (Decompress(state, &availableIn, &nextIn, &availableOut, &nextOut, &total) != 0) return 7;
            if (nextOut != sofar || availableOut != 5 || total != before) return 8;
            if ((IsFinished(state) != 0) != isWhole) return 9;
            Destroy(state);
        }

        return 0;
    }

    private static int Whole()
    {
        byte* output = stackalloc byte[64];

        fixed (byte* input = Compressed)
        {
            nuint size = 64;
            if (DecompressWhole((nuint)Compressed.Length, input, &size, output) != 1) return 1;
            if (size != (nuint)Plain.Length || !IsPlain(output, Plain.Length)) return 2;

            size = (nuint)Plain.Length;
            if (DecompressWhole((nuint)Compressed.Length, input, &size, output) != 1) return 3;

            // Too little room, and too little input: an error, though the size says that there was output.
            for (int i = 0; i < 64; i++) output[i] = 0;
            size = 10;
            if (DecompressWhole((nuint)Compressed.Length, input, &size, output) != 0) return 4;
            if (size != 10 || !IsPlain(output, 10) || output[10] != 0) return 5;

            size = 64;
            if (DecompressWhole((nuint)Compressed.Length - 1, input, &size, output) != 0) return 6;
            if (size > (nuint)Plain.Length || !IsPlain(output, (int)size)) return 7;

            size = 64;
            if (DecompressWhole((nuint)Compressed.Length, input, &size, null) != 0 || size != 0) return 8;

            size = 64;
            if (DecompressWhole(0, null, &size, output) != 0 || size != 0) return 9;
        }

        return 0;
    }

    public static int Main(string[] args)
    {
        int[] chunks = { 1, 2, 7, 1000 };

        for (int i = 0; i < chunks.Length; i++)
        {
            for (int j = 0; j < chunks.Length; j++)
            {
                int result = InChunks(chunks[i], chunks[j]);
                if (result != 0) return result + 20 * i;
            }
        }

        int errors = Errors();
        if (errors != 0) return 100 + errors;

        for (int i = 0; i < 4; i++)
        {
            int bad = BadArguments(i % 2 == 0, i < 2 ? 3 : 64);
            if (bad != 0) return 150 + 10 * i + bad;
        }

        int whole = Whole();
        if (whole != 0) return 120 + whole;

        // An allocator without a way to free, or the reverse.
        if (Create((IntPtr)1, IntPtr.Zero, IntPtr.Zero) != IntPtr.Zero) return 140;
        if (Create(IntPtr.Zero, (IntPtr)1, IntPtr.Zero) != IntPtr.Zero) return 141;
        Destroy(IntPtr.Zero);
        return 0;
    }
}
