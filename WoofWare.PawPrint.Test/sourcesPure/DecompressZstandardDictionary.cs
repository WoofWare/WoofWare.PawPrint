using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;

// Decompression with a dictionary or a prefix, through .NET 11's ZstandardDictionary, ZstandardDecoder and ZstandardStream.
// This is compiled against .NET 10, which has none of them, so it finds them by reflection.
public static class Program
{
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

    private delegate OperationStatus DecompressCall(ReadOnlySpan<byte> source, Span<byte> destination, out int consumed, out int written);

    private delegate object CreateCall(ReadOnlySpan<byte> buffer);

    private static Type Find(string name) => typeof(DeflateStream).Assembly.GetType("System.IO.Compression." + name);

    // Whether the decoder reads `frame` as `text`.
    private static bool Reads(object decoder, byte[] frame, byte[] text)
    {
        byte[] output = new byte[text.Length];
        var decompress = decoder.GetType().GetMethod("Decompress").CreateDelegate<DecompressCall>(decoder);
        OperationStatus status = decompress(frame, output, out int consumed, out int written);
        return status == OperationStatus.Done && consumed == frame.Length && written == text.Length && output.AsSpan().SequenceEqual(text);
    }

    public static int Main(string[] args)
    {
        Type dictionaryType = Find("ZstandardDictionary");
        if (dictionaryType == null) return 100;
        Type decoderType = Find("ZstandardDecoder");
        byte[] text = Lines(0, 20);

        var create = dictionaryType.GetMethod("Create", new[] { typeof(ReadOnlySpan<byte>) }).CreateDelegate<CreateCall>();
        object dictionary = create(Trained);
        var data = (ReadOnlyMemory<byte>)dictionaryType.GetProperty("Data").GetValue(dictionary);
        if (!data.Span.SequenceEqual(Trained)) return 1;

        try
        {
            create(Trained.AsSpan(0, 60));
            return 2;
        }
        catch (IOException)
        {
        }

        object decoder = Activator.CreateInstance(decoderType, dictionary);
        if (!Reads(decoder, WithDictionary, text)) return 3;
        MethodInfo reset = decoderType.GetMethod("Reset");
        reset.Invoke(decoder, null);
        if (!Reads(decoder, WithDictionary, text)) return 4;

        // The decoder still refers to the dictionary, which is therefore not freed yet.
        reset.Invoke(decoder, null);
        object other = create(Trained);
        ((IDisposable)dictionary).Dispose();
        if (!Reads(decoder, WithDictionary, text)) return 5;
        ((IDisposable)decoder).Dispose();

        using (Stream stream = (Stream)Find("ZstandardStream")
            .GetConstructor(new[] { typeof(Stream), typeof(CompressionMode), dictionaryType, typeof(bool) })
            .Invoke(new object[] { new MemoryStream(WithDictionary), CompressionMode.Decompress, other, false }))
        {
            var copy = new MemoryStream();
            stream.CopyTo(copy);
            if (!copy.ToArray().AsSpan().SequenceEqual(text)) return 6;
        }

        ((IDisposable)other).Dispose();

        decoder = Activator.CreateInstance(decoderType);
        MethodInfo setPrefix = decoderType.GetMethod("SetPrefix");
        setPrefix.Invoke(decoder, new object[] { new ReadOnlyMemory<byte>(Lines(100, 140)) });
        if (!Reads(decoder, WithPrefix, text)) return 7;

        // A prefix is for one frame.
        reset.Invoke(decoder, null);
        if (Reads(decoder, WithPrefix, text)) return 8;

        ((IDisposable)decoder).Dispose();
        return 0;
    }
}
