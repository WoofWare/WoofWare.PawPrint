using System;
using System.Runtime.InteropServices;
using System.Text;

// The dictionaries and prefixes of Zstandard's decoder in .NET 11's libSystem.IO.Compression.Native, called directly:
// which dictionaries there may be, for how long a decoder refers to one, and that it reads what is there when it needs it.
// .NET 10's library has none of these entry points.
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

    [DllImport(Lib, EntryPoint = "ZSTD_DCtx_refPrefix")]
    private static extern nuint RefPrefix(IntPtr dctx, byte* prefix, nuint size);

    [DllImport(Lib, EntryPoint = "ZSTD_DCtx_refDDict")]
    private static extern nuint RefDictionary(IntPtr dctx, IntPtr ddict);

    [DllImport(Lib, EntryPoint = "ZSTD_createDDict_byReference")]
    private static extern IntPtr CreateDictionary(byte* content, nuint size);

    [DllImport(Lib, EntryPoint = "ZSTD_freeDDict")]
    private static extern nuint FreeDictionary(IntPtr ddict);

    [DllImport(Lib, EntryPoint = "ZSTD_createCDict_byReference")]
    private static extern IntPtr CreateToCompress(byte* content, nuint size, int level);

    [DllImport(Lib, EntryPoint = "ZSTD_freeCDict")]
    private static extern nuint FreeToCompress(IntPtr cdict);

    [DllImport(Lib, EntryPoint = "ZSTD_decompressStream")]
    private static extern nuint DecompressStream(IntPtr dctx, Buffer* output, Buffer* input);

    [DllImport(Lib, EntryPoint = "ZSTD_decompress_usingDDict")]
    private static extern nuint DecompressUsing(IntPtr dctx, byte* output, nuint room, byte* input, nuint size, IntPtr ddict);

    // Made by `ZDICT_trainFromBuffer` from lines like those of `Lines`. It begins with tables.
    private static readonly byte[] Trained = Convert.FromBase64String(
        "N6Qw7H1f5U4VEOgK0wEAAAAAwIpS7iSTlAnFc0JI8wUAAGhUI5sAAAAEAEsVSQKDAcDVxGDFRQYAAAAAAAAAAAAAAAAAAAAAAACUVJT6"
        + "AgAAAAAAAAAAAAAAAAAAAQAAAAQAAAAIAAAAdWFyZWQgaXMgMTMwMTg4MQpsaW5lIDExNDIgb2YgdGhlIHRleHQ6IDExNDIgc3F1YXJh"
        + "cmVkIGlzIDEwNzMyOTYKbGluZSAxMDM3IG9mIHRoZSB0ZXh0OiAxMDM3IHNxdWFyZTk5IG9mIHRoZSB0ZXh0OiA5OTkgc3F1YXJlZCBp"
        + "cyA5OTgwMDEKbGluZSAxMDAwIG9mMDA1NjkKbGluZSA4Mzggb2YgdGhlIHRleHQ6IDgzOCBzcXVhcmVkIGlzIDcwMjI0NAo5OTA3Ngps"
        + "aW5lIDc3NSBvZiB0aGUgdGV4dDogNzc1IHNxdWFyZWQgaXMgNjAwNjI1CjAzMjI1CmxpbmUgNjM2IG9mIHRoZSB0ZXh0OiA2MzYgc3F1"
        + "YXJlZCBpcyA0MDQ0OTYKMDU4MDkKbGluZSA1NTQgb2YgdGhlIHRleHQ6IDU1NCBzcXVhcmVkIGlzIDMwNjkxNgpvZiB0aGUgdGV4dDog"
        + "NDYyIHNxdWFyZWQgaXMgMjEzNDQ0CmxpbmUgNDYzIG8=");

    // `Lines(0, 20)`, at level 3 with that dictionary, whose name it has, and a checksum.
    private static readonly byte[] WithDictionary = Convert.FromBase64String(
        "KLUv/Wd9X+VO6gENBQBzQwbsqR1qbWratm3bkfbONzt/0Kv2EXmmrYgEPfyIFjmkegxRioWljDAXN3hRwC5l7678u8tV8Lb+n+7Ztt73"
        + "6ZfvbI8OcW6D83Qg3gUDeU3MOt2hO2TMKTNxKMIV1XzZbtMy29laI1+moUMr2gt3P/3DsDN4++EnvsQtzJNWvWIkPBPohqiAC/z/Q/YJ"
        + "HKfQqWIOHLMORLuSmkEoZ4AiR6CGaUU=");

    // `Lines(0, 20)`, at level 19 with `Lines(100, 140)` as a prefix, and no checksum.
    private static readonly byte[] WithPrefix = Convert.FromBase64String(
        "KLUv/WDqAS0EALIBBgvQPc0Hf0qSklY5YyBktzO/27/st2F5GDuocD0HkEwoE2AdEBwBMxMMDjsVJhfnv7lQJoZOf6lkfIp27er3J+Nb"
        + "JZw4Zimc+kDuaUYaSW0zq/viDGqJzcCzxPWc48/EC3qWoemvAn2Da3gQeUpxouCAoOCAoAA3SyN7bOppZfEaawo=");

    private static byte[] Lines(int from, int to)
    {
        var text = new StringBuilder();
        for (int i = from; i < to; i++)
        {
            text.Append("line ").Append(i).Append(" of the text: ").Append(i).Append(" squared is ").Append(i * i).Append('\n');
        }

        return Encoding.UTF8.GetBytes(text.ToString());
    }

    private static readonly byte[] Text = Lines(0, 20);

    private static nuint Error(int code) => (nuint)(nint)(-code);

    private static bool IsText(byte* output) => new ReadOnlySpan<byte>(output, Text.Length).SequenceEqual(Text);

    // 0 if the frame is of the text, 1 if it is of something else, or the error that it ends with. Each call has at most
    // `chunk` bytes of input and of room.
    private static nuint Stream(IntPtr dctx, byte[] frame, byte* output, int chunk)
    {
        new Span<byte>(output, Text.Length).Clear();

        fixed (byte* input = frame)
        {
            Buffer source = new Buffer { Start = input };
            Buffer target = new Buffer { Start = output };

            for (int calls = 0; calls < 1000; calls++)
            {
                source.Size = Math.Min(source.Position + (nuint)chunk, (nuint)frame.Length);
                target.Size = Math.Min(target.Position + (nuint)chunk, (nuint)Text.Length);
                nuint result = DecompressStream(dctx, &target, &source);
                if (result == 0) return target.Position == (nuint)Text.Length && IsText(output) ? 0u : 1u;
                if (result > Error(120)) return result;
            }
        }

        return 2;
    }

    // Which contents there may be a dictionary of, for the decoder and for the encoder.
    private static int Creates()
    {
        byte[] corrupt = (byte[])Trained.Clone();
        corrupt[8] = 0;
        byte[] cut = Trained.AsSpan(0, 60).ToArray();

        (byte[] Content, bool IsAccepted)[] cases =
        {
            (Trained, true),
            (Lines(1, 3), true),
            (new byte[1], true),
            (new byte[] { 0x37, 0xA4, 0x30, 0xEC, 1, 2, 3 }, true),
            (new byte[] { 0x37, 0xA4, 0x30, 0xEC, 1, 2, 3, 4 }, false),
            (corrupt, false),
            (cut, false),
        };

        for (int i = 0; i < cases.Length; i++)
        {
            fixed (byte* content = cases[i].Content)
            {
                nuint size = (nuint)cases[i].Content.Length;
                IntPtr decoders = CreateDictionary(content, size);
                IntPtr encoders = CreateToCompress(content, size, i % 2 == 0 ? 3 : -7);
                if (decoders != IntPtr.Zero != cases[i].IsAccepted) return 2 * i + 1;
                if (encoders != IntPtr.Zero != cases[i].IsAccepted) return 2 * i + 2;
                if (FreeDictionary(decoders) != 0 || FreeToCompress(encoders) != 0) return 20;
            }
        }

        IntPtr empty = CreateDictionary(null, 0);
        IntPtr alsoEmpty = CreateToCompress(null, 5, 0);
        return empty != IntPtr.Zero && alsoEmpty != IntPtr.Zero && FreeDictionary(empty) == 0 && FreeToCompress(alsoEmpty) == 0 ? 0 : 21;
    }

    private static int WithDictionaries(byte* output)
    {
        fixed (byte* trained = Trained)
        fixed (byte* input = WithDictionary)
        {
            IntPtr dictionary = CreateDictionary(trained, (nuint)Trained.Length);
            IntPtr dctx = Create();
            nuint size = (nuint)WithDictionary.Length;
            nuint length = (nuint)Text.Length;

            if (DecompressUsing(dctx, output, length, input, size, dictionary) != length || !IsText(output)) return 1;
            if (DecompressUsing(dctx, output, length, input, size, IntPtr.Zero) != Error(32)) return 2;
            if (DecompressUsing(dctx, output, length - 1, input, size, dictionary) != Error(70)) return 3;
            if (Stream(dctx, WithDictionary, output, 10000) != Error(32)) return 4;

            // The decoder is within the frame that failed.
            if (RefDictionary(dctx, dictionary) != Error(60) || Reset(dctx, 1) != 0) return 5;
            if (RefDictionary(dctx, dictionary) != 0) return 6;

            // For as many frames as there are, however they are divided, and whether or not they are at once.
            foreach (int chunk in new[] { 1, 10000, 64 })
            {
                if (Stream(dctx, WithDictionary, output, chunk) != 0) return 7;
            }

            if (Reset(dctx, 1) != 0 || Stream(dctx, WithDictionary, output, 100) != 0) return 8;
            if (RefDictionary(dctx, IntPtr.Zero) != 0 || Stream(dctx, WithDictionary, output, 100) != Error(32)) return 9;
            if (Reset(dctx, 3) != 0 || RefDictionary(dctx, dictionary) != 0) return 10;
            if (Reset(dctx, 2) != 0 || Stream(dctx, WithDictionary, output, 100) != Error(32)) return 11;

            // A decoder may outlive a dictionary, and be freed after it.
            if (Reset(dctx, 1) != 0 || RefDictionary(dctx, dictionary) != 0) return 12;
            return FreeDictionary(dictionary) == 0 && Free(dctx) == 0 ? 0 : 13;
        }
    }

    private static int WithPrefixes(byte* output)
    {
        byte[] lines = Lines(100, 140);

        fixed (byte* prefix = lines)
        {
            IntPtr dctx = Create();
            nuint size = (nuint)lines.Length;

            foreach (int chunk in new[] { 1, 10000, 64 })
            {
                if (RefPrefix(dctx, prefix, size) != 0 || Stream(dctx, WithPrefix, output, chunk) != 0) return 1;
            }

            // What the decoder is told within a frame, it does not do, and does not look at.
            if (RefPrefix(dctx, prefix, size) != 0) return 11;
            new Span<byte>(output, Text.Length).Clear();

            fixed (byte* input = WithPrefix)
            {
                Buffer part = new Buffer { Start = input, Size = 50 };
                Buffer room = new Buffer { Start = output, Size = (nuint)Text.Length };
                if (DecompressStream(dctx, &room, &part) > Error(120) || part.Position != 50 || room.Position != 0) return 12;
                if (RefPrefix(dctx, prefix + 1, 100) != Error(60) || RefDictionary(dctx, IntPtr.Zero) != Error(60)) return 13;
                if (RefPrefix(dctx, prefix, nuint.MaxValue) != Error(60) || RefDictionary(dctx, (IntPtr)8) != Error(60)) return 15;
                part.Size = (nuint)WithPrefix.Length;
                if (DecompressStream(dctx, &room, &part) != 0 || !IsText(output)) return 14;
            }

            // For one frame only.
            if (Stream(dctx, WithPrefix, output, 100) != Error(20) || Reset(dctx, 1) != 0) return 2;

            // Even if that is one that is skipped.
            if (RefPrefix(dctx, prefix, size) != 0) return 3;
            byte* skipped = stackalloc byte[8] { 0x50, 0x2A, 0x4D, 0x18, 0, 0, 0, 0 };
            Buffer source = new Buffer { Start = skipped, Size = 8 };
            Buffer target = new Buffer { Start = output };
            if (DecompressStream(dctx, &target, &source) != 0) return 4;
            if (Stream(dctx, WithPrefix, output, 100) != Error(20) || Reset(dctx, 1) != 0) return 5;

            // What is there when the frame needs it, and not when the decoder came to refer to it.
            for (int i = 0; i < lines.Length; i++) lines[i] ^= 1;
            if (RefPrefix(dctx, prefix, size) != 0) return 6;
            for (int i = 0; i < lines.Length; i++) lines[i] ^= 1;
            if (Stream(dctx, WithPrefix, output, 100) != 0) return 7;
            if (RefPrefix(dctx, prefix, size) != 0) return 8;
            for (int i = 0; i < lines.Length; i++) lines[i] ^= 1;
            if (Stream(dctx, WithPrefix, output, 100) != 1) return 9;

            return Free(dctx) == 0 ? 0 : 10;
        }
    }

    // 20 zeros, and then a block of four sequences, each of one literal and three bytes from 5 back, with more bits than they
    // need.
    private static readonly byte[] TooManyBits =
    {
        0x28, 0xB5, 0x2F, 0xFD, 0, 0, 0xA0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0xAD, 0, 0, 0x60, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 4, 0x54, 1, 3, 0, 0, 0, 1,
    };

    // A decoder that has just turned to a dictionary looks at how many bits there are before it looks at how much room there
    // is, which is enough here for three of the sequences.
    private static int Turns(byte* output)
    {
        fixed (byte* trained = Trained)
        fixed (byte* input = TooManyBits)
        {
            IntPtr dictionary = CreateDictionary(trained, (nuint)Trained.Length);
            IntPtr dctx = Create();
            nuint size = (nuint)TooManyBits.Length;

            if (DecompressUsing(dctx, output, 32, input, size, IntPtr.Zero) != Error(70)) return 1;
            if (DecompressUsing(dctx, output, 32, input, size, dictionary) != Error(20)) return 2;
            if (DecompressUsing(dctx, output, 32, input, size, dictionary) != Error(70)) return 3;
            return FreeDictionary(dictionary) == 0 && Free(dctx) == 0 ? 0 : 4;
        }
    }

    public static int Main(string[] args)
    {
        byte* output = (byte*)NativeMemory.Alloc((nuint)Text.Length);

        try
        {
            int creates = Creates();
            if (creates != 0) return creates;
        }
        catch (EntryPointNotFoundException)
        {
            return 100;
        }

        int dictionaries = WithDictionaries(output);
        if (dictionaries != 0) return 30 + dictionaries;
        int prefixes = WithPrefixes(output);
        if (prefixes != 0) return 50 + prefixes;
        int turns = Turns(output);
        return turns == 0 ? 0 : 70 + turns;
    }
}
