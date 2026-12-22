using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// The inflate entry points of libSystem.IO.Compression.Native, called directly: what each leaves in the
// PAL_ZStream, for every way a call can end, and for calls that CoreLib never makes.
public static unsafe class Program
{
    private const string Lib = "libSystem.IO.Compression.Native";

    [StructLayout(LayoutKind.Sequential)]
    private struct Stream
    {
        public byte* NextIn;
        public byte* NextOut;
        public IntPtr Msg;
        public IntPtr InternalState;
        public uint AvailIn;
        public uint AvailOut;
    }

    [DllImport(Lib, EntryPoint = "CompressionNative_InflateInit2_")]
    private static extern int Init(Stream* stream, int windowBits);

    [DllImport(Lib, EntryPoint = "CompressionNative_Inflate")]
    private static extern int Inflate(Stream* stream, int flush);

    [DllImport(Lib, EntryPoint = "CompressionNative_InflateReset2_")]
    private static extern int Reset(Stream* stream, int windowBits);

    [DllImport(Lib, EntryPoint = "CompressionNative_InflateEnd")]
    private static extern int End(Stream* stream);

    // zlib's own compression of "hello hello hello hello\n".
    private static readonly byte[] Compressed =
        { 0x78, 0x9c, 0xcb, 0x48, 0xcd, 0xc9, 0xc9, 0x57, 0xc8, 0x40, 0x27, 0xb9, 0x00, 0x70, 0xbe, 0x08, 0xbb };

    private const string Plain = "hello hello hello hello\n";

    private static string Message(Stream* stream) =>
        stream->Msg == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(stream->Msg);

    // Inflates `Compressed`, with `chunk` bytes of input and of room at each call.
    private static int InChunks(Stream* stream, int chunk)
    {
        byte* output = stackalloc byte[Plain.Length + 1];
        int consumed = 0;
        int produced = 0;

        fixed (byte* input = Compressed)
        {
            for (int calls = 0; calls < 200; calls++)
            {
                stream->NextIn = input + consumed;
                stream->AvailIn = (uint)Math.Min(chunk, Compressed.Length - consumed);
                stream->NextOut = output + produced;
                stream->AvailOut = (uint)Math.Min(chunk, Plain.Length + 1 - produced);
                uint offeredIn = stream->AvailIn;
                uint offeredOut = stream->AvailOut;

                int code = Inflate(stream, 0);
                if (code < 0 && code != -5) return 100 - code;

                // Both pointers and both counts moved by as much.
                consumed += (int)(offeredIn - stream->AvailIn);
                produced += (int)(offeredOut - stream->AvailOut);
                if (stream->NextIn != input + consumed) return 1;
                if (stream->NextOut != output + produced) return 2;
                if (Message(stream) != null) return 3;

                if (code == 1)
                {
                    if (consumed != Compressed.Length || produced != Plain.Length) return 4;
                    for (int i = 0; i < Plain.Length; i++)
                    {
                        if (output[i] != Plain[i]) return 5;
                    }

                    return 0;
                }
            }
        }

        return 6;
    }

