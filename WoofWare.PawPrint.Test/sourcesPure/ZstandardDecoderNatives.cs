using System;
using System.Runtime.InteropServices;
using System.Text;

// The Zstandard decoder's entry points in .NET 11's libSystem.IO.Compression.Native, called directly: what each leaves
// behind, for every way a call can end, and for calls that CoreLib never makes. .NET 10's library has none of them.
public static unsafe class Program
{
    private const string Lib = "libSystem.IO.Compression.Native";

    [StructLayout(LayoutKind.Sequential)]
    private struct Buffer
    {
        public byte* Start;
        public nuint Size;
        public nuint Position;
    }

    [DllImport(Lib, EntryPoint = "ZSTD_createDCtx")]
    private static extern IntPtr Create();

    [DllImport(Lib, EntryPoint = "ZSTD_freeDCtx")]
    private static extern nuint Free(IntPtr dctx);

    [DllImport(Lib, EntryPoint = "ZSTD_DCtx_reset")]
    private static extern nuint Reset(IntPtr dctx, int directive);

    [DllImport(Lib, EntryPoint = "ZSTD_DCtx_setParameter")]
    private static extern nuint SetParameter(IntPtr dctx, int parameter, int value);

    [DllImport(Lib, EntryPoint = "ZSTD_DCtx_refPrefix")]
    private static extern nuint RefPrefix(IntPtr dctx, byte* prefix, nuint size);

    [DllImport(Lib, EntryPoint = "ZSTD_decompressStream")]
    private static extern nuint DecompressStream(IntPtr dctx, Buffer* output, Buffer* input);

    [DllImport(Lib, EntryPoint = "ZSTD_decompress")]
    private static extern nuint Decompress(byte* output, nuint room, byte* input, nuint size);

    [DllImport(Lib, EntryPoint = "ZSTD_decompressBound")]
    private static extern ulong Bound(byte* input, nuint size);

    [DllImport(Lib, EntryPoint = "ZSTD_isError")]
    private static extern uint IsError(nuint result);

    [DllImport(Lib, EntryPoint = "ZSTD_getErrorName")]
    private static extern IntPtr GetErrorName(nuint result);

    [DllImport(Lib, EntryPoint = "ZSTD_minCLevel")]
    private static extern int MinLevel();

    [DllImport(Lib, EntryPoint = "ZSTD_maxCLevel")]
    private static extern int MaxLevel();

    [DllImport(Lib, EntryPoint = "ZSTD_defaultCLevel")]
    private static extern int DefaultLevel();

    private const int WindowLogMax = 100;

    // Level 19, with the size of the content and a checksum.
    private static readonly byte[] Small = Convert.FromBase64String(
        "KLUv/WS6EU0TAAbwXhmQKRkOALb9+qLAH56Z71ZKmWSSaSjftQIXYwBTAFQAbJRncKvFgqZqmahUnel83ksvlY/rqkTD1JZmuXld"
        + "+WK5QaSi4VzOSyuUl+l6MOyyLMltJKnKJyrPPH6pyGlXhFuSBhsQDgYBhQQBFCBAGDYASFhQSBgKBBKGAQeGDQUDBwUCYVNfdnhu"
        + "33eSS8oPEip3ZB68XLoQkbMsrlFIeFMpdwo3mUw4l8sLMtU6npP3patYHmW7TOHwpy7pNLfPMysVZZuC6jExrz4uLSUkhHQ4aIyI"
        + "6ALkcvlR4bsllcWNtFqxVVT2EFFdZl7xSyty2dhFFBTulMoLiZtHI7o1ZdppqFoz85nPpZeRjz2uRkyY2Ck94XCrzYafermnU5Hn"
        + "c4n/0srlNfuuVzwGPF0suhVEYtFjOLw4zlPaEApfVdOsT4NBW1qWbJQkN3YcScRazT9ptLI5mz3K75OOMtlJ87zaF4t5XtdxHcdt"
        + "40aOqrxTUc1Tc/Z16UpKHgGBZagRQHHN/d/RNwqtAREkEJMIGqgP+tvWCVXY2rZOqMJW23VCFbba1gmrsNW2TqiSrbZ1QhX2/jpK"
        + "+G/VLD/2VVKcwkCrBBIgQ9oV2mp0BTFKk0tsxW8Xt0rCIEZxXr9EauiDDpRDH3SgLkoBFK4oTsEgRnGyZQEbUIAMLHlTGMQoTmpZ"
        + "YAMKEAMbULqCGIpTGGiVgAJkYAMKoHBFcQoDsYKutmD5MOP2jvEoUGZBDOJotwKNWBCDWIFGLIhBD+K4hKYBILCQG3nII48cryh0"
        + "/xCtLhLujHujnXFfITo74xXxFfGKKLpmAKoKas+8Uw==");

