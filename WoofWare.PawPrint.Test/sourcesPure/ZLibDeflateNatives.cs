using System;
using System.Runtime.InteropServices;

// The deflate entry points of libSystem.IO.Compression.Native, called directly: what each leaves in the PAL_ZStream, for
// every way a call can end, and for calls that CoreLib never makes.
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

    [DllImport(Lib, EntryPoint = "CompressionNative_DeflateInit2_")]
    private static extern int Init(Stream* stream, int level, int method, int windowBits, int memLevel, int strategy);

    [DllImport(Lib, EntryPoint = "CompressionNative_Deflate")]
    private static extern int Deflate(Stream* stream, int flush);

    [DllImport(Lib, EntryPoint = "CompressionNative_DeflateEnd")]
    private static extern int End(Stream* stream);

    private const int NoFlush = 0;
    private const int SyncFlush = 2;
    private const int Finish = 4;
    private const int HuffmanOnly = 2;
    private const int RunLength = 3;

    private static readonly byte[] Plain = "aaaaaaaaaaaaaaaaaaaabc"u8.ToArray();

    private static string Message(Stream* stream) =>
        stream->Msg == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(stream->Msg);

    // Compresses `Plain` with the arguments given, with `chunk` bytes of input and of room at each call. The hexadecimal of the
    // result, or what went wrong.
    private static string Compress(int level, int windowBits, int strategy, int chunk)
    {
        Stream stream = default;
        Stream* s = &stream;
        s->Msg = (IntPtr)12345;
        if (Init(s, level, 8, windowBits, 8, strategy) != 0) return "init";
        if (s->InternalState == IntPtr.Zero || s->Msg != IntPtr.Zero) return "after init";

        byte* output = stackalloc byte[100];
        int consumed = 0;
        int produced = 0;

        fixed (byte* input = Plain)
        {
            for (int calls = 0; calls < 200; calls++)
            {
                s->NextIn = input + consumed;
                s->AvailIn = (uint)Math.Min(chunk, Plain.Length - consumed);
                s->NextOut = output + produced;
                s->AvailOut = (uint)Math.Min(chunk, 100 - produced);
                uint offeredIn = s->AvailIn;
                uint offeredOut = s->AvailOut;

                int code = Deflate(s, consumed + offeredIn == Plain.Length ? Finish : NoFlush);
                if (code != 0 && code != 1) return "code " + code;

                // Both pointers and both counts moved by as much.
                consumed += (int)(offeredIn - s->AvailIn);
                produced += (int)(offeredOut - s->AvailOut);
                if (s->NextIn != input + consumed) return "input";
                if (s->NextOut != output + produced) return "output";
                if (Message(s) != null) return "message";

                if (code == 1)
                {
                    if (consumed != Plain.Length) return "early";
                    if (End(s) != 0 || s->InternalState != IntPtr.Zero) return "end";
                    return Convert.ToHexString(new ReadOnlySpan<byte>(output, produced));
                }
            }
        }

        return "never ended";
    }

    public static int Main(string[] args)
    {
        string stored = "011600E9FF" + Convert.ToHexString(Plain);

        foreach (int chunk in new[] { 100, 7, 1 })
        {
            int offset = chunk == 100 ? 0 : chunk == 7 ? 10 : 20;
            if (Compress(0, -15, 0, chunk) != stored) return 1 + offset;

            // The header and the checksum of RFC 1950.
            if (Compress(0, 15, 0, chunk) != "7801" + stored + "5FF7085A") return 2 + offset;

            // The same with runs, and at the best level, which only the header of a gzip stream can tell.
            if (Compress(9, -15, RunLength, chunk) != "4BC402929201") return 3 + offset;

            string gzip = Compress(9, 31, RunLength, chunk);
            byte system = OperatingSystem.IsMacOS() ? (byte)19 : (byte)3;
            if (gzip.Substring(0, 20) != "1F8B08000000000002" + system.ToString("X2")) return 4 + offset;
            if (gzip.Substring(20, 12) != "4BC402929201") return 5 + offset;
            if (gzip.Substring(gzip.Length - 8) != "16000000") return 6 + offset;

            if (Compress(1, 31, HuffmanOnly, chunk).Substring(16, 2) != "04") return 7 + offset;
        }

        Stream stream = default;
        Stream* s = &stream;
        byte* scratch = stackalloc byte[64];

        // Null pointers. The counts and pointers stay as they were, and the message says why.
        if (Init(s, 0, 8, -15, 8, 0) != 0) return 40;
        s->AvailOut = 64;
        if (Deflate(s, NoFlush) != -2 || s->AvailOut != 64 || Message(s) != "stream error") return 41;
        IntPtr message = s->Msg;
        s->NextOut = scratch;
        s->AvailIn = 1;
        if (Deflate(s, NoFlush) != -2 || s->AvailIn != 1 || s->Msg != message) return 42;

        // zlib keeps the message itself, and does not look at the one in the stream.
        s->Msg = IntPtr.Zero;
        if (Deflate(s, 6) != -2 || s->Msg != message) return 66;

        // No room.
        s->AvailIn = 0;
        s->AvailOut = 0;
        if (Deflate(s, NoFlush) != -5 || Message(s) != "buffer error") return 43;

        // A flush that zlib does not know changes nothing, not even the message.
        s->AvailOut = 64;
        if (Deflate(s, 6) != -2 || Deflate(s, -1) != -2 || Message(s) != "buffer error") return 44;

        // An empty block, and then nothing to do. The message stays after a call that succeeds.
        if (Deflate(s, SyncFlush) != 0 || s->AvailOut != 59 || s->NextOut != scratch + 5) return 45;
        if (Message(s) != "buffer error") return 46;
        if (Deflate(s, SyncFlush) != -5 || s->AvailOut != 59) return 47;

        // Freed before it has been finished.
        if (End(s) != -3 || s->InternalState != IntPtr.Zero) return 48;
        if (Message(s) != "buffer error") return 49;

        // Freed before it has been begun.
        if (Init(s, 0, 8, 31, 8, 0) != 0 || s->Msg != IntPtr.Zero || End(s) != 0) return 50;

        // Refused arguments leave a stream that must still be freed.
        if (Init(s, 10, 8, 15, 8, 0) != -2 || s->InternalState == IntPtr.Zero) return 51;
        if (Deflate(s, NoFlush) != -2 || s->Msg != IntPtr.Zero) return 52;
        if (End(s) != -2 || s->InternalState != IntPtr.Zero) return 53;

        // Once finished, a stream takes no more.
        fixed (byte* input = Plain)
        {
            if (Init(s, 0, 8, -15, 8, 0) != 0) return 54;
            s->NextIn = input;
            s->AvailIn = 3;
            s->NextOut = scratch;
            s->AvailOut = 64;
            if (Deflate(s, Finish) != 1 || s->AvailOut != 56) return 55;
            if (Deflate(s, Finish) != 1 || s->AvailOut != 56) return 56;
            if (Deflate(s, SyncFlush) != -2 || Message(s) != "stream error") return 57;
            s->AvailIn = 1;
            if (Deflate(s, Finish) != -5 || s->AvailIn != 1 || Message(s) != "buffer error") return 58;
            if (End(s) != 0) return 59;

            // Two streams at once, one's state apart from the other's.
            Stream other = default;
            if (Init(s, 0, 8, -15, 8, 0) != 0 || Init(&other, 6, 8, -15, 8, HuffmanOnly) != 0) return 60;
            s->NextIn = input;
            s->AvailIn = 2;
            other.NextIn = input + 20;
            other.AvailIn = 2;
            s->AvailOut = other.AvailOut = 30;
            s->NextOut = scratch;
            other.NextOut = scratch + 30;
            if (Deflate(s, NoFlush) != 0 || Deflate(&other, NoFlush) != 0) return 61;
            if (Deflate(&other, Finish) != 1 || Deflate(s, Finish) != 1) return 62;
            if (Convert.ToHexString(new ReadOnlySpan<byte>(scratch, 7)) != "010200FDFF6161") return 63;
            if (Convert.ToHexString(new ReadOnlySpan<byte>(scratch + 30, 4)) != "4B4A0600") return 64;
            if (End(s) != 0 || End(&other) != 0) return 65;
        }

        return 0;
    }
}