    public static int Main(string[] args)
    {
        Stream stream = default;
        Stream* s = &stream;

        // `internalState` and `msg` are written whatever they held.
        s->Msg = (IntPtr)12345;
        if (Init(s, 15) != 0) return 10;
        if (s->InternalState == IntPtr.Zero || s->Msg != IntPtr.Zero) return 11;

        foreach (int chunk in new[] { 1000, 7, 1 })
        {
            int result = InChunks(s, chunk);
            if (result != 0) return result + 10 + (chunk == 1 ? 40 : chunk == 7 ? 20 : 0);

            // Ended: another call says so again, and moves nothing.
            byte one = 0;
            s->NextOut = &one;
            s->AvailOut = 1;
            if (Inflate(s, 0) != 1 || s->AvailOut != 1) return 12;

            if (Reset(s, chunk == 1000 ? 47 : 0) != 0) return 13;
        }

        byte* scratch = stackalloc byte[64];

        // Null pointers. The counts and pointers stay as they were.
        s->NextIn = null;
        s->AvailIn = 0;
        s->NextOut = null;
        s->AvailOut = 64;
        if (Inflate(s, 0) != -2 || s->AvailOut != 64) return 80;
        s->NextOut = scratch;
        s->AvailIn = 1;
        if (Inflate(s, 0) != -2 || s->AvailIn != 1) return 81;
        s->AvailIn = 0;
        if (Inflate(s, 0) != -5 || s->NextOut != scratch) return 82;

        // A bad stream says why, at the same address each time, until it is reset.
        IntPtr message = IntPtr.Zero;
        fixed (byte* bad = new byte[] { 1, 2, 3 })
        {
            for (int i = 0; i < 2; i++)
            {
                s->NextIn = bad;
                s->AvailIn = 3;
                if (Inflate(s, 0) != -3 || Message(s) != "incorrect header check") return 83;
                if (s->AvailIn != 1 || s->NextIn != bad + 2) return 84;
                if (i == 1 && s->Msg != message) return 85;
                message = s->Msg;
                if (Inflate(s, 0) != -3 || s->AvailIn != 1) return 86;

                // A refused reset changes nothing.
                if (Reset(s, 7) != -2 || s->Msg != message) return 87;
                if (Inflate(s, 0) != -3) return 88;

                if (Reset(s, 15) != 0 || s->Msg != IntPtr.Zero) return 89;
            }
        }

        // Told to finish, with the output full.
        fixed (byte* input = Compressed)
        {
            s->NextIn = input;
            s->AvailIn = (uint)Compressed.Length;
            s->NextOut = scratch;
            s->AvailOut = 5;
            if (Inflate(s, 4) != -5 || s->AvailOut != 0 || scratch[4] != 'o') return 90;
        }

        if (End(s) != 0 || s->InternalState != IntPtr.Zero) return 91;

        // Refused arguments leave a stream that must still be ended.
        if (Init(s, 100) != -2 || s->InternalState == IntPtr.Zero) return 92;
        if (Inflate(s, 0) != -2 || Reset(s, 15) != -2) return 93;
        if (End(s) != -2 || s->InternalState != IntPtr.Zero) return 94;

        // Two streams at once, one's state apart from the other's.
        Stream other = default;
        if (Init(s, 15) != 0 || Init(&other, 15) != 0) return 95;
        if (s->InternalState == other.InternalState) return 96;
        fixed (byte* input = Compressed)
        {
            s->NextIn = input;
            s->AvailIn = 9;
            s->NextOut = scratch;
            s->AvailOut = 64;
            if (Inflate(s, 0) != 0) return 97;
            if (InChunks(&other, 3) != 0) return 98;
            if (End(&other) != 0) return 99;
            s->AvailIn = (uint)Compressed.Length - 9;
            if (Inflate(s, 2) != 1 || s->AvailOut != 64 - Plain.Length || scratch[Plain.Length - 1] != '\n') return 100;
        }

        if (End(s) != 0) return 101;

        // A stream in memory that nothing has written to.
        Stream* heap = (Stream*)NativeMemory.Alloc((nuint)sizeof(Stream));
        if (Init(heap, 15) != 0) return 102;
        if (InChunks(heap, 4) != 0) return 103;
        if (End(heap) != 0 || heap->InternalState != IntPtr.Zero) return 104;
        NativeMemory.Free(heap);

        // Streams in an array.
        fixed (Stream* streams = new Stream[2])
        {
            for (int i = 0; i < 2; i++)
            {
                if (Init(streams + i, 15) != 0) return 105;
            }

            fixed (byte* input = Compressed)
            {
                for (int i = 0; i < 2; i++)
                {
                    // In two calls, so that the second goes on from where the first left the pointers.
                    streams[i].NextIn = input;
                    streams[i].AvailIn = 9;
                    streams[i].NextOut = scratch;
                    streams[i].AvailOut = 64;
                    scratch[Plain.Length - 1] = 0;
                    if (Inflate(streams + i, 0) != 0 || streams[i].AvailIn != 0) return 106;
                    streams[i].AvailIn = (uint)Compressed.Length - 9;
                    if (Inflate(streams + i, 0) != 1 || streams[i].AvailOut != 64 - Plain.Length) return 107;
                    if (scratch[Plain.Length - 1] != '\n') return 108;
                }
            }

            for (int i = 0; i < 2; i++)
            {
                if (End(streams + i) != 0) return 109;
            }
        }

        return 0;
    }
}