    // Level 1, and a window of 1 KiB, so that Zstandard goes round its buffer. It does not say how large the content is.
    private static readonly byte[] Large = Convert.FromBase64String(
        "KLUv/QAA1AUAIskZGKAnbQBsNxNbzHffqWrIy6UtaTMHf7A+AmSOYxRZ0k67oG209fZvv1y2vN37VFdLQZsZMfffvPttl5mZ7j5V"
        + "96XkZaIR0/69u21mZI5jFEXIIYE5BBAGhIoAScIkZAgJDQpUZI5jBE2oMbR8/T8DsDNSHBAshUIz8y+ZWOKpKtuMVGJMUbYkxki2"
        + "aFHxF/RL+4C73CKuGtyo4rb8xZa8FkwLoLV2NMm7zQimrI7vMOnS0TExw1YBDAQA80cPiJVGxMJCq+++TnXLpZg5E11GzNt/r3fP"
        + "Ymvan/W6GXf/q25eKbmZaCMmmv1+WnZ357K73Lu9u9pabBcXB02oEKB3A9Ab6RAUaMJR9HKP8+SuemSWs6xILqKAz172LT39JknO"
        + "rWH2uctMlYEq1tWF/y71IEAPPwWpLEEaqgFYhAMAw8cPxYullIKlJJZSjqX4sBQ1LOWFpexLyfJM5zP1z8R7pp+59czcy7xepstl"
        + "5mXqDzHvEO9DPDvEQ7Q1YqkRq5gCTZgQsOMDABAmjUSywgMB82IA2nTfNDreP04Y+6TvHyeMfdL3jxPGPkHm+sEhBVwEAKMIEgJz"
        + "CCAMCF1Z2W2XlZVVWVlZ6e5W7m59d827W7t7qrtP3c3rrlp3TXe9RfWlqCYW1b2i6qKKVVRVU9UlVRNT9al6ZylaWQiQBEuoEKjk"
        + "A9A7ORAGUSDRkg+diazPYFIZAWaql6lbZlZmpNRTbdCTvlUbYicd7dvoUT/LID/KR/XRJvtXPqrJOiklBAAjBgyFpX33XtXVLAV/"
        + "mWgfYu7+m+XuR9tnM7Mqc1mZqe4+U3X/Us5mZWWGWKZ/WZYRcigwILAzkg6HoEsM+RAjXFnQLcZxiBF5MEgQI1/ECCcLdImRDzGF"
        + "O1pvs3zgjmUjH2KEIwu6xJRPIJa1yKd7YNN0LF2wcQhnaKSImzJzFrk/QbY=");

    private static byte[] Plain()
    {
        var text = new StringBuilder();
        for (int i = 0; i < 120; i++)
        {
            text.Append("line ").Append(i).Append(" of the text: ").Append(i).Append(" squared is ").Append(i * i).Append('\n');
        }

        return Encoding.UTF8.GetBytes(text.ToString());
    }

    private static nuint Error(int code) => (nuint)(nint)(-code);

    private static bool Matches(byte* output, byte[] expected, int length)
    {
        for (int i = 0; i < length; i++)
        {
            if (output[i] != expected[i]) return false;
        }

        return true;
    }

    private static int Results()
    {
        if (MinLevel() != -131072 || MaxLevel() != 22 || DefaultLevel() != 3) return 1;
        if (IsError(0) != 0 || IsError(Error(119)) != 1 || IsError(Error(120)) != 0 || IsError(Error(1)) != 1) return 2;
        if (Marshal.PtrToStringUTF8(GetErrorName(0)) != "No error detected") return 3;
        if (Marshal.PtrToStringUTF8(GetErrorName(Error(20))) != "Data corruption detected") return 4;
        if (Marshal.PtrToStringUTF8(GetErrorName(Error(119))) != "Unspecified error code") return 5;
        if (GetErrorName(Error(20)) != GetErrorName(Error(20))) return 6;
        return 0;
    }

    private static int Whole(byte[] plain)
    {
        byte* output = (byte*)NativeMemory.Alloc((nuint)plain.Length * 2);

        fixed (byte* small = Small)
        fixed (byte* large = Large)
        {
            if (Bound(small, (nuint)Small.Length) != (ulong)plain.Length) return 1;
            if (Bound(large, (nuint)Large.Length) < (ulong)plain.Length) return 2;
            if (Bound(small, 40) != ulong.MaxValue - 1 || Bound(null, 0) != 0) return 3;

            if (Decompress(output, (nuint)plain.Length, small, (nuint)Small.Length) != (nuint)plain.Length) return 4;
            if (!Matches(output, plain, plain.Length)) return 5;
            NativeMemory.Clear(output, (nuint)plain.Length * 2);
            if (Decompress(output, (nuint)plain.Length * 2, large, (nuint)Large.Length) != (nuint)plain.Length) return 6;
            if (!Matches(output, plain, plain.Length)) return 7;

            if (Decompress(output, (nuint)plain.Length - 1, small, (nuint)Small.Length) != Error(70)) return 8;
            if (Decompress(null, 0, small, (nuint)Small.Length) != Error(70)) return 9;
            if (Decompress(output, (nuint)plain.Length, small, (nuint)Small.Length - 1) != Error(22)) return 10;
            if (Decompress(output, (nuint)plain.Length, small, 3) != Error(72)) return 11;
            if (Decompress(output, (nuint)plain.Length, output, 0) != 0) return 12;
        }

        NativeMemory.Free(output);
        return 0;
    }

    // Decompresses `data`, with at most `inChunk` bytes of input and `outChunk` of room at each call.
    private static int InChunks(byte[] data, byte[] plain, int inChunk, int outChunk)
    {
        IntPtr dctx = Create();
        if (dctx == IntPtr.Zero) return 1;
        byte* output = (byte*)NativeMemory.Alloc((nuint)plain.Length + 1);

        fixed (byte* input = data)
        {
            // Each call goes on from the positions that the last one left.
            Buffer source = new Buffer { Start = input };
            Buffer target = new Buffer { Start = output };

            for (int calls = 0; calls < 20000; calls++)
            {
                source.Size = Math.Min(source.Position + (nuint)inChunk, (nuint)data.Length);
                target.Size = Math.Min(target.Position + (nuint)outChunk, (nuint)plain.Length + 1);
                nuint offeredIn = source.Size;
                nuint offeredOut = target.Size;

                nuint result = DecompressStream(dctx, &target, &source);

                if (IsError(result) != 0) return 2;
                if (source.Start != input || target.Start != output) return 3;
                if (source.Size != offeredIn || target.Size != offeredOut) return 4;
                if (source.Position > source.Size || target.Position > target.Size) return 5;

                if (result == 0)
                {
                    if (source.Position != (nuint)data.Length || target.Position != (nuint)plain.Length) return 6;
                    if (!Matches(output, plain, plain.Length)) return 7;
                    NativeMemory.Free(output);
                    return Free(dctx) == 0 ? 0 : 8;
                }
            }
        }

        return 9;
    }

    private static int Settings()
    {
        IntPtr dctx = Create();
        byte* output = stackalloc byte[2000];

        if (SetParameter(dctx, WindowLogMax, 9) != Error(42) || SetParameter(dctx, WindowLogMax, 32) != Error(42)) return 1;
        if (SetParameter(dctx, 7, 1) != Error(40)) return 2;
        if (SetParameter(dctx, WindowLogMax, 0) != 0 || SetParameter(dctx, WindowLogMax, 10) != 0) return 3;
        if (RefPrefix(dctx, null, 0) != 0 || RefPrefix(dctx, output, 0) != 0) return 4;

        // The magic number, and then a window of 2 KiB.
        byte* wide = stackalloc byte[6] { 0x28, 0xB5, 0x2F, 0xFD, 0, 0x08 };
        Buffer source = new Buffer { Start = wide, Size = 6 };
        Buffer target = new Buffer { Start = output, Size = 2000 };
        if (DecompressStream(dctx, &target, &source) != Error(16) || source.Position != 0) return 5;

        // The decoder is now within a frame, until it is told that it is not.
        if (SetParameter(dctx, WindowLogMax, 11) != Error(60) || RefPrefix(dctx, null, 0) != Error(60)) return 6;
        if (Reset(dctx, 2) != Error(60) || Reset(dctx, 4) != 0 || Reset(dctx, 1) != 0) return 7;
        if (SetParameter(dctx, WindowLogMax, 11) != 0) return 8;
        if (DecompressStream(dctx, &target, &source) != 3 || source.Position != 6) return 9;
        if (Reset(dctx, 3) != 0 || Reset(dctx, 2) != 0) return 10;

        return Free(dctx) == 0 && Free(IntPtr.Zero) == 0 ? 0 : 11;
    }

    private static int Errors(byte[] plain)
    {
        IntPtr dctx = Create();
        byte* output = stackalloc byte[plain.Length];

        fixed (byte* small = Small)
        {
            Buffer source = new Buffer { Start = small, Size = 10, Position = 11 };
            Buffer target = new Buffer { Start = output, Size = 10, Position = 11 };
            if (DecompressStream(dctx, &target, &source) != Error(72)) return 1;
            source.Position = 0;
            if (DecompressStream(dctx, &target, &source) != Error(70)) return 2;
            if (source.Position != 0 || target.Position != 11) return 3;

            // Without room it says how much input it would like, until it has been asked too often.
            target = new Buffer { Start = output };
            source = new Buffer { Start = small, Size = 1 };
            if (DecompressStream(dctx, &target, &source) != 8 || source.Position != 1) return 4;
            source.Size = 9;
            nuint result = DecompressStream(dctx, &target, &source);
            if (IsError(result) != 0 || source.Position != 9) return 5;

            for (int i = 0; i < 15; i++)
            {
                if (DecompressStream(dctx, &target, &source) != result) return 6;
            }

            if (DecompressStream(dctx, &target, &source) != Error(80)) return 7;
            Reset(dctx, 1);
        }

        // A block of 2 bytes in a frame that says 3. Called again after that, it takes one byte more than there should be, and
        // after that as many as it is offered, though it looks at none of them if there is no room.
        byte* tooFew = stackalloc byte[12] { 0x28, 0xB5, 0x2F, 0xFD, 0x20, 3, 0x11, 0, 0, 1, 2, 3 };
        Buffer few = new Buffer { Start = tooFew, Size = 11 };
        Buffer little = new Buffer { Start = output, Size = 2 };
        if (DecompressStream(dctx, &little, &few) != Error(20) || few.Position != 0) return 14;
        few = new Buffer { Start = tooFew + 11, Size = nuint.MaxValue / 4 };
        if (DecompressStream(dctx, &little, &few) != Error(70) || few.Position != 0) return 15;
        Reset(dctx, 1);

        // What is not a frame is consumed only if it is too short to be one.
        byte* text = stackalloc byte[8] { 1, 2, 3, 4, 5, 6, 7, 8 };
        Buffer other = new Buffer { Start = text, Size = 3 };
        Buffer room = new Buffer { Start = output, Size = 10 };
        if (DecompressStream(dctx, &room, &other) != Error(10) || other.Position != 3) return 8;
        Reset(dctx, 1);
        other = new Buffer { Start = text, Size = 8 };
        if (DecompressStream(dctx, &room, &other) != Error(10) || other.Position != 0) return 9;
        Reset(dctx, 1);

        // A frame to skip, and one with a wrong checksum after it, of which all the content is output.
        byte[] corrupt = new byte[11 + Small.Length];
        new byte[] { 0x5A, 0x2A, 0x4D, 0x18, 3, 0, 0, 0, 1, 2, 3 }.CopyTo(corrupt, 0);
        Small.CopyTo(corrupt, 11);
        corrupt[corrupt.Length - 1] ^= 1;

        fixed (byte* input = corrupt)
        {
            Buffer source = new Buffer { Start = input, Size = (nuint)corrupt.Length };
            Buffer target = new Buffer { Start = output, Size = (nuint)plain.Length };
            if (DecompressStream(dctx, &target, &source) != 0 || source.Position != 11) return 10;
            if (DecompressStream(dctx, &target, &source) != Error(22)) return 11;
            if (source.Position != 11 || target.Position != 0 || !Matches(output, plain, plain.Length)) return 12;
        }

        return Free(dctx) == 0 ? 0 : 13;
    }

    public static int Main(string[] args)
    {
        byte[] plain = Plain();

        try
        {
            int results = Results();
            if (results != 0) return results;
        }
        catch (EntryPointNotFoundException)
        {
            return 100;
        }

        int whole = Whole(plain);
        if (whole != 0) return 10 + whole;

        int[] inChunks = { 1, 100, 10000 };
        int[] outChunks = { 100, 10000, 7 };
        for (int i = 0; i < inChunks.Length; i++)
        {
            int small = InChunks(Small, plain, inChunks[i], outChunks[i]);
            if (small != 0) return 30 + 10 * i + small;
            int large = InChunks(Large, plain, inChunks[i], outChunks[i]);
            if (large != 0) return 60 + 10 * i + large;
        }

        int settings = Settings();
        if (settings != 0) return 110 + settings;

        int errors = Errors(plain);
        return errors == 0 ? 0 : 130 + errors;
    }
}
